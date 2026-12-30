namespace DCT_SD.Models.Dtos.ManualValidation;

// STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) - a dedicated
// response shape for the consolidated-model retrieval/selection flow. Originally kept deliberately
// separate from the single-record TitleSequenceDto so that DTO's own contract (used by the
// single-record Retrieve/Select endpoints) was never touched while both existed side by side;
// those single-record endpoints/DTO were removed in STEP 11G.1 once this logical surface fully
// superseded them and a repository-wide reference search confirmed the old ones had no remaining
// caller.
//
// RetrievalToken is an opaque, server-signed (ASP.NET Core Data Protection), time-limited context
// - NOT a bare client-asserted boolean - binding together the member identity, RdCode/Title/
// TitleType actually used for this retrieval, the retrieved (or, while ambiguous, the still-
// unresolved candidate) sequence(s), and the user who performed it. The client carries it forward
// unmodified (same "stable snapshot" principle as MemberRecordIds) into
// SelectTitleSequenceForLogicalTitleRecordAsync (if ambiguous) and/or
// ApplyLogicalTitleRecordChanges, where it is the actual proof that a Title Sequence value
// came from a genuine Retrieve/Select action for the CURRENT identity being saved - see
// ApplyLogicalTitleRecordChanges's own comment for why a submitted-vs-baseline text
// comparison alone cannot be trusted for this field.
public class ManualValidationLogicalTitleSequenceDto
{
    public string Sequence { get; set; } = string.Empty;
    public bool IsAmbiguous { get; set; }
    public IReadOnlyList<TitleSequenceCandidateDto> Candidates { get; set; } = Array.Empty<TitleSequenceCandidateDto>();
    public string? RetrievalToken { get; set; }
}
