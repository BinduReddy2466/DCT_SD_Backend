USE DCT_SD
GO

/* =============================================================================
   DCT_SD - Backfill Script
   File: backfill_migration_record_titles.sql

   Scope: migrates existing data from the old "one MigrationRecords row per
   (Entry Number, Title Sequence) combination" shape to the redesigned
   "one MigrationRecords row per Entry Number submission, with
   MigrationRecordInstances/MigrationRecordTitles underneath" shape (client
   requirement, 2026-12-05 - see dct_sd_main.sql's own redesign comments in
   SECTION 8/8A/8B/9 for the full rationale).

   MUST be run AFTER dct_sd_main.sql has been applied (it depends on the
   MigrationRecordInstances/MigrationRecordTitles tables and the
   MigrationDocuments.MigrationRecordInstanceId column already existing), and
   BEFORE the redesigned application code is deployed (the old code still
   reads/writes the legacy MigrationRecords columns this script consumes).

   Not idempotent in the usual "CREATE IF NOT EXISTS" sense, because this is a
   one-time data migration rather than a schema change - instead, the whole
   migration is wrapped in a single transaction with a guard that skips the
   actual migration work entirely if MigrationRecordInstances already has any
   rows (i.e. this script already ran successfully once), so re-running it
   against an already-migrated database is a safe no-op rather than a
   duplicate-data problem.

   DOES NOT COMMIT ITSELF. Run this script, review the verification SELECTs
   at the end, and only then manually uncomment the COMMIT TRANSACTION line
   (and comment out/remove the ROLLBACK) and re-run just that part - or simply
   re-run the whole script a second time after flipping those two lines, since
   the guard above makes the migration work itself a no-op on the second run.
   This is intentional per standing instruction: no script in this project
   commits destructive-adjacent changes without the user reviewing output
   first.

   Does NOT drop the legacy MigrationRecords columns (RequestNumber,
   OcrExtractionRecordId, EntryNumbersCsv, Title, TitleType, Plan, Block, Lot,
   TitleSequence, MigratedToRdName, MigrationStatus, ProcessingStatus,
   AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt,
   LastFailureReason, TargetSystemActivationStatus, TitleTargetSystemValidation,
   Document_Json) or the legacy MigrationDocuments.MigrationRecordId column -
   those are left in place, now simply unused, for a separate follow-up
   cleanup script to drop only after this backfill and the new application
   code have both been confirmed working in production.
   ============================================================================= */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

-- Second guard clause (legacy MigrationDocuments.MigrationRecordId must still exist): protects a
-- brand-new database stood up directly from the redesigned dct_sd_main.sql, which never had that
-- column at all and has nothing to backfill - without this, the branch below would still be
-- *entered* (MigrationRecordInstances is empty there too) and fail the moment it referenced a
-- column that was never created.
IF NOT EXISTS (SELECT 1 FROM dbo.MigrationRecordInstances)
   AND EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MigrationDocuments') AND name = 'MigrationRecordId')
