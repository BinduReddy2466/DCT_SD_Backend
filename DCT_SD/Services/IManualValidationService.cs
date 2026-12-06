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

    // Replaces the old "Migrate" action. Redesigned 2026-12-06 (finalized requirements: "Independent
    // and Sequential Processing" / "Mandatory Distinction"): runs ONLY the synchronous validation
    // gates (mandatory fields, no unresolved "Others" documents, not already auto-migrating) and
    // computes which (RequestNumber, split Entry Number Range value) combinations are still missing
    // across the whole Entry Number group - it no longer creates any MigrationRecords/Titles/
    // Documents rows or flips any sibling's Status itself. Returns null if nothing is missing at
    // all (every combination already exists). Otherwise returns a snapshot the caller hands, as-is,
    // to ProcessReadyForMigrationBatchAsync below - deferred to a background work item so the HTTP
    // response still returns immediately, exactly as before.
    Task<ReadyForMigrationBatch?> MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default);

    // New 2026-12-06 - the background orchestrator for the batch MarkReadyForMigrationAsync above
    // just computed. Processes each still-outstanding split Entry Number Range value in `batch`
    // SEQUENTIALLY (never in parallel) via IMigrationService.PrepareAndSubmitSplitValueAsync - a
    // value only becomes visible on Migration Monitoring (and only then proceeds into the existing
    // Migration API flow) once its own preparation has fully succeeded; a failure is captured as a
    // RecordHistory entry against every affected sibling and processing continues with the next
    // value, never rolling back a sibling value. Only once every (RequestNumber, RangeValue)
    // combination for a given sibling exists does that sibling's Status flip to ReadyForMigration
    // (logged exactly like the old synchronous flip did) - a sibling with a still-outstanding value
    // keeps its current Status and stays on the Manual Validation list; a later "Mark Ready for
    // Migration" click naturally reprocesses only what's still missing.
    Task ProcessReadyForMigrationBatchAsync(ReadyForMigrationBatch batch, CancellationToken cancellationToken = default);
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
    // parent, same as Manual Validation's own sibling-group pattern.
    // Reuses the exact same document-parsing/combination-math helpers as that path.
    // ConflictException on a genuine duplicate-creation race. Returns the touched/created
    // MigrationRecord parent ids (empty if every combination already existed).
    Task<IReadOnlyList<int>> CreateMigrationRecordsForOcrExtractionGroupAsync(IReadOnlyList<OcrExtractionRecord> group, CancellationToken cancellationToken = default);
}

// Everything needed to describe one Title Sequence's own contribution to a migration submission,
// independent of whether it came from a ManualValidationRequest sibling or an OcrExtractionRecord -
// shared by MarkReadyForMigrationAsync and CreateMigrationRecordsForOcrExtractionGroupAsync.
public sealed record TitleSubmission(
    string RequestNumber,
    int? OcrExtractionRecordId,
    string RdCode,
    string RdName,
    string? EntryNumberRangeCsv,
    string? EntryNumbersCsv,
    string? Title,
    Models.Enums.TitleType? TitleType,
    string? Plan,
    string? Block,
    string? Lot,
    string? TitleSequence,
    string? DocumentsJson);

// One still-outstanding split Entry Number Range value and every Title Submission landing on it
// within one "Ready for Migration" click.
public sealed record ReadyForMigrationRangeValueBatch(string RangeValue, IReadOnlyList<TitleSubmission> Titles);

// Snapshot MarkReadyForMigrationAsync returns once its synchronous validation gates pass - carries
// everything ProcessReadyForMigrationBatchAsync needs to run entirely in the background. SiblingIds
// is every sibling in the clicked record's own Entry Number group (not just ones with something
// outstanding), since the orchestrator re-evaluates each one's own remaining combinations once
// every batch has been attempted - one click's own batches can satisfy more than one sibling.
public sealed record ReadyForMigrationBatch(
    Guid MigrationBatchId,
    int? ProcessedByUserId,
    string? ProcessedByUsername,
    IReadOnlyList<ReadyForMigrationRangeValueBatch> Batches,
    IReadOnlyList<int> SiblingIds);
