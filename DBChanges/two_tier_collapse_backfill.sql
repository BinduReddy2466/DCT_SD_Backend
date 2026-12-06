USE DCT_SD
GO

/* =============================================================================
   DCT_SD - Backfill Script
   File: two_tier_collapse_backfill.sql

   Scope: migrates existing data from the three-tier
   "MigrationRecords -> MigrationRecordInstances -> MigrationRecordTitles/MigrationDocuments"
   shape to the collapsed two-tier "MigrationRecords -> MigrationRecordTitles/MigrationDocuments"
   shape (architecture simplification, 2026-12-06 - no traced business requirement depends on
   per-sub-group ProcessingStatus/AttemptCount/etc divergence; see dct_sd_main.sql's own
   SECTION 8/8B/9 redesign comments for the full rationale).

   MUST be run AFTER dct_sd_main.sql has been applied (it depends on the new
   MigrationRecords.ProcessingStatus/AttemptCount/.../Document_Json columns and the new
   MigrationRecordTitles.MigrationRecordId/EntryNumbersCsv and
   MigrationDocuments.MigrationRecordId/EntryNumbersCsv catch-up columns already existing), and
   BEFORE the redesigned application code (the one with MigrationRecordInstances removed) is
   deployed - the currently-live code still reads/writes MigrationRecordInstances and the legacy
   MigrationRecordInstanceId columns this script retires.

   Not idempotent in the usual "CREATE IF NOT EXISTS" sense, because this is a one-time data
   migration rather than a schema change - instead, the whole migration (data copy-up AND the
   finalize DDL that retires the old tier) is wrapped in a single transaction with a guard that
   skips the work entirely once dbo.MigrationRecordInstances no longer exists (i.e. this script
   already ran and was committed), so re-running it against an already-collapsed database is a
   safe no-op.

   DOES NOT COMMIT ITSELF. Run this script, review the verification SELECTs at the end, and only
   then manually uncomment the COMMIT TRANSACTION line (and comment out/remove the ROLLBACK) and
   re-run just that part - or simply re-run the whole script a second time after flipping those two
   lines, since the guard above makes the migration work itself a no-op on the second run. This is
   intentional per standing instruction: no script in this project commits destructive-adjacent
   changes without the user reviewing output first.

   What this script does, in order:
     1. Picks one "representative" MigrationRecordInstances row per MigrationRecords row (same
        ROW_NUMBER tie-break already used by backfill_migration_record_titles.sql: completed beats
        attempted beats never-attempted, then most recent LastAttemptAt, then highest Id) and
        copies its ProcessingStatus/AttemptCount/ProcessingStartedAt/ProcessingCompletedAt/
        LastAttemptAt/LastFailureReason/TargetSystemActivationStatus/MigratedToRdName onto the
        parent MigrationRecords row.
     2. Merges every instance's own Document_Json into MigrationRecords.Document_Json as a single
        flat JSON object keyed by ISNULL(EntryNumbersCsv, '') - the exact shape
        Helpers/MigrationRecordDocumentJsonHelper.cs's GetGroupDocumentJson/SetGroupDocumentJson
        already read/write (confirmed against the actual helper code, not just the design plan).
     3. Re-points every MigrationRecordTitles/MigrationDocuments row from MigrationRecordInstanceId
        to the new MigrationRecordId + EntryNumbersCsv columns - a pure UPDATE, no new rows
        created, no Id changes, so nothing that references these rows by Id (e.g. RecordHistory,
        which only ever keys off MigrationRecords/ManualValidationRequests, never
        MigrationRecordInstances) is affected.
     4. Only once every child row has a non-null MigrationRecordId: tightens MigrationRecordId to
        NOT NULL on both child tables, drops the legacy MigrationRecordInstanceId column/FK/index
        from both (MigrationRecordTitles.FK_MigrationRecordTitles_01, IX_MigrationRecordTitles_03;
        MigrationDocuments.FK_MigrationDocuments_01, UK_MigrationDocuments_01 (old shape),
        IX_MigrationDocuments_03), recreates UK_MigrationDocuments_01 on the new
        (MigrationRecordId, EntryNumbersCsv, FileNameHash) shape (matching a brand-new database's
        own constraint name/definition), drops the three trg_MigrationRecordInstances_* triggers,
        archives (renames, does NOT drop) MigrationRecordInstances_Log/_Hist to an _Archived
        suffix so the full pre-collapse audit history stays queryable, then drops the
        MigrationRecordInstances table itself (its own PK/FK/UK/IX/grants go with it).

   What is NOT preservable: if two sub-groups under the same MigrationRecords row had genuinely
   different ProcessingStatus/AttemptCount/timing/failure history, only the representative
   sub-group's values survive on the merged row - an accepted, already-agreed tradeoff (no live
   functionality reads per-sub-group divergence; document-level status remains the source of truth
   for partial outcomes either way). The full pre-collapse detail remains readable in the archived
   MigrationRecordInstances_Log_Archived/_Hist_Archived tables.
   ============================================================================= */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID('dbo.MigrationRecordInstances', 'U') IS NOT NULL
