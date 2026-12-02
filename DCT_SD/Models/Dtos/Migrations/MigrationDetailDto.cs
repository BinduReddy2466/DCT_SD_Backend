namespace DCT_SD.Models.Dtos.Migrations;

public class MigrationDetailDto
{
    public int Id { get; set; }
    public string RequestNumber { get; set; } = string.Empty;
    public DateTime MigrationDate { get; set; }
    public string RdCode { get; set; } = string.Empty;
    public string RdName { get; set; } = string.Empty;
    public string? EntryNumbersCsv { get; set; }
    public string? Title { get; set; }
    public string? TitleType { get; set; }
    public string? Plan { get; set; }
    public string? Block { get; set; }
    public string? Lot { get; set; }
    public string? TitleSequence { get; set; }
    public string MigrationStatus { get; set; } = string.Empty;
    public string SdStatus { get; set; } = string.Empty;
    public string MigratedTo { get; set; } = string.Empty;

    public string? MigrationType { get; set; }
    public string? ProcessedBy { get; set; }
    public string? RangeEntryNumber { get; set; }
    // The full EntryNumberRange string this combination's RangeEntryNumber was split from (added
    // 2026-12-01) - shown under the "Range Entry Number" field, while RangeEntryNumber (the
    // single split value) is shown under "Entry Number" instead.
    public string? EntryNumberRangeCsv { get; set; }
    public string? ReasonForFailing { get; set; }
    public string? TargetSystemValidation { get; set; }
    public string? TargetSystemActivationStatus { get; set; }
    public int AttemptCount { get; set; }
    public DateTime? ProcessingStartedAt { get; set; }
    public DateTime? ProcessingCompletedAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public string? ApiResponseJson { get; set; }

    // Raw MigrationProcessingStatus enum name (e.g. "Pending", "RetryPending", "Completed") or
    // null if this record has no processing-attempt concept yet (a Manual Validation row never
    // initiated). Used by the Details page to decide whether "Initiate Migration" can be shown -
    // distinct from MigrationStatus above, which is already display text for the UI to render.
    public string? ProcessingStatus { get; set; }

    // True when RdCode doesn't resolve to any active RegistryOffice CodeLookup - drives whether
    // RD Code/RD Name show as an editable searchable dropdown (spec section 3).
    public bool IsTargetRdNotIdentified { get; set; }

    // True only for a System Migration-origin record whose RD Code hasn't resolved yet - see
    // MigrationService.MarkReadyForMigrationAsync.
    public bool CanMarkReadyForMigration { get; set; }

    // True when this Entry Record's own Supporting Document Status is "Supporting Documents
    // Migrated with N/A" and its own Migration Status isn't already "Migrated" - see
    // MigrationService.GetByIdAsync's canTriggerReadyForMigration computation and
    // MigrationService.TriggerReadyForMigrationAsync. Mutually exclusive with
    // CanMarkReadyForMigration in practice.
    public bool CanTriggerReadyForMigration { get; set; }

    // Added 2026-12-01 - shows the unified "Ready for Migration" button for MigrationType =
    // AutomatedOcr ("System") records specifically, whenever this record isn't already fully
    // "Migrated". A visibility condition only - the button itself stays client-side disabled
    // until RD Code resolves and every document has a real Document Type, same
    // targetRdNotIdentified || hasPendingDocumentType check the legacy rd-fix button already
    // uses - see MigrationService.GetByIdAsync's canReadyForMigrationSystem computation.
    // Independent of CanMarkReadyForMigration/CanTriggerReadyForMigration above, which stay
    // scoped to the legacy SystemMigration origin only.
    public bool CanReadyForMigrationSystem { get; set; }

    public IReadOnlyList<MigrationDocumentDto> Documents { get; set; } = Array.Empty<MigrationDocumentDto>();
    public IReadOnlyList<MigrationTitleRecordDto> TitleRecords { get; set; } = Array.Empty<MigrationTitleRecordDto>();
    public IReadOnlyList<MigrationActionHistoryDto> ActionHistory { get; set; } = Array.Empty<MigrationActionHistoryDto>();
}
