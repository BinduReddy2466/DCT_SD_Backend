using DCT_SD.Models;
using DCT_SD.Models.Dtos.ManualValidation;
using DCT_SD.Models.Entities;

namespace DCT_SD.Services;

public interface IManualValidationService
{
    // excludeReadyForMigration: defaults to false so every existing caller (Reports included)
    // keeps seeing the full Manual Validation history exactly as before. The Manual Validation
    // list page itself passes true, since a record marked Ready for Migration is now queued for
    // migration rather than pending manual validation - MarkReadyForMigrationAsync below.
    Task<PagedResult<ManualValidationListItemDto>> SearchAsync(ManualValidationSearchRequestDto request, bool excludeReadyForMigration = false, CancellationToken cancellationToken = default);

    /// Same filters/grouping as SearchAsync, but returns every matching (grouped) row in one call
    /// instead of one SearchAsync-sized page at a time - for Reports' full-table Excel export,
    /// which previously paged through SearchAsync (capped at 100 rows/call) and, because
    /// SearchAsync redoes the full filter+group pass on every call regardless of page size,
    /// re-loaded and re-grouped the entire matching set once per 100-row page (O(n^2) for n
    /// matching rows). This method does that same load+group pass exactly once.
    Task<List<ManualValidationListItemDto>> SearchAllAsync(ManualValidationSearchRequestDto request, bool excludeReadyForMigration = false, CancellationToken cancellationToken = default);
    Task<PagedResult<ManualValidationRemarkDto>> GetRemarksHistoryAsync(int id, int pageNumber, int pageSize, CancellationToken cancellationToken = default);
    Task<ManualValidationDetailDto> OpenForEditAsync(int id, CancellationToken cancellationToken = default);
    Task<ManualValidationDetailDto> SaveAsync(int id, SaveManualValidationRequestDto request, CancellationToken cancellationToken = default);
    Task CloseAsync(int id, string remarks, CancellationToken cancellationToken = default);
    Task ReleaseLocksForUserAsync(int userId, CancellationToken cancellationToken = default);

    // Replaces the old "Migrate" action: marks every sibling in the Entry Number group Status as
    // ReadyForMigration, records it in Action History, and ensures one MigrationRecords row exists
    // per (sibling x split Entry Number Range value) combination (MigrationType=ManualValidation)
    // so each becomes visible on Migration Monitoring. Idempotent - safe to call again, only the
    // combinations that don't exist yet are created. Never sets MigratedAt itself here - that's
    // stamped later, per sibling, by MigrationService once every one of that sibling's combinations
    // has genuinely finished migrating (see MarkManualValidationRequestMigratedIfCompleteAsync).
    // Returns every not-yet-attempted combination id across the whole group (empty if every
    // combination already exists and has been attempted) - changed 2026-12-01 from "the single next
    // one" so one click can queue every remaining combination in the group at once instead of
    // requiring one click per combination.
    Task<IReadOnlyList<int>> MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default);
    Task<TitleSequenceDto> RetrieveTitleSequenceAsync(RetrieveTitleSequenceRequestDto request, CancellationToken cancellationToken = default);

    // Persists a Title Sequence value the user picked from the "Repeating Title Number" modal
    // (the single-match path inside RetrieveTitleSequenceAsync persists through the same
    // mechanism internally) - recordId identifies the specific Title Record row, never guessed
    // by position.
    Task SelectTitleSequenceAsync(int recordId, string sequence, CancellationToken cancellationToken = default);

    /// Looks up the imagePath stored in DocumentsJson for the document at the given 1-based
    /// position (the same ordering/position used by ManualValidationDocumentDto.Id from
    /// OpenForEditAsync's Documents list). Returns null if the record, or a document at that
    /// position, doesn't exist.
    Task<string?> GetDocumentImagePathAsync(int id, int documentId, CancellationToken cancellationToken = default);

    /// Immediate auto-save (client requirement, 2026-11-30): flips the Duplicate flag on the
    /// document at the given 1-based combined-list position and every identical copy of it within
    /// its own processing instance, persists right away, and returns the freshly recomputed
    /// Documents list. Never deferred to SaveAsync's own Save button.
    Task<ManualValidationDocumentDto[]> SetDocumentDuplicateFlagAsync(int id, int documentId, bool isDuplicate, CancellationToken cancellationToken = default);

    // Added 2026-12-01 (automated migration of successfully extracted OCR records) - the direct
    // OcrExtractionRecord equivalent of MarkReadyForMigrationAsync above, called only by
    // OcrAutoMigrationHostedService, never from a controller/human action. Redesigned 2026-12-05:
    // takes a GROUP of already-individually-validated OcrExtractionRecords sharing one (RdCode,
    // EntryNumberRange), batched together by the hosted service within one poll tick - every
    // Title landing on the same Entry Number in that tick collapses into one shared MigrationRecord
    // parent + MigrationRecordInstance(s), same as Manual Validation's own sibling-group pattern.
    // Reuses the exact same document-parsing/combination-math helpers as that path.
    // ConflictException on a genuine duplicate-creation race. Returns the touched/created
    // MigrationRecord parent ids (empty if every combination already existed).
    Task<IReadOnlyList<int>> CreateMigrationRecordsForOcrExtractionGroupAsync(IReadOnlyList<OcrExtractionRecord> group, CancellationToken cancellationToken = default);
}
