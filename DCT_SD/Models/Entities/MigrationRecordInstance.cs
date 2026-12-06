namespace DCT_SD.Models.Entities;

// Added 2026-12-05 (Entry-Number-level MigrationRecords redesign): one row per distinct
// EntryNumbersCsv "processing instance" within one MigrationRecords submission - usually exactly
// one, but two Titles under the same Entry Number Range can genuinely carry different supporting
// documents when they come from different OCR/Manual Validation processing instances (client bug
// report, 2026-12-05 - see ManualValidationService.PartitionIntoProcessingInstances). Everything
// that used to be duplicated identically across every sibling MigrationRecords row sharing one
// EntryNumbersCsv value (ProcessingStatus, failure/timing columns, DocumentJson) now lives here
// exactly once; everything that varies per Title Sequence lives one level further down, in
// MigrationRecordTitles.
public class MigrationRecordInstance
{
    public int Id { get; set; }
    public int MigrationRecordId { get; set; }

    public string? EntryNumbersCsv { get; set; }

    public Models.Enums.MigrationProcessingStatus? ProcessingStatus { get; set; }
    public int AttemptCount { get; set; }
    public DateTime? ProcessingStartedAt { get; set; }
    public DateTime? ProcessingCompletedAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public string? LastFailureReason { get; set; }
    public string? TargetSystemActivationStatus { get; set; }
    public string? MigratedToRdName { get; set; }

    // This instance's own supporting-document information - the original DocumentsJson copied
    // verbatim from whichever sibling ManualValidationRequest/OcrExtractionRecord this instance
    // came from, then merged with the SD Auto Conversion API's own response under a separate
    // "apiResponse" property once called (see MigrationService.SyncDocumentJsonFromDocuments /
    // MergeDocumentJsonWithApiResponse). A document flagged isDuplicate in the source JSON never
    // gets its own MigrationDocuments row, so this must start as a verbatim copy, never be rebuilt
    // purely from MigrationDocuments rows, or those duplicate-flagged entries would be lost.
    public string? DocumentJson { get; set; }

    public MigrationRecord MigrationRecord { get; set; } = null!;
    public ICollection<MigrationRecordTitle> Titles { get; set; } = new List<MigrationRecordTitle>();
    public ICollection<MigrationDocument> Documents { get; set; } = new List<MigrationDocument>();
}