BEGIN
    -- Step 1: one "survivor" MigrationRecords.Id per real submission - grouped by
    -- (RdCode, RangeEntryNumber, MigrationBatchId), the same key MigrationService's own
    -- trackedGroup logic already uses today (see IX_MigrationRecords_05). RangeEntryNumber and
    -- MigrationBatchId can both be NULL on rows created before those columns existed -
    -- ISNULL-wrapped to fixed sentinels so the subsequent join (plain '=' treats NULL vs NULL as
    -- UNKNOWN, not a match) groups/matches them correctly instead of silently dropping them.
    IF OBJECT_ID('tempdb..#Groups') IS NOT NULL DROP TABLE #Groups;
    SELECT
        RdCode,
        ISNULL(RangeEntryNumber, N'') AS RangeEntryNumberKey,
        ISNULL(MigrationBatchId, '00000000-0000-0000-0000-000000000000') AS MigrationBatchIdKey,
        MIN(Id) AS SurvivorId
    INTO #Groups
    FROM dbo.MigrationRecords
    GROUP BY RdCode, ISNULL(RangeEntryNumber, N''), ISNULL(MigrationBatchId, '00000000-0000-0000-0000-000000000000');

    IF OBJECT_ID('tempdb..#RowToSurvivor') IS NOT NULL DROP TABLE #RowToSurvivor;
    SELECT mr.Id, g.SurvivorId
    INTO #RowToSurvivor
    FROM dbo.MigrationRecords mr
    JOIN #Groups g
      ON mr.RdCode = g.RdCode
     AND ISNULL(mr.RangeEntryNumber, N'') = g.RangeEntryNumberKey
     AND ISNULL(mr.MigrationBatchId, '00000000-0000-0000-0000-000000000000') = g.MigrationBatchIdKey;

    -- Step 2: one MigrationRecordInstances row per (SurvivorId, EntryNumbersCsv) processing
    -- instance. When several sibling rows share the same instance, the one that actually
    -- completed processing (or failed trying) wins over one that was never attempted, so the
    -- surviving instance reflects the real outcome rather than an arbitrary sibling.
    IF OBJECT_ID('tempdb..#Ranked') IS NOT NULL DROP TABLE #Ranked;
    SELECT
        rts.SurvivorId,
        mr.EntryNumbersCsv,
        mr.ProcessingStatus,
        mr.AttemptCount,
        mr.ProcessingStartedAt,
        mr.ProcessingCompletedAt,
        mr.LastAttemptAt,
        mr.LastFailureReason,
        mr.TargetSystemActivationStatus,
        mr.MigratedToRdName,
        mr.Document_Json,
        ROW_NUMBER() OVER (
            PARTITION BY rts.SurvivorId, ISNULL(mr.EntryNumbersCsv, N'')
            ORDER BY
                CASE WHEN mr.ProcessingCompletedAt IS NOT NULL THEN 0 ELSE 1 END,
                mr.LastAttemptAt DESC,
                mr.Id DESC
        ) AS rn
    INTO #Ranked
    FROM dbo.MigrationRecords mr
    JOIN #RowToSurvivor rts ON rts.Id = mr.Id;

    INSERT INTO dbo.MigrationRecordInstances
        (MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt,
         ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus,
         MigratedToRdName, Document_Json)
    SELECT
        SurvivorId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt,
        ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus,
        MigratedToRdName, Document_Json
    FROM #Ranked
    WHERE rn = 1;

    -- Step 3: one MigrationRecordTitles row per legacy MigrationRecords row - every sibling
    -- becomes a Title row under its instance. RangeEntryNumber is NOT NULL on this new table
    -- (matches MigrationRecordTitleConfiguration.IsRequired()), so a legacy NULL is backfilled as
    -- empty string rather than left to violate the constraint.
    INSERT INTO dbo.MigrationRecordTitles
        (MigrationRecordInstanceId, RequestNumber, RangeEntryNumber, OcrExtractionRecordId, Title,
         TitleType, [Plan], Block, Lot, TitleSequence, TitleTargetSystemValidation, MigrationStatus)
    SELECT
        mri.Id, mr.RequestNumber, ISNULL(mr.RangeEntryNumber, N''), mr.OcrExtractionRecordId, mr.Title,
        mr.TitleType, mr.[Plan], mr.Block, mr.Lot, mr.TitleSequence, mr.TitleTargetSystemValidation, mr.MigrationStatus
    FROM dbo.MigrationRecords mr
    JOIN #RowToSurvivor rts ON rts.Id = mr.Id
    JOIN dbo.MigrationRecordInstances mri
      ON mri.MigrationRecordId = rts.SurvivorId
     AND ISNULL(mri.EntryNumbersCsv, N'') = ISNULL(mr.EntryNumbersCsv, N'');

    -- Step 4: re-point every MigrationDocuments row at its new MigrationRecordInstances row (same
    -- survivor + EntryNumbersCsv match as Step 3, joined via the document's existing, still-present
    -- legacy MigrationRecordId).
    UPDATE d
    SET d.MigrationRecordInstanceId = mri.Id
    FROM dbo.MigrationDocuments d
    JOIN dbo.MigrationRecords mr ON mr.Id = d.MigrationRecordId
    JOIN #RowToSurvivor rts ON rts.Id = mr.Id
    JOIN dbo.MigrationRecordInstances mri
      ON mri.MigrationRecordId = rts.SurvivorId
     AND ISNULL(mri.EntryNumbersCsv, N'') = ISNULL(mr.EntryNumbersCsv, N'');

    -- Step 5: re-point RecordHistory's generic audit trail from every non-survivor sibling's Id to
    -- its group's survivor, so existing "who did what" history stays visible under the one
    -- MigrationRecords row that now represents the whole submission (see
    -- MigrationService.cs's batchMemberIds lookup, which this preserves the intent of).
    UPDATE rh
    SET rh.RecordId = rts.SurvivorId
    FROM dbo.RecordHistory rh
    JOIN #RowToSurvivor rts ON rts.Id = rh.RecordId
    WHERE rh.TableName = 'MigrationRecords' AND rh.RecordId <> rts.SurvivorId;

    -- Step 6: delete every non-survivor sibling MigrationRecords row - its per-title/per-instance
    -- data now lives in MigrationRecordTitles/MigrationRecordInstances, and every
    -- MigrationDocuments/RecordHistory reference pointing at it has already been repointed above.
    DELETE mr
    FROM dbo.MigrationRecords mr
    JOIN #RowToSurvivor rts ON rts.Id = mr.Id
    WHERE mr.Id <> rts.SurvivorId;

    -- Step 7: every MigrationDocuments row must now have a MigrationRecordInstanceId. If the guard
    -- below finds any still NULL, STOP - do not let the ALTER COLUMN/index creation run, and
    -- investigate the verification SELECTs at the end before deciding whether to COMMIT or
    -- ROLLBACK.
    IF NOT EXISTS (SELECT 1 FROM dbo.MigrationDocuments WHERE MigrationRecordInstanceId IS NULL)
    BEGIN
        -- Safe only now that every row has a real value - creating this earlier (before backfill
        -- populated the column) could fail the first time two existing documents shared a
        -- FileNameHash while MigrationRecordInstanceId was still NULL on both (see
        -- dct_sd_main.sql's own comment on this in SECTION 9).
        ALTER TABLE dbo.MigrationDocuments ALTER COLUMN MigrationRecordInstanceId INT NOT NULL;

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationDocuments_03' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationDocuments_03 ON dbo.MigrationDocuments (MigrationRecordInstanceId, FileNameHash);
    END

    DROP TABLE #Ranked;
    DROP TABLE #RowToSurvivor;
    DROP TABLE #Groups;
END
ELSE
BEGIN
    PRINT 'backfill_migration_record_titles: nothing to do - either already backfilled (MigrationRecordInstances has rows), or this is a brand-new database that never had the legacy MigrationDocuments.MigrationRecordId column.';
END
GO

/* =============================================================================
   Verification - review all of this BEFORE deciding to COMMIT or ROLLBACK below.
   ============================================================================= */
SELECT COUNT(*) AS LegacyMigrationRecordsRemaining FROM dbo.MigrationRecords;                 -- expect: one row per real submission
SELECT COUNT(*) AS NewMigrationRecordInstances      FROM dbo.MigrationRecordInstances;
SELECT COUNT(*) AS NewMigrationRecordTitles         FROM dbo.MigrationRecordTitles;
SELECT COUNT(*) AS DocumentsStillUnlinked           FROM dbo.MigrationDocuments WHERE MigrationRecordInstanceId IS NULL; -- expect: 0
SELECT COUNT(*) AS OrphanedRecordHistoryRows FROM dbo.RecordHistory rh
    WHERE rh.TableName = 'MigrationRecords' AND NOT EXISTS (SELECT 1 FROM dbo.MigrationRecords mr WHERE mr.Id = rh.RecordId); -- expect: 0
-- Spot-check: every surviving MigrationRecords row should now have at least one instance, and
-- every instance at least one title.
SELECT TOP 20 mr.Id, mr.RdCode, mr.RangeEntryNumber, mr.MigrationBatchId,
       (SELECT COUNT(*) FROM dbo.MigrationRecordInstances mri WHERE mri.MigrationRecordId = mr.Id) AS InstanceCount,
       (SELECT COUNT(*) FROM dbo.MigrationRecordTitles mrt
          JOIN dbo.MigrationRecordInstances mri2 ON mri2.Id = mrt.MigrationRecordInstanceId
          WHERE mri2.MigrationRecordId = mr.Id) AS TitleCount
FROM dbo.MigrationRecords mr
ORDER BY mr.Id DESC;

-- GO decision point: review the verification output above.
--   - Everything looks correct -> comment out the ROLLBACK line below and uncomment the COMMIT
--     line, then re-run just this final batch (BEGIN TRANSACTION ... COMMIT is still open from
--     above in the same session/script execution).
--   - Anything looks wrong -> leave the ROLLBACK as-is (or just disconnect without committing);
--     nothing above this point has been made permanent yet.
-- COMMIT TRANSACTION;
ROLLBACK TRANSACTION;
GO
