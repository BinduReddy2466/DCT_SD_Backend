namespace DCT_SD.Models.Enums;

public enum MigrationType
{
    SystemMigration = 1,
    ManualValidation = 2,

    // Added 2026-12-01: a MigrationRecord created directly from an OcrExtractionRecord by
    // OcrAutoMigrationHostedService, with no ManualValidationRequest/human step in between -
    // distinct from the retired SystemMigration (see MigrationService.SearchAsync's own comment)
    // so old legacy rows are never confused with these new automated ones.
    AutomatedOcr = 3,
}