BEGIN
    -- Step 1: one representative instance per MigrationRecords row.
    IF OBJECT_ID('tempdb..#RepInstance') IS NOT NULL DROP TABLE #RepInstance;
    SELECT
        mri.Id AS InstanceId,
        mri.MigrationRecordId,
        mri.ProcessingStatus,
        mri.AttemptCount,
        mri.ProcessingStartedAt,
        mri.ProcessingCompletedAt,
        mri.LastAttemptAt,
        mri.LastFailureReason,
        mri.TargetSystemActivationStatus,
        mri.MigratedToRdName,
        ROW_NUMBER() OVER (
            PARTITION BY mri.MigrationRecordId
            ORDER BY
                CASE WHEN mri.ProcessingCompletedAt IS NOT NULL THEN 0 ELSE 1 END,
                mri.LastAttemptAt DESC,
                mri.Id DESC
        ) AS rn
    INTO #RepInstance
    FROM dbo.MigrationRecordInstances mri;

    UPDATE mr
    SET mr.ProcessingStatus = ri.ProcessingStatus,
        mr.AttemptCount = ri.AttemptCount,
        mr.ProcessingStartedAt = ri.ProcessingStartedAt,
        mr.ProcessingCompletedAt = ri.ProcessingCompletedAt,
        mr.LastAttemptAt = ri.LastAttemptAt,
        mr.LastFailureReason = ri.LastFailureReason,
        mr.TargetSystemActivationStatus = ri.TargetSystemActivationStatus,
        mr.MigratedToRdName = ri.MigratedToRdName
    FROM dbo.MigrationRecords mr
    JOIN #RepInstance ri ON ri.MigrationRecordId = mr.Id AND ri.rn = 1;

    -- Step 2: Document_Json union - one flat JSON object per MigrationRecords row, keyed by
    -- ISNULL(EntryNumbersCsv, '') -> that instance's own Document_Json blob, verbatim (not
    -- re-stringified - matches SetGroupDocumentJson, which assigns the parsed node, not a string).
    IF OBJECT_ID('tempdb..#DocJsonPairs') IS NOT NULL DROP TABLE #DocJsonPairs;
    SELECT
        mri.MigrationRecordId,
        N'"' + STRING_ESCAPE(ISNULL(mri.EntryNumbersCsv, N''), 'json') + N'":' + mri.Document_Json AS Pair
    INTO #DocJsonPairs
    FROM dbo.MigrationRecordInstances mri
    WHERE mri.Document_Json IS NOT NULL;

    UPDATE mr
    SET mr.Document_Json = N'{' + agg.Pairs + N'}'
    FROM dbo.MigrationRecords mr
    JOIN (
        SELECT MigrationRecordId, STRING_AGG(Pair, N',') AS Pairs
        FROM #DocJsonPairs
        GROUP BY MigrationRecordId
    ) agg ON agg.MigrationRecordId = mr.Id;

    -- Step 3: re-point MigrationRecordTitles/MigrationDocuments at the record directly.
    UPDATE t
    SET t.MigrationRecordId = mri.MigrationRecordId,
        t.EntryNumbersCsv = mri.EntryNumbersCsv
    FROM dbo.MigrationRecordTitles t
    JOIN dbo.MigrationRecordInstances mri ON mri.Id = t.MigrationRecordInstanceId;

    UPDATE d
    SET d.MigrationRecordId = mri.MigrationRecordId,
        d.EntryNumbersCsv = mri.EntryNumbersCsv
    FROM dbo.MigrationDocuments d
    JOIN dbo.MigrationRecordInstances mri ON mri.Id = d.MigrationRecordInstanceId;

    -- Step 4: finalize - only once every child row has a real MigrationRecordId. If the guard
    -- below finds any still NULL, this block is skipped entirely (no DDL runs) - investigate the
    -- verification SELECTs further down before deciding whether to COMMIT or ROLLBACK.
    IF NOT EXISTS (SELECT 1 FROM dbo.MigrationRecordTitles WHERE MigrationRecordId IS NULL)
       AND NOT EXISTS (SELECT 1 FROM dbo.MigrationDocuments WHERE MigrationRecordId IS NULL)
    BEGIN
        -- MigrationRecordTitles: drop the old instance-pointing FK/index, then the legacy column.
        IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationRecordTitles_01' AND parent_object_id = OBJECT_ID('dbo.MigrationRecordTitles'))
            ALTER TABLE dbo.MigrationRecordTitles DROP CONSTRAINT FK_MigrationRecordTitles_01;
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecordTitles_03' AND object_id = OBJECT_ID('dbo.MigrationRecordTitles'))
            DROP INDEX IX_MigrationRecordTitles_03 ON dbo.MigrationRecordTitles;
        ALTER TABLE dbo.MigrationRecordTitles ALTER COLUMN MigrationRecordId INT NOT NULL;
        IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MigrationRecordTitles') AND name = 'MigrationRecordInstanceId')
            ALTER TABLE dbo.MigrationRecordTitles DROP COLUMN MigrationRecordInstanceId;

        -- MigrationDocuments: drop the old instance-pointing FK/unique index/index, then the
        -- legacy column, then recreate the unique index on the new shape (same name, matching a
        -- brand-new database's own constraint - safe to reuse now that the old one is gone).
        IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationDocuments_01' AND parent_object_id = OBJECT_ID('dbo.MigrationDocuments'))
            ALTER TABLE dbo.MigrationDocuments DROP CONSTRAINT FK_MigrationDocuments_01;
        -- UK_MigrationDocuments_01 was declared inline (CONSTRAINT ... UNIQUE) in both the original
        -- three-tier CREATE TABLE and the current two-tier one, which makes it a genuine UNIQUE KEY
        -- constraint, not a free-standing index - SQL Server rejects DROP INDEX against a
        -- constraint-backed index (error 3723), so this must go through DROP CONSTRAINT instead.
        IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UK_MigrationDocuments_01' AND parent_object_id = OBJECT_ID('dbo.MigrationDocuments'))
            ALTER TABLE dbo.MigrationDocuments DROP CONSTRAINT UK_MigrationDocuments_01;
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationDocuments_03' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            DROP INDEX IX_MigrationDocuments_03 ON dbo.MigrationDocuments;
        ALTER TABLE dbo.MigrationDocuments ALTER COLUMN MigrationRecordId INT NOT NULL;
        IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MigrationDocuments') AND name = 'MigrationRecordInstanceId')
            ALTER TABLE dbo.MigrationDocuments DROP COLUMN MigrationRecordInstanceId;
        -- Recreated as a plain unique index (not a named CONSTRAINT) going forward - simpler to
        -- manage/drop in any future redesign than the constraint-backed form above.
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationDocuments_01' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments (MigrationRecordId, EntryNumbersCsv, FileNameHash);

        -- Retire MigrationRecordInstances itself - triggers first, then archive its Log/Hist
        -- shadow tables (rename, not drop - keeps the full per-sub-group audit trail readable),
        -- then the table (its own PK/FK/UK/IX/grants all go with it).
        IF OBJECT_ID('dbo.trg_MigrationRecordInstances_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_I;
        IF OBJECT_ID('dbo.trg_MigrationRecordInstances_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_U;
        IF OBJECT_ID('dbo.trg_MigrationRecordInstances_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_D;

        IF OBJECT_ID('dbo.MigrationRecordInstances_Log', 'U') IS NOT NULL
           AND OBJECT_ID('dbo.MigrationRecordInstances_Log_Archived', 'U') IS NULL
            EXEC sp_rename 'dbo.MigrationRecordInstances_Log', 'MigrationRecordInstances_Log_Archived';
        IF OBJECT_ID('dbo.MigrationRecordInstances_Hist', 'U') IS NOT NULL
           AND OBJECT_ID('dbo.MigrationRecordInstances_Hist_Archived', 'U') IS NULL
            EXEC sp_rename 'dbo.MigrationRecordInstances_Hist', 'MigrationRecordInstances_Hist_Archived';

        DROP TABLE dbo.MigrationRecordInstances;
    END
    ELSE
    BEGIN
        PRINT 'two_tier_collapse_backfill: finalize DDL skipped - some MigrationRecordTitles/MigrationDocuments rows still have a NULL MigrationRecordId. Review the verification SELECTs below before deciding whether to COMMIT or ROLLBACK.';
    END

    DROP TABLE #RepInstance;
    DROP TABLE #DocJsonPairs;
END
ELSE
BEGIN
    PRINT 'two_tier_collapse_backfill: nothing to do - MigrationRecordInstances no longer exists (already collapsed, or a brand-new two-tier database).';
END
GO

/* =============================================================================
   Verification - review all of this BEFORE deciding to COMMIT or ROLLBACK below.
   ============================================================================= */
SELECT COUNT(*) AS MigrationRecordsTotal FROM dbo.MigrationRecords;
SELECT COUNT(*) AS MigrationRecordTitlesStillUnlinked FROM dbo.MigrationRecordTitles WHERE MigrationRecordId IS NULL; -- expect: 0
SELECT COUNT(*) AS MigrationDocumentsStillUnlinked FROM dbo.MigrationDocuments WHERE MigrationRecordId IS NULL;       -- expect: 0
SELECT COUNT(*) AS MigrationRecordInstancesTableStillExists
    FROM sys.tables WHERE name = 'MigrationRecordInstances'; -- expect: 0 once the finalize block has run
SELECT COUNT(*) AS ArchivedLogRows  FROM sys.tables WHERE name = 'MigrationRecordInstances_Log_Archived';  -- expect: 1
SELECT COUNT(*) AS ArchivedHistRows FROM sys.tables WHERE name = 'MigrationRecordInstances_Hist_Archived'; -- expect: 1

-- Spot-check: every MigrationRecords row that used to have a ProcessingStatus should still have
-- one, every Title/Document should have a real MigrationRecordId, and Document_Json should be
-- valid JSON (checked by CK_MigrationRecords_DocumentJson already, re-verified here for visibility).
SELECT TOP 20 mr.Id, mr.RdCode, mr.RangeEntryNumber, mr.ProcessingStatus, mr.AttemptCount,
       ISJSON(mr.Document_Json) AS DocumentJsonIsValid,
       (SELECT COUNT(*) FROM dbo.MigrationRecordTitles t WHERE t.MigrationRecordId = mr.Id) AS TitleCount,
       (SELECT COUNT(*) FROM dbo.MigrationDocuments d WHERE d.MigrationRecordId = mr.Id) AS DocumentCount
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
