USE DCT_SD
GO

/* =============================================================================
   DCT_SD - MigrationRecords Three-Tier Redesign - CONSOLIDATED FORWARD SCRIPT
   File: migration_records_redesign.sql

   Scope: takes an EXISTING database that still has the OLD, pre-redesign
   MigrationRecords schema (one MigrationRecords row per Entry Number x Title
   Sequence combination) all the way to the redesigned three-tier schema
   (client requirement, 2026-12-05):

       MigrationRecords (one row per Entry Number submission)
         -> MigrationRecordInstances (one row per distinct EntryNumbersCsv
            processing instance under that submission)
              -> MigrationRecordTitles (one row per Title Sequence)

       MigrationDocuments now points at MigrationRecordInstances, not
       MigrationRecords directly.

   This is a single, linear, one-shot replacement for what would otherwise be
   two separate incremental artifacts (dct_sd_main.sql's own guarded catch-up
   blocks + DBChanges/backfill_migration_record_titles.sql's data backfill) -
   written for a one-time hand-off to the client, not as a repeatable/guarded
   migration step. It assumes the database is currently at the schema
   reflected by git commit 3908d27 (i.e. already has EntryNumberRangeCsv,
   MigrationBatchId, a bounded RangeEntryNumber NVARCHAR(200), and no
   UK_MigrationRecords_02 - all pre-existing, unrelated changes from before
   this redesign). It does NOT attempt to catch up a database older than that.

   Assumes nothing else is writing to MigrationRecords/MigrationDocuments
   while this runs.

   DOES NOT COMMIT ITSELF. Run this script, review the verification SELECTs
   at the end, and only then manually uncomment the COMMIT TRANSACTION line
   (and comment out/remove the ROLLBACK) and re-run just that final batch -
   same safety convention already used by backfill_migration_record_titles.sql
   elsewhere in this project: no script commits destructive-adjacent changes
   without the user reviewing output first.

   If this script has already been run successfully once (MigrationRecords no
   longer has the legacy RequestNumber column), the backfill portion below is
   skipped as a no-op, but note the schema-change statements before it are NOT
   idempotency-guarded the way dct_sd_main.sql's own catch-up blocks are -
   this script is meant to be run exactly once against a database still on the
   old schema. Re-running it against an already-migrated database will fail on
   the first DROP INDEX/DROP CONSTRAINT statement that no longer finds its
   target. (Most DROP statements below are still IF EXISTS-guarded as basic
   safety, not as a repeatable-migration guarantee.)

   See migration_records_redesign_rollback.sql for the matching rollback.
   ============================================================================= */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

/* =============================================================================
   SECTION 1 - Drop legacy triggers (their bodies reference columns that are
   about to be dropped from MigrationRecords/MigrationDocuments; rebuilt in
   SECTION 8 below with the new, trimmed column lists).
   ============================================================================= */
