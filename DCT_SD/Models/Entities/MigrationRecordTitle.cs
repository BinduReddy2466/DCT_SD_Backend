using DCT_SD.Models.Enums;

namespace DCT_SD.Models.Entities;

// Added 2026-12-05 (Entry-Number-level MigrationRecords redesign): one row per Title Sequence
// under one MigrationRecord - everything that genuinely varies per Title (confirmed via
// exhaustive grep: RequestNumber, OcrExtractionRecordId, Title/TitleType/Plan/Block/Lot,
// TitleSequence, TitleTargetSystemValidation, and MigrationStatus, which is never written again
// after creation) now lives here instead of being duplicated across N separate MigrationRecords
// rows that used to share one physical Entry Number submission.
public class MigrationRecordTitle
{
    public int Id { get; set; }
    public int MigrationRecordId { get; set; }

    // Attribution only, added 2026-12-06 (MigrationRecordInstances removal): which distinct
    // EntryNumbersCsv subgroup within the parent submission this Title belongs to. Titles sharing
    // the same (MigrationRecordId, EntryNumbersCsv) pair share the SAME MigrationDocuments rows
    // (matched the same way, via this column plus MigrationDocument's own EntryNumbersCsv).
    public string? EntryNumbersCsv { get; set; }

    public string RequestNumber { get; set; } = string.Empty;

    // Denormalized from the owning MigrationRecord's own RangeEntryNumber at creation time -
    // needed so UK_MigrationRecordTitles_01 (RequestNumber, RangeEntryNumber, TitleSequence) can
    // be a real, single-table DB constraint, directly mirroring the old UK_MigrationRecords_01
    // that used to enforce this same uniqueness before TitleSequence moved off MigrationRecords.
    public string RangeEntryNumber { get; set; } = string.Empty;

    public int? OcrExtractionRecordId { get; set; }

    public string? Title { get; set; }
    public TitleType? TitleType { get; set; }
    public string? Plan { get; set; }
    public string? Block { get; set; }
    public string? Lot { get; set; }
    public string? TitleSequence { get; set; }

    // Associated Title-level Target System Validation ("Already Associated"/"Associated") -
    // mapped from the SD Auto Conversion API's own titleStatus for this Title Sequence. See
    // MigrationService.MapTitleTargetSystemValidation.
    public string? TitleTargetSystemValidation { get; set; }

    // Immutable creation-time stamp (ReadyForMigration at creation) - confirmed via grep that
    // nothing ever writes this again afterward; kept only for legacy-row display/fallback
    // purposes, same role this column already played before this redesign.
    public MigrationStatus? MigrationStatus { get; set; }

    public MigrationRecord MigrationRecord { get; set; } = null!;
    public OcrExtractionRecord? OcrExtractionRecord { get; set; }
}
