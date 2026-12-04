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

    // "Mixed Supporting Document Status" (client's written Supporting Document Status spec, item
    // (f), 2026-12-04) - the catch-all for any combination of document statuses that doesn't
    // satisfy AllMigrated/PartiallyDuplicate/AllDuplicate/MigratedWithNA/Failed above, e.g. Migrated
    // + Duplicate SD + N/A all present together, or every document N/A with nothing ever actually
    // migrated. See MigrationService.RecalculateSupportingDocumentStatusAsync.
    PartiallyMigrated = 6,
}
