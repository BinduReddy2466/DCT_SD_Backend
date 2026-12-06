using DCT_SD.Models.Enums;

namespace DCT_SD.Models.Entities;

public class OcrExtractionRecord
{
    public int Id { get; set; }
    public string RequestNumber { get; set; } = string.Empty;

    public int? FetchRunId { get; set; }
    public string? RdCode { get; set; }
    public string? RdName { get; set; }
    public string FolderPath { get; set; } = string.Empty;
    public string? EntryNumbersCsv { get; set; }
    // Maps to the EntryNumberRange column already present in the deployed schema (added via
    // DBChanges/dct_sd_main.sql, not an EF migration - same column/purpose as
    // ManualValidationRequest.EntryNumberRange).
    public string? EntryNumberRange { get; set; }
    public string? TitleNumber { get; set; }
    public TitleType? TitleType { get; set; }
    // Added 2026-11-12: this table never had these, unlike ManualValidationRequests' own
    // Plan/Block/Lot columns - confirmed with the client that the external OCR/fetch pipeline
    // does capture this data for fully-extracted records too, it just had nowhere to be stored.
    public string? Plan { get; set; }
    public string? Block { get; set; }
    public string? Lot { get; set; }
    public string? TitleSequence { get; set; }
    public int DocumentCount { get; set; }
    public OcrExtractionStatus ExtractionStatus { get; set; }
    public DateTime ExtractionDateTime { get; set; }
    public string? DocumentsJson { get; set; }

    // Added 2026-12-01 (automated migration of successfully extracted OCR records, see
    // OcrAutoMigrationHostedService) - the claim/attempt/retry tracking for the direct
    // OcrExtractionRecords -> MigrationRecords pipeline, reusing MigrationProcessingStatus (the
    // same enum MigrationRecord.ProcessingStatus already uses) rather than a new one. Null =
    // never attempted (eligible once ExtractionStatus = FullyExtracted and no
    // ManualValidationRequest references this row - see OcrAutoMigrationHostedService's claim
    // query). Deliberately separate from ExtractionStatus, which is a different, unrelated
    // concept (OCR extraction completeness, not migration progress) and must never be
    // repurposed or overwritten by this feature.
    public MigrationProcessingStatus? AutoMigrationStatus { get; set; }
    public int AutoMigrationAttemptCount { get; set; }
    public DateTime? AutoMigrationStartedAt { get; set; }
    public DateTime? AutoMigrationCompletedAt { get; set; }
    public DateTime? AutoMigrationLastAttemptAt { get; set; }
    public string? AutoMigrationLastFailureReason { get; set; }

    public FetchRun? FetchRun { get; set; }
    public ICollection<ManualValidationRequest> ManualValidationRequests { get; set; } = new List<ManualValidationRequest>();
    // Redesigned 2026-12-05: OcrExtractionRecordId now lives on MigrationRecordTitle (one row per
    // Title Sequence), not on MigrationRecord directly - see MigrationRecordTitle.cs.
    public ICollection<MigrationRecordTitle> MigrationRecordTitles { get; set; } = new List<MigrationRecordTitle>();
}
