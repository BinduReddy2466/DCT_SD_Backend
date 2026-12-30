using DCT_SD.Models;
using DCT_SD.Models.Dtos.Migrations;

namespace DCT_SD.Services;

public interface IMigrationService
{
    Task<PagedResult<MigrationListItemDto>> SearchAsync(MigrationSearchRequestDto request, CancellationToken cancellationToken = default);
    Task<MigrationDetailDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task InitiateMigrationAsync(int id, CancellationToken cancellationToken = default);

    // Processes a batch of newly-created MigrationRecord ids (one per entry number) sequentially,
    // one InitiateMigrationAsync call at a time, awaiting each before starting the next. Called
    // from a background work item right after Manual Validation's "Ready for Migration" confirm
    // creates these rows - see MigrationService's own XML comment for the full rationale.
    Task ProcessEntryNumbersSequentiallyAsync(IReadOnlyList<int> migrationRecordIds, CancellationToken cancellationToken = default);

    // Per-split-Entry-Number-value preparation (added 2026-12-06, finalized requirements:
    // "Independent and Sequential Processing"/"Preparation Failure Handling"). `builtRecord` is a
    // fully-populated but NOT YET persisted MigrationRecord graph (Titles/Documents navigation
    // collections already set, DocumentJson already seeded verbatim) for exactly one split Entry
    // Number Range value - built by ManualValidationService.BuildMigrationRecordForRangeValue,
    // shared by both the Manual Validation and Auto Migration origins. Validates every document's
    // SourceImagePath, stages (copies) each into the PHILARIS-RD RdCode/RangeValue folder, and
    // syncs the staged DocumentJson - only once ALL of that succeeds does this add `builtRecord` to
    // the DbContext, save it (making it visible on Migration Monitoring), and immediately call
    // InitiateMigrationAsync to continue into the existing API-call flow. On any preparation
    // failure, nothing is added to the database, every file this call itself copied is deleted, and
    // the destination directory is removed only if this call created it and it's now empty - the
    // caller is expected to continue with the next split value regardless of the outcome here.
    Task<SplitValuePreparationResult> PrepareAndSubmitSplitValueAsync(Models.Entities.MigrationRecord builtRecord, CancellationToken cancellationToken = default);

    // STEP 11G.1 (2026-12-23, Durable Ready for Migration claim) - the persist-only half of what
    // PrepareAndSubmitSplitValueAsync does (Add + SaveChangesAsync, same failure handling/
    // DetachGraph-on-conflict behavior - PrepareAndSubmitSplitValueAsync itself now just calls this
    // and then InitiateMigrationAsync, unchanged for every existing caller). Exposed independently
    // so ManualValidationService.MarkReadyForMigrationAsync can persist the durable claim
    // SYNCHRONOUSLY, inside its own SQL Server lock, before the lock releases - the
    // staging/external-API phase (InitiateMigrationAsync) is deferred to the background exactly as
    // before, now driven by ProcessEntryNumbersSequentiallyAsync against the ids this call already
    // persisted, instead of rebuilding and re-persisting them from scratch in the background.
    Task<SplitValuePreparationResult> PersistSplitValueRecordAsync(Models.Entities.MigrationRecord builtRecord, CancellationToken cancellationToken = default);
    Task<string?> GetDocumentImagePathAsync(int migrationId, int documentId, CancellationToken cancellationToken = default);

    // The PHILARIS-RD comparison image for a Duplicate SD document - EncryptedBase64 is the raw
    // (still-encrypted) value stored in MigrationDocuments.DestinationPath for that one API
    // response, not a file path. Null (both values) when the document isn't found, isn't
    // Status = DuplicateSd, or has no DestinationPath recorded yet.
    Task<(string? EncryptedBase64, string? FileName)> GetDuplicateTargetImageDataAsync(int migrationId, int documentId, CancellationToken cancellationToken = default);
    Task<MigrationDetailDto> InsertAsNewDocumentAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default);
    Task<MigrationDetailDto> ConfirmDuplicateAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default);
    Task<MigrationDetailDto> SaveCorrectionsAsync(int id, SaveMigrationCorrectionsRequestDto request, CancellationToken cancellationToken = default);
    Task MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default);

    // Re-triggers migration for an existing Migration Monitoring row (distinct from
    // MarkReadyForMigrationAsync above) - see MigrationService's own XML comment.
    Task TriggerReadyForMigrationAsync(int id, CancellationToken cancellationToken = default);
    Task<MigrationDetailDto> ReprocessAsync(int id, string remarks, CancellationToken cancellationToken = default);
}

// Outcome of one split Entry Number Range value's preparation attempt - see
// PrepareAndSubmitSplitValueAsync above. MigrationRecordId is set only when Success is true.
public sealed record SplitValuePreparationResult(bool Success, int? MigrationRecordId, string? FailureReason);
