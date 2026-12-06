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
        // Redesigned 2026-12-05 (client requirement: storage must match reality - one
        // MigrationRecords row per Entry Number submission, not per Title Sequence): every Title
        // sharing this Entry Number already lives nested under this ONE row's own Instances/Titles -
        // no more cross-row GroupBy/representative-row machinery needed here.
        var query = _context.MigrationRecords.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.RdCode))
        {
            query = query.Where(r => r.RdCode == request.RdCode);
        }

        if (!string.IsNullOrWhiteSpace(request.RequestNumber))
        {
            var term = request.RequestNumber.Trim().ToLower();
            query = query.Where(r => r.Instances.Any(i => i.Titles.Any(t => t.RequestNumber.ToLower().Contains(term))));
        }

        if (!string.IsNullOrWhiteSpace(request.EntryNumbersCsv))
        {
            var term = request.EntryNumbersCsv.Trim().ToLower();
            query = query.Where(r => r.Instances.Any(i => i.EntryNumbersCsv != null && i.EntryNumbersCsv.ToLower().Contains(term)));
        }

        // Title Number is searched through this record's own nested Titles now (2026-12-05) - every
        // Title sharing this row's Entry Number already lives here, so this no longer needs a
        // cross-row EXISTS query against sibling MigrationRecords rows.
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var term = request.Title.Trim().ToLower();
            query = query.Where(r => r.Instances.Any(i => i.Titles.Any(t => t.Title != null && t.Title.ToLower().Contains(term))));
        }

        // Filters by the same consolidated status values ConsolidatedMigrationStatus computes
        // for display (Index.cshtml's dropdown offers exactly these literal strings) - expressed
        // directly as a SQL-translatable Where over the Instances/Titles navigations (2026-12-05 -
        // ProcessingStatus/MigrationStatus no longer live directly on MigrationRecords), matching
        // "at least one Instance/Title of this record satisfies the bucket" semantics.
        query = request.MigrationStatus switch
        {
            "Migrating" => query.Where(r => r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Processing)),
            // "Migrated" excludes the Failed/All-Duplicate cases below and the Existing-entry case
            // (client spec, items b/c/d, 2026-12-04: a completed record whose Target System
            // Validation is "Existing" displays as "N/A" instead, and one with SdStatus Failed
            // displays as "Failed Migration" regardless of Target System Validation) - all are
            // their own distinct filter values now, matching what the column actually displays.
            "Migrated" => query.Where(r =>
                (r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Completed) && r.SdStatus != SupportingDocumentStatus.AllDuplicate && r.SdStatus != SupportingDocumentStatus.Failed && r.TargetSystemValidation != "Existing") ||
                r.Instances.Any(i => i.ProcessingStatus == null && i.Titles.Any(t => t.MigrationStatus == MigrationStatus.MigratedToExisting || t.MigrationStatus == MigrationStatus.MigratedAsNew))),
            "All Duplicate" => query.Where(r =>
                r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Completed) && r.SdStatus == SupportingDocumentStatus.AllDuplicate),
            // Client spec, item (d), 2026-12-04: also matches a Completed record whose SdStatus is
            // Failed (a document-level failure at any applicable level), not just the pre-existing
            // whole-call Failed/RetryPending case - regardless of Target System Validation.
            "Failed Migration" => query.Where(r =>
                r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Failed || i.ProcessingStatus == MigrationProcessingStatus.RetryPending)
                || (r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Completed) && r.SdStatus == SupportingDocumentStatus.Failed)),
            "Ready for Migration" => query.Where(r =>
                r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Pending) ||
                r.Instances.Any(i => i.ProcessingStatus == null && i.Titles.Any(t => t.MigrationStatus == MigrationStatus.ReadyForMigration))),
            // Client spec, item (b), 2026-12-04: also matches a completed record whose Target
            // System Validation is "Existing" (no migration was actually required), not just the
            // pre-existing "never attempted at all" case - excluding SdStatus Failed, which now
            // takes priority and filters under "Failed Migration" instead.
            "N/A" => query.Where(r =>
                (r.Instances.Any(i => i.ProcessingStatus == MigrationProcessingStatus.Completed) && r.SdStatus != SupportingDocumentStatus.AllDuplicate && r.SdStatus != SupportingDocumentStatus.Failed && r.TargetSystemValidation == "Existing") ||
                r.Instances.Any(i => i.ProcessingStatus == null && i.Titles.Any(t => t.MigrationStatus == null))),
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
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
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
        var representative = PickRepresentativeTitle(r);
        var repInstance = representative.Instance;
        var repTitle = representative.Title;
        var consolidatedStatus = ConsolidatedMigrationStatus(repInstance.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, repTitle.MigrationStatus);
        return new()
        {
            Id = r.Id,
            RequestNumber = repTitle.RequestNumber,
            MigrationDate = r.MigrationDate,
            RdCode = r.RdCode,
            RdName = r.RdName,
            EntryNumbersCsv = repInstance.EntryNumbersCsv,
            Title = repTitle.Title,
            TitleType = repTitle.TitleType?.ToString(),
            MigrationStatus = consolidatedStatus,
            SdStatus = r.SdStatus?.ToString() ?? string.Empty,
            MigratedTo = repInstance.MigratedToRdName ?? string.Empty,
            MigrationType = r.MigrationType?.ToString(),
            ProcessedBy = r.ProcessedByUsername,
            RangeEntryNumber = NormalizeEntryNumberRange(r.RangeEntryNumber),
            EntryNumberRangeCsv = NormalizeEntryNumberRange(r.EntryNumberRangeCsv),
            ReasonForFailing = repInstance.LastFailureReason,
            TargetSystemValidation = r.TargetSystemValidation,
            TargetSystemActivationStatus = repInstance.TargetSystemActivationStatus,
            // Keyed off the consolidated display status (client requirement, 2026-11-27), not the
            // raw ProcessingStatus enum - "Ready for Migration" has two underlying paths
            // (ProcessingStatus = Pending, the legacy System-Migration one; or ProcessingStatus =
            // null with MigrationStatus = ReadyForMigration, every freshly-generated
            // Entry-Number-Range x Title-Sequence combination from Manual Validation) and both must
            // disable View/Reprocess identically - there is no "Initiate Migration" button left
            // anywhere on this page for a human to act on either one from here.
            CanView = consolidatedStatus is not ("Ready for Migration" or "Migrating"),
            // Also true when SdStatus is Failed (changed 2026-12-01) - see Details.cshtml's
            // canReprocess for why: a record already showing "Migrated" (partial document
            // success) can still have a document that needs retrying.
            CanReprocess = repInstance.ProcessingStatus is MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending
                || r.SdStatus == SupportingDocumentStatus.Failed,
        };
    }

    // Picks ONE representative (Instance, Title) pair for a record - the lowest-Id Title across
    // every Instance this record owns (2026-12-05 redesign: a record can now carry more than one
    // Instance/Title, since Titles sharing an Entry Number but NOT the same EntryNumbersCsv value
    // land in separate processing instances). Mirrors the old "lowest Id row in the group"
    // representative-row convention this replaces - every field read off the representative here
    // (RequestNumber/Title/TitleType/EntryNumbersCsv/ProcessingStatus/etc.) is the same kind of
    // single-value stand-in the List/Details pages already showed before this redesign. Requires
    // r.Instances (and each instance's own Titles) to already be loaded.
    private static (MigrationRecordInstance Instance, MigrationRecordTitle Title) PickRepresentativeTitle(MigrationRecord r) =>
        r.Instances
            .SelectMany(i => i.Titles.Select(t => (Instance: i, Title: t)))
            .OrderBy(x => x.Title.Id)
            .First();

    // Consolidated Migration Status (spec: Migration Monitoring page) - every Entry Record (and
    // each Associated Title Record sibling, which is the same entity) displays exactly one of 5
    // values, replacing the raw ProcessingStatus/MigrationStatus enum text this used to show
    // directly (e.g. "RetryPending"/"Migrated to Existing Title/Entry Record" never actually
    // appear to the user now - only this consolidated set does). This is presentation-only: the
    // underlying MigrationStatus/MigrationProcessingStatus enums and their own StatusDisplay maps
    // are unchanged and still drive DB storage (MigrationRecordTitleConfiguration's HasConversion)
    // and the Action History table's per-row status text.
    //
    // Redesigned 2026-12-05: ProcessingStatus now lives on MigrationRecordInstance and
    // MigrationStatus on MigrationRecordTitle, so a record-level convenience overload picks one
    // representative (Instance, Title) pair - see PickRepresentativeTitle.
    private static string ConsolidatedMigrationStatus(MigrationRecord r)
    {
        var representative = PickRepresentativeTitle(r);
        return ConsolidatedMigrationStatus(representative.Instance.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, representative.Title.MigrationStatus);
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

    // Title-level Migration Status (client spec, 2026-12-03): a distinct, 3-value set - unlike
    // the Entry-level ConsolidatedMigrationStatus above (6 values, including "All Duplicate" and
    // "Ready for Migration"), this column only ever shows N/A/Migrated/Failed Migration. "Already
    // Associated" (ComputeTitleTargetSystemValidationAsync, computed from DCT's own migration
    // history and independent of this record's own SdStatus/"All Duplicate" outcome) maps
    // directly to spec item (a): "N/A - Title Record is already associated with the target Entry
    // Record." Returns null (rendered as "—") while the record hasn't reached a Completed/Failed
    // outcome yet - the spec defines no value for that case.
    //
    // Redesigned 2026-12-05: parameterized over the owning Instance's ProcessingStatus and this
    // Title's own MigrationStatus/TitleTargetSystemValidation, rather than reading them off one
    // combined MigrationRecord row.
    private static string? TitleLevelMigrationStatus(MigrationProcessingStatus? processingStatus, MigrationStatus? migrationStatus, string? titleTargetSystemValidation, string alreadyAssociatedValue)
    {
        if (titleTargetSystemValidation == alreadyAssociatedValue)
        {
            return "N/A";
        }

        if (processingStatus.HasValue)
        {
            return processingStatus.Value switch
            {
                MigrationProcessingStatus.Completed => "Migrated",
                MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending => "Failed Migration",
                _ => null,
            };
        }

        return migrationStatus switch
        {
            MigrationStatus.MigratedToExisting or MigrationStatus.MigratedAsNew => "Migrated",
            _ => null,
        };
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
            .Include(r => r.Instances).ThenInclude(i => i.Documents).ThenInclude(d => d.CodeLookup)
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // Associated Title Records (redesigned 2026-12-05): every Title sharing this Entry Number
        // already lives nested under THIS ONE row's own Instances - no more cross-row query against
        // sibling MigrationRecords rows (every row used to represent a single Title Sequence; now
        // one row represents the whole Entry Number submission). Only a Title that's actually been
        // attempted belongs here (client bug report, 2026-12-01: a combination not yet sent was
        // shown next to one that had already migrated) - excluded via the same ConsolidatedMigrationStatus
        // bucketing, now evaluated per-Title against its own owning Instance. Sorted by Title
        // Sequence (numerically where it parses as a number, non-numeric/blank values last) rather
        // than insertion order - TitleSequence is a free-text NVARCHAR column, so this can't be
        // translated to SQL and is applied after materializing the (already small) set.
        var titleRecords = record.Instances
            .SelectMany(i => i.Titles.Select(t => (Instance: i, Title: t)))
            .Where(x => ConsolidatedMigrationStatus(x.Instance.ProcessingStatus, record.SdStatus, record.TargetSystemValidation, x.Title.MigrationStatus) != "Ready for Migration")
            .OrderBy(x => decimal.TryParse(x.Title.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var seq) ? seq : decimal.MaxValue)
            .ThenBy(x => x.Title.TitleSequence)
            .ToList();

        // Action History (redesigned 2026-12-05): merges THREE trigger-based audit trails now that
        // the old single MigrationRecords row's mutable columns are split across MigrationRecords
        // (parent-level), MigrationRecordInstances (per processing instance) and MigrationRecordTitles
        // (per Title) - each got its own _Log table/triggers in this same redesign (see
        // DBChanges/dct_sd_main.sql Section 23). There is only ONE real MigrationRecords row now, so
        // this no longer needs the old "batchMemberIds" cross-sibling-row aggregation - this row's own
        // Id, and the Ids of its own Instances/Titles, are already everything.
        var instanceIds = record.Instances.Select(i => i.Id).ToList();
        var recordHistoryLog = await _context.MigrationRecordLogEntries.AsNoTracking()
            .Where(h => h.Id == record.Id)
            .ToListAsync(cancellationToken);
        var instanceHistoryLog = await _context.MigrationRecordInstanceLogEntries.AsNoTracking()
            .Where(h => h.MigrationRecordId == record.Id)
            .ToListAsync(cancellationToken);
        var titleHistoryLog = await _context.MigrationRecordTitleLogEntries.AsNoTracking()
            .Where(h => h.MigrationRecordInstanceId.HasValue && instanceIds.Contains(h.MigrationRecordInstanceId.Value))
            .ToListAsync(cancellationToken);

        // Automated-migration trail (OcrAutoMigrationHostedService) - shown regardless of this
        // record's own MigrationType, since a Manual-Validation-origin Title can still trace back to
        // an OcrExtractionRecord (every FetchRun/OCR-extracted Title does) just as much as an
        // AutomatedOcr-origin one does; naturally empty when no Title under this record carries one.
        var ocrExtractionRecordIds = record.Instances
            .SelectMany(i => i.Titles.Select(t => t.OcrExtractionRecordId))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        var ocrExtractionHistoryLog = ocrExtractionRecordIds.Count == 0
            ? new List<OcrExtractionRecordLogEntry>()
            : await _context.OcrExtractionRecordLogEntries.AsNoTracking()
                .Where(h => h.Id.HasValue && ocrExtractionRecordIds.Contains(h.Id.Value))
                .ToListAsync(cancellationToken);

        var isTargetRdNotIdentified = await IsTargetRdNotIdentifiedAsync(record.RdCode, cancellationToken);
        var representative = PickRepresentativeTitle(record);
        // Keyed directly on RD Code resolution now (not ProcessingStatus - there is no more batch
        // queue distinguishing "resolved, auto-queued" from "unresolved, null"; every
        // System-Migration row starts at ProcessingStatus = null regardless, same as a
        // Manual-Validation row). ProcessingStatus is still checked here (mirroring
        // MarkReadyForMigrationAsync's own guard, via the representative Instance - every legacy
        // SystemMigration-origin record has exactly one Instance/Title, see the backfill script's
        // "MigrationBatchId IS NULL = singleton group" rule) so a record that has already entered
        // the queue/been processed never shows "Ready for Migration" again, even in the edge case
        // where its RD Code's CodeLookup is later deactivated.
        var canMarkReadyForMigration = record.MigrationType == MigrationType.SystemMigration
            && representative.Instance.ProcessingStatus is null
            && isTargetRdNotIdentified;

        var consolidatedStatus = ConsolidatedMigrationStatus(representative.Instance.ProcessingStatus, record.SdStatus, record.TargetSystemValidation, representative.Title.MigrationStatus);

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
        // is simply "this record has at least one document that's still correctable", now checked
        // across every one of this record's own Instances (2026-12-05 - documents moved from the
        // old single MigrationRecord row onto MigrationRecordInstances).
        var canReadyForMigrationSystem = record.MigrationType == MigrationType.AutomatedOcr
            && record.Instances.Any(i => i.Documents.Any(d => d.CodeLookupId is null
                || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                    or MigrationDocumentStatus.DuplicateSd
                    or MigrationDocumentStatus.InsertedAsNew
                    or MigrationDocumentStatus.ConfirmedDuplicate))));

        // Action History (spec section 10): merges the trigger-based audit trails above (system-level
        // processing transitions) with user-initiated actions (Save / Insert as New Image / Confirm
        // Duplicate / Ready for Migration), written via the generic RecordHistory mechanism exactly
        // like Manual Validation already does. Scoped to this row's own Id now (2026-12-05) - there is
        // only one real MigrationRecords row per Entry Number submission, so there are no more sibling
        // rows' own history to pool in here.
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
            var requestNumbers = record.Instances.SelectMany(i => i.Titles.Select(t => t.RequestNumber)).Distinct().ToList();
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
        return MapToDetail(record, representative, titleRecords, recordHistoryLog, instanceHistoryLog, titleHistoryLog, ocrExtractionHistoryLog, isTargetRdNotIdentified, canMarkReadyForMigration, canTriggerReadyForMigration, canReadyForMigrationSystem, userActions, manualValidationActions, alreadyAssociatedTitleValue);
    }

    // Streams a supporting document's image straight from disk. Prefers StagedImagePath - this
    // migration attempt's own private copy under the PHILARIS-RD staging folder - falling back to
    // SourceImagePath only if staging never happened (e.g. MigrationStaging:RootPath not
    // configured). documentId + migrationId are both checked together so a document can only ever
    // be resolved against the Entry Record it actually belongs to (via its owning Instance, since
    // MigrationDocuments no longer points directly at MigrationRecords - 2026-12-05). There is no
    // equivalent local path for the PHILARIS-RD (target) side - DestinationPath is a path on that
    // external system, which this app has no filesystem access to; only the source/staged image can
    // be served.
    public async Task<string?> GetDocumentImagePathAsync(int migrationId, int documentId, CancellationToken cancellationToken = default)
    {
        var paths = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.Id == documentId && d.MigrationRecordInstance.MigrationRecordId == migrationId)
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
            .Where(d => d.Id == documentId && d.MigrationRecordInstance.MigrationRecordId == migrationId && d.Status == MigrationDocumentStatus.DuplicateSd)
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
    // Redesigned 2026-12-05 - this is now the sole entry point for initiating migration (the old
    // InitiateMigrationGroupAsync/ProcessEntryNumbersSequentiallyAsync's own per-id grouping-by-
    // (RdCode, RangeEntryNumber) collapses away entirely): `id` identifies ONE MigrationRecords row,
    // which already carries every Title/Instance sharing that Entry Number - there is no more
    // cross-row grouping to do here. Claims every one of this record's own Instances that is
    // currently eligible (ProcessingStatus null or RetryPending) in one atomic ExecuteUpdateAsync,
    // then hands the whole claimed set to ProcessMigrationGroupAsync together - a record with a
    // single Instance (the common case) behaves exactly like the pre-redesign single-record method.
    public async Task InitiateMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords.AsNoTracking()
            .Include(r => r.Instances)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        if (!record.Instances.Any(i => i.ProcessingStatus is null or MigrationProcessingStatus.RetryPending))
        {
            throw new ConflictException("This Entry Record is already being migrated or has already completed.");
        }

        // Atomic claim via EF Core's ExecuteUpdateAsync, so the comparison goes through the real
        // MigrationProcessingStatus enum rather than a hand-written string literal (ProcessingStatus
        // is stored as its display text, e.g. "Retry Pending" with a space - a literal 'RetryPending'
        // would silently never match). Prevents two near-simultaneous clicks on this button from
        // both calling the external API for the same Entry Record. An external HTTP call must not
        // hold a DB transaction open while it runs, so the claim is its own statement/SaveChanges,
        // not wrapped around the API call.
        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecordInstances
            .Where(i => i.MigrationRecordId == id && (i.ProcessingStatus == null || i.ProcessingStatus == MigrationProcessingStatus.RetryPending))
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(i => i.ProcessingStartedAt, claimedAt)
                .SetProperty(i => i.LastAttemptAt, claimedAt)
                .SetProperty(i => i.AttemptCount, i => i.AttemptCount + 1)
                // Cleared on every new attempt (not just on success) - otherwise a retry's own
                // "Processing" log row still shows the PREVIOUS attempt's failure message, since
                // this column isn't touched again until/unless this attempt itself fails too.
                .SetProperty(i => i.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            throw new ConflictException("This Entry Record is already being migrated or has already completed.");
        }

        var tracked = await _context.MigrationRecords
            .Include(r => r.Instances).ThenInclude(i => i.Documents)
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
            .FirstAsync(r => r.Id == id, cancellationToken);

        await ProcessMigrationGroupAsync(tracked, isExplicitReprocess: false, cancellationToken);
    }

    // Drives migration for every entry number a single Manual Validation "Ready for Migration"
    // confirm just created (client requirement, 2026-11-27: each entry number is submitted to the
    // external API individually and sequentially - never in parallel, never as one combined
    // request - and one entry failing must never stop the others). Called from a background work
    // item enqueued by ManualValidationController.ReadyForMigration via IBackgroundTaskQueue, so
    // this never runs on the request thread and the user's Confirm click returns immediately.
    //
    // Simplified 2026-12-05: one MigrationRecords row now IS one Entry Number submission (no more
    // "siblings sharing (RdCode, RangeEntryNumber)" to group by id - every Title under that Entry
    // Number already lives nested inside the ONE row InitiateMigrationAsync(id) addresses) - this is
    // now a plain sequential loop over the given ids, each going through the same
    // InitiateMigrationAsync/ProcessMigrationGroupAsync path a manual click used to use. Its atomic
    // claim already makes a second call for the same id a safe no-op, so this loop needs no
    // additional duplicate-prevention of its own. InitiateMigrationAsync only ever throws BEFORE
    // that claim (NotFoundException, or ConflictException if something else already claimed it) -
    // everything after the claim is caught internally by ProcessMigrationGroupAsync and always
    // leaves every claimed Instance in a terminal/retryable status with its own LastFailureReason
    // set. A pre-claim throw does NOT update the record at all, so one is recorded here (guarded to
    // never clobber a status InitiateMigrationAsync itself already set) - otherwise that entry would
    // sit at ProcessingStatus = null forever with no failure reason shown anywhere on Migration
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
                await _context.MigrationRecordInstances
                    .Where(i => i.MigrationRecordId == id && i.ProcessingStatus == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.ProcessingStatus, MigrationProcessingStatus.Failed)
                        .SetProperty(i => i.LastFailureReason, Truncate(ex.Message, 500))
                        .SetProperty(i => i.LastAttemptAt, DateTime.UtcNow)
                        .SetProperty(i => i.AttemptCount, i => i.AttemptCount + 1),
                        cancellationToken);
            }
        }
    }

    // Shared by InitiateMigrationAsync and ReprocessAsync - every Instance in `record.Instances`
    // that is currently ProcessingStatus = Processing must already be claimed by the caller before
    // this is called; this only does the actual submit-and-process-response work and the
    // Processing -> terminal-status transition.
    //
    // Redesigned 2026-12-05: "trackedGroup" (the old flat list of sibling MigrationRecord rows
    // sharing one (RdCode, RangeEntryNumber)) collapses to a single MigrationRecord whose own
    // Instances ARE what the old code had to recompute via an EntryNumbersCsv GroupBy every time -
    // they're already partitioned in storage now, one row per distinct EntryNumbersCsv "processing
    // instance" actually seen at creation time (ManualValidationService.MarkReadyForMigrationAsync /
    // CreateMigrationRecordsForOcrExtractionGroupAsync). Every Instance's own Documents are shared by
    // every Title in that Instance (no duplication), submitted together in the SAME single
    // CreateSDConversion call this Entry Number's OTHER Instances (if any) also go out in - matching
    // exactly what the external API already receives per real submission.
    //
    // isExplicitReprocess suppresses this method's own "Attempt N completed successfully"
    // auto-logging (below) when the caller is ReprocessAsync, which always writes its own
    // "Reprocess Migration" entry (with the user's actual remarks) right after this returns -
    // without the flag, a Reprocess click would log two separate "Reprocess Migration" entries for
    // the same action.
    private async Task ProcessMigrationGroupAsync(MigrationRecord record, bool isExplicitReprocess, CancellationToken cancellationToken)
    {
        var claimedInstances = record.Instances.Where(i => i.ProcessingStatus == MigrationProcessingStatus.Processing).ToList();
        if (claimedInstances.Count == 0)
        {
            // Nothing was actually claimed (defensive only - the caller's own atomic claim already
            // guarantees at least one Instance is Processing whenever `claimed > 0`).
            return;
        }

        // Validate each claimed Instance independently - one with no documents, or an unparseable
        // Title Sequence on one of its own Titles, is marked Failed and excluded from this group's
        // own API call, without blocking any OTHER Instance under this same Entry Record from being
        // submitted together.
        var validInstances = new List<(MigrationRecordInstance Instance, List<(MigrationRecordTitle Title, decimal TitleSeq)> Titles, List<MigrationDocument> DocumentsToSubmit)>();
        foreach (var instance in claimedInstances)
        {
            if (instance.Documents.Count == 0)
            {
                instance.ProcessingStatus = MigrationProcessingStatus.Failed;
                instance.LastFailureReason = "No supporting documents found for this Entry Record.";
                continue;
            }

            var parsedTitles = new List<(MigrationRecordTitle, decimal)>();
            var titleSeqOk = true;
            foreach (var title in instance.Titles.OrderBy(t => t.Id))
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
                instance.ProcessingStatus = MigrationProcessingStatus.Failed;
                instance.LastFailureReason = "Title Sequence is missing or invalid for this Entry Record.";
                continue;
            }

            // Changed 2026-12-01: a document still classified "Others" (CodeLookupId == null) is
            // now submitted to the SD Auto Conversion API too, same as any classified document -
            // sent with DocumentId = d.DocumentName (the literal "OTHERS" marker). Still excludes
            // anything already resolved by a PRIOR attempt (Migrated/DuplicateSd/InsertedAsNew/
            // ConfirmedDuplicate) - a Reprocess only resubmits documents still Pending (never
            // attempted) or Failed (missing/unrecognized last time).
            var documentsToSubmit = instance.Documents
                .OrderBy(d => d.Id)
                .Where(d => d.Status is MigrationDocumentStatus.Pending or MigrationDocumentStatus.Failed)
                .ToList();

            validInstances.Add((instance, parsedTitles, documentsToSubmit));
        }

        if (validInstances.Count != claimedInstances.Count)
        {
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (validInstances.Count == 0)
        {
            return;
        }

        try
        {
            // Local staging copy (client requirement, 2026-12-05) - runs once per Instance, over
            // EVERY document it holds (not just DocumentsToSubmit) - so an "Others" document gets
            // its own staged copy too, even though it's excluded from the actual API request.
            // Shares the SAME physical (RdCode, RangeEntryNumber) folder across every Instance under
            // this record (StageSupportingDocumentImages' own collision-disambiguation already
            // handles two different Instances' documents coincidentally sharing a filename). Runs
            // before the API call so a staging failure (e.g. network share unreachable) is caught by
            // this method's own outer catch below and treated exactly like an API failure
            // (RetryPending, retryable via Reprocess).
            foreach (var (instance, _, _) in validInstances)
            {
                var allDocs = instance.Documents.OrderBy(d => d.Id).ToList();
                var stagedPaths = StageSupportingDocumentImages(record.RdCode, record.RangeEntryNumber ?? string.Empty, allDocs);
                for (var i = 0; i < allDocs.Count && i < stagedPaths.Count; i++)
                {
                    allDocs[i].StagedImagePath = stagedPaths[i];
                }

                instance.DocumentJson = SyncDocumentJsonFromDocuments(instance.DocumentJson, allDocs);
            }

            // The one, combined list actually sent to the API - every Instance's own documents,
            // concatenated in Instance order. This is what makes the request carry every genuinely
            // distinct document set under this Entry Number, not just one Instance's.
            var documentsToSubmit = validInstances.SelectMany(x => x.DocumentsToSubmit).ToList();

            if (documentsToSubmit.Count == 0)
            {
                // Nothing left eligible to resubmit (every document already resolved from a prior
                // attempt) - defensive only, since the per-Instance filter above already excludes an
                // empty-documents Instance, and Reprocess itself is only reachable while something is
                // still Pending/Failed. No API call to make here; just leave every document exactly
                // as it already is.
                var finalizedAt = DateTime.UtcNow;
                foreach (var (instance, titles, _) in validInstances)
                {
                    instance.ProcessingStatus = MigrationProcessingStatus.Completed;
                    instance.ProcessingCompletedAt = finalizedAt;
                    instance.MigratedToRdName = record.RdName;
                    instance.TargetSystemActivationStatus = "Activated";
                    // No fresh API response exists in this no-call branch to read a per-title
                    // status from (see MapTitleTargetSystemValidation, used in the branch below
                    // that actually calls the API) - falls back to DCT's own migration-history
                    // check instead.
                    foreach (var (title, _) in titles)
                    {
                        title.TitleTargetSystemValidation = await ComputeTitleTargetSystemValidationAsync(record, title, cancellationToken);
                    }
                }

                await _context.SaveChangesAsync(cancellationToken);
                await RecalculateSupportingDocumentStatusAsync(record.Id, cancellationToken);

                foreach (var requestNumber in validInstances.SelectMany(x => x.Titles.Select(t => t.Title.RequestNumber)).Distinct())
                {
                    await MarkManualValidationRequestMigratedIfCompleteAsync(requestNumber, cancellationToken);
                }

                return;
            }

            var request = new SdAutoConversionRequest
            {
                RdCode = record.RdCode,
                // One entry per Title across every valid Instance under this Entry Number
                // (client-confirmed request shape, 2026-12-04).
                TitleSeq = validInstances.SelectMany(x => x.Titles.Select(t => t.TitleSeq)).ToList(),
                // RangeEntryNumber (corrected 2026-11-27), not EntryNumbersCsv - the latter is the
                // preserved, display-only original Entry Number CSV and must never reach the
                // external API.
                EntryNumber = record.RangeEntryNumber ?? string.Empty,
                // StagedImagePath (the local PHILARIS-RD staging copy, set just above) in
                // preference to SourceImagePath - this attempt's own private copy, never the
                // shared original (client requirement, 2026-12-05).
                SupportingDocuments = documentsToSubmit
                    .Select(d => new SdAutoConversionDocumentRequest
                    {
                        DocumentId = d.DocumentName,
                        ImagePath = d.StagedImagePath ?? d.SourceImagePath!,
                    })
                    .ToList(),
            };

            var result = await _sdAutoConversionClient.CreateSdConversionAsync(request, cancellationToken);
            var now = DateTime.UtcNow;
            // Shared across the whole record now (2026-12-05) - confirmed set identically across
            // every Title/Instance under one real API call, so it belongs on the parent row.
            record.ApiResponseJson = result.RawResponseJson;
            record.ApiResponseAt = now;

            if (!result.IsSuccess || result.Response is null)
            {
                // Section 5.5: never overwrite Document_Json with an empty/invalid response -
                // leave it exactly as it was.
                foreach (var (instance, _, _) in validInstances)
                {
                    instance.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                    instance.LastFailureReason = Truncate(result.ErrorMessage ?? "The SD Auto Conversion service returned an unexpected empty response.", 500);
                    instance.TargetSystemActivationStatus = "Not Activated";
                }

                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            // Entry Record Target System Validation (spec: "Display Target System Validation Based
            // on Business Rules and Migration API Response") - comes from this same successful
            // response, regardless of whether every submitted document ends up recognized below,
            // so it's set unconditionally here rather than only on a fully-Completed outcome. One
            // shared value for the whole record, since every Instance under it shares one Entry
            // Number and one response.
            record.TargetSystemValidation = MapEntryTargetSystemValidation(result.Response.EntryStatus);

            // Positional correlation - same rationale as the former SystemMigrationService
            // .ProcessOneAsync (the API's documentId/sequence are not reliable per-item keys).
            // documentsToSubmit[i] <-> request.SupportingDocuments[i] <-> images[i], same order as
            // submitted (Instance by Instance, in the same order they were concatenated above).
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
            // a complete wipeout (recognizedCount == 0) still counts as this Instance's own attempt
            // failing outright. recognizedCount/missingOrUnrecognized are computed PER INSTANCE, from
            // that Instance's own slice of images - two Instances under the same record can
            // genuinely submit different documents and get genuinely different outcomes.
            var offset = 0;
            foreach (var (instance, titles, instanceDocumentsToSubmit) in validInstances)
            {
                var count = instanceDocumentsToSubmit.Count;
                var ownImages = images.Skip(offset).Take(count).ToList();
                offset += count;

                var recognizedCount = 0;
                var missingOrUnrecognized = new List<string>();
                for (var i = 0; i < instanceDocumentsToSubmit.Count; i++)
                {
                    var submitted = instanceDocumentsToSubmit[i];
                    var image = i < ownImages.Count ? ownImages[i] : null;

                    // An "Others"/unclassified document (sent with DocumentId "OTHERS") is expected
                    // to come back with Status "N/A" rather than Inserted/Duplicate SD, since the
                    // API never actually filed it anywhere - this is a genuine, expected outcome,
                    // not a failure.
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

                for (var i = 0; i < instanceDocumentsToSubmit.Count; i++)
                {
                    var document = instanceDocumentsToSubmit[i];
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

                // Section 5.3: merge the API response into the same Document_Json column,
                // preserving the original supporting-document information rather than overwriting
                // it. Each Instance keeps its own DocumentJson column, now updated from the same
                // shared response (the full response, same as before - this column is a raw audit
                // copy, not filtered per Instance). Re-synced against the current StagedImagePath
                // values first (the staging loop above already did this once before the API call;
                // this just re-applies it in case anything changed, then wraps with the latest
                // apiResponse).
                var synced = SyncDocumentJsonFromDocuments(instance.DocumentJson, instance.Documents.OrderBy(d => d.Id).ToList());
                instance.DocumentJson = MergeDocumentJsonWithApiResponse(synced, result.Response);

                if (recognizedCount > 0)
                {
                    instance.ProcessingStatus = MigrationProcessingStatus.Completed;
                    instance.ProcessingCompletedAt = now;
                    instance.MigratedToRdName = record.RdName;
                    instance.TargetSystemActivationStatus = "Activated";
                    // Looked up per Title by its own TitleSeq, not assumed to be TitleStatus[0] -
                    // an Instance can carry more than one Title (client-confirmed, 2026-12-04).
                    foreach (var (title, titleSeq) in titles)
                    {
                        title.TitleTargetSystemValidation = MapTitleTargetSystemValidation(result.Response, titleSeq);
                    }

                    instance.LastFailureReason = recognizedCount < instanceDocumentsToSubmit.Count
                        ? Truncate(
                            $"{missingOrUnrecognized.Count} of {instanceDocumentsToSubmit.Count} supporting document(s) missing or unrecognized in the API response: {string.Join(", ", missingOrUnrecognized)}",
                            500)
                        : null;
                }
                else
                {
                    instance.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                    instance.LastFailureReason = Truncate(
                        $"{missingOrUnrecognized.Count} of {instanceDocumentsToSubmit.Count} supporting document(s) missing or unrecognized in the API response: {string.Join(", ", missingOrUnrecognized)}",
                        500);
                    instance.TargetSystemActivationStatus = "Not Activated";
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            await RecalculateSupportingDocumentStatusAsync(record.Id, cancellationToken);

            // No longer gated on a single shared ProcessingStatus (2026-12-05) - ProcessingStatus
            // can genuinely differ across Instances within the same record, so calling this per
            // distinct RequestNumber unconditionally is safe and correct either way: it re-queries
            // the database itself for whether EVERY MigrationRecordTitle under that RequestNumber is
            // actually Completed (see MarkManualValidationRequestMigratedIfCompleteAsync), exactly
            // as the no-call branch above already does unconditionally.
            foreach (var requestNumber in validInstances.SelectMany(x => x.Titles.Select(t => t.Title.RequestNumber)).Distinct())
            {
                await MarkManualValidationRequestMigratedIfCompleteAsync(requestNumber, cancellationToken);
            }

            // Reprocess Migration (spec section 10.2) - re-clicking Initiate Migration on a record
            // that already failed at least once IS that reprocess attempt, so it's logged under
            // that name specifically when this isn't the first attempt. Suppressed for
            // ReprocessAsync's own explicit Reprocess action, which writes its own RecordHistory
            // entry separately. One entry per attempted Instance that completed (2026-12-05 - the
            // old "one entry per MigrationRecords.Id" model no longer applies, since there's only
            // one real row now; RecordId is always record.Id).
            if (!isExplicitReprocess)
            {
                var loggedAny = false;
                foreach (var (instance, _, _) in validInstances)
                {
                    if (instance.AttemptCount > 1 && instance.ProcessingStatus == MigrationProcessingStatus.Completed)
                    {
                        var reprocessDisplayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
                        var refNo = instance.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
                        _context.RecordHistory.Add(new RecordHistory
                        {
                            TableName = RecordHistoryTables.MigrationRecords,
                            RecordId = record.Id,
                            RefNo = refNo,
                            Action = "Reprocess Migration",
                            Remarks = $"Attempt {instance.AttemptCount} completed successfully.",
                            ByUserId = _currentUserService.UserId,
                            ByUsername = reprocessDisplayName ?? "system",
                            CreatedAt = DateTime.UtcNow,
                        });
                        loggedAny = true;
                    }
                }

                if (loggedAny)
                {
                    await _context.SaveChangesAsync(cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            // Never leave an Instance stuck in "Processing" forever.
            var message = Truncate(ex.Message, 500);
            foreach (var (instance, _, _) in validInstances)
            {
                instance.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                instance.LastFailureReason = message;
                instance.TargetSystemActivationStatus = "Not Activated";
            }

            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    // Copies this attempt's own supporting document images into a local staging folder (client
    // requirement, 2026-12-05: "Maintain a common PHILARIS-RD folder with RDCode and Entry
    // Number-specific subfolders... reuse the existing Entry Number folder for subsequent migration
    // attempts... prevent filename collisions and overwriting of existing images"). Receives EVERY
    // document on the owning Instance, any status - including "Others"/NotApplicable ones, which
    // are excluded from the actual API request but must still be staged (client-confirmed,
    // 2026-12-05). Always a COPY, never a move/rename - the original Manual Validation source file
    // at SourceImagePath is never touched. Returns the staged path per input document, same order,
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
                var stem = Path.GetFileNameWithoutExtension(fileName);
                var ext = Path.GetExtension(fileName);
                var n = 2;
                while (File.Exists(destPath = Path.Combine(folder, $"{stem}_{n}{ext}")))
                {
                    n++;
                }
            }

            File.Copy(document.SourceImagePath, destPath);
            result.Add(destPath);
        }

        return result;
    }

    // Keeps a MigrationRecordInstance's own Document_Json "documents" sub-array in sync with its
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

        var nonDuplicateItems = array
            .Where(n => n is JsonObject o && !(o.TryGetPropertyValue("isDuplicate", out var d) && d?.GetValue<int?>() == 1))
            .ToList();

        for (var i = 0; i < nonDuplicateItems.Count && i < orderedDocuments.Count; i++)
        {
            if (nonDuplicateItems[i] is not JsonObject item)
            {
                continue;
            }

            var document = orderedDocuments[i];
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
    // Redesigned 2026-12-05: RequestNumber/ProcessingStatus now live on MigrationRecordTitles/
    // MigrationRecordInstances respectively, not directly on MigrationRecords.
    private async Task MarkManualValidationRequestMigratedIfCompleteAsync(string requestNumber, CancellationToken cancellationToken)
    {
        var allCompleted = await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.RequestNumber == requestNumber)
            .AllAsync(t => t.MigrationRecordInstance.ProcessingStatus == MigrationProcessingStatus.Completed, cancellationToken);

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
    // Record's own migration, and every Title Sequence that shares this document's own processing
    // Instance (2026-12-05 - this mirrors exactly what ProcessMigrationGroupAsync itself already
    // submitted this document alongside the first time). The file is renamed first (continuing
    // this document type's own sequence) so the API sees a genuinely new file rather than the one
    // it already flagged as a duplicate.
    public async Task<MigrationDetailDto> InsertAsNewDocumentAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default)
    {
        var trimmedRemarks = ValidateRemarks(remarks);
        var document = await GetDuplicateDocumentForActionAsync(migrationId, documentId, cancellationToken);
        var instance = document.MigrationRecordInstance;
        var record = instance.MigrationRecord;

        var titleSeqs = new List<decimal>();
        foreach (var title in instance.Titles)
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
        // document type under the corresponding Entry Number" - scans every Instance's documents
        // under this record, not just this document's own Instance.
        var sequence = NextSequenceForRealDocuments(record.Instances.SelectMany(i => i.Documents), code, name);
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

        // Redesigned 2026-12-05: there is only ONE real MigrationRecords row per Entry Number
        // submission now, so there is no more "propagate to sibling rows' own guaranteed-identical
        // document copy" to do (FindSiblingDuplicateDocumentsAsync and its call here are gone) -
        // this document IS the only row representing this exact document, full stop.
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = migrationId,
            RefNo = instance.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty,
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
        var instance = document.MigrationRecordInstance;

        document.Status = MigrationDocumentStatus.ConfirmedDuplicate;
        document.PerformedByUserId = _currentUserService.UserId;
        document.ActionDate = DateTime.UtcNow;

        // "Performed By" - FirstName_LastName, same as InsertAsNewDocumentAsync's own comment above.
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        document.PerformedByUsername = displayName ?? _currentUserService.Username;

        // Redesigned 2026-12-05: no more sibling-row propagation needed - see
        // InsertAsNewDocumentAsync's identical comment above.
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = migrationId,
            RefNo = instance.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty,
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
    //
    // Redesigned 2026-12-05: rolls up across every Instance's own documents under this record
    // (migrationId is now the parent MigrationRecords.Id - documents no longer belong to this row
    // directly, only via their owning Instance), matching the client-confirmed scope of SdStatus
    // as a whole-record value now that one row represents a whole Entry Number submission.
    private async Task RecalculateSupportingDocumentStatusAsync(int migrationId, CancellationToken cancellationToken)
    {
        var documents = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.MigrationRecordInstance.MigrationRecordId == migrationId)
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
            .Include(d => d.MigrationRecordInstance).ThenInclude(i => i.MigrationRecord).ThenInclude(r => r.Instances).ThenInclude(i => i.Documents)
            .Include(d => d.MigrationRecordInstance).ThenInclude(i => i.Titles)
            .Include(d => d.CodeLookup)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.MigrationRecordInstance.MigrationRecordId == migrationId, cancellationToken)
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
            .Include(r => r.Instances).ThenInclude(i => i.Documents).ThenInclude(d => d.CodeLookup)
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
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
        // Documents now live per-Instance (2026-12-05) - a correction can touch a document under
        // any one of this record's own Instances, matched by the same physical staging folder they
        // all share (record.RdCode/record.RangeEntryNumber).
        var allDocuments = record.Instances.SelectMany(i => i.Documents).ToList();

        try
        {
            if (documentCorrections.Count > 0)
            {
                var touchedInstances = await ApplyRealDocumentCorrectionsAsync(record, allDocuments, documentCorrections, renamesToRollBack, changeDescriptions, cancellationToken);
                foreach (var instance in touchedInstances)
                {
                    instance.DocumentJson = SyncDocumentJsonFromDocuments(instance.DocumentJson, instance.Documents.OrderBy(d => d.Id).ToList());
                }
            }

            var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
            var refNo = record.Instances.SelectMany(i => i.Titles).OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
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
    // its RD Code didn't resolve at creation time. Every legacy SystemMigration-origin record has
    // exactly one Instance/Title (the backfill script never consolidates a MigrationBatchId-null
    // row with anything else - see DBChanges/backfill_migration_record_titles.sql), so reaching into
    // the single Instance here is always safe. Note: fixing RD Code here no longer leads anywhere
    // further automatically, since "Initiate Migration" has been removed from this page (client
    // requirement, 2026-11-27).
    public async Task MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords
            .Include(r => r.Instances).ThenInclude(i => i.Documents).ThenInclude(d => d.CodeLookup)
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        var instance = record.Instances.OrderBy(i => i.Id).First();

        if (record.MigrationType != MigrationType.SystemMigration || instance.ProcessingStatus is not null)
        {
            throw new ConflictException("This Entry Record is already in the migration queue or has already been processed.");
        }

        var blockers = new List<string>();
        if (await IsTargetRdNotIdentifiedAsync(record.RdCode, cancellationToken))
        {
            blockers.Add("RD Code");
        }

        if (instance.Documents.Any(d => d.CodeLookupId is null))
        {
            blockers.Add("Document Type");
        }

        if (instance.Documents.Any(d => d.Status == MigrationDocumentStatus.DuplicateSd))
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

        var refNo = instance.Titles.OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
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
            .Include(r => r.Instances).ThenInclude(i => i.Documents)
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // AutomatedOcr/"System" records (2026-12-02): re-checks the exact same "still has a
        // correctable Others document" condition GetByIdAsync's canReadyForMigrationSystem computes
        // for button visibility - see that flag's comment. Independent of overall Migration
        // Status/SdStatus entirely, per direct client clarification.
        var hasCorrectableOthersDocument = record.MigrationType == MigrationType.AutomatedOcr
            && record.Instances.Any(i => i.Documents.Any(d => d.CodeLookupId is null
                || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                    or MigrationDocumentStatus.DuplicateSd
                    or MigrationDocumentStatus.InsertedAsNew
                    or MigrationDocumentStatus.ConfirmedDuplicate))));

        if (!hasCorrectableOthersDocument
            && (record.SdStatus != SupportingDocumentStatus.MigratedWithNA || ConsolidatedMigrationStatus(record) == "Migrated"))
        {
            throw new ConflictException("This Entry Record is not eligible for Ready for Migration.");
        }

        var refNo = record.Instances.SelectMany(i => i.Titles).OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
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
    // Redesigned 2026-12-05: resubmits every Instance under THIS record that's currently eligible
    // for Reprocess (same CanReprocess predicate the button's own visibility already uses, now
    // evaluated per Instance) - no more cross-row "eligible sibling ids" query, since every
    // Instance under this Entry Number already lives nested inside this ONE row. An Instance
    // that's already clean/Completed is left untouched, not resubmitted. Claims the eligible
    // Instances atomically and reuses the same ProcessMigrationGroupAsync core.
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
            .Include(r => r.Instances).ThenInclude(i => i.Documents)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // Fixed 2026-12-05: an Instance only participates in Reprocess if IT OWN(S) at least one
        // document still Pending or Failed - a genuine per-Instance signal. Previously this checked
        // "Completed AND the record's rolled-up SdStatus == Failed", which wrongly swept in a
        // perfectly healthy, already-fully-resolved Instance any time a DIFFERENT sibling Instance
        // under the same Entry Record had failed - that Instance had nothing left to resubmit, so it
        // got carried through ProcessMigrationGroupAsync with zero submitted documents and was then
        // wrongly downgraded from Completed to RetryPending by the "0 recognized" result path.
        var eligibleInstanceIds = preCheck.Instances
            .Where(i => i.Documents.Any(d => d.Status is MigrationDocumentStatus.Pending or MigrationDocumentStatus.Failed))
            .Select(i => i.Id)
            .ToList();

        if (eligibleInstanceIds.Count == 0)
        {
            throw new ConflictException("This Entry Record is not currently in a Failed Migration status, or is already being processed.");
        }

        // Captured before the claim below clears LastFailureReason - spec: "keep old message in
        // Log" when a Reprocess attempt fails again, so the previous failure reason isn't silently
        // discarded, only the live Reason for Failing column is overwritten with the latest one.
        var previousFailureReasonById = await _context.MigrationRecordInstances.AsNoTracking()
            .Where(i => eligibleInstanceIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, i => i.LastFailureReason, cancellationToken);

        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecordInstances
            .Where(i => eligibleInstanceIds.Contains(i.Id))
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(i => i.ProcessingStartedAt, claimedAt)
                .SetProperty(i => i.LastAttemptAt, claimedAt)
                .SetProperty(i => i.AttemptCount, i => i.AttemptCount + 1)
                .SetProperty(i => i.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            throw new ConflictException("This Entry Record is not currently in a Failed Migration status, or is already being processed.");
        }

        var tracked = await _context.MigrationRecords
            .Include(r => r.Instances).ThenInclude(i => i.Documents)
            .Include(r => r.Instances).ThenInclude(i => i.Titles)
            .FirstAsync(r => r.Id == id, cancellationToken);

        await ProcessMigrationGroupAsync(tracked, isExplicitReprocess: true, cancellationToken);

        var updatedInstances = tracked.Instances.Where(i => eligibleInstanceIds.Contains(i.Id)).ToList();
        var refNo = tracked.Instances.SelectMany(i => i.Titles).OrderBy(t => t.Id).Select(t => t.RequestNumber).FirstOrDefault() ?? string.Empty;
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        foreach (var instance in updatedInstances)
        {
            var previousFailureReason = previousFailureReasonById.GetValueOrDefault(instance.Id);
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.MigrationRecords,
                RecordId = id,
                RefNo = refNo,
                Action = "Reprocess Migration",
                // Checks SdStatus, not just ProcessingStatus == Completed (changed 2026-12-01) - a
                // reprocess attempt that resubmitted 2 still-failed documents and only fixed 1 of them
                // now leaves the Instance at ProcessingStatus = Completed (partial success already
                // shows "Migrated"), but the record's own SdStatus stays Failed for the one that's
                // still broken - that attempt did NOT fully complete, so it must still log the
                // "did not complete" outcome, not a clean success line.
                Remarks = instance.ProcessingStatus == MigrationProcessingStatus.Completed && tracked.SdStatus != SupportingDocumentStatus.Failed
                    ? trimmedRemarks
                    : Truncate($"{trimmedRemarks} | Outcome: Reprocess attempt did not complete. Previous failure reason: {(string.IsNullOrWhiteSpace(previousFailureReason) ? "(none)" : previousFailureReason)} | Latest failure reason: {instance.LastFailureReason}", 500),
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });
        }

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
    // Redesigned 2026-12-05: `allDocuments` spans every Instance under this record (they all share
    // the SAME physical staging folder - record.RdCode/record.RangeEntryNumber - so filename
    // collision avoidance must consider all of them, not just one Instance's own documents).
    // Returns every Instance actually touched, so the caller can re-sync just those Instances' own
    // DocumentJson.
    private async Task<HashSet<MigrationRecordInstance>> ApplyRealDocumentCorrectionsAsync(
        MigrationRecord record,
        List<MigrationDocument> allDocuments,
        List<DocumentCorrectionItemDto> corrections,
        List<(string NewPath, string OriginalPath)> rollbacks,
        List<string> changeDescriptions,
        CancellationToken cancellationToken)
    {
        var documentsById = allDocuments.ToDictionary(d => d.Id);
        var touchedInstances = new HashSet<MigrationRecordInstance>();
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
            touchedInstances.Add(document.MigrationRecordInstance);
        }

        return touchedInstances;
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
        (MigrationRecordInstance Instance, MigrationRecordTitle Title) representative,
        IReadOnlyList<(MigrationRecordInstance Instance, MigrationRecordTitle Title)> titleRecords,
        IReadOnlyList<MigrationRecordLogEntry> recordHistoryLog,
        IReadOnlyList<MigrationRecordInstanceLogEntry> instanceHistoryLog,
        IReadOnlyList<MigrationRecordTitleLogEntry> titleHistoryLog,
        IReadOnlyList<OcrExtractionRecordLogEntry> ocrExtractionHistoryLog,
        bool isTargetRdNotIdentified,
        bool canMarkReadyForMigration,
        bool canTriggerReadyForMigration,
        bool canReadyForMigrationSystem,
        IReadOnlyList<RecordHistory> userActions,
        IReadOnlyList<RecordHistory> manualValidationActions,
        string alreadyAssociatedTitleValue)
    {
        var repInstance = representative.Instance;
        var repTitle = representative.Title;
        var consolidatedStatus = ConsolidatedMigrationStatus(repInstance.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, repTitle.MigrationStatus);

        return new()
        {
            Id = r.Id,
            RequestNumber = repTitle.RequestNumber,
            MigrationDate = r.MigrationDate,
            RdCode = r.RdCode,
            RdName = r.RdName,
            EntryNumbersCsv = repInstance.EntryNumbersCsv,
            Title = repTitle.Title,
            TitleType = repTitle.TitleType?.ToString(),
            Plan = repTitle.Plan,
            Block = repTitle.Block,
            Lot = repTitle.Lot,
            TitleSequence = repTitle.TitleSequence,
            MigrationStatus = consolidatedStatus,
            SdStatus = r.SdStatus?.ToString() ?? string.Empty,
            MigratedTo = repInstance.MigratedToRdName ?? string.Empty,
            MigrationType = r.MigrationType?.ToString(),
            ProcessedBy = r.ProcessedByUsername,
            RangeEntryNumber = NormalizeEntryNumberRange(r.RangeEntryNumber),
            EntryNumberRangeCsv = NormalizeEntryNumberRange(r.EntryNumberRangeCsv),
            ReasonForFailing = repInstance.LastFailureReason,
            TargetSystemValidation = r.TargetSystemValidation,
            TargetSystemActivationStatus = repInstance.TargetSystemActivationStatus,
            AttemptCount = repInstance.AttemptCount,
            ProcessingStartedAt = repInstance.ProcessingStartedAt,
            ProcessingCompletedAt = repInstance.ProcessingCompletedAt,
            LastAttemptAt = repInstance.LastAttemptAt,
            ApiResponseJson = r.ApiResponseJson,
            ProcessingStatus = repInstance.ProcessingStatus?.ToString(),
            IsTargetRdNotIdentified = isTargetRdNotIdentified,
            CanMarkReadyForMigration = canMarkReadyForMigration,
            CanTriggerReadyForMigration = canTriggerReadyForMigration,
            CanReadyForMigrationSystem = canReadyForMigrationSystem,
            // Document Type ascending, then Image File Name ascending - the Supporting Document
            // Images table and the viewer's Previous/Next navigation share this exact same order.
            // Nulls (unresolved Document Type) sort first.
            //
            // Redesigned 2026-12-05: every one of this record's own Instances' own Documents is
            // already this record's own, non-duplicated set - no more raw-union-then-dedupe-by-
            // EntryNumbersCsv logic needed (that existed only because the old schema duplicated the
            // SAME document content across sibling title rows sharing one EntryNumbersCsv value).
            Documents = r.Instances
                .OrderBy(i => i.Id)
                .SelectMany(i => i.Documents)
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
                    SourceImagePath = d.SourceImagePath,
                    // Document-level value (MigrationDocuments.TargetSystemValidation) - independent
                    // of the parent record's own value at r.TargetSystemValidation.
                    TargetSystemValidation = d.TargetSystemValidation,
                    ReasonForFailing = d.ReasonForFailing,
                    // Editable while still unresolved (CodeLookupId null - "Others") - see
                    // MigrationService.ApplyRealDocumentCorrectionsAsync - OR, changed 2026-12-01,
                    // while it WAS originally Others and hasn't actually migrated successfully yet.
                    // No more "x.Owner.Id == r.Id" restriction (2026-12-05) - every document shown
                    // here already belongs to THIS record's own Instances; there is no more pooled-in
                    // sibling row's document to exclude.
                    CanChangeDocumentType = d.CodeLookupId is null
                        || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                            or MigrationDocumentStatus.DuplicateSd
                            or MigrationDocumentStatus.InsertedAsNew
                            or MigrationDocumentStatus.ConfirmedDuplicate)),
                    IsUnclassified = d.CodeLookupId is null,
                })
                .ToArray(),
            TitleRecords = titleRecords.Select(x => new MigrationTitleRecordDto
            {
                Id = x.Title.Id,
                Title = x.Title.Title,
                TitleSequence = x.Title.TitleSequence,
                MigrationType = r.MigrationType?.ToString(),
                MigrationStatus = TitleLevelMigrationStatus(x.Instance.ProcessingStatus, x.Title.MigrationStatus, x.Title.TitleTargetSystemValidation, alreadyAssociatedTitleValue) ?? string.Empty,
                // Associated Title-level value ("Already Associated"/"Associated") - distinct from
                // r.TargetSystemValidation, which is this same record's Entry Record-level value
                // ("Existing"/"Not Existing").
                TargetSystemValidation = x.Title.TitleTargetSystemValidation,
                ReasonForFailing = x.Instance.LastFailureReason,
            }).ToArray(),
            ActionHistory = recordHistoryLog.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.Log_Date,
                    Activity = DisplayLogActivity(h.Log_Activity),
                    MigrationType = h.MigrationType,
                    // ProcessingStatus/MigrationStatus no longer populated here going forward (both
                    // moved to the Instance/Title logs below, 2026-12-05) - still read for any
                    // historical row written before this redesign, so old Action History entries
                    // keep displaying exactly as they always did. Resolved to display text here
                    // (not left to the view) - this row's own MigrationType is NOT a reliable signal
                    // for which of the two was actually populated (ProcessingStatus gets set
                    // regardless of MigrationType once processing starts), so it's picked the same
                    // way Status itself always was: whichever field is actually non-empty.
                    Status = !string.IsNullOrEmpty(h.ProcessingStatus)
                        ? StatusDisplay.MigrationProcessingStatusToDisplay(h.ProcessingStatus)
                        : StatusDisplay.MigrationStatusToDisplay(h.MigrationStatus ?? string.Empty),
                    PerformedBy = h.ProcessedByUsername,
                    Remarks = h.LastFailureReason,
                })
                .Concat(instanceHistoryLog.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.Log_Date,
                    Activity = DisplayLogActivity(h.Log_Activity),
                    MigrationType = null,
                    // Always a MigrationProcessingStatus value (2026-12-05: this table only ever
                    // tracks ProcessingStatus) - resolved directly, no MigrationType guess needed.
                    Status = string.IsNullOrEmpty(h.ProcessingStatus) ? string.Empty : StatusDisplay.MigrationProcessingStatusToDisplay(h.ProcessingStatus),
                    PerformedBy = null,
                    Remarks = h.LastFailureReason,
                }))
                .Concat(titleHistoryLog.Select(h => new MigrationActionHistoryDto
                {
                    ActionDate = h.Log_Date,
                    Activity = DisplayLogActivity(h.Log_Activity),
                    MigrationType = null,
                    // Always a MigrationStatus value (2026-12-05: this table only ever tracks
                    // MigrationStatus) - resolved directly, no MigrationType guess needed.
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

    // Associated Title-level Target System Validation (spec section 2) - DCT's own migration-
    // history fallback, used ONLY when ProcessMigrationGroupAsync's "nothing left eligible to
    // resubmit" branch finalizes an Instance without making a fresh API call (so there's no
    // response to read a per-title status from). Every branch that DOES make a live call instead
    // reads the outcome straight from the response - see MapTitleTargetSystemValidation below.
    //
    // Redesigned 2026-12-05: takes the owning MigrationRecord (for RdCode) and the specific
    // MigrationRecordTitle being checked, since TitleSequence/Id now live on the child table.
    private async Task<string> ComputeTitleTargetSystemValidationAsync(MigrationRecord record, MigrationRecordTitle title, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title.TitleSequence))
        {
            // No reliable identity to match "this same Title" against another row - can't tell
            // whether it was previously associated, so treat as a first-time association rather
            // than risk a false "Already Associated" match.
            return _configuration["TargetSystemValidation:TitleNewValue"] ?? "Associated";
        }

        var previouslyMigrated = await _context.MigrationRecordTitles.AsNoTracking()
            .AnyAsync(t => t.Id != title.Id
                && t.MigrationRecordInstance.MigrationRecord.RdCode == record.RdCode
                && t.TitleSequence == title.TitleSequence
                && t.MigrationRecordInstance.ProcessingStatus == MigrationProcessingStatus.Completed,
                cancellationToken);

        return previouslyMigrated
            ? _configuration["TargetSystemValidation:ExistingTitleValue"] ?? "Already Associated"
            : _configuration["TargetSystemValidation:TitleNewValue"] ?? "Associated";
    }

    // Associated Title-level Target System Validation, read directly from this same call's own
    // response (client-confirmed 2026-12-04 - see SdAutoConversionResponseDto.TitleStatus).
    // Matched by TitleSeq rather than assumed to be response.TitleStatus[0], since a grouped-by-
    // RangeEntryNumber call carries more than one entry here. Falls back to the same default a
    // brand-new title gets (TargetSystemValidation:TitleNewValue) if this record's own TitleSeq is
    // unexpectedly missing from the list - logged, since every submitted TitleSeq should have its
    // own entry in a well-formed response.
    private string MapTitleTargetSystemValidation(SdAutoConversionResponseDto response, decimal titleSeq)
    {
        var match = response.TitleStatus.FirstOrDefault(t => t.TitleSeq == titleSeq);
        if (!string.IsNullOrWhiteSpace(match?.Status))
        {
            return match.Status;
        }

        _logger.LogWarning(
            "CreateSDConversion response did not include a TitleStatus entry for TitleSeq {TitleSeq} - defaulting to a first-time association.",
            titleSeq);
        return _configuration["TargetSystemValidation:TitleNewValue"] ?? "Associated";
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
    // or restructures the original content. If Document_Json was already merged by a previous
    // attempt, only its "documents" portion is kept (the stale apiResponse is replaced, not
    // nested again).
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

    // Document_Json starts out as a plain array (the verbatim copy of ManualValidationRequests.
    // DocumentsJson made on "Ready for Migration"). The first successful/attempted API call wraps
    // it into { documents: [...], apiResponse: {...} } (see MergeDocumentJsonWithApiResponse) - any
    // later read of "the original documents array" (a retry's request-building, or a later merge)
    // must handle both shapes, never assuming which one is currently stored.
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
