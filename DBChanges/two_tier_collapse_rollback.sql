USE DCT_SD
GO

/* =============================================================================
   DCT_SD - Two-Tier Collapse - ROLLBACK SCRIPT
   File: two_tier_collapse_rollback.sql

   Reverses two_tier_collapse_backfill.sql: takes a database that has already been collapsed to
   the two-tier schema (MigrationRecords -> MigrationRecordTitles/MigrationDocuments directly) back
   to the three-tier schema (MigrationRecords -> MigrationRecordInstances ->
   MigrationRecordTitles/MigrationDocuments) that the currently-deployed-before-this-change
   application code expects.

   Only run this if you need to redeploy the OLD (pre-collapse) application code against an
   already-collapsed database. If you have not yet committed two_tier_collapse_backfill.sql, you do
   not need this script - just leave that one's transaction rolled back instead.

   *** KNOWN DATA-FAN-OUT LOSSINESS - READ BEFORE RUNNING ***
   The forward backfill merged every sub-group's own ProcessingStatus/AttemptCount/
   ProcessingStartedAt/ProcessingCompletedAt/LastAttemptAt/LastFailureReason/
   TargetSystemActivationStatus/MigratedToRdName onto ONE representative value per MigrationRecords
   row, discarding any genuine divergence between sibling sub-groups. This rollback FANS these
   merged values back OUT to every reconstructed MigrationRecordInstances row (one per distinct
   EntryNumbersCsv found among the record's own Titles/Documents) - every fanned-out instance gets
   an IDENTICAL copy of the merged lifecycle state, not its own original, pre-collapse value. This
   was already an accepted tradeoff when the two-tier collapse itself was approved (see the
   backfill script's own header comment) - this rollback cannot recover finer-grained history than
   what survived the forward merge. The full pre-collapse detail, if still needed, lives in
   MigrationRecordInstances_Log_Archived/_Hist_Archived (if the forward backfill's finalize step
   ran and archived them) - this script un-archives those tables (renames them back) rather than
   creating fresh, empty ones, when they are present.

   Document_Json is split back out per sub-group using the JSON path '$."<EntryNumbersCsv>"' against
   MigrationRecords.Document_Json - the exact reverse of
   Helpers/MigrationRecordDocumentJsonHelper.cs's SetGroupDocumentJson. If a MigrationRecords row
   has no Titles/Documents at all (nothing to derive a group key from), one fallback instance with
   EntryNumbersCsv = NULL is created, carrying the record's entire Document_Json unsplit - review
   the verification SELECTs for how many of these fallback rows were created.

   DOES NOT COMMIT ITSELF - same convention as every other script in this folder: run, review the
   verification SELECTs, then manually swap ROLLBACK for COMMIT once satisfied.
   ============================================================================= */

SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

