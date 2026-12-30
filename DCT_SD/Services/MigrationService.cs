using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DCT_SD.Configuration;
using DCT_SD.Helpers;
using DCT_SD.Helpers.Exceptions;
using DCT_SD.Models;
using DCT_SD.Models.Dtos.Migrations;
using DCT_SD.Models.Dtos.SdAutoConversion;
using DCT_SD.Models.Entities;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace DCT_SD.Services;

public class MigrationService : IMigrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ApplicationDbContext _context;
    private readonly ICurrentUserService _currentUserService;
    private readonly ISdAutoConversionClient _sdAutoConversionClient;
    private readonly IConfiguration _configuration;

    private readonly ILogger<MigrationService> _logger;

    public MigrationService(ApplicationDbContext context, ICurrentUserService currentUserService, ISdAutoConversionClient sdAutoConversionClient, IConfiguration configuration, ILogger<MigrationService> logger)
    {
        _context = context;
        _currentUserService = currentUserService;
        _sdAutoConversionClient = sdAutoConversionClient;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<PagedResult<MigrationListItemDto>> SearchAsync(MigrationSearchRequestDto request, CancellationToken cancellationToken = default)
    {
        // Migration Monitoring is view-only (client requirement, 2026-11-27): it no longer pulls
        // OcrExtractionRecords in directly - every row here arrives exclusively through
        // ManualValidationService.MarkReadyForMigrationAsync. Any MigrationType.SystemMigration row
        // already in the table from before that change keeps showing as before; nothing creates a
        // new one anymore.
        //
        // Simplified 2026-12-06 (MigrationRecordInstances removal - see MigrationRecord.cs's own
        // comment): every Title sharing this Entry Number already lives directly under this ONE
        // row's own Titles - no more Instances hop to go through.
        var query = _context.MigrationRecords.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.RdCode))
        {
            query = query.Where(r => r.RdCode == request.RdCode);
        }

        if (!string.IsNullOrWhiteSpace(request.RequestNumber))
        {
            var term = request.RequestNumber.Trim().ToLower();
            query = query.Where(r => r.Titles.Any(t => t.RequestNumber.ToLower().Contains(term)));
        }

        if (!string.IsNullOrWhiteSpace(request.EntryNumbersCsv))
        {
            var term = request.EntryNumbersCsv.Trim().ToLower();
            query = query.Where(r => r.Titles.Any(t => t.EntryNumbersCsv != null && t.EntryNumbersCsv.ToLower().Contains(term)));
        }

        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var term = request.Title.Trim().ToLower();
            query = query.Where(r => r.Titles.Any(t => t.Title != null && t.Title.ToLower().Contains(term)));
        }

        // Filters by the same consolidated status values ConsolidatedMigrationStatus computes
        // for display (Index.cshtml's dropdown offers exactly these literal strings) - expressed
        // directly as a SQL-translatable Where over this record's own ProcessingStatus/SdStatus/
        // TargetSystemValidation plus its Titles (simplified 2026-12-06 - ProcessingStatus now
        // lives directly on MigrationRecords, one value per record, so no more "any Instance of
        // this record satisfies the bucket" indirection is needed).
        query = request.MigrationStatus switch
        {
            "Migrating" => query.Where(r => r.ProcessingStatus == MigrationProcessingStatus.Processing),
            // "Migrated" excludes the Failed/All-Duplicate cases below and the Existing-entry case
            // (client spec, items b/c/d, 2026-12-04: a completed record whose Target System
            // Validation is "Existing" displays as "N/A" instead, and one with SdStatus Failed
            // displays as "Failed Migration" regardless of Target System Validation) - all are
            // their own distinct filter values now, matching what the column actually displays.
            "Migrated" => query.Where(r =>
                (r.ProcessingStatus == MigrationProcessingStatus.Completed && r.SdStatus != SupportingDocumentStatus.AllDuplicate && r.SdStatus != SupportingDocumentStatus.Failed && r.TargetSystemValidation != "Existing") ||
                (r.ProcessingStatus == null && r.Titles.Any(t => t.MigrationStatus == MigrationStatus.MigratedToExisting || t.MigrationStatus == MigrationStatus.MigratedAsNew))),
            "All Duplicate" => query.Where(r =>
                r.ProcessingStatus == MigrationProcessingStatus.Completed && r.SdStatus == SupportingDocumentStatus.AllDuplicate),
            // Client spec, item (d), 2026-12-04: also matches a Completed record whose SdStatus is
            // Failed (a document-level failure at any applicable level), not just the pre-existing
            // whole-call Failed/RetryPending case - regardless of Target System Validation.
            "Failed Migration" => query.Where(r =>
                r.ProcessingStatus == MigrationProcessingStatus.Failed || r.ProcessingStatus == MigrationProcessingStatus.RetryPending
                || (r.ProcessingStatus == MigrationProcessingStatus.Completed && r.SdStatus == SupportingDocumentStatus.Failed)),
            "Ready for Migration" => query.Where(r =>
                r.ProcessingStatus == MigrationProcessingStatus.Pending ||
                (r.ProcessingStatus == null && r.Titles.Any(t => t.MigrationStatus == MigrationStatus.ReadyForMigration))),
            // Client spec, item (b), 2026-12-04: also matches a completed record whose Target
            // System Validation is "Existing" (no migration was actually required), not just the
            // pre-existing "never attempted at all" case - excluding SdStatus Failed, which now
            // takes priority and filters under "Failed Migration" instead.
            "N/A" => query.Where(r =>
                (r.ProcessingStatus == MigrationProcessingStatus.Completed && r.SdStatus != SupportingDocumentStatus.AllDuplicate && r.SdStatus != SupportingDocumentStatus.Failed && r.TargetSystemValidation == "Existing") ||
                (r.ProcessingStatus == null && r.Titles.Any(t => t.MigrationStatus == null))),
            _ => query,
        };

        if (request.DateFrom.HasValue)
        {
            query = query.Where(r => r.MigrationDate >= DateRangeFilter.StartOfDayUtc(request.DateFrom.Value));
        }

        if (request.DateTo.HasValue)
        {
            query = query.Where(r => r.MigrationDate < DateRangeFilter.EndOfDayExclusive(request.DateTo.Value));
        }

        var pageNumber = request.PageNumber < 1 ? 1 : request.PageNumber;
        // Only the 4 page sizes the UI dropdown actually offers are honored - anything else
        // (tampered query string, future UI change forgetting to update both ends) falls back to
        // the default rather than letting an arbitrary page size through.
        var pageSize = request.PageSize is 10 or 25 or 50 or 100 ? request.PageSize : 25;

        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query
            .Include(r => r.Titles)
            .OrderByDescending(r => r.MigrationDate)
            .ThenBy(r => r.Id)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<MigrationListItemDto>
        {
            Items = items.Select(MapToListItem).ToArray(),
            TotalCount = totalCount,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    private static MigrationListItemDto MapToListItem(MigrationRecord r)
    {
        var repTitle = PickRepresentativeTitle(r);
        var consolidatedStatus = ConsolidatedMigrationStatus(r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, repTitle.MigrationStatus);
        return new()
        {
            Id = r.Id,
            RequestNumber = repTitle.RequestNumber,
            MigrationDate = r.MigrationDate,
            RdCode = r.RdCode,
            RdName = r.RdName,
            EntryNumbersCsv = repTitle.EntryNumbersCsv,
            Title = repTitle.Title,
            TitleType = repTitle.TitleType?.ToString(),
            MigrationStatus = consolidatedStatus,
            SdStatus = r.SdStatus?.ToString() ?? string.Empty,
            MigratedTo = r.MigratedToRdName ?? string.Empty,
            MigrationType = r.MigrationType?.ToString(),
            ProcessedBy = r.ProcessedByUsername,
            RangeEntryNumber = NormalizeEntryNumberRange(r.RangeEntryNumber),
            EntryNumberRangeCsv = NormalizeEntryNumberRange(r.EntryNumberRangeCsv),
            ReasonForFailing = r.LastFailureReason,
            TargetSystemValidation = r.TargetSystemValidation,
            TargetSystemActivationStatus = r.TargetSystemActivationStatus,
            // Keyed off the consolidated display status (client requirement, 2026-11-27), not the
            // raw ProcessingStatus enum - "Ready for Migration" has two underlying paths
            // (ProcessingStatus = Pending, the legacy System-Migration one; or ProcessingStatus =
            // null with MigrationStatus = ReadyForMigration, every freshly-generated
            // Entry-Number-Range x Title-Sequence combination from Manual Validation) and both must
            // disable View identically - there is no "Initiate Migration" button left anywhere on
            // this page for a human to act on either one from here under ordinary circumstances
            // (this state is normally transient - InitiateMigrationAsync runs moments after
            // creation).
            CanView = consolidatedStatus is not ("Ready for Migration" or "Migrating"),
            // Also true when SdStatus is Failed (changed 2026-12-01) - see Details.cshtml's
            // canReprocess for why: a record already showing "Migrated" (partial document
            // success) can still have a document that needs retrying.
            //
            // STEP 11G.1 (2026-12-23, Durable Ready for Migration claim) - also true for a record
            // that's durably persisted (ProcessingStatus == null, AttemptCount == 0) but has never
            // actually been attempted. Before this step, the ONLY way such a row could exist was as
            // a sub-second gap between PrepareAndSubmitSplitValueAsync's own Add+SaveChangesAsync
            // and its own immediately-following InitiateMigrationAsync call, in the SAME method
            // invocation - never observable by a human. Since ManualValidationService.
            // MarkReadyForMigrationAsync now persists this durable claim synchronously but defers
            // the actual staging/submission (InitiateMigrationAsync, via
            // MigrationService.ProcessEntryNumbersSequentiallyAsync) to a background work item
            // queued on the in-process, non-durable IBackgroundTaskQueue, a process
            // crash/restart between those two steps can leave a record genuinely stuck at this
            // state indefinitely - with no automatic retry. Offering Reprocess here (mechanically
            // already supported - ReprocessAsync's own claim only excludes ProcessingStatus ==
            // Processing, and a freshly-created record's own MigrationDocuments already start at
            // MigrationDocumentStatus.Pending, which ReprocessAsync's own eligibility check already
            // accepts) is this engagement's chosen recovery path over a schema change or a
            // durable-queue redesign - accepted trade-off: the button is also visible (harmlessly,
            // the same atomic claim both actions share makes a race safe - see InitiateMigrationAsync's
            // own comment) during the ordinary sub-second window before the background phase runs.
            CanReprocess = r.ProcessingStatus is MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending
                || r.SdStatus == SupportingDocumentStatus.Failed
                || (r.ProcessingStatus == null && r.AttemptCount == 0 && repTitle.MigrationStatus == MigrationStatus.ReadyForMigration),
        };
    }

    // Picks ONE representative Title for a record - the lowest-Id Title (2026-12-06, simplified:
    // MigrationRecordInstances removed, so this is now a plain pick-by-Id over r.Titles, no more
    // Instance half to pair it with). Mirrors the old "lowest Id row in the group" representative-
    // row convention this replaces - every field read off the representative here
    // (RequestNumber/Title/TitleType/EntryNumbersCsv/etc.) is the same kind of single-value
    // stand-in the List/Details pages already showed before this redesign. Requires r.Titles to
    // already be loaded.
    private static MigrationRecordTitle PickRepresentativeTitle(MigrationRecord r) =>
        r.Titles.OrderBy(t => t.Id).First();

    // Consolidated Migration Status (spec: Migration Monitoring page) - every Entry Record (and
    // each Associated Title Record sibling, which is the same entity) displays exactly one of 5
    // values, replacing the raw ProcessingStatus/MigrationStatus enum text this used to show
    // directly (e.g. "RetryPending"/"Migrated to Existing Title/Entry Record" never actually
    // appear to the user now - only this consolidated set does). This is presentation-only: the
    // underlying MigrationStatus/MigrationProcessingStatus enums and their own StatusDisplay maps
    // are unchanged and still drive DB storage (MigrationRecordTitleConfiguration's HasConversion)
    // and the Action History table's per-row status text.
    private static string ConsolidatedMigrationStatus(MigrationRecord r)
    {
        var representative = PickRepresentativeTitle(r);
        return ConsolidatedMigrationStatus(r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, representative.MigrationStatus);
    }

    // Same bucketing as above, parameterized over just the 4 underlying fields it actually reads -
    // lets DashboardService (2026-12-04 Dashboard spec review) bucket its own per-RD Migrated/
    // Failed Migration folder counts the exact same way Migration Monitoring does, by projecting
    // only these columns instead of pulling full MigrationRecord entities, WITHOUT maintaining a
    // second, independent copy of this logic that could silently drift from this one (which is
    // exactly the gap that review found - the Dashboard's old Migrated/Failed Migration counts used
    // their own separate, now-stale definitions that predated the 2026-12-04 Migration Status spec
    // fixes above). This is the single source of truth both now share.
    internal static string ConsolidatedMigrationStatus(MigrationProcessingStatus? processingStatus, SupportingDocumentStatus? sdStatus, string? targetSystemValidation, MigrationStatus? migrationStatus)
    {
        if (processingStatus.HasValue)
        {
            return processingStatus.Value switch
            {
                MigrationProcessingStatus.Processing => "Migrating",
                // Client spec, item (d), 2026-12-04: "Failed Migration" - a failure at any
                // applicable migration level (e.g. Image Level) takes priority regardless of
                // Target System Validation (Existing or Not Existing) - a record can be
                // ProcessingStatus = Completed (at least one document still succeeded, so the
                // combination isn't retried outright) while SdStatus = Failed (at least one
                // document's migration failed outright) - that combination now displays "Failed
                // Migration" here, ahead of All Duplicate/N-A/Migrated below.
                MigrationProcessingStatus.Completed when sdStatus == SupportingDocumentStatus.Failed => "Failed Migration",
                // Client spec, item (f): "All Duplicate" - completed, but every supporting document
                // was a duplicate, none genuinely migrated - takes priority over the general
                // "Migrated" case below for that one specific, already-computed SdStatus value.
                MigrationProcessingStatus.Completed when sdStatus == SupportingDocumentStatus.AllDuplicate => "All Duplicate",
                // Client spec, item (b)/(c), 2026-12-04: "N/A" vs "Migrated" is decided by this
                // same completed call's own Target System Validation outcome - "Existing" means no
                // migration was actually required (the Entry Record already existed in the target
                // system), "Not Existing" means the migration genuinely happened.
                MigrationProcessingStatus.Completed when targetSystemValidation == "Existing" => "N/A",
                MigrationProcessingStatus.Completed => "Migrated",
                MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending => "Failed Migration",
                MigrationProcessingStatus.Pending => "Ready for Migration",
                _ => "N/A",
            };
        }

        return migrationStatus switch
        {
            MigrationStatus.ReadyForMigration => "Ready for Migration",
            MigrationStatus.MigratedToExisting or MigrationStatus.MigratedAsNew => "Migrated",
            _ => "N/A",
        };
    }

    // Title-level Migration Status (client bug report, 2026-12-07: "must reflect the individual
    // title's API-returned outcome, independently of the parent ProcessingStatus and supporting
    // document failures") - a pure function of this title's own TitleTargetSystemValidation alone,
    // never the record's ProcessingStatus/document outcome or the title's own legacy MigrationStatus
    // enum (both deliberately dropped from this computation - see git history for the prior
    // ProcessingStatus-coupled version). Mapping (client-confirmed): the already-associated value
    // (e.g. "Already Associated") -> "N/A"; the first-time-association value (e.g. "Associated")
    // -> "Migrated"; any OTHER non-blank value the API actually returned -> "Failed Migration" (an
    // explicit title-level failure signal, same existing label used elsewhere); no value at all
    // (this title has never had a confirmed status, or its previous one was correctly preserved by
    // ProcessMigrationGroupAsync's own preservation rules) -> null (rendered as "—") - never assumed
    // to be a successful association. Compared case-insensitively (client bug report, 2026-12-07:
    // the real SD Auto Conversion API returns "ASSOCIATED", not the configured literal's own
    // "Associated" casing - an ordinal match against TargetSystemValidation:TitleNewValue/
    // ExistingTitleValue silently fell through to "Failed Migration" for every genuinely successful
    // title).
    private static string? TitleLevelMigrationStatus(string? titleTargetSystemValidation, string alreadyAssociatedValue, string newAssociationValue)
    {
        if (string.IsNullOrWhiteSpace(titleTargetSystemValidation))
        {
            return null;
        }

        if (string.Equals(titleTargetSystemValidation, alreadyAssociatedValue, StringComparison.OrdinalIgnoreCase))
        {
            return "N/A";
        }

        if (string.Equals(titleTargetSystemValidation, newAssociationValue, StringComparison.OrdinalIgnoreCase))
        {
            return "Migrated";
        }

        return "Failed Migration";
    }

    // Both OcrExtractionRecords.EntryNumberRange and ManualValidationRequests.EntryNumberRange
    // (MigrationRecord.RangeEntryNumber's two possible sources) default to the literal string "0"
    // when no real range has ever been set - that default isn't a meaningful range to show, so it
    // displays the same as "no range at all".
    private static string NormalizeEntryNumberRange(string? range) =>
        string.IsNullOrWhiteSpace(range) || range == "0" ? "N/A" : range;

    // "Target RD Not Identified" (Manual Corrections spec section 3): true whenever RdCode doesn't
    // resolve to any active RegistryOffice CodeLookup - this is the only realistic way RdCode can
    // be "wrong" since the column itself is required/non-null. Computed on read, not stored -
    // becomes false automatically the moment ApplyRdCodeCorrectionAsync sets a resolvable code.
    private async Task<bool> IsTargetRdNotIdentifiedAsync(string rdCode, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(rdCode) || !await _context.CodeLookups.AsNoTracking()
            .AnyAsync(c => c.LookupType == CodeLookupTypes.RegistryOffice && c.IsActive && c.Code == rdCode, cancellationToken);

    public async Task<MigrationDetailDto> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords.AsNoTracking()
            .Include(r => r.Documents).ThenInclude(d => d.CodeLookup)
            .Include(r => r.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // Associated Title Records: every Title sharing this Entry Number already lives directly
        // under THIS ONE row's own Titles. Only a Title that's actually been attempted belongs here
        // (client bug report, 2026-12-01: a combination not yet sent was shown next to one that had
        // already migrated) - excluded via the same ConsolidatedMigrationStatus bucketing. Sorted
        // by Title Sequence (numerically where it parses as a number, non-numeric/blank values
        // last) rather than insertion order - TitleSequence is a free-text NVARCHAR column, so this
        // can't be translated to SQL and is applied after materializing the (already small) set.
        var titleRecords = record.Titles
            .Where(t => ConsolidatedMigrationStatus(record.ProcessingStatus, record.SdStatus, record.TargetSystemValidation, t.MigrationStatus) != "Ready for Migration")
            .OrderBy(t => decimal.TryParse(t.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var seq) ? seq : decimal.MaxValue)
            .ThenBy(t => t.TitleSequence)
            .ToList();

        // Action History: merges the trigger-based audit trails for MigrationRecords (parent-level)
        // and MigrationRecordTitles (per Title) - each has its own _Log table/triggers (see
        // DBChanges/dct_sd_main.sql). Simplified 2026-12-06 (MigrationRecordInstances removal): the
        // old 3-way merge collapses to 2-way - MigrationRecordLogEntry already carries
        // ProcessingStatus/LastFailureReason natively (these are the same legacy columns this table
        // tracked before the 2026-12-05 redesign, now live again). There is only ONE real
        // MigrationRecords row now, so this no longer needs the old "batchMemberIds" cross-sibling-
        // row aggregation - this row's own Id, and its own Titles' Ids, are already everything.
        var recordHistoryLog = await _context.MigrationRecordLogEntries.AsNoTracking()
            .Where(h => h.Id == record.Id)
            .ToListAsync(cancellationToken);
        var titleHistoryLog = await _context.MigrationRecordTitleLogEntries.AsNoTracking()
            .Where(h => h.MigrationRecordId == record.Id)
            .ToListAsync(cancellationToken);

        // Automated-migration trail (OcrAutoMigrationHostedService) - shown regardless of this
        // record's own MigrationType, since a Manual-Validation-origin Title can still trace back to
        // an OcrExtractionRecord (every FetchRun/OCR-extracted Title does) just as much as an
        // AutomatedOcr-origin one does; naturally empty when no Title under this record carries one.
        var ocrExtractionRecordIds = record.Titles
            .Where(t => t.OcrExtractionRecordId.HasValue)
            .Select(t => t.OcrExtractionRecordId!.Value)
            .Distinct()
            .ToList();
        var ocrExtractionHistoryLog = ocrExtractionRecordIds.Count == 0
            ? new List<OcrExtractionRecordLogEntry>()
            : await _context.OcrExtractionRecordLogEntries.AsNoTracking()
                .Where(h => h.Id.HasValue && ocrExtractionRecordIds.Contains(h.Id.Value))
                .ToListAsync(cancellationToken);

        var isTargetRdNotIdentified = await IsTargetRdNotIdentifiedAsync(record.RdCode, cancellationToken);
        var representativeTitle = PickRepresentativeTitle(record);
        // Keyed directly on RD Code resolution now (not ProcessingStatus - there is no more batch
        // queue distinguishing "resolved, auto-queued" from "unresolved, null"; every
        // System-Migration row starts at ProcessingStatus = null regardless, same as a
        // Manual-Validation row). ProcessingStatus is read straight off the record now (simplified
        // 2026-12-06) so a record that has already entered the queue/been processed never shows
        // "Ready for Migration" again, even in the edge case where its RD Code's CodeLookup is
        // later deactivated.
        var canMarkReadyForMigration = record.MigrationType == MigrationType.SystemMigration
            && record.ProcessingStatus is null
            && isTargetRdNotIdentified;

        var consolidatedStatus = ConsolidatedMigrationStatus(record.ProcessingStatus, record.SdStatus, record.TargetSystemValidation, representativeTitle.MigrationStatus);

        // New "Ready for Migration" trigger (client requirement, 2026-11-27), independent of the
        // legacy System-Migration RD-Code-fix gate above - shown ONLY when this Entry Record's own
        // Supporting Document Status is "Supporting Documents Migrated with N/A" AND its own
        // Migration Status is anything other than "Migrated". Mutually exclusive with
        // canMarkReadyForMigration in practice - canMarkReadyForMigration still takes precedence if
        // both were ever somehow true.
        var canTriggerReadyForMigration = !canMarkReadyForMigration
            && record.SdStatus == SupportingDocumentStatus.MigratedWithNA
            && consolidatedStatus != "Migrated";

        // Shows the unified "Ready for Migration" button for AutomatedOcr ("System") records
        // specifically (added 2026-12-01, simplified 2026-12-02 per direct client clarification:
        // this button's entire purpose is the "Others" document correction + resubmit flow). VISIBILITY
        // is simply "this record has at least one document that's still correctable", read straight
        // off this record's own Documents now (simplified 2026-12-06 - documents hang directly off
        // MigrationRecords, no more Instances hop).
        var canReadyForMigrationSystem = record.MigrationType == MigrationType.AutomatedOcr
            && record.Documents.Any(d => d.CodeLookupId is null
                || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                    or MigrationDocumentStatus.DuplicateSd
                    or MigrationDocumentStatus.InsertedAsNew
                    or MigrationDocumentStatus.ConfirmedDuplicate)));

        // Action History (spec section 10): merges the trigger-based audit trails above (system-level
        // processing transitions) with user-initiated actions (Save / Insert as New Image / Confirm
        // Duplicate / Ready for Migration), written via the generic RecordHistory mechanism exactly
        // like Manual Validation already does. Scoped to this row's own Id - there is only one real
        // MigrationRecords row per Entry Number submission, so there are no sibling rows' own
        // history to pool in here.
        var userActions = await _context.RecordHistory.AsNoTracking()
            .Where(h => h.TableName == RecordHistoryTables.MigrationRecords && h.RecordId == record.Id)
            .OrderByDescending(h => h.CreatedAt)
            .ToListAsync(cancellationToken);

        // Spec: "when the selected Entry Record originated from the Manual Validation page, the
        // system shall display the records recorded during Manual Validation" - that page writes
        // its own actions to RecordHistory tagged TableName = ManualValidationRequests, RecordId =
        // that request's own Id (a different table/id space than this record's own history above),
        // so they have to be looked up separately via this record's own Titles' RequestNumber.
        var manualValidationActions = new List<RecordHistory>();
        if (record.MigrationType == MigrationType.ManualValidation)
        {
            var requestNumbers = record.Titles.Select(t => t.RequestNumber).Distinct().ToList();
            var manualValidationRequestIds = await _context.ManualValidationRequests.AsNoTracking()
                .Where(mv => requestNumbers.Contains(mv.RequestNumber))
                .Select(mv => mv.Id)
                .ToListAsync(cancellationToken);
            manualValidationActions = await _context.RecordHistory.AsNoTracking()
                .Where(h => h.TableName == RecordHistoryTables.ManualValidationRequests && h.RecordId.HasValue && manualValidationRequestIds.Contains(h.RecordId.Value))
                .OrderByDescending(h => h.CreatedAt)
                .ToListAsync(cancellationToken);
        }

        var alreadyAssociatedTitleValue = _configuration["TargetSystemValidation:ExistingTitleValue"] ?? "Already Associated";
        var newAssociationTitleValue = _configuration["TargetSystemValidation:TitleNewValue"] ?? "Associated";
        return MapToDetail(record, representativeTitle, titleRecords, recordHistoryLog, titleHistoryLog, ocrExtractionHistoryLog, isTargetRdNotIdentified, canMarkReadyForMigration, canTriggerReadyForMigration, canReadyForMigrationSystem, userActions, manualValidationActions, alreadyAssociatedTitleValue, newAssociationTitleValue);
    }

    // Streams a supporting document's image straight from disk. Prefers StagedImagePath - this
    // migration attempt's own private copy under the PHILARIS-RD staging folder - falling back to
    // SourceImagePath only if staging never happened (e.g. MigrationStaging:RootPath not
    // configured). documentId + migrationId are both checked together so a document can only ever
    // be resolved against the Entry Record it actually belongs to. There is no equivalent local
    // path for the PHILARIS-RD (target) side - DestinationPath is a path on that external system,
    // which this app has no filesystem access to; only the source/staged image can be served.
    public async Task<string?> GetDocumentImagePathAsync(int migrationId, int documentId, CancellationToken cancellationToken = default)
    {
        var paths = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.Id == documentId && d.MigrationRecordId == migrationId)
            .Select(d => new { d.StagedImagePath, d.SourceImagePath })
            .FirstOrDefaultAsync(cancellationToken);

        return paths is null ? null : (paths.StagedImagePath ?? paths.SourceImagePath);
    }

    // See IMigrationService's own XML comment - only ever meaningful for Status = DuplicateSd,
    // where DestinationPath holds the encrypted Base64 the SD Auto Conversion API's own response
    // returned for the existing PHILARIS-RD image, not a real file path (client confirmation,
    // 2026-12-03).
    public async Task<(string? EncryptedBase64, string? FileName)> GetDuplicateTargetImageDataAsync(int migrationId, int documentId, CancellationToken cancellationToken = default)
    {
        var document = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.Id == documentId && d.MigrationRecordId == migrationId && d.Status == MigrationDocumentStatus.DuplicateSd)
            .Select(d => new { d.DestinationPath, d.FileName })
            .FirstOrDefaultAsync(cancellationToken);

        return document is null ? (null, null) : (document.DestinationPath, document.FileName);
    }

    // The ONLY place that ever calls the external SD Auto Conversion API, regardless of origin.
    // No UI on Migration Monitoring triggers this directly anymore (client requirement,
    // 2026-11-27: Migration Monitoring is view-only) - it's called automatically, once per entry
    // number, by ProcessEntryNumbersSequentiallyAsync right after
    // ManualValidationService.MarkReadyForMigrationAsync creates the MigrationRecord row(s).
    // Deliberately never touches OcrExtractionRecords directly.
    //
    // Simplified 2026-12-06 (MigrationRecordInstances removal): `id` identifies ONE MigrationRecords
    // row, which already carries every Title/Document sharing that Entry Number directly - claims
    // this ONE record atomically (ProcessingStatus null or RetryPending) in a single-row
    // ExecuteUpdateAsync, then hands it to ProcessMigrationGroupAsync, which internally groups this
    // record's own Titles/Documents by EntryNumbersCsv to reproduce exactly the same per-subgroup
    // submission/response-correlation behavior the old MigrationRecordInstances rows used to
    // provide, without a separate persisted row per subgroup.
    public async Task InitiateMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        if (record.ProcessingStatus is not (null or MigrationProcessingStatus.RetryPending))
        {
            throw new ConflictException("This Entry Record is already being migrated or has already completed.");
        }

        // Atomic claim via EF Core's ExecuteUpdateAsync, so the comparison goes through the real
        // MigrationProcessingStatus enum rather than a hand-written string literal (ProcessingStatus
        // is stored as its display text, e.g. "Retry Pending" with a space - a literal 'RetryPending'
        // would silently never match). Prevents two near-simultaneous clicks on this button from
        // both calling the external API for the same Entry Record. An external HTTP call must not
        // hold a DB transaction open while it runs, so the claim is its own statement/SaveChanges,
        // not wrapped around the API call. Claims exactly 0 or 1 row (simplified 2026-12-06 - there
        // is only one lifecycle to claim per record now, not one per Instance).
        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecords
            .Where(r => r.Id == id && (r.ProcessingStatus == null || r.ProcessingStatus == MigrationProcessingStatus.RetryPending))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(r => r.ProcessingStartedAt, claimedAt)
                .SetProperty(r => r.LastAttemptAt, claimedAt)
                .SetProperty(r => r.AttemptCount, r => r.AttemptCount + 1)
                // Cleared on every new attempt (not just on success) - otherwise a retry's own
                // "Processing" log row still shows the PREVIOUS attempt's failure message, since
                // this column isn't touched again until/unless this attempt itself fails too.
                .SetProperty(r => r.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            throw new ConflictException("This Entry Record is already being migrated or has already completed.");
        }

        var tracked = await _context.MigrationRecords
            .Include(r => r.Documents)
            .Include(r => r.Titles)
            .FirstAsync(r => r.Id == id, cancellationToken);

        // The ExecuteUpdateAsync claim above bypasses the change tracker (it's a direct SQL
        // UPDATE), so if `id` was already tracked by this same DbContext - e.g. just Add()-ed by
        // PrepareAndSubmitSplitValueAsync in this same scope, right before calling here - EF
        // Core's identity resolution returns that existing tracked instance as-is above, without
        // refreshing its scalar properties from the database. Without this reload, `tracked`
        // would still show its pre-claim values (ProcessingStatus = null), which would fail
        // ProcessMigrationGroupAsync's own claim check below and make it bail out silently -
        // never calling the API, never recording a failure reason, leaving the record stuck at
        // Processing forever. Reloading here makes `tracked` reflect the claim exactly, whether
        // or not it was already tracked.
        await _context.Entry(tracked).ReloadAsync(cancellationToken);

        await ProcessMigrationGroupAsync(tracked, isExplicitReprocess: false, cancellationToken);
    }

    // Drives migration for every entry number a single Manual Validation "Ready for Migration"
    // confirm just created (client requirement, 2026-11-27: each entry number is submitted to the
    // external API individually and sequentially - never in parallel, never as one combined
    // request - and one entry failing must never stop the others). Called from a background work
    // item enqueued by ManualValidationController.ReadyForMigration via IBackgroundTaskQueue, so
    // this never runs on the request thread and the user's Confirm click returns immediately.
    //
    // One MigrationRecords row IS one Entry Number submission - this is a plain sequential loop
    // over the given ids, each going through the same InitiateMigrationAsync/
    // ProcessMigrationGroupAsync path a manual click uses. Its atomic claim already makes a second
    // call for the same id a safe no-op, so this loop needs no additional duplicate-prevention of
    // its own. InitiateMigrationAsync only ever throws BEFORE that claim (NotFoundException, or
    // ConflictException if something else already claimed it) - everything after the claim is
    // caught internally by ProcessMigrationGroupAsync and always leaves the claimed record in a
    // terminal/retryable status with its own LastFailureReason set. A pre-claim throw does NOT
    // update the record at all, so one is recorded here (guarded to never clobber a status
    // InitiateMigrationAsync itself already set) - otherwise that entry would sit at
    // ProcessingStatus = null forever with no failure reason shown anywhere on Migration
    // Monitoring.
    public async Task ProcessEntryNumbersSequentiallyAsync(IReadOnlyList<int> migrationRecordIds, CancellationToken cancellationToken = default)
    {
        foreach (var id in migrationRecordIds.Distinct())
        {
            try
            {
                await InitiateMigrationAsync(id, cancellationToken);
            }
            catch (ConflictException)
            {
                // Already claimed/completed by something else (e.g. a duplicate Confirm click
                // racing this same loop) - nothing to do, move on to the next entry number.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sequential migration initiation failed for MigrationRecord {Id}.", id);
                await _context.MigrationRecords
                    .Where(r => r.Id == id && r.ProcessingStatus == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.ProcessingStatus, MigrationProcessingStatus.Failed)
                        .SetProperty(r => r.LastFailureReason, Truncate(ex.Message, 500))
                        .SetProperty(r => r.LastAttemptAt, DateTime.UtcNow)
                        .SetProperty(r => r.AttemptCount, r => r.AttemptCount + 1),
                        cancellationToken);
            }
        }
    }

    // One group of Titles/Documents sharing a distinct EntryNumbersCsv value within one
    // MigrationRecords submission - computed on the fly from the record's own flat Titles/Documents
    // collections (2026-12-06, replacing the old persisted MigrationRecordInstances row). Usually
    // exactly one group per record, but two Titles under the same Entry Number can genuinely carry
    // different supporting documents when they come from different OCR/Manual Validation source
    // rows (client bug report, 2026-12-05) - see ManualValidationService.PartitionIntoProcessingInstances.
    private sealed record SubmissionGroup(string GroupKey, List<MigrationRecordTitle> Titles, List<MigrationDocument> AllDocuments);

    // Builds the submission groups for a record - one per distinct EntryNumbersCsv value seen
    // across its own Titles, each paired with the Documents sharing that same value. Ordered by
    // the group's lowest Title Id for a deterministic, stable submission order (matches the old
    // "Instance order" convention this replaces).
    private static List<SubmissionGroup> BuildSubmissionGroups(MigrationRecord record)
    {
        var documentsByGroup = record.Documents
            .GroupBy(d => d.EntryNumbersCsv ?? string.Empty)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.Id).ToList());

        return record.Titles
            .GroupBy(t => t.EntryNumbersCsv ?? string.Empty)
            .Select(g => new SubmissionGroup(
                g.Key,
                g.OrderBy(t => t.Id).ToList(),
                documentsByGroup.TryGetValue(g.Key, out var docs) ? docs : new List<MigrationDocument>()))
            .OrderBy(g => g.Titles.Min(t => t.Id))
            .ToList();
    }

    // A group that passed validation (has documents, every Title has a parseable Title Sequence)
    // and is ready to be included in this attempt's combined API call.
    private sealed record ValidSubmissionGroup(
        string GroupKey,
        List<(MigrationRecordTitle Title, decimal TitleSeq)> Titles,
        List<MigrationDocument> AllDocuments,
        List<MigrationDocument> DocumentsToSubmit);

    // Shared by InitiateMigrationAsync and ReprocessAsync - `record` must already be claimed
    // (ProcessingStatus = Processing) by the caller before this is called; this only does the
    // actual submit-and-process-response work and the Processing -> terminal-status transition.
    //
    // Simplified 2026-12-06 (MigrationRecordInstances removal): groups this record's own Titles/
    // Documents by EntryNumbersCsv (BuildSubmissionGroups) to reproduce exactly what the old
    // MigrationRecordInstances rows already provided pre-partitioned in storage. Every group's own
    // Documents are shared by every Title in that group (no duplication), submitted together in the
    // SAME single CreateSDConversion call this Entry Number's OTHER groups (if any) also go out in -
    // matching exactly what the external API already receives per real submission. Processing
    // lifecycle fields (ProcessingStatus/AttemptCount/etc.) are now single-valued per record - see
    // MigrationRecord.cs's own comment for why no business requirement needs independent
    // per-subgroup lifecycle state.
    //
    // isExplicitReprocess suppresses this method's own "Attempt N completed successfully"
    // auto-logging (below) when the caller is ReprocessAsync, which always writes its own
    // "Reprocess Migration" entry (with the user's actual remarks) right after this returns -
    // without the flag, a Reprocess click would log two separate "Reprocess Migration" entries for
    // the same action.
    private async Task ProcessMigrationGroupAsync(MigrationRecord record, bool isExplicitReprocess, CancellationToken cancellationToken)
    {
        if (record.ProcessingStatus != MigrationProcessingStatus.Processing)
        {
            // Defensive only - the caller's own atomic claim already guarantees this is Processing.
            return;
        }

        var groups = BuildSubmissionGroups(record);

        // Validate each group independently - one with no documents, or an unparseable Title
        // Sequence on one of its own Titles, is excluded from this attempt's own API call, without
        // blocking any OTHER group under this same Entry Record from being submitted together.
        var validGroups = new List<ValidSubmissionGroup>();
        var invalidReasons = new List<string>();
        foreach (var group in groups)
        {
            if (group.AllDocuments.Count == 0)
            {
                invalidReasons.Add($"No supporting documents found for Entry Numbers '{group.GroupKey}'.");
                continue;
            }

            var parsedTitles = new List<(MigrationRecordTitle Title, decimal TitleSeq)>();
            var titleSeqOk = true;
            foreach (var title in group.Titles)
            {
                if (!decimal.TryParse(title.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var seq))
                {
                    titleSeqOk = false;
                    break;
                }

                parsedTitles.Add((title, seq));
            }

            if (!titleSeqOk || parsedTitles.Count == 0)
            {
                invalidReasons.Add($"Title Sequence is missing or invalid for Entry Numbers '{group.GroupKey}'.");
                continue;
            }

            // Changed 2026-12-01: a document still classified "Others" (CodeLookupId == null) is
            // now submitted to the SD Auto Conversion API too, same as any classified document -
            // sent with DocumentId = d.DocumentName (the literal "OTHERS" marker). Still excludes
            // anything already resolved by a PRIOR attempt (Migrated/DuplicateSd/InsertedAsNew/
            // ConfirmedDuplicate) - a Reprocess only resubmits documents still Pending (never
            // attempted) or Failed (missing/unrecognized last time).
            var documentsToSubmit = group.AllDocuments
                .Where(d => d.Status is MigrationDocumentStatus.Pending or MigrationDocumentStatus.Failed)
                .ToList();

            validGroups.Add(new ValidSubmissionGroup(group.GroupKey, parsedTitles, group.AllDocuments, documentsToSubmit));
        }

        if (validGroups.Count == 0)
        {
            record.ProcessingStatus = MigrationProcessingStatus.Failed;
            record.LastFailureReason = Truncate(
                invalidReasons.Count > 0 ? string.Join(" ", invalidReasons) : "No supporting documents found for this Entry Record.",
                500);
            record.TargetSystemActivationStatus = "Not Activated";
            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        try
        {
            // Local staging copy (client requirement, 2026-12-05) - runs once, over EVERY document
            // on this record (not just DocumentsToSubmit), so an "Others" document gets its own
            // staged copy too, even though it's excluded from the actual API request. Every group
            // under this record shares the SAME physical (RdCode, RangeEntryNumber) folder
            // (StageSupportingDocumentImages' own collision-disambiguation already handles two
            // different groups' documents coincidentally sharing a filename). Runs before the API
            // call so a staging failure (e.g. network share unreachable) is caught by this method's
            // own outer catch below and treated exactly like an API failure (RetryPending,
            // retryable via Reprocess).
            var allRecordDocs = record.Documents.OrderBy(d => d.Id).ToList();
            var stagedPaths = StageSupportingDocumentImages(record.RdCode, record.RangeEntryNumber ?? string.Empty, allRecordDocs);
            for (var i = 0; i < allRecordDocs.Count && i < stagedPaths.Count; i++)
            {
                allRecordDocs[i].StagedImagePath = stagedPaths[i];
            }

            // Each group keeps its own Document_Json block (seeded verbatim at creation time) in
            // sync with its current documents - see GetGroupDocumentJson/SetGroupDocumentJson.
            foreach (var group in validGroups)
            {
                var syncedGroupJson = SyncDocumentJsonFromDocuments(MigrationRecordDocumentJsonHelper.GetGroupDocumentJson(record.DocumentJson, group.GroupKey), group.AllDocuments);
                record.DocumentJson = MigrationRecordDocumentJsonHelper.SetGroupDocumentJson(record.DocumentJson, group.GroupKey, syncedGroupJson);
            }

            // The one, combined list actually sent to the API - every group's own documents,
            // concatenated in group order. This is what makes the request carry every genuinely
            // distinct document set under this Entry Number, not just one group's.
            var documentsToSubmit = validGroups.SelectMany(g => g.DocumentsToSubmit).ToList();

            if (documentsToSubmit.Count == 0)
            {
                // Nothing left eligible to resubmit (every document already resolved from a prior
                // attempt) - defensive only, since the per-group filter above already excludes an
                // empty-documents group, and Reprocess itself is only reachable while something is
                // still Pending/Failed. No API call to make here; just leave every document exactly
                // as it already is.
                var finalizedAt = DateTime.UtcNow;
                record.ProcessingStatus = MigrationProcessingStatus.Completed;
                record.ProcessingCompletedAt = finalizedAt;
                record.MigratedToRdName = record.RdName;
                record.TargetSystemActivationStatus = "Activated";
                record.LastFailureReason = invalidReasons.Count > 0 ? Truncate(string.Join(" ", invalidReasons), 500) : null;

                // Client bug report, 2026-12-07: no fresh API response exists in this no-call
                // branch, so every title's own TitleTargetSystemValidation is left exactly as it
                // already is - never recomputed from DCT's own migration history. A title's
                // confirmed status only ever changes when a genuine API response says so (see the
                // branch below that actually calls the API).

                await _context.SaveChangesAsync(cancellationToken);
                await RecalculateSupportingDocumentStatusAsync(record.Id, cancellationToken);

                foreach (var requestNumber in validGroups.SelectMany(g => g.Titles.Select(t => t.Title.RequestNumber)).Distinct())
                {
                    await MarkManualValidationRequestMigratedIfCompleteAsync(requestNumber, cancellationToken);
                }

                return;
            }

            // Client bug report, 2026-12-07: "under no circumstances should images be submitted
            // directly from SourceImagePath" - the staging loop above already tried to produce a
            // StagedImagePath for every document (reusing an existing staged copy, or copying fresh
            // from SourceImagePath); if any document actually being submitted this attempt still has
            // no usable staged file (staging root not configured, source image missing, or the copy
            // itself failed), this attempt must not fall back to SourceImagePath - it fails outright,
            // exactly like an API failure, visible in Migration Monitoring as Failed Migration and
            // retryable via Reprocess once staging can succeed.
            var unstagedDocumentNames = documentsToSubmit
                .Where(d => string.IsNullOrWhiteSpace(d.StagedImagePath) || !File.Exists(d.StagedImagePath))
                .Select(d => d.DocumentName)
                .ToList();

            if (unstagedDocumentNames.Count > 0)
            {
                record.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                record.LastFailureReason = Truncate(
                    string.IsNullOrWhiteSpace(_configuration["MigrationStaging:RootPath"])
                        ? "Migration staging root path is not configured; supporting documents could not be staged."
                        : $"Supporting document(s) could not be staged for submission (source image missing or the staging copy failed): {string.Join(", ", unstagedDocumentNames)}.",
                    500);
                record.TargetSystemActivationStatus = "Not Activated";

                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            var request = new SdAutoConversionRequest
            {
                RdCode = record.RdCode,
                // One entry per Title across every valid group under this Entry Number
                // (client-confirmed request shape, 2026-12-04).
                TitleSeq = validGroups.SelectMany(g => g.Titles.Select(t => t.TitleSeq)).ToList(),
                // RangeEntryNumber (corrected 2026-11-27), not EntryNumbersCsv - the latter is the
                // preserved, display-only original Entry Number CSV and must never reach the
                // external API.
                EntryNumber = record.RangeEntryNumber ?? string.Empty,
                // StagedImagePath only (client bug report, 2026-12-07: "under no circumstances
                // should the Migration API upload images directly from SourceImagePath") - the
                // pre-flight check just above already guarantees every document here has a valid,
                // existing StagedImagePath, so there is no fallback to apply.
                SupportingDocuments = documentsToSubmit
                    .Select(d => new SdAutoConversionDocumentRequest
                    {
                        DocumentId = d.DocumentName,
                        ImagePath = d.StagedImagePath!,
                    })
                    .ToList(),
            };

            var result = await _sdAutoConversionClient.CreateSdConversionAsync(request, cancellationToken);
            var now = DateTime.UtcNow;
            record.ApiResponseJson = result.RawResponseJson;
            record.ApiResponseAt = now;

            if (!result.IsSuccess || result.Response is null)
            {
                // Section 5.5: never overwrite Document_Json with an empty/invalid response -
                // leave it exactly as it was.
                record.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                record.LastFailureReason = Truncate(result.ErrorMessage ?? "The SD Auto Conversion service returned an unexpected empty response.", 500);
                record.TargetSystemActivationStatus = "Not Activated";

                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            // Entry Record Target System Validation (spec: "Display Target System Validation Based
            // on Business Rules and Migration API Response") - comes from this same successful
            // response, regardless of whether every submitted document ends up recognized below,
            // so it's set unconditionally here rather than only on a fully-Completed outcome. One
            // shared value for the whole record, since every group under it shares one Entry Number
            // and one response.
            record.TargetSystemValidation = MapEntryTargetSystemValidation(result.Response.EntryStatus);

            // Positional correlation - same rationale as the former SystemMigrationService
            // .ProcessOneAsync (the API's documentId/sequence are not reliable per-item keys).
            // documentsToSubmit[i] <-> request.SupportingDocuments[i] <-> images[i], same order as
            // submitted (group by group, in the same order they were concatenated above).
            var images = result.Response.Images;

            // More response images than were submitted - a genuine "unmatched" case. Logged for
            // investigation, never inserted (client requirement, 2026-11-12).
            if (images.Count > documentsToSubmit.Count)
            {
                for (var i = documentsToSubmit.Count; i < images.Count; i++)
                {
                    _logger.LogWarning(
                        "InitiateMigration: MigrationRecords.Id {Id} - response contained an extra image at position {Position} (documentId {DocumentId}, sequence {Sequence}, fileName {FileName}) with no corresponding submitted document - ignored, not inserted.",
                        record.Id, i, images[i].DocumentId, images[i].Sequence, images[i].FileName);
                }
            }

            // Changed 2026-12-01: the Entry/Title combination now shows "Migrated" as soon as AT
            // LEAST ONE submitted document succeeds, not only when every document succeeds - only
            // a complete wipeout (recognizedCount == 0) still counts as this group's own attempt
            // failing outright. recognizedCount/missingOrUnrecognized are computed PER GROUP, from
            // that group's own slice of images - two groups under the same record can genuinely
            // submit different documents and get genuinely different outcomes; the record's own
            // single ProcessingStatus reflects whether AT LEAST ONE group succeeded (Completed) or
            // EVERY group failed outright (RetryPending) - see the aggregation below.
            //
            // Corrected: a group with zero documents left to submit (every document already
            // resolved from a prior attempt, e.g. during Reprocess) has nothing outstanding - it is
            // neither this attempt's success nor its failure, so it must not generate a "0 of 0"
            // failure reason, and its already-resolved documents/Document_Json are left completely
            // untouched. It does NOT count toward anyGroupSucceeded either way (corrected 2026-12-06
            // - previously treated as an automatic success, which let an already-resolved group mask
            // a genuine, complete failure of every group actually submitted this attempt, incorrectly
            // marking the whole attempt Completed when nothing new succeeded).
            var offset = 0;
            var anyGroupSucceeded = false;
            var failureReasons = new List<string>();
            foreach (var group in validGroups)
            {
                var count = group.DocumentsToSubmit.Count;
                var ownImages = images.Skip(offset).Take(count).ToList();
                offset += count;

                if (count == 0)
                {
                    // Nothing outstanding in this group - skip it entirely, contributing neither
                    // success nor failure to this attempt's own outcome.
                }
                else
                {
                    var recognizedCount = 0;
                    var missingOrUnrecognized = new List<string>();
                    for (var i = 0; i < group.DocumentsToSubmit.Count; i++)
                    {
                        var submitted = group.DocumentsToSubmit[i];
                        var image = i < ownImages.Count ? ownImages[i] : null;

                        // An "Others"/unclassified document (sent with DocumentId "OTHERS") is
                        // expected to come back with Status "N/A" rather than Inserted/Duplicate
                        // SD, since the API never actually filed it anywhere - this is a genuine,
                        // expected outcome, not a failure.
                        if (image is not null && string.Equals(image.Status, "N/A", StringComparison.OrdinalIgnoreCase))
                        {
                            recognizedCount++;
                            continue;
                        }

                        if (image is null || (image.Status != "Inserted" && image.Status != "Duplicate SD"))
                        {
                            missingOrUnrecognized.Add(submitted.DocumentName);
                            continue;
                        }

                        recognizedCount++;
                    }

                    for (var i = 0; i < group.DocumentsToSubmit.Count; i++)
                    {
                        var document = group.DocumentsToSubmit[i];
                        var image = i < ownImages.Count ? ownImages[i] : null;

                        if (image is not null && string.Equals(image.Status, "N/A", StringComparison.OrdinalIgnoreCase))
                        {
                            UpsertNotApplicableDocument(document, image);
                            continue;
                        }

                        if (image is null || (image.Status != "Inserted" && image.Status != "Duplicate SD"))
                        {
                            var reason = image is null
                                ? "This document was not returned by the SD Auto Conversion API response."
                                : $"The SD Auto Conversion API returned an unrecognized status '{image.Status}' for this document.";
                            UpsertFailedMigrationDocument(document, reason);
                            continue;
                        }

                        UpsertMigrationDocument(document, image);
                    }

                    // Section 5.3: merge the API response into the same Document_Json block,
                    // preserving the original supporting-document information rather than
                    // overwriting it. Each group keeps its own block (a raw audit copy, not
                    // filtered beyond that group), re-synced against the current StagedImagePath
                    // values first (the staging loop above already did this once before the API
                    // call; this just re-applies it in case anything changed, then wraps with the
                    // latest apiResponse). Skipped entirely above when count == 0 - there is
                    // nothing new to sync, and this group's block must stay exactly as it was.
                    var synced = SyncDocumentJsonFromDocuments(MigrationRecordDocumentJsonHelper.GetGroupDocumentJson(record.DocumentJson, group.GroupKey), group.AllDocuments.OrderBy(d => d.Id).ToList());
                    var merged = MergeDocumentJsonWithApiResponse(synced, result.Response);
                    record.DocumentJson = MigrationRecordDocumentJsonHelper.SetGroupDocumentJson(record.DocumentJson, group.GroupKey, merged);

                    if (recognizedCount > 0)
                    {
                        anyGroupSucceeded = true;
                        if (recognizedCount < group.DocumentsToSubmit.Count)
                        {
                            failureReasons.Add($"{missingOrUnrecognized.Count} of {group.DocumentsToSubmit.Count} supporting document(s) missing or unrecognized for Entry Numbers '{group.GroupKey}': {string.Join(", ", missingOrUnrecognized)}");
                        }
                    }
                    else
                    {
                        failureReasons.Add($"{missingOrUnrecognized.Count} of {group.DocumentsToSubmit.Count} supporting document(s) missing or unrecognized for Entry Numbers '{group.GroupKey}': {string.Join(", ", missingOrUnrecognized)}");
                    }
                }

                // Title status is refreshed from the API's own latest titleStatus for every
                // submitted Title, independent of this group's own document outcome (corrected -
                // previously gated behind recognizedCount > 0, which meant a title whose own
                // group's documents all failed, or had nothing left to submit, never had its
                // status refreshed from the response at all). Looked up per Title by its own
                // TitleSeq, not assumed to be TitleStatus[0] - a group can carry more than one
                // Title (client-confirmed, 2026-12-04). Only applied when MapTitleTargetSystemValidation
                // returns an actual value (client bug report, 2026-12-07) - a TitleSeq missing from
                // the response entirely, or present with no usable Status, must leave the title's
                // previously confirmed status untouched rather than being overwritten or defaulted.
                foreach (var (title, titleSeq) in group.Titles)
                {
                    var mapped = MapTitleTargetSystemValidation(result.Response, titleSeq);
                    if (mapped is not null)
                    {
                        title.TitleTargetSystemValidation = mapped;
                    }
                }
            }

            if (anyGroupSucceeded)
            {
                record.ProcessingStatus = MigrationProcessingStatus.Completed;
                record.ProcessingCompletedAt = now;
                record.MigratedToRdName = record.RdName;
                record.TargetSystemActivationStatus = "Activated";
                record.LastFailureReason = failureReasons.Count > 0 ? Truncate(string.Join(" ", failureReasons), 500) : null;
            }
            else
            {
                record.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                record.LastFailureReason = Truncate(string.Join(" ", failureReasons), 500);
                record.TargetSystemActivationStatus = "Not Activated";
            }

            await _context.SaveChangesAsync(cancellationToken);
            await RecalculateSupportingDocumentStatusAsync(record.Id, cancellationToken);

            // Re-queries the database itself for whether EVERY MigrationRecordTitle under that
            // RequestNumber is actually Completed (see MarkManualValidationRequestMigratedIfCompleteAsync),
            // exactly as the no-call branch above already does unconditionally.
            foreach (var requestNumber in validGroups.SelectMany(g => g.Titles.Select(t => t.Title.RequestNumber)).Distinct())
            {
                await MarkManualValidationRequestMigratedIfCompleteAsync(requestNumber, cancellationToken);
            }

            // Reprocess Migration (spec section 10.2) - re-clicking Initiate Migration on a record
            // that already failed at least once IS that reprocess attempt, so it's logged under
            // that name specifically when this isn't the first attempt. Suppressed for
            // ReprocessAsync's own explicit Reprocess action, which writes its own RecordHistory
            // entry separately. One entry per record now (simplified 2026-12-06 - there is only one
            // real lifecycle per record, not one per group).
            if (!isExplicitReprocess && record.AttemptCount > 1 && record.ProcessingStatus == MigrationProcessingStatus.Completed)
            {
                var reprocessDisplayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
                var refNo = record.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
                _context.RecordHistory.Add(new RecordHistory
                {
                    TableName = RecordHistoryTables.MigrationRecords,
                    RecordId = record.Id,
                    RefNo = refNo,
                    Action = "Reprocess Migration",
                    Remarks = $"Attempt {record.AttemptCount} completed successfully.",
                    ByUserId = _currentUserService.UserId,
                    ByUsername = reprocessDisplayName ?? "system",
                    CreatedAt = DateTime.UtcNow,
                });

                await _context.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // Never leave the record stuck in "Processing" forever.
            record.ProcessingStatus = MigrationProcessingStatus.RetryPending;
            record.LastFailureReason = Truncate(ex.Message, 500);
            record.TargetSystemActivationStatus = "Not Activated";

            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    // Copies this attempt's own supporting document images into a local staging folder (client
    // requirement, 2026-12-05: "Maintain a common PHILARIS-RD folder with RDCode and Entry
    // Number-specific subfolders... reuse the existing Entry Number folder for subsequent migration
    // attempts... prevent filename collisions and overwriting of existing images"). Receives EVERY
    // document on the record, any status - including "Others"/NotApplicable ones, which are
    // excluded from the actual API request but must still be staged (client-confirmed, 2026-12-05).
    // Always a COPY, never a move/rename - the original Manual Validation source file at
    // SourceImagePath is never touched. Returns the staged path per input document, same order,
    // null for an entry that couldn't be staged (not configured, or the source file is missing) -
    // callers fall back to SourceImagePath in that case.
    //
    // MigrationStaging:RootPath left unset/blank skips this entirely (opt-in) rather than failing
    // every migration attempt in an environment that hasn't configured it yet.
    private List<string?> StageSupportingDocumentImages(string rdCode, string rangeEntryNumber, IReadOnlyList<MigrationDocument> documents)
    {
        var root = _configuration["MigrationStaging:RootPath"];
        if (string.IsNullOrWhiteSpace(root))
        {
            return documents.Select(d => (string?)null).ToList();
        }

        var folder = Path.Combine(root, rdCode, rangeEntryNumber);
        Directory.CreateDirectory(folder);

        var result = new List<string?>();
        foreach (var document in documents)
        {
            // Already staged (an earlier attempt on this same record, or Reprocess re-running the
            // same attempt) and the file is still there - reuse it as-is. This is the authoritative
            // "already staged" signal (not a filename/size guess), so a prior genuine collision's
            // "_2" suffix is preserved correctly on every later re-run instead of being recomputed.
            if (!string.IsNullOrWhiteSpace(document.StagedImagePath) && File.Exists(document.StagedImagePath))
            {
                result.Add(document.StagedImagePath);
                continue;
            }

            if (string.IsNullOrWhiteSpace(document.SourceImagePath) || !File.Exists(document.SourceImagePath))
            {
                result.Add(null);
                continue;
            }

            var fileName = !string.IsNullOrWhiteSpace(document.FileName) ? document.FileName : Path.GetFileName(document.SourceImagePath);
            var destPath = Path.Combine(folder, fileName);

            if (File.Exists(destPath))
            {
                // A DIFFERENT file already sits at this name (e.g. an earlier, independent
                // migration attempt's own document coincidentally has the same original filename) -
                // disambiguate rather than overwrite.
                destPath = Path.Combine(folder, NextAvailableDisambiguatedFileName(folder, fileName));
            }

            File.Copy(document.SourceImagePath, destPath);

            // Client bug report, 2026-12-07: FileName must describe the actual staged file -
            // SyncDocumentJsonFromDocuments' renamedFileName and the Migration API payload both
            // read FileName directly, never StagedImagePath, so a collision that renamed the file
            // above must be reflected here too or they'd describe a file that was never written.
            var actualFileName = Path.GetFileName(destPath);
            if (!string.Equals(actualFileName, document.FileName, StringComparison.Ordinal))
            {
                document.FileName = actualFileName;
            }

            result.Add(destPath);
        }

        return result;
    }

    // Trailing "_<digits>" already present on every generated document file name (e.g.
    // "DOC409_Loan Purchase Agreement_1.jpg" - see NextSequenceForRealDocuments' own naming
    // convention). Client bug report, 2026-12-07: a collision used to blindly append another
    // "_<n>" to the whole stem regardless of this existing suffix, producing "_1_2.jpg" instead of
    // a single sequential number. Continues that SAME trailing number instead (next collision on
    // "..._1.jpg" becomes "..._2.jpg", not "..._1_2.jpg"); only falls back to appending a fresh
    // "_2" when the name has no trailing number to continue (an unusual/manually-named file).
    private static readonly Regex TrailingSequenceNumber = new(@"_(\d+)$", RegexOptions.Compiled);

    private static string NextAvailableDisambiguatedFileName(string folder, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);

        var match = TrailingSequenceNumber.Match(stem);
        var baseStem = match.Success ? stem[..match.Index] : stem;
        var n = match.Success && int.TryParse(match.Groups[1].Value, out var existing) ? existing + 1 : 2;

        string candidate;
        while (File.Exists(Path.Combine(folder, candidate = $"{baseStem}_{n}{ext}")))
        {
            n++;
        }

        return candidate;
    }

    // Per-split-Entry-Number-value preparation (finalized requirements, 2026-12-07: "Simplify
    // Manual Validation completion / failure handling") - see IMigrationService's own XML comment
    // for the full contract. `builtRecord` arrives fully populated but untracked. Persistence is
    // now unconditional (no pre-staging gate): the only way this method returns Success = false is
    // a genuine failure to create the MigrationRecord/Titles/Documents rows themselves (DB save
    // failure/concurrent-submission conflict) - that is the one case the caller should still retain
    // the originating Manual Validation request for. Every other failure (missing source image,
    // unreachable staging share, directory/copy errors, the Migration API call itself) happens
    // AFTER this method has already persisted and returned success, inside the existing
    // ProcessMigrationGroupAsync flow (reached via InitiateMigrationAsync below), which already
    // stages internally, already treats a staging failure exactly like an API failure
    // (RetryPending + LastFailureReason), and is already recoverable solely via Migration
    // Monitoring's Reprocess action - by design, never by leaving the request on Manual Validation.
    public async Task<SplitValuePreparationResult> PrepareAndSubmitSplitValueAsync(MigrationRecord builtRecord, CancellationToken cancellationToken = default)
    {
        var persisted = await PersistSplitValueRecordAsync(builtRecord, cancellationToken);
        if (!persisted.Success)
        {
            return persisted;
        }

        // Now persisted and visible on Migration Monitoring - continue into the existing,
        // unchanged API-call flow immediately. ProcessMigrationGroupAsync's own staging call will
        // see StagedImagePath already set + the file present and simply reuse it (existing reuse
        // logic) - no double copy. An exception here is not expected (InitiateMigrationAsync's own
        // atomic claim can't realistically lose a race for an id this call just created, and every
        // ordinary API/staging-reuse failure is already caught internally, leaving the record
        // RetryPending/Failed with its own LastFailureReason) - logged defensively rather than
        // thrown, since preparation itself already succeeded and the record already exists.
        try
        {
            await InitiateMigrationAsync(builtRecord.Id, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PrepareAndSubmitSplitValueAsync: unexpected error initiating migration for newly created MigrationRecord {Id}.", builtRecord.Id);
        }

        return persisted;
    }

    // STEP 11G.1 (2026-12-23, Durable Ready for Migration claim) - extracted unchanged from
    // PrepareAndSubmitSplitValueAsync above (same Add+SaveChangesAsync, same DbUpdateException/
    // DetachGraph handling) so ManualValidationService.MarkReadyForMigrationAsync can call just
    // this persist half SYNCHRONOUSLY, inside its own SQL Server lock, instead of only building an
    // in-memory batch that used to get persisted later, in a background work item that can be lost
    // entirely if the process restarts before it runs (see that method's own comment for the full
    // rationale). PrepareAndSubmitSplitValueAsync itself now just calls this, then
    // InitiateMigrationAsync - unchanged behavior for every other existing caller (Auto Migration's
    // CreateMigrationRecordsForOcrExtractionGroupAsync).
    public async Task<SplitValuePreparationResult> PersistSplitValueRecordAsync(MigrationRecord builtRecord, CancellationToken cancellationToken = default)
    {
        try
        {
            _context.MigrationRecords.Add(builtRecord);
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Catches both DbUpdateException (UK_MigrationRecordTitles_01 catching a concurrent
            // duplicate submission, e.g. two overlapping poll ticks or a near-simultaneous Manual
            // Validation click for the same real-world combination) and any other save failure (a
            // transient SQL/connectivity error, etc.) - the underlying SQL transaction for this one
            // SaveChangesAsync call already guarantees nothing was actually written on ANY failure,
            // so only the in-memory graph needs detaching here; no files were ever touched, since
            // staging no longer happens before this point. OperationCanceledException is
            // deliberately excluded - that means the caller itself is shutting down, not an
            // ordinary preparation failure to report and continue past.
            DetachGraph(builtRecord);
            var reason = ex is DbUpdateException
                ? "This Entry Number has already been migrated by a concurrent submission."
                : ex.Message;
            return new SplitValuePreparationResult(false, null, reason);
        }

        return new SplitValuePreparationResult(true, builtRecord.Id, null);
    }

    // Only ever needed right after Add(record) + a failed SaveChangesAsync (DbUpdateException) -
    // detaches the whole in-memory graph so a later SaveChangesAsync call for a DIFFERENT split
    // value (same DbContext instance, same per-batch orchestration loop) never tries to re-insert
    // it.
    private void DetachGraph(MigrationRecord record)
    {
        // STEP 11G.1 closeout (2026-12-23) - snapshot both collections via ToList() before
        // iterating. Setting a dependent's own State to Detached triggers EF Core's relationship
        // fixup, which removes that entity from its principal's live collection navigation (the
        // SAME List<T> instance record.Documents/record.Titles already is) - mutating it while a
        // plain foreach is still enumerating it throws "Collection was modified; enumeration
        // operation may not execute." Reproduced empirically: any record with >=1 Title (i.e. every
        // real split-value record) threw this the moment a conflicting duplicate combination hit
        // this method, which would otherwise have propagated past PersistSplitValueRecordAsync's own
        // catch (it does not run inside that catch's own try) straight into
        // BuildReadyForMigrationBatchAsync's loop and MarkReadyForMigrationAsync's outer catch -
        // aborting and rolling back the ENTIRE Ready for Migration transaction (every other,
        // unrelated combination in the same click included) instead of just logging this one
        // combination as failed and continuing, exactly the "independent and sequential processing"
        // regression this closeout step was asked to rule out.
        foreach (var document in record.Documents.ToList())
        {
            _context.Entry(document).State = EntityState.Detached;
        }

        foreach (var title in record.Titles.ToList())
        {
            _context.Entry(title).State = EntityState.Detached;
        }

        _context.Entry(record).State = EntityState.Detached;
    }

    // Keeps a submission group's own Document_Json "documents" sub-array in sync with its
    // current structured MigrationDocuments rows - documentId/documentTypeCode/renamedFileName/
    // imagePath per item (client requirement, 2026-12-05: "Prepare the migration-specific Document
    // JSON using the newly copied image paths"). Matched positionally against the non-duplicate-
    // flagged items in array order, same convention ManualValidationService used when it first
    // created these MigrationDocuments rows from this same filtered list. Preserves whichever
    // wrapping shape is already stored (a plain array, or the { documents, apiResponse } object
    // MergeDocumentJsonWithApiResponse produces) - this only ever rewrites fields inside the
    // "documents" portion.
    private static string? SyncDocumentJsonFromDocuments(string? documentJson, IReadOnlyList<MigrationDocument> orderedDocuments)
    {
        if (string.IsNullOrWhiteSpace(documentJson))
        {
            return documentJson;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(documentJson);
        }
        catch (JsonException)
        {
            return documentJson; // not valid JSON - leave untouched, defensive
        }

        var isWrapped = parsed is JsonObject obj && obj.ContainsKey("documents");
        var documentsNode = isWrapped ? ((JsonObject)parsed!)["documents"] : parsed;
        if (documentsNode is not JsonArray array)
        {
            return documentJson; // unexpected shape - leave untouched, defensive
        }

        // Matched by DocumentName (the same documentId/documentTypeCode value a MigrationDocument's
        // own DocumentName was derived from at creation time - see
        // GetOrCreateMigrationRecordWithTitle), never by array position (client bug report,
        // 2026-12-07: a merged group's own "documents" block can now hold TWO extraction instances'
        // raw items side by side - see BuildMigrationRecordForRangeValue's own comment - while only
        // ONE MigrationDocument row exists per genuinely-distinct physical document; a positional
        // match drifts out of alignment the moment any item earlier in the array was excluded from
        // row creation, silently writing one document's latest status onto a completely different
        // item). Ties (more than one item sharing the same DocumentName) fall back to array order,
        // the same risk the old positional match always carried for that case. isDuplicate-flagged
        // entries are excluded from matching - they never get their own MigrationDocuments row (see
        // GetOrCreateMigrationRecordWithTitle), so there is nothing to sync them against; they stay
        // exactly as already stored.
        var candidatesByName = new Dictionary<string, Queue<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in array)
        {
            if (node is not JsonObject candidate)
            {
                continue;
            }

            if (candidate.TryGetPropertyValue("isDuplicate", out var dup) && dup?.GetValue<int?>() == 1)
            {
                continue;
            }

            var name = candidate.TryGetPropertyValue("documentId", out var docId) ? docId?.GetValue<string?>() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = candidate.TryGetPropertyValue("documentTypeCode", out var typeCode) ? typeCode?.GetValue<string?>() : null;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (!candidatesByName.TryGetValue(name, out var queue))
            {
                queue = new Queue<JsonObject>();
                candidatesByName[name] = queue;
            }

            queue.Enqueue(candidate);
        }

        foreach (var document in orderedDocuments)
        {
            if (string.IsNullOrWhiteSpace(document.DocumentName) || !candidatesByName.TryGetValue(document.DocumentName, out var queue) || queue.Count == 0)
            {
                continue;
            }

            var item = queue.Dequeue();
            item["documentId"] = document.DocumentName;
            item["documentTypeCode"] = document.DocumentName;
            item["renamedFileName"] = document.FileName;
            if (!string.IsNullOrWhiteSpace(document.StagedImagePath))
            {
                item["imagePath"] = document.StagedImagePath;
            }

            // Client requirement, 2026-12-05: Document JSON must carry each document's own
            // individual migration outcome, not just its identity/path fields - including an
            // "Others" document, which already carries Status = NotApplicable ("N/A") and
            // TargetSystemValidation = "Not Existing" from the moment it's created, even though
            // it's excluded from the actual API request.
            item["migrationStatus"] = StatusDisplay.MigrationDocStatusToDisplay(document.Status.ToString());
            item["targetSystemValidation"] = document.TargetSystemValidation;
        }

        return parsed!.ToJsonString(JsonOptions); // mutations above are in-place on the shared tree
    }

    // Client requirement, 2026-11-28: once every Entry-Number-Range x Title-Sequence combination
    // generated for one Manual Validation sibling (one ManualValidationRequests row, identified by
    // RequestNumber) has genuinely finished migrating (ProcessingStatus = Completed - never just
    // "attempted"), stamp that sibling's MigratedAt so it drops out of Manual Validation's own
    // listing. Deliberately touches ONLY ManualValidationRequests. A no-op for a non-Manual-
    // Validation-origin record (no matching RequestNumber row) or one already stamped.
    //
    // Fixed 2026-12-06 (finalized requirements, "Mandatory Distinction" verification pass): the old
    // check only looked at EXISTING MigrationRecordTitles rows for this RequestNumber and asked
    // whether all of THEM were Completed - with per-split-value deferred preparation, a split value
    // whose own preparation failed never gets a row created at all, so AllAsync over the remaining
    // rows was vacuously true and this sibling got prematurely stamped Migrated while that value was
    // still outstanding. Now also verifies every one of the sibling's own split Entry Number Range
    // values (same EntryNumberCsvParser.Split the rest of this feature already uses) actually HAS a
    // row at all, not just that the ones that exist are Completed.
    private async Task MarkManualValidationRequestMigratedIfCompleteAsync(string requestNumber, CancellationToken cancellationToken)
    {
        var siblingRanges = await _context.ManualValidationRequests.AsNoTracking()
            .Where(v => v.RequestNumber == requestNumber && v.MigratedAt == null)
            .Select(v => v.EntryNumberRange)
            .ToListAsync(cancellationToken);

        if (siblingRanges.Count == 0)
        {
            // No non-Manual-Validation-origin sibling for this RequestNumber, or already stamped -
            // nothing to do.
            return;
        }

        var expectedRangeValues = siblingRanges
            .SelectMany(EntryNumberCsvParser.Split)
            .Select(v => v ?? string.Empty)
            .Distinct()
            .ToList();

        var completedByRangeValue = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.RequestNumber == requestNumber)
            .Select(t => new { RangeValue = t.RangeEntryNumber ?? string.Empty, t.MigrationRecord.ProcessingStatus })
            .ToListAsync(cancellationToken))
            .GroupBy(t => t.RangeValue)
            .ToDictionary(g => g.Key, g => g.All(t => t.ProcessingStatus == MigrationProcessingStatus.Completed));

        var allCompleted = expectedRangeValues.All(v => completedByRangeValue.TryGetValue(v, out var completed) && completed);

        if (!allCompleted)
        {
            return;
        }

        await _context.ManualValidationRequests
            .Where(v => v.RequestNumber == requestNumber && v.MigratedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.MigratedAt, DateTime.UtcNow), cancellationToken);
    }

    // Duplicate SD resolution (spec sections 6-8): the two actions a Duplicate SD image can
    // resolve to are Insert as New Image (this DCT-SD image is additionally registered,
    // PHILARIS-RD's existing image is kept) and Confirm Duplicate (PHILARIS-RD's existing image is
    // kept, this DCT-SD image is never migrated) - see ConfirmDuplicateAsync below.
    //
    // Insert as New Image calls the SAME SD Auto Conversion API used for the original migration
    // (client-confirmed, 2026-11-13: there is no separate PHILARIS-RD write endpoint) - submitting
    // only this one document, with the same RdCode/EntryNumber already used for this Entry
    // Record's own migration, and every Title Sequence that shares this document's own
    // EntryNumbersCsv submission group (this mirrors exactly what ProcessMigrationGroupAsync itself
    // already submitted this document alongside the first time). The file is renamed first
    // (continuing this document type's own sequence) so the API sees a genuinely new file rather
    // than the one it already flagged as a duplicate.
    public async Task<MigrationDetailDto> InsertAsNewDocumentAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default)
    {
        var trimmedRemarks = ValidateRemarks(remarks);
        var document = await GetDuplicateDocumentForActionAsync(migrationId, documentId, cancellationToken);
        var record = document.MigrationRecord;
        var groupTitles = record.Titles
            .Where(t => (t.EntryNumbersCsv ?? string.Empty) == (document.EntryNumbersCsv ?? string.Empty))
            .OrderBy(t => t.Id)
            .ToList();

        var titleSeqs = new List<decimal>();
        foreach (var title in groupTitles)
        {
            if (!decimal.TryParse(title.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var seq))
            {
                throw new BusinessValidationException("Title Sequence is missing or invalid for this Entry Record.");
            }

            titleSeqs.Add(seq);
        }

        // Prefer this migration attempt's own staged copy - falls back to staging it on the spot
        // from the true original if that never happened yet (same fallback
        // ApplyRealDocumentCorrectionsAsync uses for Document Type correction).
        var stagedSource = document.StagedImagePath;
        if (string.IsNullOrWhiteSpace(stagedSource) || !System.IO.File.Exists(stagedSource))
        {
            var root = _configuration["MigrationStaging:RootPath"];
            if (!string.IsNullOrWhiteSpace(root) && !string.IsNullOrWhiteSpace(document.SourceImagePath) && System.IO.File.Exists(document.SourceImagePath))
            {
                var folder = Path.Combine(root, record.RdCode, record.RangeEntryNumber ?? string.Empty);
                Directory.CreateDirectory(folder);
                stagedSource = Path.Combine(folder, document.FileName);
                System.IO.File.Copy(document.SourceImagePath, stagedSource, overwrite: false);
            }
        }

        if (string.IsNullOrWhiteSpace(stagedSource) || !System.IO.File.Exists(stagedSource))
        {
            throw new BusinessValidationException($"The staged image file for '{document.FileName}' could not be found on disk.");
        }

        // Renamed to the next available sequence (2026-12-05) - same <Code>_<Name>_<Sequence>
        // convention Document Type correction uses (ApplyRealDocumentCorrectionsAsync) - so this
        // document is resubmitted to the API under a fresh identity instead of whatever name it was
        // rejected under as a duplicate. Renames only this migration attempt's own STAGED copy,
        // never SourceImagePath/DCT File Explorer's own file.
        var code = document.CodeLookup?.Code ?? document.DocumentName;
        var name = document.CodeLookup?.Name ?? document.DocumentName;
        var directory = Path.GetDirectoryName(stagedSource)!;
        var extension = Path.GetExtension(stagedSource);
        // Spec: "continuing the sequence number from the last existing sequence of the same
        // document type under the corresponding Entry Number" - scans every document under this
        // record, not just this document's own submission group.
        var sequence = NextSequenceForRealDocuments(record.Documents, code, name);
        var newFileName = $"{SanitizeForFileName(code)}_{SanitizeForFileName(name)}_{sequence}{extension}";
        var newPath = Path.Combine(directory, newFileName);

        if (!string.Equals(newPath, stagedSource, StringComparison.OrdinalIgnoreCase))
        {
            System.IO.File.Move(stagedSource, newPath);
        }

        document.StagedImagePath = newPath;
        document.FileName = newFileName;

        try
        {
            var request = new SdAutoConversionRequest
            {
                RdCode = record.RdCode,
                TitleSeq = titleSeqs,
                // RangeEntryNumber (corrected 2026-11-27), not EntryNumbersCsv.
                EntryNumber = record.RangeEntryNumber ?? string.Empty,
                // The renamed STAGED copy (set just above), never SourceImagePath - this attempt's
                // own private, freshly-sequenced copy, same preference every other submission uses.
                SupportingDocuments = new List<SdAutoConversionDocumentRequest>
                {
                    new() { DocumentId = document.DocumentName, ImagePath = newPath },
                },
            };

            var result = await _sdAutoConversionClient.CreateSdConversionAsync(request, cancellationToken);
            var image = result.IsSuccess ? result.Response?.Images.FirstOrDefault() : null;

            if (!result.IsSuccess || image is null || (image.Status != "Inserted" && image.Status != "Duplicate SD"))
            {
                var reason = !result.IsSuccess
                    ? (result.ErrorMessage ?? "The SD Auto Conversion service returned an unexpected empty response.")
                    : image is null
                        ? "This document was not returned by the SD Auto Conversion API response."
                        : $"The SD Auto Conversion API returned an unrecognized status '{image.Status}' for this document.";

                document.ReasonForFailing = Truncate(reason, 500);
                await _context.SaveChangesAsync(cancellationToken);
                throw new BusinessValidationException("Unable to insert the image as a new image. Please review the failure reason.");
            }

            if (image.Status == "Duplicate SD")
            {
                // The API itself still recognized this as a duplicate - the insertion did not
                // actually happen, so this stays Duplicate SD (spec: retain the Duplicate SD status
                // on failure), not InsertedAsNew.
                document.ReasonForFailing = "The SD Auto Conversion API still reported this document as a duplicate.";
                await _context.SaveChangesAsync(cancellationToken);
                throw new BusinessValidationException("Unable to insert the image as a new image. Please review the failure reason.");
            }

            // PHILARIS-RD's own returned filename takes priority when present; otherwise keeps the
            // <Code>_<Name>_<Sequence> name this method just renamed the staged copy to above -
            // either way SourceImagePath/DCT File Explorer's own file is never renamed or moved, only
            // this migration attempt's own StagedImagePath copy.
            document.FileName = !string.IsNullOrWhiteSpace(image.FileName) ? image.FileName : document.FileName;
            document.DestinationPath = image.DestinationPath;
            document.SizeBytes = image.SizeBytes;
            document.Sequence = image.Sequence;
            document.ReasonForFailing = null;
            document.Status = MigrationDocumentStatus.InsertedAsNew;
            // The only reachable success outcome here is image.Status == "Inserted" (a lingering
            // "Duplicate SD" throws above instead) - Not Existing per the same per-image mapping
            // UpsertMigrationDocument uses (spec section 3).
            document.TargetSystemValidation = "Not Existing";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // A file-system error surfacing from inside the try block above still needs to persist
            // a Reason for Failing like every other failure branch in this method.
            document.ReasonForFailing = Truncate(ex.Message, 500);
            await _context.SaveChangesAsync(cancellationToken);
            throw new BusinessValidationException("Unable to insert the image as a new image. Please review the failure reason.");
        }

        document.PerformedByUserId = _currentUserService.UserId;
        document.ActionDate = DateTime.UtcNow;

        // "Performed By" (Associated Title Records' own document detail pane, spec, 2026-12-05):
        // FirstName_LastName, the same display name Action History's own ByUsername already shows,
        // not the raw login username/email - falls back to that raw username only if the user's
        // name can't be resolved (e.g. the account was since deleted).
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        document.PerformedByUsername = displayName ?? _currentUserService.Username;

        // There is only ONE real MigrationRecords row per Entry Number submission, so there is no
        // "propagate to sibling rows' own guaranteed-identical document copy" to do - this document
        // IS the only row representing this exact document, full stop.
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = migrationId,
            RefNo = groupTitles.Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty,
            Action = "Insert as New Image",
            Remarks = $"Image File Name: {document.FileName} | Remarks: {trimmedRemarks}",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
        await RecalculateSupportingDocumentStatusAsync(migrationId, cancellationToken);

        return await GetByIdAsync(migrationId, cancellationToken);
    }

    public async Task<MigrationDetailDto> ConfirmDuplicateAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default)
    {
        var trimmedRemarks = ValidateRemarks(remarks);
        var document = await GetDuplicateDocumentForActionAsync(migrationId, documentId, cancellationToken);
        var record = document.MigrationRecord;
        var groupTitles = record.Titles
            .Where(t => (t.EntryNumbersCsv ?? string.Empty) == (document.EntryNumbersCsv ?? string.Empty))
            .OrderBy(t => t.Id)
            .ToList();

        document.Status = MigrationDocumentStatus.ConfirmedDuplicate;
        document.PerformedByUserId = _currentUserService.UserId;
        document.ActionDate = DateTime.UtcNow;

        // "Performed By" - FirstName_LastName, same as InsertAsNewDocumentAsync's own comment above.
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        document.PerformedByUsername = displayName ?? _currentUserService.Username;

        // No sibling-row propagation needed - see InsertAsNewDocumentAsync's identical comment
        // above.
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = migrationId,
            RefNo = groupTitles.Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty,
            Action = "Confirm Duplicate",
            Remarks = $"Image File Name: {document.FileName} | Remarks: {trimmedRemarks}",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
        await RecalculateSupportingDocumentStatusAsync(migrationId, cancellationToken);

        return await GetByIdAsync(migrationId, cancellationToken);
    }

    // Remarks validation (spec sections 7.1/8.1): mandatory, trimmed, at least 10 characters -
    // enforced here (server side) in addition to the client-side check, per spec section 14.
    private static string ValidateRemarks(string? remarks)
    {
        var trimmed = remarks?.Trim() ?? string.Empty;
        if (trimmed.Length < 10)
        {
            throw new BusinessValidationException("Remarks is required and must be at least 10 characters.");
        }

        return trimmed;
    }

    // Supporting Document Status recalculation (spec: Migration Monitoring page) - called after
    // Save (corrections), Insert as New Image, Confirm Duplicate, and Initiate Migration's own
    // completion branch, so there is one single source of truth instead of each caller computing
    // it inline. Follows a defined priority (most to least severe/actionable), never overridden by
    // a lower one:
    //   1. Failed      - at least one document's migration failed outright.
    //   2. AllDuplicate / PartiallyDuplicate - at least one Duplicate SD remains unresolved.
    //   3. MigratedWithNA - at least one document is still "Others" (NotApplicable), nothing else
    //      outstanding.
    //   4. AllMigrated - everything resolved, no Duplicate/N/A/Failed left.
    // A record with no documents at all yet is left untouched (nothing to report).
    private async Task RecalculateSupportingDocumentStatusAsync(int migrationId, CancellationToken cancellationToken)
    {
        var documents = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.MigrationRecordId == migrationId)
            .Select(d => d.Status)
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            return;
        }

        // Every document is created Pending immediately at "Ready for Migration" - don't roll up
        // SdStatus at all while any of them haven't been attempted yet.
        if (documents.Any(s => s == MigrationDocumentStatus.Pending))
        {
            return;
        }

        var duplicateCount = documents.Count(s => s == MigrationDocumentStatus.DuplicateSd);
        var notApplicableCount = documents.Count(s => s == MigrationDocumentStatus.NotApplicable);
        var resolvedOrMigratedCount = documents.Count(s =>
            s is MigrationDocumentStatus.Migrated or MigrationDocumentStatus.InsertedAsNew or MigrationDocumentStatus.ConfirmedDuplicate);

        SupportingDocumentStatus newStatus;
        if (documents.Any(s => s == MigrationDocumentStatus.Failed))
        {
            newStatus = SupportingDocumentStatus.Failed;
        }
        else if (duplicateCount == documents.Count)
        {
            newStatus = SupportingDocumentStatus.AllDuplicate;
        }
        else if (resolvedOrMigratedCount > 0 && duplicateCount > 0 && notApplicableCount == 0)
        {
            newStatus = SupportingDocumentStatus.PartiallyDuplicate;
        }
        else if (resolvedOrMigratedCount > 0 && notApplicableCount > 0 && duplicateCount == 0)
        {
            newStatus = SupportingDocumentStatus.MigratedWithNA;
        }
        else if (resolvedOrMigratedCount == documents.Count)
        {
            newStatus = SupportingDocumentStatus.AllMigrated;
        }
        else
        {
            newStatus = SupportingDocumentStatus.PartiallyMigrated;
        }

        var record = await _context.MigrationRecords.FirstAsync(r => r.Id == migrationId, cancellationToken);
        if (record.SdStatus != newStatus)
        {
            record.SdStatus = newStatus;
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<MigrationDocument> GetDuplicateDocumentForActionAsync(int migrationId, int documentId, CancellationToken cancellationToken)
    {
        var document = await _context.MigrationDocuments
            .Include(d => d.MigrationRecord).ThenInclude(r => r.Documents)
            .Include(d => d.MigrationRecord).ThenInclude(r => r.Titles)
            .Include(d => d.CodeLookup)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.MigrationRecordId == migrationId, cancellationToken)
            ?? throw new NotFoundException("Supporting document", documentId);

        if (document.Status != MigrationDocumentStatus.DuplicateSd)
        {
            throw new ConflictException("This supporting document has already been resolved.");
        }

        return document;
    }

    // Manual corrections Save (spec section 4): persists RD Code (only when this record is
    // currently "Target RD Not Identified") and/or Others -> real Document Type corrections
    // together, in one transaction (a single SaveChangesAsync call), and records one "Save" Action
    // History entry listing only the fields that actually changed.
    public async Task<MigrationDetailDto> SaveCorrectionsAsync(int id, SaveMigrationCorrectionsRequestDto request, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords
            .Include(r => r.Documents).ThenInclude(d => d.CodeLookup)
            .Include(r => r.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        var changeDescriptions = new List<string>();

        var newRdCode = request.RdCode?.Trim();
        if (!string.IsNullOrWhiteSpace(newRdCode) && !string.Equals(newRdCode, record.RdCode, StringComparison.Ordinal))
        {
            if (!await IsTargetRdNotIdentifiedAsync(record.RdCode, cancellationToken))
            {
                throw new BusinessValidationException("This Entry Record's Target RD is already identified and cannot be changed here.");
            }

            var resolvedRdName = await _context.CodeLookups.AsNoTracking()
                .Where(c => c.LookupType == CodeLookupTypes.RegistryOffice && c.IsActive && c.Code == newRdCode)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new BusinessValidationException("The selected RD Code was not found. Please select a valid RD Code.");

            var originalRdCode = record.RdCode;
            var originalRdName = record.RdName;
            record.RdCode = newRdCode;
            record.RdName = resolvedRdName;
            AddFieldChange(changeDescriptions, "RD Code", originalRdCode, record.RdCode);
            AddFieldChange(changeDescriptions, "RD Name", originalRdName, record.RdName);
        }

        var documentCorrections = ParseDocumentCorrections(request.DocumentCorrectionsJson);
        var renamesToRollBack = new List<(string NewPath, string OriginalPath)>();
        var allDocuments = record.Documents.ToList();

        try
        {
            if (documentCorrections.Count > 0)
            {
                var touchedGroupKeys = await ApplyRealDocumentCorrectionsAsync(record, allDocuments, documentCorrections, renamesToRollBack, changeDescriptions, cancellationToken);
                foreach (var groupKey in touchedGroupKeys)
                {
                    var groupDocs = record.Documents.Where(d => (d.EntryNumbersCsv ?? string.Empty) == groupKey).OrderBy(d => d.Id).ToList();
                    var syncedGroupJson = SyncDocumentJsonFromDocuments(MigrationRecordDocumentJsonHelper.GetGroupDocumentJson(record.DocumentJson, groupKey), groupDocs);
                    record.DocumentJson = MigrationRecordDocumentJsonHelper.SetGroupDocumentJson(record.DocumentJson, groupKey, syncedGroupJson);
                }
            }

            var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
            var refNo = record.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.MigrationRecords,
                RecordId = record.Id,
                RefNo = refNo,
                Action = "Save",
                Remarks = BuildChangeRemarks(changeDescriptions),
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });

            await _context.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            foreach (var rollback in renamesToRollBack)
            {
                if (System.IO.File.Exists(rollback.NewPath))
                {
                    System.IO.File.Move(rollback.NewPath, rollback.OriginalPath);
                }
            }

            throw;
        }

        await RecalculateSupportingDocumentStatusAsync(id, cancellationToken);
        return await GetByIdAsync(id, cancellationToken);
    }

    // Ready for Migration on Migration Details (spec section 5) - distinct from
    // ManualValidationService.MarkReadyForMigrationAsync, which operates on a ManualValidationRequest
    // and creates a brand-new MigrationRecords row. This one operates on an EXISTING, legacy
    // MigrationType.SystemMigration MigrationRecords row (no new ones are created anymore - see
    // SearchAsync), for the one case that needs a human confirmation before migration can proceed:
    // its RD Code didn't resolve at creation time. Note: fixing RD Code here no longer leads
    // anywhere further automatically, since "Initiate Migration" has been removed from this page
    // (client requirement, 2026-11-27).
    public async Task MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords
            .Include(r => r.Documents).ThenInclude(d => d.CodeLookup)
            .Include(r => r.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        if (record.MigrationType != MigrationType.SystemMigration || record.ProcessingStatus is not null)
        {
            throw new ConflictException("This Entry Record is already in the migration queue or has already been processed.");
        }

        var blockers = new List<string>();
        if (await IsTargetRdNotIdentifiedAsync(record.RdCode, cancellationToken))
        {
            blockers.Add("RD Code");
        }

        if (record.Documents.Any(d => d.CodeLookupId is null))
        {
            blockers.Add("Document Type");
        }

        if (record.Documents.Any(d => d.Status == MigrationDocumentStatus.DuplicateSd))
        {
            blockers.Add("Duplicate SD resolution");
        }

        if (blockers.Count > 0)
        {
            throw new BusinessValidationException($"Please complete the following before marking this Entry Record Ready for Migration: {string.Join(", ", blockers)}.");
        }

        // ProcessingStatus is left exactly as it already is (null) - there is no more batch queue
        // to enter. The record becomes an ordinary null-status row, same as if its RD Code had
        // resolved at creation time, which is what makes "Initiate Migration" appear next
        // (CanMarkReadyForMigration is now false, since RD Code is resolved).

        var refNo = record.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = record.Id,
            RefNo = refNo,
            Action = "Ready for Migration",
            Remarks = "This Entry Record is now ready to Initiate Migration.",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
    }

    // New "Ready for Migration" trigger on Migration Monitoring (client requirement, 2026-11-27) -
    // distinct from both MarkReadyForMigrationAsync above (legacy RD-Code fix, no migration call)
    // and ManualValidationService.MarkReadyForMigrationAsync (creates brand-new MigrationRecords
    // rows). This one re-triggers migration for an EXISTING MigrationRecords row that's already
    // "Supporting Documents Migrated with N/A" but not yet "Migrated" overall. Only records the
    // Action History entry and returns - the caller (MigrationsController) enqueues the actual
    // background processing via the same IBackgroundTaskQueue + ProcessEntryNumbersSequentiallyAsync
    // path Manual Validation's own Ready for Migration uses.
    public async Task TriggerReadyForMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords.AsNoTracking()
            .Include(r => r.Documents)
            .Include(r => r.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // AutomatedOcr/"System" records (2026-12-02): re-checks the exact same "still has a
        // correctable Others document" condition GetByIdAsync's canReadyForMigrationSystem computes
        // for button visibility - see that flag's comment. Independent of overall Migration
        // Status/SdStatus entirely, per direct client clarification.
        var hasCorrectableOthersDocument = record.MigrationType == MigrationType.AutomatedOcr
            && record.Documents.Any(d => d.CodeLookupId is null
                || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                    or MigrationDocumentStatus.DuplicateSd
                    or MigrationDocumentStatus.InsertedAsNew
                    or MigrationDocumentStatus.ConfirmedDuplicate)));

        if (!hasCorrectableOthersDocument
            && (record.SdStatus != SupportingDocumentStatus.MigratedWithNA || ConsolidatedMigrationStatus(record) == "Migrated"))
        {
            throw new ConflictException("This Entry Record is not eligible for Ready for Migration.");
        }

        var refNo = record.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = record.Id,
            RefNo = refNo,
            Action = "Ready for Migration",
            Remarks = "This Entry Record is now ready to migrate.",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
    }

    // Reprocess (Migration Details button, shown when ProcessingStatus = Failed or RetryPending -
    // both display as the same "Failed Migration" consolidated status) - a record nothing
    // automatically retries. Now that "Initiate Migration" no longer exists on Migration Monitoring
    // (client requirement, 2026-11-27), this is the ONLY way left to retry a RetryPending row.
    //
    // Simplified 2026-12-06 (MigrationRecordInstances removal): eligibility is now purely
    // document-status-driven (does this record have at least one Pending/Failed document?) and the
    // atomic claim operates on this ONE record - no more cross-group "eligible ids" query, since the
    // actual resubmission list is still filtered per document inside ProcessMigrationGroupAsync
    // regardless of which submission group each document belongs to. A document that's already
    // clean/resolved is left untouched, not resubmitted.
    public async Task<MigrationDetailDto> ReprocessAsync(int id, string remarks, CancellationToken cancellationToken = default)
    {
        // Mandatory (spec: Reprocess Failed Migration), but no minimum length - unlike Insert as
        // New Image/Confirm Duplicate's 10-character rule, which is a different, unrelated action.
        var trimmedRemarks = remarks?.Trim() ?? string.Empty;
        if (trimmedRemarks.Length == 0)
        {
            throw new BusinessValidationException("Remarks is required.");
        }

        var preCheck = await _context.MigrationRecords.AsNoTracking()
            .Include(r => r.Documents)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        var hasEligibleDocuments = preCheck.Documents.Any(d => d.Status is MigrationDocumentStatus.Pending or MigrationDocumentStatus.Failed);
        if (!hasEligibleDocuments)
        {
            throw new ConflictException("This Entry Record is not currently in a Failed Migration status, or is already being processed.");
        }

        // Captured before the claim below clears LastFailureReason - spec: "keep old message in
        // Log" when a Reprocess attempt fails again, so the previous failure reason isn't silently
        // discarded, only the live Reason for Failing column is overwritten with the latest one.
        var previousFailureReason = preCheck.LastFailureReason;

        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecords
            .Where(r => r.Id == id && r.ProcessingStatus != MigrationProcessingStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(r => r.ProcessingStartedAt, claimedAt)
                .SetProperty(r => r.LastAttemptAt, claimedAt)
                .SetProperty(r => r.AttemptCount, r => r.AttemptCount + 1)
                .SetProperty(r => r.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            throw new ConflictException("This Entry Record is not currently in a Failed Migration status, or is already being processed.");
        }

        var tracked = await _context.MigrationRecords
            .Include(r => r.Documents)
            .Include(r => r.Titles)
            .FirstAsync(r => r.Id == id, cancellationToken);

        // Same reasoning as InitiateMigrationAsync's identical reload above - the ExecuteUpdateAsync
        // claim bypasses the change tracker, so this guards against the same stale-tracked-instance
        // hazard if `id` is ever already tracked by this context when Reprocess is called.
        await _context.Entry(tracked).ReloadAsync(cancellationToken);

        await ProcessMigrationGroupAsync(tracked, isExplicitReprocess: true, cancellationToken);

        var refNo = tracked.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = id,
            RefNo = refNo,
            Action = "Reprocess Migration",
            // Checks SdStatus, not just ProcessingStatus == Completed (changed 2026-12-01) - a
            // reprocess attempt that resubmitted 2 still-failed documents and only fixed 1 of them
            // now leaves the record at ProcessingStatus = Completed (partial success already shows
            // "Migrated"), but the record's own SdStatus stays Failed for the one that's still
            // broken - that attempt did NOT fully complete, so it must still log the "did not
            // complete" outcome, not a clean success line.
            Remarks = tracked.ProcessingStatus == MigrationProcessingStatus.Completed && tracked.SdStatus != SupportingDocumentStatus.Failed
                ? trimmedRemarks
                : Truncate($"{trimmedRemarks} | Outcome: Reprocess attempt did not complete. Previous failure reason: {(string.IsNullOrWhiteSpace(previousFailureReason) ? "(none)" : previousFailureReason)} | Latest failure reason: {tracked.LastFailureReason}", 500),
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
        await RecalculateSupportingDocumentStatusAsync(id, cancellationToken);

        return await GetByIdAsync(id, cancellationToken);
    }

    private static List<DocumentCorrectionItemDto> ParseDocumentCorrections(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<DocumentCorrectionItemDto>>(json, JsonOptions) ?? [];
    }

    // Document Type correction (spec section 2) - CodeLookupId null means this document's type is
    // still unresolved/"Others" (see MapToDetail's CanChangeDocumentType). The underlying DCT-SD
    // image file is renamed on disk, same <Code>_<Name>_<Sequence> convention as Manual
    // Validation's own ApplyDocumentTypeChange.
    //
    // `allDocuments` spans every document under this record (they all share the SAME physical
    // staging folder - record.RdCode/record.RangeEntryNumber - so filename collision avoidance must
    // consider all of them, not just one submission group's own documents). Returns every
    // submission group (by its EntryNumbersCsv key) actually touched, so the caller can re-sync
    // just those groups' own Document_Json block.
    private async Task<HashSet<string>> ApplyRealDocumentCorrectionsAsync(
        MigrationRecord record,
        List<MigrationDocument> allDocuments,
        List<DocumentCorrectionItemDto> corrections,
        List<(string NewPath, string OriginalPath)> rollbacks,
        List<string> changeDescriptions,
        CancellationToken cancellationToken)
    {
        var documentsById = allDocuments.ToDictionary(d => d.Id);
        var touchedGroupKeys = new HashSet<string>();
        foreach (var change in corrections)
        {
            if (!documentsById.TryGetValue(change.DocumentId, out var document))
            {
                continue;
            }

            if (document.CodeLookupId is not null)
            {
                throw new BusinessValidationException("Only supporting documents currently classified as \"Others\" can have their Document Type corrected.");
            }

            var newType = await _context.CodeLookups.AsNoTracking()
                .FirstOrDefaultAsync(c => c.LookupType == CodeLookupTypes.DocumentType && c.IsActive && c.Code == change.Code, cancellationToken)
                ?? throw new BusinessValidationException("The selected Document Type was not found.");

            var originalFileName = document.FileName;

            // Renames this document's own STAGED copy (2026-12-05) - never the true original at
            // SourceImagePath, which this method must not touch at all. Defensive fallback: stage it
            // on the spot from SourceImagePath if it somehow was never staged yet.
            var stagedSource = document.StagedImagePath;
            if (string.IsNullOrWhiteSpace(stagedSource) || !System.IO.File.Exists(stagedSource))
            {
                var root = _configuration["MigrationStaging:RootPath"];
                if (!string.IsNullOrWhiteSpace(root) && !string.IsNullOrWhiteSpace(document.SourceImagePath) && System.IO.File.Exists(document.SourceImagePath))
                {
                    var folder = Path.Combine(root, record.RdCode, record.RangeEntryNumber ?? string.Empty);
                    Directory.CreateDirectory(folder);
                    stagedSource = Path.Combine(folder, document.FileName);
                    System.IO.File.Copy(document.SourceImagePath, stagedSource, overwrite: false);
                }
            }

            if (!string.IsNullOrWhiteSpace(stagedSource))
            {
                if (!System.IO.File.Exists(stagedSource))
                {
                    throw new BusinessValidationException($"The staged image file for '{originalFileName}' could not be found on disk. The Document Type change was not saved.");
                }

                var directory = Path.GetDirectoryName(stagedSource)!;
                var extension = Path.GetExtension(stagedSource);
                var sequence = NextSequenceForRealDocuments(allDocuments, newType.Code, newType.Name);
                var newFileName = $"{SanitizeForFileName(newType.Code)}_{SanitizeForFileName(newType.Name)}_{sequence}{extension}";
                var newPath = Path.Combine(directory, newFileName);

                if (!string.Equals(newPath, stagedSource, StringComparison.OrdinalIgnoreCase))
                {
                    System.IO.File.Move(stagedSource, newPath);
                    rollbacks.Add((newPath, stagedSource));
                }

                document.StagedImagePath = newPath;
                document.FileName = newFileName;
            }

            document.CodeLookupId = newType.Id;
            // Kept in sync with CodeLookupId - submission now sources DocumentId straight from this
            // row's own DocumentName, so without this a later (re)submission would still send the
            // stale "OTHERS" value to the external API even after a successful correction.
            document.DocumentName = newType.Code;

            // Added 2026-12-01 - fixes a pre-existing bug: this correction never used to touch
            // Status, so a document left at NotApplicable (the API's "N/A" response for an
            // Others document) stayed NotApplicable forever even after being given a real type -
            // ProcessMigrationGroupAsync's own documentsToSubmit filter only ever includes Pending/
            // Failed, so it was silently never resubmitted. Resetting to Pending here (unless it
            // already migrated successfully, which a correction can't even reach per the
            // CodeLookupId-is-null guard above) makes that same existing filter correctly pick it
            // up on the very next trigger/Reprocess, with no new submission logic required.
            document.Status = MigrationDocumentStatus.Pending;
            document.ReasonForFailing = null;
            document.TargetSystemValidation = null;
            changeDescriptions.Add($"Supporting Document '{originalFileName}' - Document Type: Previous = 'Others', Current = '{newType.Name}'");
            touchedGroupKeys.Add(document.EntryNumbersCsv ?? string.Empty);
        }

        return touchedGroupKeys;
    }

    private static int NextSequenceForRealDocuments(IEnumerable<MigrationDocument> documents, string code, string name)
    {
        var pattern = new Regex("^" + Regex.Escape(SanitizeForFileName(code)) + "_" + Regex.Escape(SanitizeForFileName(name)) + @"_(\d+)\.[^.]+$", RegexOptions.IgnoreCase);
        var max = 0;
        foreach (var document in documents)
        {
            var match = pattern.Match(document.FileName);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var n) && n > max)
            {
                max = n;
            }
        }

        return max + 1;
    }

    // Mirrors ManualValidationService.SanitizeForFileName exactly - a CodeLookups Document Name
    // can contain characters invalid in a file name (e.g. a "/").
    private static string SanitizeForFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    // Same pattern as ManualValidationService's own copies - "<label>: Previous = '<before>',
    // Current = '<after>'", only when the value actually changed.
    private static void AddFieldChange(List<string> changes, string label, string? before, string? after)
    {
        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return;
        }

        changes.Add($"{label}: Previous = '{FormatValueForHistory(before)}', Current = '{FormatValueForHistory(after)}'");
    }

    private static string FormatValueForHistory(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Empty" : value;

    // RecordHistory.Remarks is capped at 500 characters, same as ManualValidationService's own
    // BuildChangeRemarks.
    private const int RemarksMaxLength = 500;

    private static string BuildChangeRemarks(List<string> changeDescriptions)
    {
        if (changeDescriptions.Count == 0)
        {
            return "No changes were made.";
        }

        var combined = string.Join('\n', changeDescriptions);
        if (combined.Length <= RemarksMaxLength)
        {
            return combined;
        }

        const string suffix = "...";
        return combined[..(RemarksMaxLength - suffix.Length)] + suffix;
    }

    private static MigrationDetailDto MapToDetail(
        MigrationRecord r,
        MigrationRecordTitle representativeTitle,
        IReadOnlyList<MigrationRecordTitle> titleRecords,
        IReadOnlyList<MigrationRecordLogEntry> recordHistoryLog,
        IReadOnlyList<MigrationRecordTitleLogEntry> titleHistoryLog,
        IReadOnlyList<OcrExtractionRecordLogEntry> ocrExtractionHistoryLog,
        bool isTargetRdNotIdentified,
        bool canMarkReadyForMigration,
        bool canTriggerReadyForMigration,
        bool canReadyForMigrationSystem,
        IReadOnlyList<RecordHistory> userActions,
        IReadOnlyList<RecordHistory> manualValidationActions,
        string alreadyAssociatedTitleValue,
        string newAssociationTitleValue)
    {
        var consolidatedStatus = ConsolidatedMigrationStatus(r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, representativeTitle.MigrationStatus);

        return new()
        {
            Id = r.Id,
            RequestNumber = representativeTitle.RequestNumber,
            MigrationDate = r.MigrationDate,
            RdCode = r.RdCode,
            RdName = r.RdName,
            EntryNumbersCsv = representativeTitle.EntryNumbersCsv,
            Title = representativeTitle.Title,
            TitleType = representativeTitle.TitleType?.ToString(),
            Plan = representativeTitle.Plan,
            Block = representativeTitle.Block,
            Lot = representativeTitle.Lot,
            TitleSequence = representativeTitle.TitleSequence,
            MigrationStatus = consolidatedStatus,
            SdStatus = r.SdStatus?.ToString() ?? string.Empty,
            MigratedTo = r.MigratedToRdName ?? string.Empty,
            MigrationType = r.MigrationType?.ToString(),
            ProcessedBy = r.ProcessedByUsername,
            RangeEntryNumber = NormalizeEntryNumberRange(r.RangeEntryNumber),
            EntryNumberRangeCsv = NormalizeEntryNumberRange(r.EntryNumberRangeCsv),
            ReasonForFailing = r.LastFailureReason,
            TargetSystemValidation = r.TargetSystemValidation,
            TargetSystemActivationStatus = r.TargetSystemActivationStatus,
            AttemptCount = r.AttemptCount,
            ProcessingStartedAt = r.ProcessingStartedAt,
            ProcessingCompletedAt = r.ProcessingCompletedAt,
            LastAttemptAt = r.LastAttemptAt,
            ApiResponseJson = r.ApiResponseJson,
            ProcessingStatus = r.ProcessingStatus?.ToString(),
            IsTargetRdNotIdentified = isTargetRdNotIdentified,
            CanMarkReadyForMigration = canMarkReadyForMigration,
            CanTriggerReadyForMigration = canTriggerReadyForMigration,
            CanReadyForMigrationSystem = canReadyForMigrationSystem,
            // Document Type ascending, then Image File Name ascending - the Supporting Document
            // Images table and the viewer's Previous/Next navigation share this exact same order.
            // Nulls (unresolved Document Type) sort first. Every one of this record's own Documents
            // is already this record's own, non-duplicated set - no dedupe-by-EntryNumbersCsv logic
            // needed (that existed only because the old schema duplicated the SAME document content
            // across sibling title rows sharing one EntryNumbersCsv value).
            Documents = r.Documents
                .OrderBy(d => d.CodeLookup?.Name)
                .ThenBy(d => d.FileName)
                .Select(d => new MigrationDocumentDto
                {
                    Id = d.Id,
                    MigrationRecordId = r.Id,
                    DocumentName = d.DocumentName,
                    FileName = d.FileName,
                    Status = d.Status.ToString(),
                    ExistingFileName = d.ExistingFileName,
                    PerformedBy = d.PerformedByUsername,
                    ActionDate = d.ActionDate,
                    DestinationPath = d.DestinationPath,
                    SizeBytes = d.SizeBytes,
                    DocumentType = d.CodeLookup?.Name,
                    // Shows the PHILARIS-RD staged copy actually submitted to the Migration API
                    // (same precedence as the real submission at :780), not the original network
                    // share path - falls back to SourceImagePath only if staging was never
                    // configured/never happened for this document.
                    SourceImagePath = d.StagedImagePath ?? d.SourceImagePath,
                    // Document-level value (MigrationDocuments.TargetSystemValidation) - independent
                    // of the parent record's own value at r.TargetSystemValidation.
                    TargetSystemValidation = d.TargetSystemValidation,
                    ReasonForFailing = d.ReasonForFailing,
                    // Editable while still unresolved (CodeLookupId null - "Others") - see
                    // MigrationService.ApplyRealDocumentCorrectionsAsync - OR, changed 2026-12-01,
                    // while it WAS originally Others and hasn't actually migrated successfully yet.
                    CanChangeDocumentType = d.CodeLookupId is null
                        || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                            or MigrationDocumentStatus.DuplicateSd
                            or MigrationDocumentStatus.InsertedAsNew
                            or MigrationDocumentStatus.ConfirmedDuplicate)),
                    IsUnclassified = d.CodeLookupId is null,
                })
                .ToArray(),
            TitleRecords = ConsolidateTitleRecordsForDisplay(titleRecords, r, alreadyAssociatedTitleValue, newAssociationTitleValue),
            ActionHistory = recordHistoryLog.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.Log_Date,
                    Activity = DisplayLogActivity(h.Log_Activity),
                    MigrationType = h.MigrationType,
                    // Resolved to display text here (not left to the view) - this row's own
                    // MigrationType is NOT a reliable signal for which of ProcessingStatus/
                    // MigrationStatus was actually populated (ProcessingStatus gets set regardless
                    // of MigrationType once processing starts), so it's picked the same way Status
                    // itself always was: whichever field is actually non-empty.
                    Status = !string.IsNullOrEmpty(h.ProcessingStatus)
                        ? StatusDisplay.MigrationProcessingStatusToDisplay(h.ProcessingStatus)
                        : StatusDisplay.MigrationStatusToDisplay(h.MigrationStatus ?? string.Empty),
                    PerformedBy = h.ProcessedByUsername,
                    Remarks = h.LastFailureReason,
                })
                .Concat(titleHistoryLog.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.Log_Date,
                    Activity = DisplayLogActivity(h.Log_Activity),
                    MigrationType = null,
                    // Always a MigrationStatus value (this table only ever tracks MigrationStatus) -
                    // resolved directly, no MigrationType guess needed.
                    Status = string.IsNullOrEmpty(h.MigrationStatus) ? string.Empty : StatusDisplay.MigrationStatusToDisplay(h.MigrationStatus),
                    PerformedBy = null,
                    Remarks = null,
                }))
                // Automated-migration (OcrAutoMigrationHostedService) trail - see GetByIdAsync's
                // ocrExtractionHistoryLog comment for why this isn't gated to MigrationType.AutomatedOcr.
                // AutoMigrationStatus shares MigrationProcessingStatus's own values (Pending/
                // Processing/Completed/Failed/RetryPending), so the same display map applies.
                .Concat(ocrExtractionHistoryLog.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.Log_Date,
                    Activity = DisplayLogActivity(h.Log_Activity),
                    MigrationType = null,
                    Status = string.IsNullOrEmpty(h.AutoMigrationStatus) ? string.Empty : StatusDisplay.MigrationProcessingStatusToDisplay(h.AutoMigrationStatus),
                    PerformedBy = null,
                    Remarks = h.AutoMigrationLastFailureReason,
                }))
                .Concat(userActions.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.CreatedAt,
                    Activity = h.Action,
                    MigrationType = null,
                    Status = string.Empty,
                    PerformedBy = h.ByUsername,
                    Remarks = h.Remarks,
                }))
                // Spec: records from Manual Validation shown here too, when this Entry Record
                // originated from that page (see GetByIdAsync's manualValidationActions).
                .Concat(manualValidationActions.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.CreatedAt,
                    Activity = h.Action,
                    MigrationType = null,
                    Status = string.Empty,
                    PerformedBy = h.ByUsername,
                    Remarks = h.Remarks,
                }))
                .OrderByDescending(h => h.ActionDate)
                .ToArray(),
        };
    }

    // STEP 12 (2026-12-23, Migration Monitoring Title Record Display Consolidation) - a display-
    // only row DEDUP (never aggregation - Plan/Block/Lot are explicitly out of scope and stay
    // off MigrationTitleRecordDto entirely, per the client's own clarification): multiple physical
    // MigrationRecordTitle rows within this SAME MigrationRecord that are fully compatible on
    // every field this section displays collapse into one row. TitleType is fetched here purely
    // to use as part of the consolidation key (two rows sharing the same Title Number/Sequence but
    // a different, populated Title Type must NOT collapse) - it is never placed on
    // MigrationTitleRecordDto and never reaches either render path (Details.cshtml's server-
    // rendered table or migration-monitoring.js's client-rendered expand panel, both of which
    // consume this same TitleRecords list via MigrationDetailDto/the Expand action's JSON), so no
    // Title Type column is introduced anywhere. Purely a projection over the existing `titleRecords`
    // read already in hand - the underlying physical MigrationRecordTitle rows, Reprocess, Auto
    // Migration, and the external API payload construction all keep using the original,
    // unconsolidated collections elsewhere in this class; nothing here mutates or re-queries them.
    private static MigrationTitleRecordDto[] ConsolidateTitleRecordsForDisplay(
        IReadOnlyList<MigrationRecordTitle> titleRecords,
        MigrationRecord r,
        string alreadyAssociatedTitleValue,
        string newAssociationTitleValue)
    {
        var seenKeys = new HashSet<(string Title, string TitleType, string TitleSequence, string MigrationStatus, string TargetSystemValidation, string ReasonForFailing)>();
        var result = new List<MigrationTitleRecordDto>();

        foreach (var t in titleRecords.OrderBy(t => t.Id))
        {
            var migrationStatus = TitleLevelMigrationStatus(t.TitleTargetSystemValidation, alreadyAssociatedTitleValue, newAssociationTitleValue) ?? string.Empty;

            var key = (
                Title: (t.Title ?? string.Empty).Trim().ToUpperInvariant(),
                TitleType: t.TitleType?.ToString().Trim().ToUpperInvariant() ?? string.Empty,
                TitleSequence: (t.TitleSequence ?? string.Empty).Trim().ToUpperInvariant(),
                MigrationStatus: migrationStatus.Trim().ToUpperInvariant(),
                TargetSystemValidation: (t.TitleTargetSystemValidation ?? string.Empty).Trim().ToUpperInvariant(),
                ReasonForFailing: (r.LastFailureReason ?? string.Empty).Trim().ToUpperInvariant());

            if (!seenKeys.Add(key))
            {
                continue;
            }

            result.Add(new MigrationTitleRecordDto
            {
                Id = t.Id,
                Title = t.Title,
                TitleSequence = t.TitleSequence,
                MigrationType = r.MigrationType?.ToString(),
                MigrationStatus = migrationStatus,
                // Associated Title-level value ("Already Associated"/"Associated") - distinct from
                // r.TargetSystemValidation, which is this same record's Entry Record-level value
                // ("Existing"/"Not Existing").
                TargetSystemValidation = t.TitleTargetSystemValidation,
                ReasonForFailing = r.LastFailureReason,
            });
        }

        return result.ToArray();
    }

    private static string DisplayLogActivity(string activity) => activity switch
    {
        "I" => "Created",
        "U" => "Updated",
        "D" => "Deleted",
        _ => activity,
    };

    // Entry Record-level Target System Validation (spec: "Display Target System Validation Based
    // on Business Rules and Migration API Response", section 1). entryStatus == "Existing entry"
    // -> "Existing" is CONFIRMED (client-provided real API response, 2026-11-20) and hardcoded.
    // What entryStatus looks like for a brand-new entry has no confirmed sample yet - the value
    // shown for that case (TargetSystemValidation:EntryNewValue, default "Not Existing") is
    // configurable in appsettings.json rather than hardcoded, so the client's eventual confirmed
    // answer can be applied without a code change. Applied whenever entryStatus isn't the
    // confirmed "Existing entry" value (absent, blank, or anything else) - this is only called
    // after a successful API response that otherwise proves the migration ran.
    private string MapEntryTargetSystemValidation(string? entryStatus) =>
        string.Equals(entryStatus?.Trim(), "Existing entry", StringComparison.OrdinalIgnoreCase)
            ? "Existing"
            : _configuration["TargetSystemValidation:EntryNewValue"] ?? "Not Existing";

    // Associated Title-level Target System Validation, read directly from this same call's own
    // response (client-confirmed 2026-12-04 - see SdAutoConversionResponseDto.TitleStatus).
    // Matched by TitleSeq rather than assumed to be response.TitleStatus[0], since a grouped-by-
    // RangeEntryNumber call carries more than one entry here. Returns null (client bug report,
    // 2026-12-07: "do not assume successful association") when this record's own TitleSeq entry
    // exists but carries no usable Status - the caller must then preserve the title's previously
    // confirmed value rather than default to a first-time association guess.
    private string? MapTitleTargetSystemValidation(SdAutoConversionResponseDto response, decimal titleSeq)
    {
        var match = response.TitleStatus.FirstOrDefault(t => t.TitleSeq == titleSeq);
        if (!string.IsNullOrWhiteSpace(match?.Status))
        {
            return match.Status;
        }

        _logger.LogWarning(
            "CreateSDConversion response included a TitleStatus entry for TitleSeq {TitleSeq} with no usable Status - preserving its previously confirmed value.",
            titleSeq);
        return null;
    }

    // FileName is saved as whatever the SD Auto Conversion API itself returned for this image -
    // not the name we submitted, even though the API is free to alter it. Falls back to our own
    // submitted name only if the response omits fileName entirely. "document" is always a
    // pre-existing, already-tracked MigrationDocuments row - this only ever UPDATES it in place,
    // never inserts (client requirement, 2026-11-12).
    private static void UpsertMigrationDocument(MigrationDocument document, SdAutoConversionImageDto image)
    {
        document.FileName = !string.IsNullOrWhiteSpace(image.FileName) ? image.FileName : Path.GetFileName(document.SourceImagePath) ?? document.FileName;
        document.Status = image.Status == "Duplicate SD" ? MigrationDocumentStatus.DuplicateSd : MigrationDocumentStatus.Migrated;
        document.DestinationPath = image.DestinationPath;
        document.SizeBytes = image.SizeBytes;
        document.Sequence = image.Sequence;
        document.ReasonForFailing = null;
        // Supporting Document-level Target System Validation (spec section 3): Duplicate SD ->
        // Existing (already in PHILARIS-RD), Inserted -> Not Existing (migrated for the first
        // time).
        document.TargetSystemValidation = image.Status switch
        {
            "Duplicate SD" => "Existing",
            "Inserted" => "Not Existing",
            _ => null,
        };
    }

    // An "Others"/unclassified document the API itself reported "N/A" for (never actually filed
    // anywhere on PHILARIS-RD) - not a failure, so no ReasonForFailing, but nothing was really
    // filed either, so no DestinationPath/TargetSystemValidation.
    private static void UpsertNotApplicableDocument(MigrationDocument document, SdAutoConversionImageDto image)
    {
        document.FileName = !string.IsNullOrWhiteSpace(image.FileName) ? image.FileName : Path.GetFileName(document.SourceImagePath) ?? document.FileName;
        document.Status = MigrationDocumentStatus.NotApplicable;
        document.ReasonForFailing = null;
        document.DestinationPath = null;
        document.SizeBytes = image.SizeBytes;
        document.Sequence = image.Sequence;
        document.TargetSystemValidation = null;
    }

    // A document the API never recognized - Status = Failed, ReasonForFailing set - mirrors
    // SystemMigrationService.UpsertFailedMigrationDocument.
    private static void UpsertFailedMigrationDocument(MigrationDocument document, string reason)
    {
        document.Status = MigrationDocumentStatus.Failed;
        document.ReasonForFailing = Truncate(reason, 500);
        document.DestinationPath = null;
        document.SizeBytes = null;
        document.Sequence = null;
        // No recognized image status to map from - leave unassigned rather than guessing.
        document.TargetSystemValidation = null;
    }

    // Preserves the original supporting-document JSON under a "documents" property and adds the
    // API response under a separate "apiResponse" property (task section 5.3/9) - never discards
    // or restructures the original content. If the group's own block was already merged by a
    // previous attempt, only its "documents" portion is kept (the stale apiResponse is replaced,
    // not nested again).
    private static string MergeDocumentJsonWithApiResponse(string? existingDocumentJson, SdAutoConversionResponseDto response)
    {
        var originalDocumentsJson = ExtractOriginalDocumentsJson(existingDocumentJson);
        var documentsNode = string.IsNullOrWhiteSpace(originalDocumentsJson) ? null : JsonNode.Parse(originalDocumentsJson);

        var merged = new JsonObject
        {
            ["documents"] = documentsNode,
            ["apiResponse"] = JsonSerializer.SerializeToNode(response, JsonOptions),
        };

        return merged.ToJsonString(JsonOptions);
    }

    // A submission group's own Document_Json block starts out as a plain array (the verbatim copy
    // of ManualValidationRequests.DocumentsJson made on "Ready for Migration"). The first
    // successful/attempted API call wraps it into { documents: [...], apiResponse: {...} } (see
    // MergeDocumentJsonWithApiResponse) - any later read of "the original documents array" (a
    // retry's request-building, or a later merge) must handle both shapes, never assuming which one
    // is currently stored.
    private static string? ExtractOriginalDocumentsJson(string? documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson))
        {
            return documentJson;
        }

        var parsed = JsonNode.Parse(documentJson);
        return parsed is JsonObject obj && obj.TryGetPropertyValue("documents", out var docsProp)
            ? docsProp?.ToJsonString(JsonOptions)
            : documentJson;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
