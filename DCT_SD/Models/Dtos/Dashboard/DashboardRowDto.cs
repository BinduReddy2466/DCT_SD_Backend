namespace DCT_SD.Models.Dtos.Dashboard;

// One statistical row for one RD + Record Type ("Folder", "Entry Record" or "Images") on the
// Dashboard page (Step 14, 2026-12-17, final table integration). A null value renders as "N/A" -
// the statistic genuinely does not apply to this Record Type, never "zero"; an applicable column
// with nothing to count is a real 0, never null. See DashboardService.GetStatsAsync's own
// applicability-matrix comment for exactly which Record Type populates which column.
public class DashboardRowDto
{
    public string RdCode { get; set; } = string.Empty;
    public string RdName { get; set; } = string.Empty;
    public string RecordType { get; set; } = string.Empty;

    // Applicable to every Record Type - never null.
    public int Fetched { get; set; }

    // Folder only.
    public int? ManualValidation { get; set; }
    public int? EmptyFolders { get; set; }
    public int? FailedExtraction { get; set; }

    // Entry Record + Images.
    public int? Migrated { get; set; }
    public int? FailedMigration { get; set; }

    // Images only.
    public int? DuplicateSd { get; set; }
    public int? ConfirmedDuplicate { get; set; }
    public int? Inserted { get; set; }
    public int? Others { get; set; }

    // Entry Record only (DashboardService.ComputeUniqueEntryRecordCounts) - Folder/Images are N/A
    // (Step 14 business requirement, superseding the earlier Folder-level Activated calculation).
    public int? Activated { get; set; }
}
