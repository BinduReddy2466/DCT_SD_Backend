using DCT_SD.Configuration;
using DCT_SD.Helpers.Exceptions;
using DCT_SD.Models.Entities;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace DCT_SD.Services;

// Continuously migrates OcrExtractionRecords (ExtractionStatus = FullyExtracted) that never went
// through Manual Validation - see the approved plan ("Automated Migration of Successfully
// Extracted OCR Records"). Deliberately thin: this class only finds, claims, and batches eligible
// records; the actual combination-creation logic is IManualValidationService
// .CreateMigrationRecordsForOcrExtractionGroupAsync (shared with Manual Validation's own
// MarkReadyForMigrationAsync), and the actual external API call is the existing, unchanged
// IMigrationService.ProcessEntryNumbersSequentiallyAsync - this file duplicates neither.
//
// No distributed lock is needed for multi-instance deployments beyond the atomic claim below
// (an UPDATE...WHERE statement is atomic under SQL Server's default read-committed isolation),
// same mechanism already trusted by MigrationService.InitiateMigrationAsync/ReprocessAsync.
//
// Redesigned 2026-12-05 (Entry-Number-level MigrationRecords): before, each OcrExtractionRecord
// was claimed and migrated completely independently, each minting its own MigrationBatchId - two
// Titles landing on the same Entry Number never collapsed into one submission even if they were
// both eligible in the very same poll tick. Now, once a record is claimed, this service looks for
// other STILL-ELIGIBLE records from this same tick's own candidate set sharing (RdCode,
// EntryNumberRange), claims those too, and migrates the whole batch together - mirroring
// ManualValidationService.MarkReadyForMigrationAsync's own sibling-group pattern. A record whose
// own OCR extraction only finishes on a LATER, separate tick still correctly starts its own new
// submission - consistent with the existing, already-confirmed "a later independent submission
// must show as its own separate record" policy.
public class OcrAutoMigrationHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OcrAutoMigrationHostedService> _logger;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _stuckClaimTimeout;

    public OcrAutoMigrationHostedService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<OcrAutoMigrationHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _pollInterval = TimeSpan.FromSeconds(configuration.GetValue("OcrAutoMigration:PollIntervalSeconds", 30));
        _stuckClaimTimeout = TimeSpan.FromMinutes(configuration.GetValue("OcrAutoMigration:StuckClaimTimeoutMinutes", 30));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        do
        {
            try
            {
                await RunOneTickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "OcrAutoMigrationHostedService: unhandled error during a poll tick.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunOneTickAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await ReconcileStuckClaimsAsync(context, cancellationToken);

        // Re-queried fresh every tick (not cached across ticks) - this is what makes "newly
        // available eligible records are automatically picked up" and "no eligible record is
        // missed" true, without needing any separate change-notification mechanism.
        var eligibleIds = await context.OcrExtractionRecords.AsNoTracking()
            .Where(o => o.ExtractionStatus == OcrExtractionStatus.FullyExtracted
                && (o.AutoMigrationStatus == null || o.AutoMigrationStatus == MigrationProcessingStatus.RetryPending)
                && !o.ManualValidationRequests.Any())
            .OrderBy(o => o.Id)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken);

        // One group at a time (same "never in parallel, one failure never stops the rest" rule
        // MigrationService.ProcessEntryNumbersSequentiallyAsync already follows) - processedIds
        // tracks ids already claimed/handled as part of an earlier id's own group within this same
        // tick, so the outer loop never re-claims/re-processes them a second time.
        var processedIds = new HashSet<int>();
        foreach (var id in eligibleIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processedIds.Contains(id))
            {
                continue;
            }

            await ProcessGroupStartingFromAsync(scope.ServiceProvider, context, id, eligibleIds, processedIds, cancellationToken);
        }
    }

    // Any record this (or another) instance claimed but never resolved - an app restart/crash
    // mid-processing - is reset to RetryPending once its claim is older than the configured
    // timeout, so it's picked up again on a later tick instead of being stuck forever.
    private async Task ReconcileStuckClaimsAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow - _stuckClaimTimeout;
        var reconciled = await context.OcrExtractionRecords
            .Where(o => o.AutoMigrationStatus == MigrationProcessingStatus.Processing && o.AutoMigrationStartedAt < cutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.RetryPending), cancellationToken);

        if (reconciled > 0)
        {
            _logger.LogWarning("OcrAutoMigrationHostedService: reconciled {Count} stuck claim(s) older than {Timeout}.", reconciled, _stuckClaimTimeout);
        }
    }

    // Same atomic ExecuteUpdateAsync claim shape as MigrationService.InitiateMigrationAsync/
    // ReprocessAsync - re-checks eligibility (including "no ManualValidationRequest exists") at
    // claim time, not just at the query above, closing the race where one appeared between the
    // query and this claim.
    private static async Task<bool> TryClaimAsync(ApplicationDbContext context, int id, DateTime claimedAt, CancellationToken cancellationToken)
    {
        var claimed = await context.OcrExtractionRecords
            .Where(o => o.Id == id
                && (o.AutoMigrationStatus == null || o.AutoMigrationStatus == MigrationProcessingStatus.RetryPending)
                && !o.ManualValidationRequests.Any())
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.Processing)
                .SetProperty(o => o.AutoMigrationStartedAt, claimedAt)
                .SetProperty(o => o.AutoMigrationLastAttemptAt, claimedAt)
                .SetProperty(o => o.AutoMigrationAttemptCount, o => o.AutoMigrationAttemptCount + 1)
                .SetProperty(o => o.AutoMigrationLastFailureReason, (string?)null),
                cancellationToken);

        return claimed > 0;
    }

    private async Task ProcessGroupStartingFromAsync(
        IServiceProvider services,
        ApplicationDbContext context,
        int id,
        IReadOnlyList<int> eligibleIds,
        HashSet<int> processedIds,
        CancellationToken cancellationToken)
    {
        var claimedAt = DateTime.UtcNow;

        if (!await TryClaimAsync(context, id, claimedAt, cancellationToken))
        {
            // Raced with another instance/tick, or a ManualValidationRequest appeared for it in
            // the meantime - leave it alone, it's no longer this service's to process.
            processedIds.Add(id);
            return;
        }

        var claimedIds = new List<int> { id };
        var seed = await context.OcrExtractionRecords.AsNoTracking().FirstAsync(o => o.Id == id, cancellationToken);

        // Other records from THIS SAME tick's own still-eligible candidate set, sharing one
        // (RdCode, EntryNumberRange) - claimed individually, via the exact same atomic mechanism,
        // so a sibling that another instance/tick grabs first is simply left out of this batch
        // rather than causing a failure.
        var candidateSiblingIds = await context.OcrExtractionRecords.AsNoTracking()
            .Where(o => eligibleIds.Contains(o.Id) && o.Id != id && o.RdCode == seed.RdCode && o.EntryNumberRange == seed.EntryNumberRange)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken);

        foreach (var siblingId in candidateSiblingIds)
        {
            if (await TryClaimAsync(context, siblingId, claimedAt, cancellationToken))
            {
                claimedIds.Add(siblingId);
            }
        }

        foreach (var claimedId in claimedIds)
        {
            processedIds.Add(claimedId);
        }

        var manualValidationService = services.GetRequiredService<IManualValidationService>();
        var migrationService = services.GetRequiredService<IMigrationService>();
        var ocrRecords = await context.OcrExtractionRecords.Where(o => claimedIds.Contains(o.Id)).ToListAsync(cancellationToken);

        // Isolate permanently-invalid members (missing mandatory fields) from the rest of the
        // batch - same per-record isolation the previous one-at-a-time version already had; one
        // bad record must never block its valid siblings from migrating together.
        var validGroup = new List<OcrExtractionRecord>();
        foreach (var ocrRecord in ocrRecords)
        {
            if (IsMissingMandatoryFields(ocrRecord))
            {
                // Permanent - genuinely invalid/incomplete source data. Retrying this every tick
                // would just spin forever on the same unfixable problem. Deliberately NOT
                // RetryPending, so ManualValidationService's own blocker check
                // (MarkReadyForMigrationAsync) still lets a human pick this up later if it ever
                // does get a ManualValidationRequest.
                _logger.LogError("OcrAutoMigrationHostedService: permanent failure for OcrExtractionRecord {Id} - missing mandatory fields.", ocrRecord.Id);
                await context.OcrExtractionRecords
                    .Where(o => o.Id == ocrRecord.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.Failed)
                        .SetProperty(o => o.AutoMigrationLastFailureReason, "This OCR Extraction Record is missing mandatory fields required for migration."),
                        cancellationToken);
            }
            else
            {
                validGroup.Add(ocrRecord);
            }
        }

        if (validGroup.Count == 0)
        {
            return;
        }

        try
        {
            await manualValidationService.CreateMigrationRecordsForOcrExtractionGroupAsync(validGroup, cancellationToken);

            foreach (var ocrRecord in validGroup)
            {
                await FinalizeOneAsync(context, migrationService, ocrRecord.Id, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // Shared/transient failure affecting the whole batched creation call (e.g. a
            // ConflictException from a genuine race, a DB blip) - retryable on a later tick, same
            // outcome every member of the batch would have gotten individually before this change.
            _logger.LogError(ex, "OcrAutoMigrationHostedService: transient failure creating migration records for a batch of {Count} OCR Extraction Record(s), will retry.", validGroup.Count);
            foreach (var ocrRecord in validGroup)
            {
                await context.OcrExtractionRecords
                    .Where(o => o.Id == ocrRecord.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.RetryPending)
                        .SetProperty(o => o.AutoMigrationLastFailureReason, Truncate(ex.Message, 500)),
                        cancellationToken);
            }
        }
    }

    private static bool IsMissingMandatoryFields(OcrExtractionRecord ocrRecord) =>
        string.IsNullOrWhiteSpace(ocrRecord.RdCode)
        || string.IsNullOrWhiteSpace(ocrRecord.RdName)
        || string.IsNullOrWhiteSpace(ocrRecord.EntryNumberRange)
        || string.IsNullOrWhiteSpace(ocrRecord.TitleNumber)
        || ocrRecord.TitleType is null
        || string.IsNullOrWhiteSpace(ocrRecord.TitleSequence);

    // Finalizes ONE OcrExtractionRecord's own AutoMigrationStatus after its batch's migration
    // records have been created - unchanged semantics from before this redesign, just rerouted
    // through MigrationRecordTitles (which now carries OcrExtractionRecordId) and each title's own
    // MigrationRecordInstance (which now carries ProcessingStatus), since neither lives directly
    // on MigrationRecords anymore. One OcrExtractionRecord can still correspond to more than one
    // MigrationRecordTitle row (its own EntryNumberRange can split into several range values, each
    // landing in its own parent/instance) - every one of them is checked here, same as before.
    private static async Task FinalizeOneAsync(ApplicationDbContext context, IMigrationService migrationService, int id, CancellationToken cancellationToken)
    {
        // Resubmits every MigrationRecord parent tied to this OcrExtractionRecord that's still
        // outstanding (not just ones just created) - on a retry tick it returns none at all, since
        // every combination already exists from the earlier attempt (its own "only create what's
        // missing" idempotency), so without this a record whose external API call previously
        // failed would otherwise never actually be resubmitted again, even though
        // ProcessingStatus = RetryPending says it's eligible. Full reuse of the exact same
        // sequential, per-record-isolated API-calling path every Manual-Validation-origin
        // MigrationRecord already goes through.
        var outstandingParentIds = await context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.OcrExtractionRecordId == id
                && (t.MigrationRecordInstance.ProcessingStatus == null || t.MigrationRecordInstance.ProcessingStatus == MigrationProcessingStatus.RetryPending))
            .Select(t => t.MigrationRecordInstance.MigrationRecordId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (outstandingParentIds.Count > 0)
        {
            await migrationService.ProcessEntryNumbersSequentiallyAsync(outstandingParentIds, cancellationToken);
        }

        // Only marks this OcrExtractionRecord fully Completed once none of the MigrationRecords it
        // created are still RetryPending. A per-record API failure never throws here
        // (SdAutoConversionClient is designed to never throw for an ordinary request failure) - it
        // just leaves that record's own instance at ProcessingStatus = RetryPending - so
        // unconditionally marking Completed right after the call above would silently swallow a
        // transient failure forever, since AutoMigrationStatus == Completed is excluded from every
        // future poll tick. Checking here instead makes a transient failure retried automatically
        // on a later tick, same as RetryPending already means everywhere else in this app. A
        // record stuck at the rarer, non-retryable ProcessingStatus = Failed is deliberately not
        // checked here - it's left for a human to resolve via the existing manual Reprocess button
        // on Migration Monitoring instead, independent of this flag.
        var stillRetryingCount = await context.MigrationRecordTitles.AsNoTracking()
            .CountAsync(t => t.OcrExtractionRecordId == id && t.MigrationRecordInstance.ProcessingStatus == MigrationProcessingStatus.RetryPending, cancellationToken);

        if (stillRetryingCount == 0)
        {
            await context.OcrExtractionRecords
                .Where(o => o.Id == id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.Completed)
                    .SetProperty(o => o.AutoMigrationCompletedAt, DateTime.UtcNow),
                    cancellationToken);
        }
        else
        {
            await context.OcrExtractionRecords
                .Where(o => o.Id == id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.RetryPending)
                    .SetProperty(o => o.AutoMigrationLastFailureReason, $"{stillRetryingCount} Migration Record(s) created from this record have not completed successfully yet - see Migration Monitoring for details."),
                    cancellationToken);
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
