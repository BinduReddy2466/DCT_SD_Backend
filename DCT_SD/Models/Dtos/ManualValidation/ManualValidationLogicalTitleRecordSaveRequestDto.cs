namespace DCT_SD.Models.Dtos.ManualValidation;

// STEP 2 (2026-12-22, Consolidated Title Record Editing and Save Behaviour) - the payload the
// Details page's Save submits for ONE logical (consolidated) Title Record, as part of
// ManualValidationUnifiedSaveRequestDto.LogicalTitleRecords (live since Step 11E). The field-level
// validation this comment block describes is implemented in
// ManualValidationService.ApplyLogicalTitleRecordChanges, called from
// SaveManualValidationUnifiedAsync.
//
// AnchorRecordId is any one physical RecordId already known to belong to this logical Title
// Record (any of Step 1's own MemberRecordIds works - it is only used to locate the
// RdCode/EntryNumberRange group server-side).
//
// MemberRecordIds is the client's OWN remembered Step 1 membership snapshot (what the page showed
// when it was opened/last reloaded) - captured once, never rediscovered from the (possibly
// just-edited) Title value. It is re-validated server-side against the CURRENT live group before
// anything is written - see ApplyLogicalTitleRecordChanges for why a mismatch is rejected
// outright instead of partially applied.
//
// Title/TitleType/Plan/Block/Lot are the consolidated field values exactly as the user left them
// on screen - i.e. what Step 1 displayed, possibly edited. A field left exactly as displayed is
// detected as unchanged server-side and never overwrites any member's own original value.
//
// STEP 2A (2026-12-22, Consolidated Title Record Save Safeguards) - OriginalTitle/OriginalTitleType/
// OriginalPlan/OriginalBlock/OriginalLot are the BASELINE the user is editing from: exactly what
// GetLogicalTitleRecordsAsync returned the last time this page was opened or reloaded,
// carried alongside the (possibly edited) fields above the same way MemberRecordIds already is -
// a snapshot captured once, never rediscovered or inferred. The server never trusts these values
// outright; it compares them against the CURRENT live aggregate to tell "the user actually edited
// this field" (submitted != baseline) apart from "this field merely drifted since the page was
// opened" (baseline != live), and rejects the whole Save only when those two overlap for the same
// field - see ApplyLogicalTitleRecordChanges for why that specific combination, and only that
// one, is unsafe to apply.
//
// STEP 3 (2026-12-22, Logical Title Record Identity and Title Sequence Retrieval) -
// TitleSequence/OriginalTitleSequence follow the exact same submitted-vs-baseline-vs-live pattern
// as every other field above: a value the user never touched (submitted == baseline) is never
// written, regardless of what is currently displayed - this is what stops a Title Sequence that
// merely came from ONE member (and is shown on the consolidated display because the others are
// still blank) from being auto-persisted onto those other members without the user ever actually
// retrieving/confirming it for them. Only a value that came from an explicit Retrieve/Repeating-
// Title-Number-picker action (and therefore differs from the baseline) is written, and - as with
// every other field - identically to every member, never redistributed. See
// ApplyLogicalTitleRecordChanges for the additional rule that an edited Title Number or Title
// Type in the SAME save blocks a simultaneous non-blank Title Sequence change, since a sequence
// retrieved for the OLD identity must never be carried over onto a NEW one.
//
// STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) -
// TitleSequenceRetrievalToken REPLACES the submitted-vs-baseline comparison as the actual proof of
// an explicit Retrieve/Select action for Title Sequence: see
// ManualValidationLogicalTitleSequenceDto.RetrievalToken, which this field carries forward
// unmodified. Section 2's "simultaneous identity + sequence change" blanket rejection above is
// REMOVED - see ApplyLogicalTitleRecordChanges's own comment for the token-based replacement,
// which allows exactly this combination once the token itself proves the sequence was retrieved
// for the CURRENT (possibly just-edited) Title/TitleType being saved. When this token is absent,
// TitleSequence/OriginalTitleSequence still participate in the ordinary drift/no-op checks, but a
// submitted value that differs from the baseline without a token is rejected outright (it cannot
// have come from a genuine Retrieve/Select).
public class ManualValidationLogicalTitleRecordSaveRequestDto
{
    public int AnchorRecordId { get; set; }
    public List<int> MemberRecordIds { get; set; } = [];

    public string? Title { get; set; }
    public string? TitleType { get; set; }
    public string? Plan { get; set; }
    public string? Block { get; set; }
    public string? Lot { get; set; }
    public string? TitleSequence { get; set; }
    public string? TitleSequenceRetrievalToken { get; set; }

    public string? OriginalTitle { get; set; }
    public string? OriginalTitleType { get; set; }
    public string? OriginalPlan { get; set; }
    public string? OriginalBlock { get; set; }
    public string? OriginalLot { get; set; }
    public string? OriginalTitleSequence { get; set; }
}
