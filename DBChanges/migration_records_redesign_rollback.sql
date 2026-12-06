USE DCT_SD
GO

/* =============================================================================
   DCT_SD - MigrationRecords Three-Tier Redesign - ROLLBACK SCRIPT
   File: migration_records_redesign_rollback.sql

   Reverses migration_records_redesign.sql: takes a database that has already
   been migrated to the three-tier schema (MigrationRecords /
   MigrationRecordInstances / MigrationRecordTitles, MigrationDocuments
   pointing at MigrationRecordInstances) back to the old, pre-redesign
   MigrationRecords schema (one MigrationRecords row per Entry Number x Title
   Sequence combination, MigrationDocuments pointing directly at
   MigrationRecords).

   *** KNOWN DATA-FAN-OUT LOSSINESS - READ BEFORE RUNNING ***
   The old schema had no concept of a shared "processing instance" - every
   Title Sequence was its own fully independent MigrationRecords row, and
   MigrationDocuments pointed at one specific such row. The redesign merged
   all of a submission's Title Sequences under shared MigrationRecordInstances
   rows, and re-pointed MigrationDocuments at the INSTANCE, not at any one
   specific Title row. This rollback FANS OUT every MigrationRecordTitles row
   back into its own MigrationRecords row (so no Title/record data is lost),
   but it CANNOT recover which specific original sibling row a document used
   to belong to when an instance has more than one Title - that finer-grained
   association no longer exists anywhere in the database. Where an instance
   has multiple titles, every document that instance owns is reattached to
   just ONE representative fanned-out row (the lowest-Id Title under that
   instance) - see SECTION 5 below. Review the verification queries at the
   end, specifically the "instances with >1 title" count, before deciding
   whether this default is acceptable for your data or needs manual
   correction first.

   Similarly, RecordHistory rows were re-pointed from non-survivor rows onto
   their group's survivor row during the forward migration's backfill, and
   the original non-survivor RecordId values were never preserved anywhere -
   this rollback does NOT attempt to re-split RecordHistory back out; it stays
   consolidated under whichever row ends up with the original survivor's Id
   (see SECTION 4).

   DOES NOT COMMIT ITSELF - same convention as migration_records_redesign.sql:
   run, review the verification SELECTs, then manually swap ROLLBACK for
   COMMIT once satisfied.
   ============================================================================= */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

/* =============================================================================
   SECTION 1 - Drop the redesigned triggers (their bodies reference columns
   that are about to disappear again from MigrationRecords/MigrationDocuments,
   or tables that are about to be dropped entirely).
   ============================================================================= */
