using DCT_SD.Configuration;
using DCT_SD.Helpers.Exceptions;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace DCT_SD.Services;

// Continuously migrates OcrExtractionRecords (ExtractionStatus = FullyExtracted) that never went
// through Manual Validation - see the approved plan ("Automated Migration of Successfully
// Extracted OCR Records"). Deliberately thin: this class only finds and claims eligible records;
// the actual combination-creation logic is IManualValidationService
// .CreateMigrationRecordsForOcrExtractionAsync (shared with Manual Validation's own
// MarkReadyForMigrationAsync), and the actual external API call is the existing, unchanged
// IMigrationService.ProcessEntryNumbersSequentiallyAsync - this file duplicates neither.
//
// No distributed lock is needed for multi-instance deployments beyond the atomic claim below
// (an UPDATE...WHERE statement is atomic under SQL Server's default read-committed isolation),
// same mechanism already trusted by MigrationService.InitiateMigrationAsync/ReprocessAsync.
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

        // Sequential, one at a time (same "never in parallel, one failure never stops the rest"
        // rule MigrationService.ProcessEntryNumbersSequentiallyAsync already follows) - each
        // record gets its own fresh scope's worth of work via ProcessOneAsync below, but reuses
        // this same outer scope's DbContext for the claim/status bookkeeping.
        foreach (var id in eligibleIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProcessOneAsync(scope.ServiceProvider, context, id, cancellationToken);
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

    private async Task ProcessOneAsync(IServiceProvider services, ApplicationDbContext context, int id, CancellationToken cancellationToken)
    {
        var claimedAt = DateTime.UtcNow;
        // Same atomic ExecuteUpdateAsync claim shape as MigrationService.InitiateMigrationAsync/
        // ReprocessAsync - re-checks eligibility (including "no ManualValidationRequest exists")
        // at claim time, not just at the query above, closing the race where one appeared between
        // the query and this claim.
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

        if (claimed == 0)
        {
            // Raced with another instance/tick, or a ManualValidationRequest appeared for it in
            // the meantime - leave it alone, it's no longer this service's to process.
            return;
        }

        var manualValidationService = services.GetRequiredService<IManualValidationService>();
        var migrationService = services.GetRequiredService<IMigrationService>();
        var ocrRecord = await context.OcrExtractionRecords.FirstAsync(o => o.Id == id, cancellationToken);

        try
        {
            await manualValidationService.CreateMigrationRecordsForOcrExtractionAsync(ocrRecord, cancellationToken);

            // Resubmits every MigrationRecord tied to this OcrExtractionRecord that's still
            // outstanding (not just the ones CreateMigrationRecordsForOcrExtractionAsync just
            // created) - on a retry tick it returns none at all, since every combination already
            // exists from the earlier attempt (its own "only create what's missing" idempotency),
            // so without this a record whose external API call previously failed (e.g. the RD
            // database or image storage server being temporarily unavailable - see
            // SdAutoConversionClient/ExtractErrorDetail) would otherwise never actually be
            // resubmitted again, even though ProcessingStatus = RetryPending says it's eligible.
            // The exact same sequential, per-record-isolated API-calling path every
            // Manual-Validation-origin MigrationRecord already goes through - full reuse,
            // including its own failure handling and "never stops the rest" guarantee.
            var outstandingIds = await context.MigrationRecords.AsNoTracking()
                .Where(m => m.OcrExtractionRecordId == id
                    && (m.ProcessingStatus == null || m.ProcessingStatus == MigrationProcessingStatus.RetryPending))
                .Select(m => m.Id)
                .ToListAsync(cancellationToken);

            if (outstandingIds.Count > 0)
            {
                await migrationService.ProcessEntryNumbersSequentiallyAsync(outstandingIds, cancellationToken);
            }

            // Only marks this OcrExtractionRecord fully Completed once none of the MigrationRecords
            // it created are still RetryPending. A per-record API failure never throws here
            // (SdAutoConversionClient is designed to never throw for an ordinary request failure) -
            // it just leaves that record at ProcessingStatus = RetryPending - so unconditionally
            // marking Completed right after the call above would silently swallow a transient
            // failure forever, since AutoMigrationStatus == Completed is excluded from every future
            // poll tick (see the eligibility query above). Checking here instead makes a transient
            // failure retried automatically on a later tick (client confirmation, 2026-12-03), same
            // as RetryPending already means everywhere else in this app. A record stuck at the
            // rarer, non-retryable ProcessingStatus = Failed (see ProcessEntryNumbersSequentiallyAsync's
            // own catch block) is deliberately not checked here - it's left for a human to resolve
            // via the existing manual Reprocess button on Migration Monitoring instead (which always
            // requires Remarks), independent of this flag; re-querying it forever would otherwise
            // spin this background service on an unfixable record.
            var stillRetryingCount = await context.MigrationRecords.AsNoTracking()
                .CountAsync(m => m.OcrExtractionRecordId == id && m.ProcessingStatus == MigrationProcessingStatus.RetryPending, cancellationToken);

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
        catch (BusinessValidationException ex)
        {
            // Permanent - genuinely invalid/incomplete source data (missing mandatory fields).
            // Retrying this every tick would just spin forever on the same unfixable problem
            // (rule: "prevent infinite retries for permanent errors... invalid request data").
            // Deliberately NOT RetryPending, so ManualValidationService's own blocker check
            // (MarkReadyForMigrationAsync) still lets a human pick this up later if it ever does
            // get a ManualValidationRequest.
            _logger.LogError(ex, "OcrAutoMigrationHostedService: permanent failure for OcrExtractionRecord {Id}.", id);
            await context.OcrExtractionRecords
                .Where(o => o.Id == id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.Failed)
                    .SetProperty(o => o.AutoMigrationLastFailureReason, Truncate(ex.Message, 500)),
                    cancellationToken);
        }
        catch (Exception ex)
        {
            // Transient/unexpected (e.g. a ConflictException from a genuine race, a DB blip) -
            // retryable on a later tick.
            _logger.LogError(ex, "OcrAutoMigrationHostedService: transient failure for OcrExtractionRecord {Id}, will retry.", id);
            await context.OcrExtractionRecords
                .Where(o => o.Id == id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(o => o.AutoMigrationStatus, MigrationProcessingStatus.RetryPending)
                    .SetProperty(o => o.AutoMigrationLastFailureReason, Truncate(ex.Message, 500)),
                    cancellationToken);
        }
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];
}