IF OBJECT_ID('dbo.MigrationRecordInstances', 'U') IS NULL
BEGIN
    /* =========================================================================
       SECTION 1 - Recreate MigrationRecordInstances (table + indexes)
       ========================================================================= */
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
        CONSTRAINT CK_MigrationRecordInstances_DocumentJson CHECK (Document_Json IS NULL OR ISJSON(Document_Json) = 1)
    );

    /* =========================================================================
       SECTION 2 - One instance per distinct EntryNumbersCsv found among each
       MigrationRecords row's own Titles/Documents (fallback: one NULL-keyed
       instance if the record has neither).
       ========================================================================= */
    IF OBJECT_ID('tempdb..#Groups') IS NOT NULL DROP TABLE #Groups;
    SELECT DISTINCT MigrationRecordId, ISNULL(EntryNumbersCsv, N'') AS GroupKey
    INTO #Groups
    FROM (
        SELECT MigrationRecordId, EntryNumbersCsv FROM dbo.MigrationRecordTitles
        UNION
        SELECT MigrationRecordId, EntryNumbersCsv FROM dbo.MigrationDocuments
    ) x;

    INSERT INTO #Groups (MigrationRecordId, GroupKey)
    SELECT mr.Id, N''
    FROM dbo.MigrationRecords mr
    WHERE NOT EXISTS (SELECT 1 FROM #Groups g WHERE g.MigrationRecordId = mr.Id);

    INSERT INTO dbo.MigrationRecordInstances
        (MigrationRecordId, EntryNumbersCsv, ProcessingStatus, AttemptCount, ProcessingStartedAt,
         ProcessingCompletedAt, LastAttemptAt, LastFailureReason, TargetSystemActivationStatus,
         MigratedToRdName, Document_Json)
    SELECT
        g.MigrationRecordId,
        NULLIF(g.GroupKey, N''),
        mr.ProcessingStatus, mr.AttemptCount, mr.ProcessingStartedAt, mr.ProcessingCompletedAt,
        mr.LastAttemptAt, mr.LastFailureReason, mr.TargetSystemActivationStatus, mr.MigratedToRdName,
        JSON_QUERY(mr.Document_Json, N'$."' + STRING_ESCAPE(g.GroupKey, 'json') + N'"')
    FROM #Groups g
    JOIN dbo.MigrationRecords mr ON mr.Id = g.MigrationRecordId;

    IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationRecordInstances_01' AND parent_object_id = OBJECT_ID('dbo.MigrationRecordInstances'))
        ALTER TABLE dbo.MigrationRecordInstances WITH NOCHECK ADD CONSTRAINT FK_MigrationRecordInstances_01 FOREIGN KEY (MigrationRecordId) REFERENCES dbo.MigrationRecords (Id);
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationRecordInstances_01' AND object_id = OBJECT_ID('dbo.MigrationRecordInstances'))
        CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationRecordInstances_01 ON dbo.MigrationRecordInstances (MigrationRecordId, EntryNumbersCsv);
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecordInstances_01' AND object_id = OBJECT_ID('dbo.MigrationRecordInstances'))
        CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_01 ON dbo.MigrationRecordInstances (ProcessingStatus);

    /* =========================================================================
       SECTION 3 - Re-point MigrationRecordTitles/MigrationDocuments at the
       reconstructed instances.
       ========================================================================= */
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MigrationRecordTitles') AND name = 'MigrationRecordInstanceId')
        ALTER TABLE dbo.MigrationRecordTitles ADD MigrationRecordInstanceId INT NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MigrationDocuments') AND name = 'MigrationRecordInstanceId')
        ALTER TABLE dbo.MigrationDocuments ADD MigrationRecordInstanceId INT NULL;

    UPDATE t
    SET t.MigrationRecordInstanceId = mri.Id
    FROM dbo.MigrationRecordTitles t
    JOIN dbo.MigrationRecordInstances mri
      ON mri.MigrationRecordId = t.MigrationRecordId
     AND ISNULL(mri.EntryNumbersCsv, N'') = ISNULL(t.EntryNumbersCsv, N'');

    UPDATE d
    SET d.MigrationRecordInstanceId = mri.Id
    FROM dbo.MigrationDocuments d
    JOIN dbo.MigrationRecordInstances mri
      ON mri.MigrationRecordId = d.MigrationRecordId
     AND ISNULL(mri.EntryNumbersCsv, N'') = ISNULL(d.EntryNumbersCsv, N'');

    IF NOT EXISTS (SELECT 1 FROM dbo.MigrationRecordTitles WHERE MigrationRecordInstanceId IS NULL)
       AND NOT EXISTS (SELECT 1 FROM dbo.MigrationDocuments WHERE MigrationRecordInstanceId IS NULL)
    BEGIN
        /* =====================================================================
           SECTION 4 - Finalize: drop the two-tier FK/unique index/direct
           MigrationRecordId column, recreate the three-tier FK/unique index
           pointing at MigrationRecordInstanceId.
           ===================================================================== */
        IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationRecordTitles_03' AND parent_object_id = OBJECT_ID('dbo.MigrationRecordTitles'))
            ALTER TABLE dbo.MigrationRecordTitles DROP CONSTRAINT FK_MigrationRecordTitles_03;
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecordTitles_04' AND object_id = OBJECT_ID('dbo.MigrationRecordTitles'))
            DROP INDEX IX_MigrationRecordTitles_04 ON dbo.MigrationRecordTitles;
        ALTER TABLE dbo.MigrationRecordTitles ALTER COLUMN MigrationRecordInstanceId INT NOT NULL;
        IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationRecordTitles_01' AND parent_object_id = OBJECT_ID('dbo.MigrationRecordTitles'))
            ALTER TABLE dbo.MigrationRecordTitles WITH NOCHECK ADD CONSTRAINT FK_MigrationRecordTitles_01 FOREIGN KEY (MigrationRecordInstanceId) REFERENCES dbo.MigrationRecordInstances (Id);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationRecordTitles_03' AND object_id = OBJECT_ID('dbo.MigrationRecordTitles'))
            CREATE NONCLUSTERED INDEX IX_MigrationRecordTitles_03 ON dbo.MigrationRecordTitles (MigrationRecordInstanceId);

        IF EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationDocuments_04' AND parent_object_id = OBJECT_ID('dbo.MigrationDocuments'))
            ALTER TABLE dbo.MigrationDocuments DROP CONSTRAINT FK_MigrationDocuments_04;
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationDocuments_01' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            DROP INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments;
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationDocuments_04' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            DROP INDEX IX_MigrationDocuments_04 ON dbo.MigrationDocuments;
        ALTER TABLE dbo.MigrationDocuments ALTER COLUMN MigrationRecordInstanceId INT NOT NULL;
        IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name = 'FK_MigrationDocuments_01' AND parent_object_id = OBJECT_ID('dbo.MigrationDocuments'))
            ALTER TABLE dbo.MigrationDocuments WITH NOCHECK ADD CONSTRAINT FK_MigrationDocuments_01 FOREIGN KEY (MigrationRecordInstanceId) REFERENCES dbo.MigrationRecordInstances (Id);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UK_MigrationDocuments_01' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            CREATE UNIQUE NONCLUSTERED INDEX UK_MigrationDocuments_01 ON dbo.MigrationDocuments (MigrationRecordInstanceId, FileNameHash);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MigrationDocuments_03' AND object_id = OBJECT_ID('dbo.MigrationDocuments'))
            CREATE NONCLUSTERED INDEX IX_MigrationDocuments_03 ON dbo.MigrationDocuments (MigrationRecordInstanceId);

        /* =====================================================================
           SECTION 5 - Un-archive (or recreate) MigrationRecordInstances_Log/
           _Hist, then recreate the three-tier triggers.
           ===================================================================== */
        IF OBJECT_ID('dbo.MigrationRecordInstances_Log_Archived', 'U') IS NOT NULL
           AND OBJECT_ID('dbo.MigrationRecordInstances_Log', 'U') IS NULL
            EXEC sp_rename 'dbo.MigrationRecordInstances_Log_Archived', 'MigrationRecordInstances_Log';
        IF OBJECT_ID('dbo.MigrationRecordInstances_Hist_Archived', 'U') IS NOT NULL
           AND OBJECT_ID('dbo.MigrationRecordInstances_Hist', 'U') IS NULL
            EXEC sp_rename 'dbo.MigrationRecordInstances_Hist_Archived', 'MigrationRecordInstances_Hist';

        IF OBJECT_ID('dbo.MigrationRecordInstances_Log', 'U') IS NULL
        BEGIN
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
            CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Log_01 ON dbo.MigrationRecordInstances_Log (Id);
            CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Log_02 ON dbo.MigrationRecordInstances_Log (Log_Date, Log_UserID);
        END
        IF OBJECT_ID('dbo.MigrationRecordInstances_Hist', 'U') IS NULL
        BEGIN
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
            CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Hist_01 ON dbo.MigrationRecordInstances_Hist (Id);
            CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Hist_02 ON dbo.MigrationRecordInstances_Hist (Hist_Date, Hist_UserID);
            CREATE NONCLUSTERED INDEX IX_MigrationRecordInstances_Hist_03 ON dbo.MigrationRecordInstances_Hist (Hist_RefNo);
        END

        IF OBJECT_ID('dbo.trg_MigrationRecordInstances_I', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_I;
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

        IF OBJECT_ID('dbo.trg_MigrationRecordInstances_U', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_U;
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

        IF OBJECT_ID('dbo.trg_MigrationRecordInstances_D', 'TR') IS NOT NULL DROP TRIGGER dbo.trg_MigrationRecordInstances_D;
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
    END
    ELSE
    BEGIN
        PRINT 'two_tier_collapse_rollback: finalize DDL skipped - some MigrationRecordTitles/MigrationDocuments rows failed to match a reconstructed instance. Review the verification SELECTs below before deciding whether to COMMIT or ROLLBACK.';
    END

    DROP TABLE #Groups;
END
ELSE
BEGIN
    PRINT 'two_tier_collapse_rollback: nothing to do - MigrationRecordInstances already exists (not currently collapsed).';
END
GO

/* =============================================================================
   Verification - review all of this BEFORE deciding to COMMIT or ROLLBACK below.
   ============================================================================= */
SELECT COUNT(*) AS NewMigrationRecordInstances FROM dbo.MigrationRecordInstances;
SELECT COUNT(*) AS TitlesStillUnlinked    FROM dbo.MigrationRecordTitles WHERE MigrationRecordInstanceId IS NULL; -- expect: 0
SELECT COUNT(*) AS DocumentsStillUnlinked FROM dbo.MigrationDocuments WHERE MigrationRecordInstanceId IS NULL;    -- expect: 0
SELECT COUNT(*) AS FallbackNullKeyedInstances FROM dbo.MigrationRecordInstances mri
    WHERE mri.EntryNumbersCsv IS NULL
      AND NOT EXISTS (SELECT 1 FROM dbo.MigrationRecordTitles t WHERE t.MigrationRecordInstanceId = mri.Id)
      AND NOT EXISTS (SELECT 1 FROM dbo.MigrationDocuments d WHERE d.MigrationRecordInstanceId = mri.Id);
-- Spot-check: records whose sub-groups fanned out to more than one instance (the lossy case - every
-- one of these instances now carries an IDENTICAL copy of the merged ProcessingStatus/etc state).
SELECT mr.Id, mr.RdCode, mr.RangeEntryNumber, COUNT(*) AS InstanceCount
FROM dbo.MigrationRecords mr
JOIN dbo.MigrationRecordInstances mri ON mri.MigrationRecordId = mr.Id
GROUP BY mr.Id, mr.RdCode, mr.RangeEntryNumber
HAVING COUNT(*) > 1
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
