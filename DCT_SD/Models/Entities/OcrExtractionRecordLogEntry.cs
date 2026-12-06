namespace DCT_SD.Models.Entities;

// Read-only mapping over OcrExtractionRecords_Log (dct_sd_main.sql), populated entirely by
// trg_OcrExtractionRecords_I/U/D - the app never inserts into this table, only queries it to show
// the automated-migration (OcrAutoMigrationHostedService) trail on the Migration Details page's
// Action History for an Entry Record that originated from an OcrExtractionRecord - either directly
// (MigrationType.AutomatedOcr) or via a Manual Validation request that itself came from one.
public class OcrExtractionRecordLogEntry
{
    public int Log_ID { get; set; }
    public string Log_UserID { get; set; } = string.Empty;
    public DateTime Log_Date { get; set; }
    public string Log_Activity { get; set; } = string.Empty;
    public int? Id { get; set; }
    public string? RequestNumber { get; set; }
    public string? AutoMigrationStatus { get; set; }
    public string? AutoMigrationLastFailureReason { get; set; }
}
