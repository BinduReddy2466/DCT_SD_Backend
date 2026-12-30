using DCT_SD.Models.Dtos.ManualValidation;

namespace DCT_SD.Models.ViewModels;

// STEP 11E (2026-12-23, Actual Manual Validation UI Integration) - the model for one
// _LogicalTitleRecordRow partial instance (Details.cshtml's consolidated Title Record table).
public class LogicalTitleRecordRowViewModel
{
    public int Index { get; set; }
    public ManualValidationLogicalTitleRecordDto Record { get; set; } = new();
}
