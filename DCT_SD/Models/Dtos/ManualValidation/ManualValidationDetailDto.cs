namespace DCT_SD.Models.Dtos.ManualValidation;

public class ManualValidationDetailDto
{
    public int Id { get; set; }
    public string RequestNumber { get; set; } = string.Empty;
    public string? RdCode { get; set; }
    public string? RdName { get; set; }
    public string? EntryNumbersCsv { get; set; }
    public string? Title { get; set; }
    public string? TitleType { get; set; }
    public string? Plan { get; set; }
    public string? Block { get; set; }
    public string? Lot { get; set; }
    public string? TitleSequence { get; set; }
    public string Status { get; set; } = string.Empty;
    public IReadOnlyList<string> MissingFields { get; set; } = Array.Empty<string>();

    // One entry per ManualValidationRequests row sharing this record's exact EntryNumberRange
    // (always at least 1 - the opened record itself, when it has no group siblings). Title/
    // TitleType/Plan/Block/Lot/TitleSequence above still describe the opened record alone (kept
    // for backward compatibility); this is the source of truth for rendering "Title Record N".
    public IReadOnlyList<ManualValidationTitleRecordDto> TitleRecords { get; set; } = Array.Empty<ManualValidationTitleRecordDto>();

    // Supporting Documents merged across every row in the group and de-duplicated by physical
    // image identity (see ManualValidationService.BuildCombinedSortedDocuments) - Id is this
    // document's 1-based position in that merged/sorted list, not a position within any single
    // row's own DocumentsJson.
    public IReadOnlyList<ManualValidationDocumentDto> Documents { get; set; } = Array.Empty<ManualValidationDocumentDto>();

    // STEP 11D (2026-12-23, Manual Validation Controller and DTO Integration) - the consolidated
    // logical view of TitleRecords above (Step 1's "Repeated Title Number Consolidation" -
    // ManualValidationService.BuildLogicalTitleRecords/GetLogicalTitleRecordsAsync), now surfaced
    // on the live Details response for the first time. TitleRecords (physical, one row per group
    // member) is deliberately NOT removed - the current Razor view/JS still render from it and
    // continue to work unchanged until Step 11E's consolidated-view cutover; this is purely an
    // ADDITIVE field.
    public IReadOnlyList<ManualValidationLogicalTitleRecordDto> LogicalTitleRecords { get; set; } = Array.Empty<ManualValidationLogicalTitleRecordDto>();

    // STEP 11D - the Step 11B protected whole-group editing snapshot token, minted from the EXACT
    // SAME group/anchor this Detail model itself was just built from (never a separate, later
    // query that could race and describe a different membership - see
    // ManualValidationService.OpenForEditAsync's own comment). The unified Save
    // (SaveManualValidationUnifiedAsync) and the logical Title Sequence retrieval/selection
    // endpoints all require this token. Only the token and its expiry are exposed here - never the
    // snapshot's own internal protected payload (original RdCode/EntryNumberRange/member values),
    // which stays opaque/encrypted inside the token itself.
    public string EditingSnapshotToken { get; set; } = string.Empty;
    public DateTime EditingSnapshotExpiresAtUtc { get; set; }
}
