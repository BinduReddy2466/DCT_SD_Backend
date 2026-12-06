using DCT_SD.Models.Enums;

namespace DCT_SD.Models.Entities;

// Redesigned 2026-12-05 (client requirement: storage must match reality - exactly one
// CreateSDConversion API call happens per Entry Number submission): this is now the ONE row for
// an entire (RdCode, individual Entry Number, independent submission) - Title Sequences no longer
// get their own separate MigrationRecords row (see MigrationRecordTitle). Everything that genuinely
// varies per "processing instance" (distinct EntryNumbersCsv value - documents are NOT always
// identical across every Title sharing an Entry Number, only across Titles sharing the SAME
// EntryNumbersCsv value) lives on MigrationRecordInstance instead; everything that varies per
// Title Sequence lives on MigrationRecordTitle.
public class MigrationRecord
{
    public int Id { get; set; }
    public DateTime MigrationDate { get; set; }

    public string RdCode { get; set; } = string.Empty;
    public string RdName { get; set; } = string.Empty;

    // Corrected 2026-11-27: holds the per-COMBINATION split value - one item from the originating
    // sibling's own EntryNumberRange (via Helpers/EntryNumberCsvParser.Split), e.g. "1"/"8"/"9" for
    // Entry Number Range "1,8,9" - sent to the external SD Auto Conversion API.
    public string? RangeEntryNumber { get; set; }

    // Added 2026-12-01: the FULL EntryNumberRange string (e.g. "6138,5816,5817,5818") copied
    // verbatim from the originating sibling at the moment this submission was created. Display-only
    // ("Range Entry Number" column/Details page), never split, never sent to the external API.
    public string? EntryNumberRangeCsv { get; set; }

    // Identifies how this row was produced. Null for rows written before this column existed.
    public MigrationType? MigrationType { get; set; }
    public int? ProcessedByUserId { get; set; }
    public string? ProcessedByUsername { get; set; }

    public string? ApiResponseJson { get; set; }
    public DateTime? ApiResponseAt { get; set; }

    // Entry Record-level Target System Validation ("Existing"/"Not Existing", mapped from the SD
    // Auto Conversion API's entryStatus) - confirmed set identically across every Title in one
    // submission (one shared API call/response), so this stays at this level.
    public string? TargetSystemValidation { get; set; }

    public SupportingDocumentStatus? SdStatus { get; set; }

    // Added 2026-12-05 (client-confirmed: resubmitting the same RdCode/RangeEntryNumber combination
    // with different documents must show as its own separate record in Migration Monitoring, not
    // merged into an earlier submission's row). Stamped with ONE new Guid per creation call.
    public Guid? MigrationBatchId { get; set; }

    public ICollection<MigrationRecordInstance> Instances { get; set; } = new List<MigrationRecordInstance>();
}
