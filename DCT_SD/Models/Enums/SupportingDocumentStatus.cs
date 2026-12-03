namespace DCT_SD.Models.Enums;

public enum SupportingDocumentStatus
{
    AllMigrated = 1,
    PartiallyDuplicate = 2,
    AllDuplicate = 3,

    // At least one document is still classified "Others" (MigrationDocumentStatus.NotApplicable)
    // but everything else resolved - see MigrationService.RecalculateSupportingDocumentStatusAsync.
    MigratedWithNA = 4,

    // At least one document's migration failed outright - regardless of how the rest resolved.
    Failed = 5,

    // Duplicate SD + N/A mixed together, with nothing genuinely migrated/resolved - doesn't meet
    // AllDuplicate (not every document is actually a duplicate) nor MigratedWithNA (nothing besides
    // the N/A ones was migrated/resolved). Catch-all per the client's written Supporting Document
    // Status spec, item (g), 2026-12-02.
    PartiallyMigrated = 6,
}
