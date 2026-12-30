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
    Task CloseAsync(int id, string remarks, CancellationToken cancellationToken = default);
    Task ReleaseLocksForUserAsync(int userId, CancellationToken cancellationToken = default);

    // Replaces the old "Migrate" action. Runs the synchronous validation gates (mandatory fields,
    // no unresolved "Others" documents, not already auto-migrating, STEP 11F's confirmed-group/
    // snapshot-drift checks) and computes which (RequestNumber, split Entry Number Range value)
    // combinations are still missing across the whole Entry Number group.
    //
    // STEP 11G.1 (2026-12-23, Durable Ready for Migration claim) - UNLIKE the 2026-12-06 design this
    // replaces, this method now ALSO durably PERSISTS every still-missing combination's
    // MigrationRecord/Titles/Documents graph itself, synchronously, inside its own SQL Server lock,
    // before returning - this is the durable claim that makes a second concurrent Ready for
    // Migration click for the same combination fail at persistence time (the existing
    // UK_MigrationRecordTitles_01 unique index), not later, in a background work item that might be
    // lost entirely (process crash/restart) before it ever runs. Returns null if nothing is missing
    // at all, or if every missing combination failed to persist (same "retain the originating
    // Manual Validation request" semantics as a genuine DB-save failure always has). Otherwise
    // returns a batch of already-persisted MigrationRecord ids for ProcessReadyForMigrationBatchAsync
    // below to drive through the remaining staging/external-API phase in the background - the HTTP
    // response still returns immediately, exactly as before; only the (fast, local, no file I/O or
    // external calls) persistence itself moved earlier, not the slow part.
    //
    // `editingSnapshotToken` is required: the caller's own most recently refreshed protected
    // whole-group editing snapshot (returned by its own prior SaveManualValidationUnifiedAsync
    // call), used to prove this is the exact group the user reviewed and saved, not merely whatever
    // group a fresh DB query happens to match right now. See the implementation's own comment.
    Task<ReadyForMigrationBatch?> MarkReadyForMigrationAsync(int id, string editingSnapshotToken, CancellationToken cancellationToken = default);

    // The background orchestrator for the batch MarkReadyForMigrationAsync above just computed.
    //
    // STEP 11G.1 (2026-12-23) - persistence already happened synchronously inside
    // MarkReadyForMigrationAsync; this method now only drives the remaining staging/external-API
    // phase for each already-persisted id (via IMigrationService.ProcessEntryNumbersSequentiallyAsync,
    // SEQUENTIALLY, never in parallel - reusing the same sequential driver Auto Migration recovery
    // and Migration Monitoring's own "re-trigger" action already use, instead of a second hand-rolled
    // loop) and then the final per-sibling Status flip. Only once every (RequestNumber, RangeValue)
    // combination for a given sibling exists AND has fully succeeded does that sibling's Status flip
    // to ReadyForMigration (logged exactly like the old synchronous flip did) - a sibling with a
    // still-outstanding value keeps its current Status and stays on the Manual Validation list; a
    // later "Mark Ready for Migration" click naturally reprocesses only what's still missing. A
    // staging/API failure for one of these ids is now recorded directly on its own MigrationRecord
    // (RetryPending/Failed + LastFailureReason, same as any other migration failure, recoverable via
    // Migration Monitoring's Reprocess) rather than as a ManualValidationRequests-level RecordHistory
    // entry - persistence failures (the only ones that still produce that entry) are now handled
    // entirely inside MarkReadyForMigrationAsync, before this method ever runs.
    Task ProcessReadyForMigrationBatchAsync(ReadyForMigrationBatch batch, CancellationToken cancellationToken = default);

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

    // STEP 11D (2026-12-23, Manual Validation Controller and DTO Integration) - promotes the
    // Step 1/11B/11C/11C.1 consolidated logical Title Record / protected editing snapshot / unified
    // Save / Title Sequence retrieval-selection surface, verified in isolation across those steps,
    // onto the formal service contract so ManualValidationController can reach it. Renamed from
    // each method's own "...PreviewAsync" working name to its production name as part of this
    // promotion - no behavior changed by the rename itself. The older single/multi-cluster Save
    // wrappers from Steps 2-4 (SaveLogicalTitleRecordPreviewAsync/
    // SaveLogicalTitleRecordsWithHistoryPreviewAsync) were never promoted here - the unified Save
    // (SaveManualValidationUnifiedAsync) superseded both for controller purposes - and were removed
    // entirely in Step 11G once a repository-wide reference search confirmed neither had any
    // remaining caller; their shared field-level core (ApplyLogicalTitleRecordChanges) lives on,
    // still used directly by SaveManualValidationUnifiedAsync.

    /// Read-only consolidated ("Repeated Title Number") view of an Entry Number group's Title
    /// Records - also returned embedded in OpenForEditAsync's own Detail.LogicalTitleRecords for
    /// the live Details page; exposed here independently for a caller that only needs this one
    /// piece (e.g. a future partial refresh) without a full Details reload.
    Task<IReadOnlyList<ManualValidationLogicalTitleRecordDto>> GetLogicalTitleRecordsAsync(int id, CancellationToken cancellationToken = default);

    /// Mints a fresh Step 11B protected whole-group editing snapshot for the given anchor record -
    /// the same token OpenForEditAsync's own Detail.EditingSnapshotToken already carries, exposed
    /// independently for a caller that needs to re-arm an edit session without a full Details
    /// reload (e.g. after a rejected Save whose own error response still requires a fresh token to
    /// retry).
    Task<WholeGroupEditingSnapshotResult> CreateWholeGroupEditingSnapshotAsync(int anchorRecordId, CancellationToken cancellationToken = default);

    /// Combines General Information, one or more logical Title Record edits, and Supporting
    /// Document Type/rename corrections into a single atomic Save with one combined Action History
    /// entry - see ManualValidationService's own leading comment on this method for the full
    /// locking/transaction/audit design. Requires the protected editing snapshot token issued by
    /// OpenForEditAsync/CreateWholeGroupEditingSnapshotAsync above.
    Task<ManualValidationUnifiedSaveResult> SaveManualValidationUnifiedAsync(ManualValidationUnifiedSaveRequestDto request, CancellationToken cancellationToken = default);

    /// Retrieves the Title Sequence for one logical (consolidated) Title Record against its
    /// currently-edited RD Code/Title Number/Title Type - the logical-record counterpart of
    /// RetrieveTitleSequenceAsync above. Never persists; returns a signed, time-limited retrieval
    /// token SaveManualValidationUnifiedAsync re-validates before trusting any submitted Title
    /// Sequence value.
    Task<ManualValidationLogicalTitleSequenceDto> RetrieveTitleSequenceForLogicalTitleRecordAsync(ManualValidationLogicalTitleRecordRetrieveSequenceRequestDto request, CancellationToken cancellationToken = default);

    /// Selects one candidate from an ambiguous ("Repeating Title Number") retrieval result above -
    /// the logical-record counterpart of SelectTitleSequenceAsync above. Never persists; returns a
    /// CONFIRMED retrieval token carrying the chosen sequence.
    Task<ManualValidationLogicalTitleSequenceDto> SelectTitleSequenceForLogicalTitleRecordAsync(int anchorRecordId, IReadOnlyList<int> memberRecordIds, string editingSnapshotToken, string pendingToken, string selectedSequence, CancellationToken cancellationToken = default);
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

// Snapshot MarkReadyForMigrationAsync returns once its synchronous validation gates pass AND every
// still-missing combination's MigrationRecord/Titles/Documents graph has already been durably
// persisted (STEP 11G.1 - see MarkReadyForMigrationAsync's own comment for why persistence happens
// synchronously now, inside its own lock, rather than being deferred to the background). Carries
// everything ProcessReadyForMigrationBatchAsync needs to run entirely in the background from this
// point on: PersistedMigrationRecordIds only drives the staging/external-API phase
// (MigrationService.ProcessEntryNumbersSequentiallyAsync) - no more rebuilding or re-persisting.
// SiblingIds is every sibling in the clicked record's own Entry Number group (not just ones with
// something outstanding), since the orchestrator re-evaluates each one's own remaining combinations
// once every id has been attempted - one click's own ids can satisfy more than one sibling.
public sealed record ReadyForMigrationBatch(
    Guid MigrationBatchId,
    int? ProcessedByUserId,
    string? ProcessedByUsername,
    IReadOnlyList<int> PersistedMigrationRecordIds,
    IReadOnlyList<int> SiblingIds);
