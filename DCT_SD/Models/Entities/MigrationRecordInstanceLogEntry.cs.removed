namespace DCT_SD.Models.Entities;

// Read-only mapping over MigrationRecordInstances_Log (dct_sd_main.sql Section 23), populated
// entirely by trg_MigrationRecordInstances_I/U/D - the app never inserts into this table, only
// queries it to show Action History on the Migration Details page. Added 2026-12-05 (MigrationRecords
// redesign): ProcessingStatus/LastFailureReason moved off MigrationRecords onto this table, so
// Action History now needs to read them from here instead of MigrationRecordLogEntry.
public class MigrationRecordInstanceLogEntry
{
    public int Log_ID { get; set; }
    public string Log_UserID { get; set; } = string.Empty;
    public DateTime Log_Date { get; set; }
    public string Log_Activity { get; set; } = string.Empty;
    public int? Id { get; set; }
    public int? MigrationRecordId { get; set; }
    public string? ProcessingStatus { get; set; }
    public string? LastFailureReason { get; set; }
}