IF OBJECT_ID('dbo.trg_MigrationRecords_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecords_I;
IF OBJECT_ID('dbo.trg_MigrationRecords_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecords_U;
IF OBJECT_ID('dbo.trg_MigrationRecords_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecords_D;
IF OBJECT_ID('dbo.trg_MigrationDocuments_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationDocuments_I;
IF OBJECT_ID('dbo.trg_MigrationDocuments_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationDocuments_U;
IF OBJECT_ID('dbo.trg_MigrationDocuments_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationDocuments_D;
IF OBJECT_ID('dbo.trg_MigrationRecordInstances_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_I;
IF OBJECT_ID('dbo.trg_MigrationRecordInstances_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_U;
IF OBJECT_ID('dbo.trg_MigrationRecordInstances_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_D;
IF OBJECT_ID('dbo.trg_MigrationRecordTitles_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordTitles_I;
IF OBJECT_ID('dbo.trg_MigrationRecordTitles_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordTitles_U;
IF OBJECT_ID('dbo.trg_MigrationRecordTitles_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordTitles_D;
GO

/* =============================================================================
   SECTION 2 - Drop the redesign's own _Log/_Hist audit tables.
   ============================================================================= */
IF OBJECT_ID('dbo.MigrationRecordInstances_Log', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordInstances_Log;
IF OBJECT_ID('dbo.MigrationRecordInstances_Hist', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordInstances_Hist;
IF OBJECT_ID('dbo.MigrationRecordTitles_Log', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordTitles_Log;
IF OBJECT_ID('dbo.MigrationRecordTitles_Hist', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordTitles_Hist;
GO

/* =============================================================================
   SECTION 3 - Re-add the legacy columns (nullable for now - populated in
   SECTION 4 below, then tightened to NOT NULL/defaulted in SECTION 6).
   ============================================================================= */
ALTER TABLE dbo.MigrationRecords ADD
    RequestNumber         NVARCHAR(30)      NULL,
    OcrExtractionRecordId INT               NULL,
    EntryNumbersCsv       NVARCHAR(200)     NULL,
    Title                 NVARCHAR(50)      NULL,
    TitleType             INT               NULL,
    [Plan]                NVARCHAR(255)      NULL,
    Block                 NVARCHAR(255)      NULL,
    Lot                   NVARCHAR(255)      NULL,
    TitleSequence         NVARCHAR(50)      NULL,
    MigratedToRdName      NVARCHAR(150)     NULL,
    MigrationStatus       NVARCHAR(50)      NULL,
    ProcessingStatus      NVARCHAR(20)      NULL,
    AttemptCount          INT               NOT NULL CONSTRAINT DF_MigrationRecords_AttemptCount DEFAULT ((0)),
    ProcessingStartedAt   DATETIME2         NULL,
    ProcessingCompletedAt DATETIME2         NULL,
    LastAttemptAt         DATETIME2         NULL,
    LastFailureReason     NVARCHAR(500)     NULL,
    TargetSystemActivationStatus NVARCHAR(20)  NULL,
    TitleTargetSystemValidation   NVARCHAR(100) NULL,
    Document_Json         NVARCHAR(MAX)     NULL;
GO

ALTER TABLE dbo.MigrationDocuments ADD MigrationRecordId INT NULL;
GO

/* =============================================================================
   SECTION 4 - Fan out every MigrationRecordTitles row back into its own
   MigrationRecords row. The original survivor row (same Id it has today)
   is reused for exactly one title per parent (FanRank = 1 below, chosen as
   the lowest MigrationRecordInstances.Id then lowest MigrationRecordTitles.Id)
   so nothing else pointing at that Id (e.g. any FK not managed by this
   script) breaks; every other title gets a newly-inserted MigrationRecords
   row. Parent-level fields (MigrationDate, RdCode, RdName, SdStatus,
   MigrationType, ProcessedBy*, ApiResponse*, TargetSystemValidation,
   EntryNumberRangeCsv, MigrationBatchId - all still live on MigrationRecords,
   untouched throughout) and instance-level fields are duplicated onto every
   fanned-out row, matching how the OLD schema actually stored them (every
   sibling row carried its own identical copy - see
   migration_crossproduct_title_entry in project notes for the confirmed
   cross-product behavior this mirrors).
   ============================================================================= */
IF OBJECT_ID('tempdb..#Fanout') IS NOT NULL DROP TABLE #Fanout;
SELECT
    mr.Id AS ParentId,
    mri.Id AS InstanceId,
    mrt.Id AS TitleId,
    ROW_NUMBER() OVER (PARTITION BY mr.Id ORDER BY mri.Id, mrt.Id) AS FanRank,
    ROW_NUMBER() OVER (PARTITION BY mri.Id ORDER BY mrt.Id) AS TitleRankInInstance,
    mrt.RequestNumber, mrt.RangeEntryNumber, mrt.OcrExtractionRecordId, mrt.Title, mrt.TitleType,
    mrt.[Plan], mrt.Block, mrt.Lot, mrt.TitleSequence, mrt.TitleTargetSystemValidation, mrt.MigrationStatus,
    mri.EntryNumbersCsv, mri.ProcessingStatus, mri.AttemptCount, mri.ProcessingStartedAt,
    mri.ProcessingCompletedAt, mri.LastAttemptAt, mri.LastFailureReason,
    mri.TargetSystemActivationStatus, mri.MigratedToRdName, mri.Document_Json
INTO #Fanout
FROM dbo.MigrationRecords mr
JOIN dbo.MigrationRecordInstances mri ON mri.MigrationRecordId = mr.Id
JOIN dbo.MigrationRecordTitles mrt ON mrt.MigrationRecordInstanceId = mri.Id;

-- The existing survivor row keeps its Id - just fill in the legacy columns from its FanRank = 1 title.
UPDATE mr
SET mr.RequestNumber = f.RequestNumber,
    mr.OcrExtractionRecordId = f.OcrExtractionRecordId,
    mr.EntryNumbersCsv = f.EntryNumbersCsv,
    mr.Title = f.Title,
    mr.TitleType = f.TitleType,
    mr.[Plan] = f.[Plan],
    mr.Block = f.Block,
    mr.Lot = f.Lot,
    mr.TitleSequence = f.TitleSequence,
    mr.MigratedToRdName = f.MigratedToRdName,
    mr.MigrationStatus = f.MigrationStatus,
    mr.ProcessingStatus = f.ProcessingStatus,
    mr.AttemptCount = f.AttemptCount,
    mr.ProcessingStartedAt = f.ProcessingStartedAt,
    mr.ProcessingCompletedAt = f.ProcessingCompletedAt,
    mr.LastAttemptAt = f.LastAttemptAt,
    mr.LastFailureReason = f.LastFailureReason,
    mr.TargetSystemActivationStatus = f.TargetSystemActivationStatus,
    mr.TitleTargetSystemValidation = f.TitleTargetSystemValidation,
    mr.Document_Json = f.Document_Json,
    mr.RangeEntryNumber = f.RangeEntryNumber
FROM dbo.MigrationRecords mr
JOIN #Fanout f ON f.ParentId = mr.Id AND f.FanRank = 1;

-- Every other title under the same parent becomes a brand-new MigrationRecords row, carrying its
-- own copy of every parent-level field (read from the survivor row, which already has them).
-- Written as a MERGE (always "not matched") rather than a plain INSERT...SELECT purely so OUTPUT
-- can capture the source row's TitleId alongside the new IDENTITY value - a plain INSERT's OUTPUT
-- clause cannot reference anything outside inserted/deleted.
IF OBJECT_ID('tempdb..#NewIds') IS NOT NULL DROP TABLE #NewIds;
CREATE TABLE #NewIds (NewId INT NOT NULL, TitleId INT NOT NULL);

MERGE INTO dbo.MigrationRecords AS tgt
USING (
    SELECT
        f.TitleId,
        mr.MigrationDate, mr.RdCode, mr.RdName, mr.SdStatus, mr.MigrationType, mr.ProcessedByUserId,
        mr.ProcessedByUsername, mr.ApiResponseJson, mr.ApiResponseAt, mr.TargetSystemValidation,
        f.RangeEntryNumber, mr.EntryNumberRangeCsv, mr.MigrationBatchId,
        f.RequestNumber, f.OcrExtractionRecordId, f.EntryNumbersCsv, f.Title, f.TitleType, f.[Plan],
        f.Block, f.Lot, f.TitleSequence, f.MigratedToRdName, f.MigrationStatus, f.ProcessingStatus,
        f.AttemptCount, f.ProcessingStartedAt, f.ProcessingCompletedAt, f.LastAttemptAt,
        f.LastFailureReason, f.TargetSystemActivationStatus, f.TitleTargetSystemValidation, f.Document_Json
    FROM #Fanout f
    JOIN dbo.MigrationRecords mr ON mr.Id = f.ParentId
    WHERE f.FanRank > 1
) AS src
ON 1 = 0
WHEN NOT MATCHED THEN
    INSERT (MigrationDate, RdCode, RdName, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername,
            ApiResponseJson, ApiResponseAt, TargetSystemValidation, RangeEntryNumber, EntryNumberRangeCsv,
            MigrationBatchId, RequestNumber, OcrExtractionRecordId, EntryNumbersCsv, Title, TitleType,
            [Plan], Block, Lot, TitleSequence, MigratedToRdName, MigrationStatus, ProcessingStatus,
            AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason,
            TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json)
    VALUES (src.MigrationDate, src.RdCode, src.RdName, src.SdStatus, src.MigrationType, src.ProcessedByUserId, src.ProcessedByUsername,
            src.ApiResponseJson, src.ApiResponseAt, src.TargetSystemValidation, src.RangeEntryNumber, src.EntryNumberRangeCsv,
            src.MigrationBatchId, src.RequestNumber, src.OcrExtractionRecordId, src.EntryNumbersCsv, src.Title, src.TitleType,
            src.[Plan], src.Block, src.Lot, src.TitleSequence, src.MigratedToRdName, src.MigrationStatus, src.ProcessingStatus,
            src.AttemptCount, src.ProcessingStartedAt, src.ProcessingCompletedAt, src.LastAttemptAt, src.LastFailureReason,
            src.TargetSystemActivationStatus, src.TitleTargetSystemValidation, src.Document_Json)
OUTPUT inserted.Id, src.TitleId INTO #NewIds (NewId, TitleId);

-- Map every title to whichever MigrationRecords.Id now represents it (the survivor's own Id for
-- FanRank = 1, a newly-inserted Id otherwise).
IF OBJECT_ID('tempdb..#TitleToRecordId') IS NOT NULL DROP TABLE #TitleToRecordId;
SELECT f.TitleId, f.ParentId AS RecordId
INTO #TitleToRecordId
FROM #Fanout f
WHERE f.FanRank = 1
UNION ALL
SELECT n.TitleId, n.NewId
FROM #NewIds n;
GO

/* =============================================================================
   SECTION 5 - Re-point MigrationDocuments.MigrationRecordId. Per instance,
   every document is attached to the FanRank-1-within-instance title's
   MigrationRecords row (TitleRankInInstance = 1 in #Fanout) - see the
   fan-out lossiness note at the top of this file: an instance with more than
   one title cannot have its documents split back across those titles, since
   that original per-sibling association no longer exists in the data.
   ============================================================================= */
IF OBJECT_ID('tempdb..#InstanceRepresentative') IS NOT NULL DROP TABLE #InstanceRepresentative;
SELECT f.InstanceId, t.RecordId
INTO #InstanceRepresentative
FROM #Fanout f
JOIN #TitleToRecordId t ON t.TitleId = f.TitleId
WHERE f.TitleRankInInstance = 1;

UPDATE d
SET d.MigrationRecordId = rep.RecordId
FROM dbo.MigrationDocuments d
JOIN #InstanceRepresentative rep ON rep.InstanceId = d.MigrationRecordInstanceId;
GO

DROP TABLE #Fanout;
DROP TABLE #NewIds;
DROP TABLE #TitleToRecordId;
DROP TABLE #InstanceRepresentative;
GO

/* =============================================================================
   SECTION 6 - Tighten columns back to their original NOT NULL/constrained
   shape, now that every row has real data. Every step that depends on
   MigrationDocuments.MigrationRecordId being fully populated is skipped if
   the guard below finds any row still NULL (matching this project's standing
   convention - see migration_records_redesign.sql's own SECTION 7) - the
   DocumentsStillUnlinked verification query near the end of this script will
   then read nonzero, which is the signal to ROLLBACK and investigate rather
   than COMMIT.
   ============================================================================= */
ALTER TABLE dbo.MigrationRecords ALTER COLUMN RequestNumber NVARCHAR(30) NOT NULL;
GO

ALTER TABLE dbo.MigrationRecords ADD CONSTRAINT FK_MigrationRecords_01 FOREIGN KEY (OcrExtractionRecordId) REFERENCES dbo.OcrExtractionRecords (Id);
ALTER TABLE dbo.MigrationRecords ADD CONSTRAINT CK_MigrationRecords_DocumentJson CHECK (Document_Json IS NULL OR ISJSON(Document_Json) = 1);
GO

CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationRecords_01 ON dbo.MigrationRecords (RequestNumber, RangeEntryNumber, TitleSequence);
CREATE NONCLUSTERED INDEX IX_MigrationRecords_02 ON dbo.MigrationRecords (MigrationStatus);
CREATE NONCLUSTERED INDEX IX_MigrationRecords_03 ON dbo.MigrationRecords (OcrExtractionRecordId);
CREATE NONCLUSTERED INDEX IX_MigrationRecords_04 ON dbo.MigrationRecords (ProcessingStatus);
GO

IF NOT EXISTS (SELECT 1 FROM dbo.MigrationDocuments WHERE MigrationRecordId IS NULL)
BEGIN
    ALTER TABLE dbo.MigrationDocuments ALTER COLUMN MigrationRecordId INT NOT NULL;

    IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationDocuments_01' AND parent_object_id = OBJECT_ID('dbo.MigrationDocuments'))
        ALTER TABLE dbo.MigrationDocuments DROP CONSTRAINT FK_MigrationDocuments_01;
    IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationDocuments_01' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
        DROP INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments;
    IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationDocuments_03' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
        DROP INDEX IX_MigrationDocuments_03 ON dbo.MigrationDocuments;

    ALTER TABLE dbo.MigrationDocuments DROP COLUMN MigrationRecordInstanceId;

    ALTER TABLE dbo.MigrationDocuments ADD CONSTRAINT FK_MigrationDocuments_01 FOREIGN KEY (MigrationRecordId) REFERENCES dbo.MigrationRecords (Id);
    CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments (MigrationRecordId, FileNameHash);
    CREATE NONCLUSTERED INDEX IX_MigrationDocuments_01 ON dbo.MigrationDocuments (MigrationRecordId);
END
ELSE
BEGIN
    PRINT 'migration_records_redesign_rollback: MigrationDocuments still has rows with no MigrationRecordId after fan-out - skipped NOT NULL/index finalization and left MigrationRecordInstanceId in place. Review the verification output below before deciding whether to COMMIT.';
END
GO

/* =============================================================================
   SECTION 7 - Drop the redesign's own tables entirely (their data has all
   been fanned out into MigrationRecords by now).
   ============================================================================= */
IF OBJECT_ID('dbo.MigrationRecordTitles', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordTitles;
IF OBJECT_ID('dbo.MigrationRecordInstances', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordInstances;
GO

/* =============================================================================
   SECTION 8 - Recreate the old, wide-column triggers exactly as they were
   before the redesign (captured from git commit 3908d27).
   ============================================================================= */
EXEC('
CREATE TRIGGER dbo.trg_MigrationRecords_I ON dbo.MigrationRecords AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecords_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, RequestNumber, OcrExtractionRecordId, MigrationDate, RdCode, RdName, EntryNumbersCsv, Title, TitleType, [Plan], Block, Lot, TitleSequence, MigratedToRdName, MigrationStatus, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, ApiResponseJson, ApiResponseAt, TargetSystemValidation, TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, ''I'', i.Id, i.RequestNumber, i.OcrExtractionRecordId, i.MigrationDate, i.RdCode, i.RdName, i.EntryNumbersCsv, i.Title, i.TitleType, i.[Plan], i.Block, i.Lot, i.TitleSequence, i.MigratedToRdName, i.MigrationStatus, i.SdStatus, i.MigrationType, i.ProcessedByUserId, i.ProcessedByUsername, i.ProcessingStatus, i.AttemptCount, i.ProcessingStartedAt, i.ProcessingCompletedAt, i.LastAttemptAt, i.LastFailureReason, i.ApiResponseJson, i.ApiResponseAt, i.TargetSystemValidation, i.TargetSystemActivationStatus, i.TitleTargetSystemValidation, i.Document_Json, i.RangeEntryNumber, i.EntryNumberRangeCsv, i.MigrationBatchId FROM inserted i;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecords_U ON dbo.MigrationRecords AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecords_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, RequestNumber, OcrExtractionRecordId, MigrationDate, RdCode, RdName, EntryNumbersCsv, Title, TitleType, [Plan], Block, Lot, TitleSequence, MigratedToRdName, MigrationStatus, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, ApiResponseJson, ApiResponseAt, TargetSystemValidation, TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, ''U'', i.Id, i.RequestNumber, i.OcrExtractionRecordId, i.MigrationDate, i.RdCode, i.RdName, i.EntryNumbersCsv, i.Title, i.TitleType, i.[Plan], i.Block, i.Lot, i.TitleSequence, i.MigratedToRdName, i.MigrationStatus, i.SdStatus, i.MigrationType, i.ProcessedByUserId, i.ProcessedByUsername, i.ProcessingStatus, i.AttemptCount, i.ProcessingStartedAt, i.ProcessingCompletedAt, i.LastAttemptAt, i.LastFailureReason, i.ApiResponseJson, i.ApiResponseAt, i.TargetSystemValidation, i.TargetSystemActivationStatus, i.TitleTargetSystemValidation, i.Document_Json, i.RangeEntryNumber, i.EntryNumberRangeCsv, i.MigrationBatchId FROM inserted i;

    INSERT INTO dbo.MigrationRecords_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, RequestNumber, OcrExtractionRecordId, MigrationDate, RdCode, RdName, EntryNumbersCsv, Title, TitleType, [Plan], Block, Lot, TitleSequence, MigratedToRdName, MigrationStatus, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, ApiResponseJson, ApiResponseAt, TargetSystemValidation, TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, LEFT(i.RequestNumber, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           (SELECT i2.* FROM inserted i2 WHERE i2.Id = i.Id FOR JSON AUTO),
           d.Id, d.RequestNumber, d.OcrExtractionRecordId, d.MigrationDate, d.RdCode, d.RdName, d.EntryNumbersCsv, d.Title, d.TitleType, d.[Plan], d.Block, d.Lot, d.TitleSequence, d.MigratedToRdName, d.MigrationStatus, d.SdStatus, d.MigrationType, d.ProcessedByUserId, d.ProcessedByUsername, d.ProcessingStatus, d.AttemptCount, d.ProcessingStartedAt, d.ProcessingCompletedAt, d.LastAttemptAt, d.LastFailureReason, d.ApiResponseJson, d.ApiResponseAt, d.TargetSystemValidation, d.TargetSystemActivationStatus, d.TitleTargetSystemValidation, d.Document_Json, d.RangeEntryNumber, d.EntryNumberRangeCsv, d.MigrationBatchId
    FROM inserted i JOIN deleted d ON i.Id = d.Id;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecords_D ON dbo.MigrationRecords AFTER DELETE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecords_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, RequestNumber, OcrExtractionRecordId, MigrationDate, RdCode, RdName, EntryNumbersCsv, Title, TitleType, [Plan], Block, Lot, TitleSequence, MigratedToRdName, MigrationStatus, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, ApiResponseJson, ApiResponseAt, TargetSystemValidation, TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, ''D'', d.Id, d.RequestNumber, d.OcrExtractionRecordId, d.MigrationDate, d.RdCode, d.RdName, d.EntryNumbersCsv, d.Title, d.TitleType, d.[Plan], d.Block, d.Lot, d.TitleSequence, d.MigratedToRdName, d.MigrationStatus, d.SdStatus, d.MigrationType, d.ProcessedByUserId, d.ProcessedByUsername, d.ProcessingStatus, d.AttemptCount, d.ProcessingStartedAt, d.ProcessingCompletedAt, d.LastAttemptAt, d.LastFailureReason, d.ApiResponseJson, d.ApiResponseAt, d.TargetSystemValidation, d.TargetSystemActivationStatus, d.TitleTargetSystemValidation, d.Document_Json, d.RangeEntryNumber, d.EntryNumberRangeCsv, d.MigrationBatchId FROM deleted d;

    INSERT INTO dbo.MigrationRecords_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, RequestNumber, OcrExtractionRecordId, MigrationDate, RdCode, RdName, EntryNumbersCsv, Title, TitleType, [Plan], Block, Lot, TitleSequence, MigratedToRdName, MigrationStatus, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, ApiResponseJson, ApiResponseAt, TargetSystemValidation, TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, LEFT(d.RequestNumber, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           NULL,
           d.Id, d.RequestNumber, d.OcrExtractionRecordId, d.MigrationDate, d.RdCode, d.RdName, d.EntryNumbersCsv, d.Title, d.TitleType, d.[Plan], d.Block, d.Lot, d.TitleSequence, d.MigratedToRdName, d.MigrationStatus, d.SdStatus, d.MigrationType, d.ProcessedByUserId, d.ProcessedByUsername, d.ProcessingStatus, d.AttemptCount, d.ProcessingStartedAt, d.ProcessingCompletedAt, d.LastAttemptAt, d.LastFailureReason, d.ApiResponseJson, d.ApiResponseAt, d.TargetSystemValidation, d.TargetSystemActivationStatus, d.TitleTargetSystemValidation, d.Document_Json, d.RangeEntryNumber, d.EntryNumberRangeCsv, d.MigrationBatchId
    FROM deleted d;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationDocuments_I ON dbo.MigrationDocuments AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationDocuments_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, ''I'', i.Id, i.MigrationRecordId, i.CodeLookupId, i.DocumentName, i.FileName, i.Status, i.ExistingFileName, i.PerformedByUserId, i.PerformedByUsername, i.ActionDate, i.DestinationPath, i.SizeBytes, i.Sequence, i.SourceImagePath, i.ReasonForFailing, i.TargetSystemValidation, i.WasOriginallyOthers, i.StagedImagePath FROM inserted i;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationDocuments_U ON dbo.MigrationDocuments AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationDocuments_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, ''U'', i.Id, i.MigrationRecordId, i.CodeLookupId, i.DocumentName, i.FileName, i.Status, i.ExistingFileName, i.PerformedByUserId, i.PerformedByUsername, i.ActionDate, i.DestinationPath, i.SizeBytes, i.Sequence, i.SourceImagePath, i.ReasonForFailing, i.TargetSystemValidation, i.WasOriginallyOthers, i.StagedImagePath FROM inserted i;

    INSERT INTO dbo.MigrationDocuments_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, LEFT(i.FileName, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           (SELECT i2.* FROM inserted i2 WHERE i2.Id = i.Id FOR JSON AUTO),
           d.Id, d.MigrationRecordId, d.CodeLookupId, d.DocumentName, d.FileName, d.Status, d.ExistingFileName, d.PerformedByUserId, d.PerformedByUsername, d.ActionDate, d.DestinationPath, d.SizeBytes, d.Sequence, d.SourceImagePath, d.ReasonForFailing, d.TargetSystemValidation, d.WasOriginallyOthers, d.StagedImagePath
    FROM inserted i JOIN deleted d ON i.Id = d.Id;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationDocuments_D ON dbo.MigrationDocuments AFTER DELETE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationDocuments_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, ''D'', d.Id, d.MigrationRecordId, d.CodeLookupId, d.DocumentName, d.FileName, d.Status, d.ExistingFileName, d.PerformedByUserId, d.PerformedByUsername, d.ActionDate, d.DestinationPath, d.SizeBytes, d.Sequence, d.SourceImagePath, d.ReasonForFailing, d.TargetSystemValidation, d.WasOriginallyOthers, d.StagedImagePath FROM deleted d;

    INSERT INTO dbo.MigrationDocuments_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, LEFT(d.FileName, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           NULL,
           d.Id, d.MigrationRecordId, d.CodeLookupId, d.DocumentName, d.FileName, d.Status, d.ExistingFileName, d.PerformedByUserId, d.PerformedByUsername, d.ActionDate, d.DestinationPath, d.SizeBytes, d.Sequence, d.SourceImagePath, d.ReasonForFailing, d.TargetSystemValidation, d.WasOriginallyOthers, d.StagedImagePath
    FROM deleted d;
END
');
GO

/* =============================================================================
   Verification - review all of this BEFORE deciding to COMMIT or ROLLBACK below.
   ============================================================================= */
SELECT COUNT(*) AS TotalMigrationRecordsAfterFanout FROM dbo.MigrationRecords; -- expect: one row per old Title Sequence (was one per submission just before this ran)
SELECT COUNT(*) AS DocumentsStillUnlinked FROM dbo.MigrationDocuments WHERE MigrationRecordId IS NULL; -- expect: 0
SELECT OBJECT_ID('dbo.MigrationRecordInstances', 'U') AS MigrationRecordInstancesStillExists, -- expect: NULL
       OBJECT_ID('dbo.MigrationRecordTitles', 'U') AS MigrationRecordTitlesStillExists;        -- expect: NULL
-- Spot-check the fan-out: every RequestNumber should be unique again, matching the old schema's
-- one-row-per-Title-Sequence shape.
SELECT TOP 20 Id, RequestNumber, RdCode, RangeEntryNumber, TitleSequence, MigrationBatchId
FROM dbo.MigrationRecords
ORDER BY Id DESC;

-- GO decision point: review the verification output above.
--   - Everything looks correct -> comment out the ROLLBACK line below and uncomment the COMMIT
--     line, then re-run just this final batch.
--   - Anything looks wrong -> leave the ROLLBACK as-is; nothing above this point has been made
--     permanent yet.
-- COMMIT TRANSACTION;
ROLLBACK TRANSACTION;
GO