IF OBJECT_ID('dbo.trg_MigrationRecords_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecords_I;
IF OBJECT_ID('dbo.trg_MigrationRecords_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecords_U;
IF OBJECT_ID('dbo.trg_MigrationRecords_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecords_D;
IF OBJECT_ID('dbo.trg_MigrationDocuments_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationDocuments_I;
IF OBJECT_ID('dbo.trg_MigrationDocuments_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationDocuments_U;
IF OBJECT_ID('dbo.trg_MigrationDocuments_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationDocuments_D;
GO

/* =============================================================================
   SECTION 2 - Drop legacy constraints/indexes on MigrationRecords that are
   built on columns moving to MigrationRecordInstances/MigrationRecordTitles.
   The columns themselves are NOT dropped yet - the backfill in SECTION 6
   still needs to read them.
   ============================================================================= */
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationRecords_01' AND object_id = OBJECT_ID('dbo.MigrationRecords'))
    DROP INDEX UK_MigrationRecords_01 ON dbo.MigrationRecords;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationRecords_02' AND object_id = OBJECT_ID('dbo.MigrationRecords'))
    DROP INDEX UK_MigrationRecords_02 ON dbo.MigrationRecords;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecords_02' AND object_id = OBJECT_ID('dbo.MigrationRecords'))
    DROP INDEX IX_MigrationRecords_02 ON dbo.MigrationRecords;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecords_03' AND object_id = OBJECT_ID('dbo.MigrationRecords'))
    DROP INDEX IX_MigrationRecords_03 ON dbo.MigrationRecords;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecords_04' AND object_id = OBJECT_ID('dbo.MigrationRecords'))
    DROP INDEX IX_MigrationRecords_04 ON dbo.MigrationRecords;
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationRecords_01' AND parent_object_id = OBJECT_ID('dbo.MigrationRecords'))
    ALTER TABLE dbo.MigrationRecords DROP CONSTRAINT FK_MigrationRecords_01;
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = 'CK_MigrationRecords_DocumentJson' AND parent_object_id = OBJECT_ID('dbo.MigrationRecords'))
    ALTER TABLE dbo.MigrationRecords DROP CONSTRAINT CK_MigrationRecords_DocumentJson;
IF EXISTS (SELECT 1 FROM sys.default_constraints WHERE name = 'DF_MigrationRecords_AttemptCount' AND parent_object_id = OBJECT_ID('dbo.MigrationRecords'))
    ALTER TABLE dbo.MigrationRecords DROP CONSTRAINT DF_MigrationRecords_AttemptCount;
GO

/* =============================================================================
   SECTION 3 - Drop legacy constraints/indexes on MigrationDocuments that are
   built on the old MigrationRecordId column. The column itself is NOT dropped
   yet - the backfill in SECTION 6 still needs to read it.
   ============================================================================= */
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationDocuments_01' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
    DROP INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationDocuments_01' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
    DROP INDEX IX_MigrationDocuments_01 ON dbo.MigrationDocuments;
IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationDocuments_01' AND parent_object_id = OBJECT_ID('dbo.MigrationDocuments'))
    ALTER TABLE dbo.MigrationDocuments DROP CONSTRAINT FK_MigrationDocuments_01;
GO

/* =============================================================================
   SECTION 4 - New tables: MigrationRecordInstances, MigrationRecordTitles
   ============================================================================= */
CREATE TABLE dbo.MigrationRecordInstances
(
    Id                           INT IDENTITY(1,1) NOT NULL,
    MigrationRecordId            INT               NOT NULL,
    EntryNumbersCsv              NVARCHAR(200)     NULL,
    ProcessingStatus             NVARCHAR(20)      NULL,
    AttemptCount                 INT               NOT NULL CONSTRAINT DF_MigrationRecordInstances_AttemptCount DEFAULT ((0)),
    ProcessingStartedAt          DATETIME2         NULL,
    ProcessingCompletedAt        DATETIME2         NULL,
    LastAttemptAt                DATETIME2         NULL,
    LastFailureReason            NVARCHAR(500)     NULL,
    TargetSystemActivationStatus NVARCHAR(20)      NULL,
    MigratedToRdName             NVARCHAR(150)     NULL,
    Document_Json                NVARCHAR(MAX)     NULL,
    CONSTRAINT PK_MigrationRecordInstances PRIMARY KEY (Id),
    CONSTRAINT FK_MigrationRecordInstances_01 FOREIGN KEY (MigrationRecordId) REFERENCES dbo.MigrationRecords (Id),
    CONSTRAINT CK_MigrationRecordInstances_DocumentJson CHECK (Document_Json IS NULL OR ISJSON(Document_Json) = 1)
);
GO

CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationRecordInstances_01 ON dbo.MigrationRecordInstances (MigrationRecordId, EntryNumbersCsv);
CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_01 ON dbo.MigrationRecordInstances (ProcessingStatus);
GO

CREATE TABLE dbo.MigrationRecordTitles
(
    Id                          INT IDENTITY(1,1) NOT NULL,
    MigrationRecordInstanceId   INT               NOT NULL,
    RequestNumber               NVARCHAR(30)      NOT NULL,
    RangeEntryNumber            NVARCHAR(200)     NOT NULL,
    OcrExtractionRecordId       INT               NULL,
    Title                       NVARCHAR(50)      NULL,
    TitleType                   INT               NULL,
    [Plan]                      NVARCHAR(255)      NULL,
    Block                       NVARCHAR(255)      NULL,
    Lot                         NVARCHAR(255)      NULL,
    TitleSequence               NVARCHAR(50)      NULL,
    TitleTargetSystemValidation NVARCHAR(100)     NULL,
    MigrationStatus             NVARCHAR(50)      NULL,
    CONSTRAINT PK_MigrationRecordTitles PRIMARY KEY (Id),
    CONSTRAINT FK_MigrationRecordTitles_01 FOREIGN KEY (MigrationRecordInstanceId) REFERENCES dbo.MigrationRecordInstances (Id),
    CONSTRAINT FK_MigrationRecordTitles_02 FOREIGN KEY (OcrExtractionRecordId) REFERENCES dbo.OcrExtractionRecords (Id)
);
GO

CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationRecordTitles_01 ON dbo.MigrationRecordTitles (RequestNumber, RangeEntryNumber, TitleSequence);
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_01 ON dbo.MigrationRecordTitles (MigrationStatus);
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_02 ON dbo.MigrationRecordTitles (OcrExtractionRecordId);
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_03 ON dbo.MigrationRecordTitles (MigrationRecordInstanceId);
GO

/* =============================================================================
   SECTION 5 - New _Log/_Hist audit tables for MigrationRecordInstances and
   MigrationRecordTitles (same trigger-based audit pattern already used
   throughout this project).
   ============================================================================= */
CREATE TABLE dbo.MigrationRecordInstances_Log
(
    Log_ID        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MigrationRecordInstances_Log PRIMARY KEY,
    Log_UserID    NVARCHAR(50)  NOT NULL,
    Log_AppName   NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordInstances_Log_AppName DEFAULT (dbo.ufn_GetAppName()),
    Log_IPAddr    NVARCHAR(64)  NULL CONSTRAINT DF_MigrationRecordInstances_Log_IPAddr DEFAULT (dbo.ufn_GetIPAddress()),
    Log_HostName  NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordInstances_Log_HostName DEFAULT (dbo.ufn_GetHostName()),
    Log_Date      DATETIME2     NOT NULL CONSTRAINT DF_MigrationRecordInstances_Log_Date DEFAULT (SYSUTCDATETIME()),
    Log_Activity  NVARCHAR(1)   NOT NULL,
    Id            INT           NULL,
    MigrationRecordId INT NULL,
    EntryNumbersCsv NVARCHAR(200) NULL,
    ProcessingStatus NVARCHAR(20) NULL,
    AttemptCount INT NULL,
    ProcessingStartedAt DATETIME2 NULL,
    ProcessingCompletedAt DATETIME2 NULL,
    LastAttemptAt DATETIME2 NULL,
    LastFailureReason NVARCHAR(500) NULL,
    TargetSystemActivationStatus NVARCHAR(20) NULL,
    MigratedToRdName NVARCHAR(150) NULL,
    Document_Json NVARCHAR(MAX) NULL
);
GO
CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Log_01 ON dbo.MigrationRecordInstances_Log (Id);
CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Log_02 ON dbo.MigrationRecordInstances_Log (Log_Date, Log_UserID);
GO

CREATE TABLE dbo.MigrationRecordInstances_Hist
(
    Hist_ID        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MigrationRecordInstances_Hist PRIMARY KEY,
    Hist_UserID    NVARCHAR(50)  NOT NULL,
    Hist_AppName   NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordInstances_Hist_AppName DEFAULT (dbo.ufn_GetAppName()),
    Hist_IPAddr    NVARCHAR(64)  NULL CONSTRAINT DF_MigrationRecordInstances_Hist_IPAddr DEFAULT (dbo.ufn_GetIPAddress()),
    Hist_HostName  NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordInstances_Hist_HostName DEFAULT (dbo.ufn_GetHostName()),
    Hist_Date      DATETIME2     NOT NULL CONSTRAINT DF_MigrationRecordInstances_Hist_Date DEFAULT (SYSUTCDATETIME()),
    Hist_RefNo     NVARCHAR(50)  NULL,
    OldValuesJson  NVARCHAR(MAX) NULL CONSTRAINT CK_MigrationRecordInstances_Hist_Old CHECK (OldValuesJson IS NULL OR ISJSON(OldValuesJson) = 1),
    NewValuesJson  NVARCHAR(MAX) NULL CONSTRAINT CK_MigrationRecordInstances_Hist_New CHECK (NewValuesJson IS NULL OR ISJSON(NewValuesJson) = 1),
    Id             INT           NULL,
    MigrationRecordId INT NULL,
    EntryNumbersCsv NVARCHAR(200) NULL,
    ProcessingStatus NVARCHAR(20) NULL,
    AttemptCount INT NULL,
    ProcessingStartedAt DATETIME2 NULL,
    ProcessingCompletedAt DATETIME2 NULL,
    LastAttemptAt DATETIME2 NULL,
    LastFailureReason NVARCHAR(500) NULL,
    TargetSystemActivationStatus NVARCHAR(20) NULL,
    MigratedToRdName NVARCHAR(150) NULL,
    Document_Json NVARCHAR(MAX) NULL
);
GO
CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Hist_01 ON dbo.MigrationRecordInstances_Hist (Id);
CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Hist_02 ON dbo.MigrationRecordInstances_Hist (Hist_Date, Hist_UserID);
CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Hist_03 ON dbo.MigrationRecordInstances_Hist (Hist_RefNo);
GO

CREATE TABLE dbo.MigrationRecordTitles_Log
(
    Log_ID        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MigrationRecordTitles_Log PRIMARY KEY,
    Log_UserID    NVARCHAR(50)  NOT NULL,
    Log_AppName   NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordTitles_Log_AppName DEFAULT (dbo.ufn_GetAppName()),
    Log_IPAddr    NVARCHAR(64)  NULL CONSTRAINT DF_MigrationRecordTitles_Log_IPAddr DEFAULT (dbo.ufn_GetIPAddress()),
    Log_HostName  NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordTitles_Log_HostName DEFAULT (dbo.ufn_GetHostName()),
    Log_Date      DATETIME2     NOT NULL CONSTRAINT DF_MigrationRecordTitles_Log_Date DEFAULT (SYSUTCDATETIME()),
    Log_Activity  NVARCHAR(1)   NOT NULL,
    Id            INT           NULL,
    MigrationRecordInstanceId INT NULL,
    RequestNumber NVARCHAR(30) NULL,
    RangeEntryNumber NVARCHAR(200) NULL,
    OcrExtractionRecordId INT NULL,
    Title NVARCHAR(50) NULL,
    TitleType INT NULL,
    [Plan] NVARCHAR(255) NULL,
    Block NVARCHAR(255) NULL,
    Lot NVARCHAR(255) NULL,
    TitleSequence NVARCHAR(50) NULL,
    TitleTargetSystemValidation NVARCHAR(100) NULL,
    MigrationStatus NVARCHAR(50) NULL
);
GO
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_Log_01 ON dbo.MigrationRecordTitles_Log (Id);
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_Log_02 ON dbo.MigrationRecordTitles_Log (Log_Date, Log_UserID);
GO

CREATE TABLE dbo.MigrationRecordTitles_Hist
(
    Hist_ID        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_MigrationRecordTitles_Hist PRIMARY KEY,
    Hist_UserID    NVARCHAR(50)  NOT NULL,
    Hist_AppName   NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordTitles_Hist_AppName DEFAULT (dbo.ufn_GetAppName()),
    Hist_IPAddr    NVARCHAR(64)  NULL CONSTRAINT DF_MigrationRecordTitles_Hist_IPAddr DEFAULT (dbo.ufn_GetIPAddress()),
    Hist_HostName  NVARCHAR(30)  NULL CONSTRAINT DF_MigrationRecordTitles_Hist_HostName DEFAULT (dbo.ufn_GetHostName()),
    Hist_Date      DATETIME2     NOT NULL CONSTRAINT DF_MigrationRecordTitles_Hist_Date DEFAULT (SYSUTCDATETIME()),
    Hist_RefNo     NVARCHAR(50)  NULL,
    OldValuesJson  NVARCHAR(MAX) NULL CONSTRAINT CK_MigrationRecordTitles_Hist_Old CHECK (OldValuesJson IS NULL OR ISJSON(OldValuesJson) = 1),
    NewValuesJson  NVARCHAR(MAX) NULL CONSTRAINT CK_MigrationRecordTitles_Hist_New CHECK (NewValuesJson IS NULL OR ISJSON(NewValuesJson) = 1),
    Id             INT           NULL,
    MigrationRecordInstanceId INT NULL,
    RequestNumber NVARCHAR(30) NULL,
    RangeEntryNumber NVARCHAR(200) NULL,
    OcrExtractionRecordId INT NULL,
    Title NVARCHAR(50) NULL,
    TitleType INT NULL,
    [Plan] NVARCHAR(255) NULL,
    Block NVARCHAR(255) NULL,
    Lot NVARCHAR(255) NULL,
    TitleSequence NVARCHAR(50) NULL,
    TitleTargetSystemValidation NVARCHAR(100) NULL,
    MigrationStatus NVARCHAR(50) NULL
);
GO
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_Hist_01 ON dbo.MigrationRecordTitles_Hist (Id);
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_Hist_02 ON dbo.MigrationRecordTitles_Hist (Hist_Date, Hist_UserID);
CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_Hist_03 ON dbo.MigrationRecordTitles_Hist (Hist_RefNo);
GO

/* =============================================================================
   SECTION 6 - Data backfill (logic folded in from
   DBChanges/backfill_migration_record_titles.sql - see that file for the
   original, standalone, idempotency-guarded version).
   ============================================================================= */
IF NOT EXISTS (SELECT 1 FROM dbo.MigrationRecordInstances)
BEGIN
    -- Step 1: one "survivor" MigrationRecords.Id per real submission - grouped by
    -- (RdCode, RangeEntryNumber, MigrationBatchId). ISNULL-wrapped to fixed sentinels so the
    -- join below groups/matches NULLs correctly instead of silently dropping them.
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
    -- completed processing (or failed trying) wins over one that was never attempted.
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
    -- becomes a Title row under its instance.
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

    -- Step 4: re-point every MigrationDocuments row at its new MigrationRecordInstances row.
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
    -- MigrationRecords row that now represents the whole submission.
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

    DROP TABLE #Ranked;
    DROP TABLE #RowToSurvivor;
    DROP TABLE #Groups;
END
GO

/* =============================================================================
   SECTION 7 - Finalize MigrationDocuments: every row must now have a real
   MigrationRecordInstanceId before it's safe to tighten the column and build
   the new unique index. If the guard below finds any still NULL, this whole
   block is skipped (matching DBChanges/backfill_migration_record_titles.sql's
   own convention) - the DocumentsStillUnlinked verification query near the
   end of this script will then read nonzero, which is the signal to
   ROLLBACK and investigate rather than COMMIT.
   ============================================================================= */
IF NOT EXISTS (SELECT 1 FROM dbo.MigrationDocuments WHERE MigrationRecordInstanceId IS NULL)
BEGIN
    ALTER TABLE dbo.MigrationDocuments ALTER COLUMN MigrationRecordInstanceId INT NOT NULL;
    ALTER TABLE dbo.MigrationDocuments DROP COLUMN MigrationRecordId;
    ALTER TABLE dbo.MigrationDocuments ADD CONSTRAINT FK_MigrationDocuments_01 FOREIGN KEY (MigrationRecordInstanceId) REFERENCES dbo.MigrationRecordInstances (Id);
    CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments (MigrationRecordInstanceId, FileNameHash);
    CREATE NONCLUSTERED INDEX IX_MigrationDocuments_03 ON dbo.MigrationDocuments (MigrationRecordInstanceId);
END
ELSE
BEGIN
    PRINT 'migration_records_redesign: MigrationDocuments still has rows with no MigrationRecordInstanceId - skipped NOT NULL/index finalization and the legacy MigrationRecordId column was left in place. Review the verification output below before deciding whether to COMMIT.';
END
GO

/* =============================================================================
   SECTION 8 - Drop the now-superseded legacy columns from MigrationRecords -
   everything the backfill in SECTION 6 needed has already been copied into
   MigrationRecordInstances/MigrationRecordTitles.
   ============================================================================= */
ALTER TABLE dbo.MigrationRecords DROP COLUMN
    RequestNumber, OcrExtractionRecordId, EntryNumbersCsv, Title, TitleType, [Plan], Block, Lot,
    TitleSequence, MigratedToRdName, MigrationStatus, ProcessingStatus, AttemptCount,
    ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason,
    TargetSystemActivationStatus, TitleTargetSystemValidation, Document_Json;
GO

/* =============================================================================
   SECTION 9 - Recreate triggers with the new, trimmed column lists.
   ============================================================================= */
EXEC('
CREATE TRIGGER dbo.trg_MigrationRecords_I ON dbo.MigrationRecords AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecords_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationDate, RdCode, RdName, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ApiResponseJson, ApiResponseAt, TargetSystemValidation, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, ''I'', i.Id, i.MigrationDate, i.RdCode, i.RdName, i.SdStatus, i.MigrationType, i.ProcessedByUserId, i.ProcessedByUsername, i.ApiResponseJson, i.ApiResponseAt, i.TargetSystemValidation, i.RangeEntryNumber, i.EntryNumberRangeCsv, i.MigrationBatchId FROM inserted i;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecords_U ON dbo.MigrationRecords AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecords_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationDate, RdCode, RdName, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ApiResponseJson, ApiResponseAt, TargetSystemValidation, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, ''U'', i.Id, i.MigrationDate, i.RdCode, i.RdName, i.SdStatus, i.MigrationType, i.ProcessedByUserId, i.ProcessedByUsername, i.ApiResponseJson, i.ApiResponseAt, i.TargetSystemValidation, i.RangeEntryNumber, i.EntryNumberRangeCsv, i.MigrationBatchId FROM inserted i;

    INSERT INTO dbo.MigrationRecords_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationDate, RdCode, RdName, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ApiResponseJson, ApiResponseAt, TargetSystemValidation, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, LEFT(CONCAT(i.RdCode, N''/'', i.RangeEntryNumber), 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           (SELECT i2.* FROM inserted i2 WHERE i2.Id = i.Id FOR JSON AUTO),
           d.Id, d.MigrationDate, d.RdCode, d.RdName, d.SdStatus, d.MigrationType, d.ProcessedByUserId, d.ProcessedByUsername, d.ApiResponseJson, d.ApiResponseAt, d.TargetSystemValidation, d.RangeEntryNumber, d.EntryNumberRangeCsv, d.MigrationBatchId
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

    INSERT INTO dbo.MigrationRecords_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationDate, RdCode, RdName, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ApiResponseJson, ApiResponseAt, TargetSystemValidation, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, ''D'', d.Id, d.MigrationDate, d.RdCode, d.RdName, d.SdStatus, d.MigrationType, d.ProcessedByUserId, d.ProcessedByUsername, d.ApiResponseJson, d.ApiResponseAt, d.TargetSystemValidation, d.RangeEntryNumber, d.EntryNumberRangeCsv, d.MigrationBatchId FROM deleted d;

    INSERT INTO dbo.MigrationRecords_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationDate, RdCode, RdName, SdStatus, MigrationType, ProcessedByUserId, ProcessedByUsername, ApiResponseJson, ApiResponseAt, TargetSystemValidation, RangeEntryNumber, EntryNumberRangeCsv, MigrationBatchId)
    SELECT @UserId, @IPAddr, LEFT(CONCAT(d.RdCode, N''/'', d.RangeEntryNumber), 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           NULL,
           d.Id, d.MigrationDate, d.RdCode, d.RdName, d.SdStatus, d.MigrationType, d.ProcessedByUserId, d.ProcessedByUsername, d.ApiResponseJson, d.ApiResponseAt, d.TargetSystemValidation, d.RangeEntryNumber, d.EntryNumberRangeCsv, d.MigrationBatchId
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

    INSERT INTO dbo.MigrationDocuments_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordInstanceId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, ''I'', i.Id, i.MigrationRecordInstanceId, i.CodeLookupId, i.DocumentName, i.FileName, i.Status, i.ExistingFileName, i.PerformedByUserId, i.PerformedByUsername, i.ActionDate, i.DestinationPath, i.SizeBytes, i.Sequence, i.SourceImagePath, i.ReasonForFailing, i.TargetSystemValidation, i.WasOriginallyOthers, i.StagedImagePath FROM inserted i;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationDocuments_U ON dbo.MigrationDocuments AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationDocuments_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordInstanceId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, ''U'', i.Id, i.MigrationRecordInstanceId, i.CodeLookupId, i.DocumentName, i.FileName, i.Status, i.ExistingFileName, i.PerformedByUserId, i.PerformedByUsername, i.ActionDate, i.DestinationPath, i.SizeBytes, i.Sequence, i.SourceImagePath, i.ReasonForFailing, i.TargetSystemValidation, i.WasOriginallyOthers, i.StagedImagePath FROM inserted i;

    INSERT INTO dbo.MigrationDocuments_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordInstanceId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, LEFT(i.FileName, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           (SELECT i2.* FROM inserted i2 WHERE i2.Id = i.Id FOR JSON AUTO),
           d.Id, d.MigrationRecordInstanceId, d.CodeLookupId, d.DocumentName, d.FileName, d.Status, d.ExistingFileName, d.PerformedByUserId, d.PerformedByUsername, d.ActionDate, d.DestinationPath, d.SizeBytes, d.Sequence, d.SourceImagePath, d.ReasonForFailing, d.TargetSystemValidation, d.WasOriginallyOthers, d.StagedImagePath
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

    INSERT INTO dbo.MigrationDocuments_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordInstanceId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, ''D'', d.Id, d.MigrationRecordInstanceId, d.CodeLookupId, d.DocumentName, d.FileName, d.Status, d.ExistingFileName, d.PerformedByUserId, d.PerformedByUsername, d.ActionDate, d.DestinationPath, d.SizeBytes, d.Sequence, d.SourceImagePath, d.ReasonForFailing, d.TargetSystemValidation, d.WasOriginallyOthers, d.StagedImagePath FROM deleted d;

    INSERT INTO dbo.MigrationDocuments_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordInstanceId, CodeLookupId, DocumentName, FileName, Status, ExistingFileName, PerformedByUserId, PerformedByUsername, ActionDate, DestinationPath, SizeBytes, Sequence, SourceImagePath, ReasonForFailing, TargetSystemValidation, WasOriginallyOthers, StagedImagePath)
    SELECT @UserId, @IPAddr, LEFT(d.FileName, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           NULL,
           d.Id, d.MigrationRecordInstanceId, d.CodeLookupId, d.DocumentName, d.FileName, d.Status, d.ExistingFileName, d.PerformedByUserId, d.PerformedByUsername, d.ActionDate, d.DestinationPath, d.SizeBytes, d.Sequence, d.SourceImagePath, d.ReasonForFailing, d.TargetSystemValidation, d.WasOriginallyOthers, d.StagedImagePath
    FROM deleted d;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecordInstances_I ON dbo.MigrationRecordInstances AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecordInstances_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus, MigratedToRdName, Document_Json)
    SELECT @UserId, @IPAddr, ''I'', i.Id, i.MigrationRecordId, i.EntryNumbersCsv, i.ProcessingStatus, i.AttemptCount, i.ProcessingStartedAt, i.ProcessingCompletedAt, i.LastAttemptAt, i.LastFailureReason, i.TargetSystemActivationStatus, i.MigratedToRdName, i.Document_Json FROM inserted i;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecordInstances_U ON dbo.MigrationRecordInstances AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecordInstances_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus, MigratedToRdName, Document_Json)
    SELECT @UserId, @IPAddr, ''U'', i.Id, i.MigrationRecordId, i.EntryNumbersCsv, i.ProcessingStatus, i.AttemptCount, i.ProcessingStartedAt, i.ProcessingCompletedAt, i.LastAttemptAt, i.LastFailureReason, i.TargetSystemActivationStatus, i.MigratedToRdName, i.Document_Json FROM inserted i;

    INSERT INTO dbo.MigrationRecordInstances_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus, MigratedToRdName, Document_Json)
    SELECT @UserId, @IPAddr, LEFT(ISNULL(i.EntryNumbersCsv, CAST(i.MigrationRecordId AS NVARCHAR(50))), 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           (SELECT i2.* FROM inserted i2 WHERE i2.Id = i.Id FOR JSON AUTO),
           d.Id, d.MigrationRecordId, d.EntryNumbersCsv, d.ProcessingStatus, d.AttemptCount, d.ProcessingStartedAt, d.ProcessingCompletedAt, d.LastAttemptAt, d.LastFailureReason, d.TargetSystemActivationStatus, d.MigratedToRdName, d.Document_Json
    FROM inserted i JOIN deleted d ON i.Id = d.Id;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecordInstances_D ON dbo.MigrationRecordInstances AFTER DELETE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecordInstances_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus, MigratedToRdName, Document_Json)
    SELECT @UserId, @IPAddr, ''D'', d.Id, d.MigrationRecordId, d.EntryNumbersCsv, d.ProcessingStatus, d.AttemptCount, d.ProcessingStartedAt, d.ProcessingCompletedAt, d.LastAttemptAt, d.LastFailureReason, d.TargetSystemActivationStatus, d.MigratedToRdName, d.Document_Json FROM deleted d;

    INSERT INTO dbo.MigrationRecordInstances_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt, ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus, MigratedToRdName, Document_Json)
    SELECT @UserId, @IPAddr, LEFT(ISNULL(d.EntryNumbersCsv, CAST(d.MigrationRecordId AS NVARCHAR(50))), 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           NULL,
           d.Id, d.MigrationRecordId, d.EntryNumbersCsv, d.ProcessingStatus, d.AttemptCount, d.ProcessingStartedAt, d.ProcessingCompletedAt, d.LastAttemptAt, d.LastFailureReason, d.TargetSystemActivationStatus, d.MigratedToRdName, d.Document_Json
    FROM deleted d;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecordTitles_I ON dbo.MigrationRecordTitles AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecordTitles_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordInstanceId, RequestNumber, RangeEntryNumber, OcrExtractionRecordId, Title, TitleType, [Plan], Block, Lot, TitleSequence, TitleTargetSystemValidation, MigrationStatus)
    SELECT @UserId, @IPAddr, ''I'', i.Id, i.MigrationRecordInstanceId, i.RequestNumber, i.RangeEntryNumber, i.OcrExtractionRecordId, i.Title, i.TitleType, i.[Plan], i.Block, i.Lot, i.TitleSequence, i.TitleTargetSystemValidation, i.MigrationStatus FROM inserted i;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecordTitles_U ON dbo.MigrationRecordTitles AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecordTitles_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordInstanceId, RequestNumber, RangeEntryNumber, OcrExtractionRecordId, Title, TitleType, [Plan], Block, Lot, TitleSequence, TitleTargetSystemValidation, MigrationStatus)
    SELECT @UserId, @IPAddr, ''U'', i.Id, i.MigrationRecordInstanceId, i.RequestNumber, i.RangeEntryNumber, i.OcrExtractionRecordId, i.Title, i.TitleType, i.[Plan], i.Block, i.Lot, i.TitleSequence, i.TitleTargetSystemValidation, i.MigrationStatus FROM inserted i;

    INSERT INTO dbo.MigrationRecordTitles_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordInstanceId, RequestNumber, RangeEntryNumber, OcrExtractionRecordId, Title, TitleType, [Plan], Block, Lot, TitleSequence, TitleTargetSystemValidation, MigrationStatus)
    SELECT @UserId, @IPAddr, LEFT(i.RequestNumber, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           (SELECT i2.* FROM inserted i2 WHERE i2.Id = i.Id FOR JSON AUTO),
           d.Id, d.MigrationRecordInstanceId, d.RequestNumber, d.RangeEntryNumber, d.OcrExtractionRecordId, d.Title, d.TitleType, d.[Plan], d.Block, d.Lot, d.TitleSequence, d.TitleTargetSystemValidation, d.MigrationStatus
    FROM inserted i JOIN deleted d ON i.Id = d.Id;
END
');
GO

EXEC('
CREATE TRIGGER dbo.trg_MigrationRecordTitles_D ON dbo.MigrationRecordTitles AFTER DELETE AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @UserId NVARCHAR(50) = ISNULL(CAST(SESSION_CONTEXT(N''AppUserId'') AS NVARCHAR(50)), N''0'');
    DECLARE @IPAddr NVARCHAR(64) = CAST(SESSION_CONTEXT(N''AppClientIp'') AS NVARCHAR(64));

    INSERT INTO dbo.MigrationRecordTitles_Log (Log_UserID, Log_IPAddr, Log_Activity, Id, MigrationRecordInstanceId, RequestNumber, RangeEntryNumber, OcrExtractionRecordId, Title, TitleType, [Plan], Block, Lot, TitleSequence, TitleTargetSystemValidation, MigrationStatus)
    SELECT @UserId, @IPAddr, ''D'', d.Id, d.MigrationRecordInstanceId, d.RequestNumber, d.RangeEntryNumber, d.OcrExtractionRecordId, d.Title, d.TitleType, d.[Plan], d.Block, d.Lot, d.TitleSequence, d.TitleTargetSystemValidation, d.MigrationStatus FROM deleted d;

    INSERT INTO dbo.MigrationRecordTitles_Hist (Hist_UserID, Hist_IPAddr, Hist_RefNo, OldValuesJson, NewValuesJson, Id, MigrationRecordInstanceId, RequestNumber, RangeEntryNumber, OcrExtractionRecordId, Title, TitleType, [Plan], Block, Lot, TitleSequence, TitleTargetSystemValidation, MigrationStatus)
    SELECT @UserId, @IPAddr, LEFT(d.RequestNumber, 50),
           (SELECT d2.* FROM deleted d2 WHERE d2.Id = d.Id FOR JSON AUTO),
           NULL,
           d.Id, d.MigrationRecordInstanceId, d.RequestNumber, d.RangeEntryNumber, d.OcrExtractionRecordId, d.Title, d.TitleType, d.[Plan], d.Block, d.Lot, d.TitleSequence, d.TitleTargetSystemValidation, d.MigrationStatus
    FROM deleted d;
END
');
GO

/* =============================================================================
   Verification - review all of this BEFORE deciding to COMMIT or ROLLBACK below.
   ============================================================================= */
SELECT COUNT(*) AS SurvivingMigrationRecords      FROM dbo.MigrationRecords;         -- expect: one row per real submission
SELECT COUNT(*) AS NewMigrationRecordInstances     FROM dbo.MigrationRecordInstances;
SELECT COUNT(*) AS NewMigrationRecordTitles        FROM dbo.MigrationRecordTitles;
SELECT COUNT(*) AS DocumentsStillUnlinked          FROM dbo.MigrationDocuments WHERE MigrationRecordInstanceId IS NULL; -- expect: 0
SELECT COUNT(*) AS OrphanedRecordHistoryRows FROM dbo.RecordHistory rh
    WHERE rh.TableName = 'MigrationRecords' AND NOT EXISTS (SELECT 1 FROM dbo.MigrationRecords mr WHERE mr.Id = rh.RecordId); -- expect: 0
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
