USE DCT_SD
GO

/* =============================================================================
   DCT_SD - Fresh Install ROLLBACK Script
   File: dct_sd_fresh_install_rollback.sql

   Derived from, and the exact inverse of, DBChanges/dct_sd_fresh_install.sql
   (itself derived from DBChanges/dct_sd_main.sql on 2026-12-05).

   *** DESTRUCTIVE / IRREVERSIBLE ***
   This script DROPS every table (and all data in it), the __EFMigrationsHistory
   bookkeeping table, every _Log/_Hist shadow table, and the three
   ufn_GetAppName/ufn_GetHostName/ufn_GetIPAddress helper functions that
   dct_sd_fresh_install.sql creates. There is no undo once this runs - every row
   in every one of these tables is gone. Running this against a database that
   has any real/production data in it will permanently destroy that data.

   You are responsible for running this ONLY against a database you intend to
   fully wipe (e.g. a throwaway dev/test database, or to tear down a failed
   fresh-install attempt before retrying). Do NOT run this against the live
   DCT_SD database, or any database whose data you need to keep. There is no
   confirmation prompt, no transaction, and no ROLLBACK safety net below - each
   DROP commits immediately, by design (a full teardown of an empty/throwaway
   database does not need the same safety net as a data-bearing ALTER would).

   Idempotent: every DROP is guarded (IF OBJECT_ID(...) IS NOT NULL), so this
   script can be re-run safely against a database that is already partially or
   fully torn down.

   Order: SQL Server auto-drops a table's own triggers when the table itself
   is dropped, so trigger drops are not listed separately here. _Log/_Hist
   shadow tables carry no foreign keys back to their base table (plain INT
   mirror columns only), so they are dropped first, in any order, without
   affecting drop order for the base tables below them. The base tables are
   then dropped in reverse dependency order (a table with a foreign key is
   dropped before the table its foreign key points to) - the exact reverse of
   the CREATE order in dct_sd_fresh_install.sql. The three helper functions
   are dropped last, after every trigger that could reference them is gone.
   ============================================================================= */

/* =============================================================================
   STEP 1 - _Log and _Hist shadow tables (no FKs to any base table - order
   does not matter among themselves or relative to Step 2/3)
   ============================================================================= */
