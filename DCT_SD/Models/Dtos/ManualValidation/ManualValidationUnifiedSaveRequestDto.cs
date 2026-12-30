namespace DCT_SD.Models.Dtos.ManualValidation;

// STEP 11C (2026-12-22, Unified Manual Validation Save and Transaction Integration) - the payload
// the Details page's single Save button submits (live since Step 11E): General Information
// (RdCode/EntryNumbersCsv - same field names/conventions SaveManualValidationRequestDto already
// uses), the Step 11B editing snapshot token this edit session was issued, zero or more logical
// Title Record edits (reusing ManualValidationLogicalTitleRecordSaveRequestDto completely
// unchanged - one entry per logical Title Record the user actually touched), and the existing
// Supporting Document Type/rename change JSON payloads (reusing SaveManualValidationRequestDto's
// own DocumentChangesJson/DocumentRenamesJson string-JSON convention unchanged). Bound via the
// controller's SaveUnified action - see ManualValidationService.SaveManualValidationUnifiedAsync's
// own comment for the full design.
public class ManualValidationUnifiedSaveRequestDto
{
    public int AnchorRecordId { get; set; }
    public string EditingSnapshotToken { get; set; } = string.Empty;

    public string? RdCode { get; set; }
    public string? EntryNumbersCsv { get; set; }

    public List<ManualValidationLogicalTitleRecordSaveRequestDto> LogicalTitleRecords { get; set; } = [];

    public string? DocumentChangesJson { get; set; }
    public string? DocumentRenamesJson { get; set; }
}
