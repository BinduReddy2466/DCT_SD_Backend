namespace DCT_SD.Models.Dtos.ManualValidation;

// STEP 1 (2026-12-22, Repeated Title Record Consolidation and Comma-Separated Display) - a
// read-only, NOT YET WIRED preview of what one logical Title Record would look like if every
// physical ManualValidationRequests row sharing the same (normalized) Title Number, within an
// existing eligible Entry Number group (see GetEntryNumberGroupAsync - unchanged, reused as-is),
// were displayed as a single row instead of one row per physical record.
//
// Plan/Block/Lot aggregate every distinct, non-blank value across the cluster's members into a
// comma-separated display string (the business requirement itself) - see
// ManualValidationService.AggregateDistinctCsv.
//
// Title Type and Title Sequence are deliberately NOT aggregated the same way: a genuine
// disagreement between members is surfaced as an explicit conflict (HasTitleTypeConflict/
// HasTitleSequenceConflict + the distinct ConflictingTitleTypes/ConflictingTitleSequences found)
// rather than silently merged or arbitrarily picked, since it may mean the cluster's members are
// not actually the same legal title despite sharing a Title Number - see
// ManualValidationService.ResolveSingleValueOrConflict.
//
// MemberRecordIds is the stable logical-to-physical mapping - every physical RecordId belonging
// to this cluster, recomputed fresh every time from the live group (each row's own existing Id,
// never a new/persisted identity). Members retains each physical row's own original, unmodified
// Plan/Block/Lot/Title/TitleType/TitleSequence combination, unaggregated, so nothing about the
// originals is lost internally even though the display fields above merge them.
//
// NOT YET connected to the live Details page (OpenForEditAsync/MapToDetail) or to SaveAsync - see
// ManualValidationService.GetLogicalTitleRecordsAsync's own comment for why.
public class ManualValidationLogicalTitleRecordDto
{
    public string? Title { get; set; }

    public string? TitleType { get; set; }
    public bool HasTitleTypeConflict { get; set; }
    public IReadOnlyList<string> ConflictingTitleTypes { get; set; } = Array.Empty<string>();

    public string? Plan { get; set; }
    public string? Block { get; set; }
    public string? Lot { get; set; }

    public string? TitleSequence { get; set; }
    public bool HasTitleSequenceConflict { get; set; }
    public IReadOnlyList<string> ConflictingTitleSequences { get; set; } = Array.Empty<string>();

    public IReadOnlyList<int> MemberRecordIds { get; set; } = Array.Empty<int>();
    public IReadOnlyList<ManualValidationTitleRecordDto> Members { get; set; } = Array.Empty<ManualValidationTitleRecordDto>();
}