IF OBJECT_ID('dbo.Users_Log', 'U') IS NOT NULL DROP TABLE dbo.Users_Log;
IF OBJECT_ID('dbo.Users_Hist', 'U') IS NOT NULL DROP TABLE dbo.Users_Hist;
IF OBJECT_ID('dbo.RefreshTokens_Log', 'U') IS NOT NULL DROP TABLE dbo.RefreshTokens_Log;
IF OBJECT_ID('dbo.RefreshTokens_Hist', 'U') IS NOT NULL DROP TABLE dbo.RefreshTokens_Hist;
IF OBJECT_ID('dbo.AppSettings_Log', 'U') IS NOT NULL DROP TABLE dbo.AppSettings_Log;
IF OBJECT_ID('dbo.AppSettings_Hist', 'U') IS NOT NULL DROP TABLE dbo.AppSettings_Hist;
IF OBJECT_ID('dbo.CodeLookups_Log', 'U') IS NOT NULL DROP TABLE dbo.CodeLookups_Log;
IF OBJECT_ID('dbo.CodeLookups_Hist', 'U') IS NOT NULL DROP TABLE dbo.CodeLookups_Hist;
IF OBJECT_ID('dbo.FetchRuns_Log', 'U') IS NOT NULL DROP TABLE dbo.FetchRuns_Log;
IF OBJECT_ID('dbo.FetchRuns_Hist', 'U') IS NOT NULL DROP TABLE dbo.FetchRuns_Hist;
IF OBJECT_ID('dbo.OcrExtractionRecords_Log', 'U') IS NOT NULL DROP TABLE dbo.OcrExtractionRecords_Log;
IF OBJECT_ID('dbo.OcrExtractionRecords_Hist', 'U') IS NOT NULL DROP TABLE dbo.OcrExtractionRecords_Hist;
IF OBJECT_ID('dbo.OcrExtractionEntries_Log', 'U') IS NOT NULL DROP TABLE dbo.OcrExtractionEntries_Log;
IF OBJECT_ID('dbo.OcrExtractionEntries_Hist', 'U') IS NOT NULL DROP TABLE dbo.OcrExtractionEntries_Hist;
IF OBJECT_ID('dbo.ManualValidationRequests_Log', 'U') IS NOT NULL DROP TABLE dbo.ManualValidationRequests_Log;
IF OBJECT_ID('dbo.ManualValidationRequests_Hist', 'U') IS NOT NULL DROP TABLE dbo.ManualValidationRequests_Hist;
IF OBJECT_ID('dbo.MigrationRecords_Log', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecords_Log;
IF OBJECT_ID('dbo.MigrationRecords_Hist', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecords_Hist;
IF OBJECT_ID('dbo.MigrationRecordInstances_Log', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordInstances_Log;
IF OBJECT_ID('dbo.MigrationRecordInstances_Hist', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordInstances_Hist;
IF OBJECT_ID('dbo.MigrationRecordTitles_Log', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordTitles_Log;
IF OBJECT_ID('dbo.MigrationRecordTitles_Hist', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordTitles_Hist;
IF OBJECT_ID('dbo.MigrationDocuments_Log', 'U') IS NOT NULL DROP TABLE dbo.MigrationDocuments_Log;
IF OBJECT_ID('dbo.MigrationDocuments_Hist', 'U') IS NOT NULL DROP TABLE dbo.MigrationDocuments_Hist;
IF OBJECT_ID('dbo.EmptyFolderRecords_Log', 'U') IS NOT NULL DROP TABLE dbo.EmptyFolderRecords_Log;
IF OBJECT_ID('dbo.EmptyFolderRecords_Hist', 'U') IS NOT NULL DROP TABLE dbo.EmptyFolderRecords_Hist;
IF OBJECT_ID('dbo.FailedExtractionRecords_Log', 'U') IS NOT NULL DROP TABLE dbo.FailedExtractionRecords_Log;
IF OBJECT_ID('dbo.FailedExtractionRecords_Hist', 'U') IS NOT NULL DROP TABLE dbo.FailedExtractionRecords_Hist;
IF OBJECT_ID('dbo.BrandingSettings_Log', 'U') IS NOT NULL DROP TABLE dbo.BrandingSettings_Log;
IF OBJECT_ID('dbo.BrandingSettings_Hist', 'U') IS NOT NULL DROP TABLE dbo.BrandingSettings_Hist;
IF OBJECT_ID('dbo.EmailTemplates_Log', 'U') IS NOT NULL DROP TABLE dbo.EmailTemplates_Log;
IF OBJECT_ID('dbo.EmailTemplates_Hist', 'U') IS NOT NULL DROP TABLE dbo.EmailTemplates_Hist;
IF OBJECT_ID('dbo.DocumentTypes_Log', 'U') IS NOT NULL DROP TABLE dbo.DocumentTypes_Log;
IF OBJECT_ID('dbo.DocumentTypes_Hist', 'U') IS NOT NULL DROP TABLE dbo.DocumentTypes_Hist;
IF OBJECT_ID('dbo.ImageExtractionStaging_Log', 'U') IS NOT NULL DROP TABLE dbo.ImageExtractionStaging_Log;
IF OBJECT_ID('dbo.ImageExtractionStaging_Hist', 'U') IS NOT NULL DROP TABLE dbo.ImageExtractionStaging_Hist;
GO

/* =============================================================================
   STEP 2 - Base tables with foreign keys, dropped before the tables their
   foreign keys point to (reverse of dct_sd_fresh_install.sql's CREATE order)
   ============================================================================= */
-- MigrationDocuments -> MigrationRecordInstances, CodeLookups
IF OBJECT_ID('dbo.MigrationDocuments', 'U') IS NOT NULL DROP TABLE dbo.MigrationDocuments;
-- MigrationRecordTitles -> MigrationRecordInstances, OcrExtractionRecords
IF OBJECT_ID('dbo.MigrationRecordTitles', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordTitles;
-- MigrationRecordInstances -> MigrationRecords
IF OBJECT_ID('dbo.MigrationRecordInstances', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecordInstances;
-- MigrationRecords (no outgoing FK; safe to drop once MigrationRecordInstances is gone)
IF OBJECT_ID('dbo.MigrationRecords', 'U') IS NOT NULL DROP TABLE dbo.MigrationRecords;
-- ManualValidationRequests -> OcrExtractionRecords
IF OBJECT_ID('dbo.ManualValidationRequests', 'U') IS NOT NULL DROP TABLE dbo.ManualValidationRequests;
-- OcrExtractionEntries -> OcrExtractionRecords
IF OBJECT_ID('dbo.OcrExtractionEntries', 'U') IS NOT NULL DROP TABLE dbo.OcrExtractionEntries;
-- CodeLookups (no outgoing FK; safe to drop once MigrationDocuments is gone)
IF OBJECT_ID('dbo.CodeLookups', 'U') IS NOT NULL DROP TABLE dbo.CodeLookups;
-- OcrExtractionRecords -> FetchRuns (drop once everything that points at OcrExtractionRecords is gone)
IF OBJECT_ID('dbo.OcrExtractionRecords', 'U') IS NOT NULL DROP TABLE dbo.OcrExtractionRecords;
-- FetchRuns (no outgoing FK; safe to drop once OcrExtractionRecords is gone)
IF OBJECT_ID('dbo.FetchRuns', 'U') IS NOT NULL DROP TABLE dbo.FetchRuns;
-- RefreshTokens -> Users
IF OBJECT_ID('dbo.RefreshTokens', 'U') IS NOT NULL DROP TABLE dbo.RefreshTokens;
-- Users (no outgoing FK; safe to drop once RefreshTokens is gone)
IF OBJECT_ID('dbo.Users', 'U') IS NOT NULL DROP TABLE dbo.Users;
GO

/* =============================================================================
   STEP 3 - Base tables with no foreign keys either way (order does not matter)
   ============================================================================= */
IF OBJECT_ID('dbo.EmptyFolderRecords', 'U') IS NOT NULL DROP TABLE dbo.EmptyFolderRecords;
IF OBJECT_ID('dbo.FailedExtractionRecords', 'U') IS NOT NULL DROP TABLE dbo.FailedExtractionRecords;
IF OBJECT_ID('dbo.AppSettings', 'U') IS NOT NULL DROP TABLE dbo.AppSettings;
IF OBJECT_ID('dbo.AuditLog', 'U') IS NOT NULL DROP TABLE dbo.AuditLog;
IF OBJECT_ID('dbo.RecordHistory', 'U') IS NOT NULL DROP TABLE dbo.RecordHistory;
IF OBJECT_ID('dbo.ImageExtractionStaging', 'U') IS NOT NULL DROP TABLE dbo.ImageExtractionStaging;
IF OBJECT_ID('dbo.BrandingSettings', 'U') IS NOT NULL DROP TABLE dbo.BrandingSettings;
IF OBJECT_ID('dbo.EmailTemplates', 'U') IS NOT NULL DROP TABLE dbo.EmailTemplates;
IF OBJECT_ID('dbo.DocumentTypes', 'U') IS NOT NULL DROP TABLE dbo.DocumentTypes;
IF OBJECT_ID('dbo.__EFMigrationsHistory', 'U') IS NOT NULL DROP TABLE dbo.__EFMigrationsHistory;
GO

/* =============================================================================
   STEP 4 - Helper functions used only inside the _Log/_Hist triggers (which
   are already gone along with their tables in Step 1/2 above)
   ============================================================================= */
IF OBJECT_ID('dbo.ufn_GetAppName', 'FN') IS NOT NULL DROP FUNCTION dbo.ufn_GetAppName;
IF OBJECT_ID('dbo.ufn_GetHostName', 'FN') IS NOT NULL DROP FUNCTION dbo.ufn_GetHostName;
IF OBJECT_ID('dbo.ufn_GetIPAddress', 'FN') IS NOT NULL DROP FUNCTION dbo.ufn_GetIPAddress;
GO

PRINT 'dct_sd_fresh_install_rollback.sql completed - database wiped back to empty.';
GO
