namespace DCT_SD.Models.Dtos.ManualValidation;

// STEP 3 (2026-12-22, Logical Title Record Identity and Title Sequence Retrieval) - the payload the
// Details page's "Retrieve Title Sequence" action submits for ONE logical (consolidated) Title
// Record (wired in by Step 11D/11E's RetrieveLogicalTitleSequence controller action) - see
// ManualValidationService.RetrieveTitleSequenceForLogicalTitleRecordAsync's own comment.
//
// AnchorRecordId/MemberRecordIds are the same stable logical-to-physical membership snapshot
// principle as the Save request DTO - re-validated server-side against the current live group
// before anything is retrieved. This membership validation is deliberately kept SEPARATE from
// Title/TitleType below (STEP 3A, 2026-12-22, correcting Step 3's original design): membership is
// still derived only from the server's own persisted RdCode/EntryNumberRange group, never
// rediscovered from an edited Title Number.
//
// Title/TitleType ARE now accepted from the client (STEP 3A correction - Step 3 originally forced
// these from the server's own persisted cluster, which broke the existing workflow of editing
// Title Number/Title Type and retrieving against the NEW value before Save). These represent
// whatever the user currently has displayed/edited on screen - sent to the external API exactly
// as typed (trimmed). RdCode is unchanged from Step 3 - still client-supplied for the same
// in-progress-edit reason.
public class ManualValidationLogicalTitleRecordRetrieveSequenceRequestDto
{
    public int AnchorRecordId { get; set; }
    public List<int> MemberRecordIds { get; set; } = [];
    public string RdCode { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string TitleType { get; set; } = string.Empty;

    // STEP 11D (2026-12-23, Manual Validation Controller and DTO Integration) - the Step 11B
    // protected whole-group editing snapshot token issued when the Details page was opened (same
    // token the unified Save itself requires). Validated (ValidateWholeGroupEditingSnapshotAsync/
    // EnsureEditingSnapshotValid - both reused verbatim from Step 11B/11C) as an ADDITIONAL gate
    // alongside this method's own pre-existing live-re-cluster membership check, never a
    // replacement for it - see RetrieveTitleSequenceForLogicalTitleRecordAsync's own comment.
    public string EditingSnapshotToken { get; set; } = string.Empty;
}
