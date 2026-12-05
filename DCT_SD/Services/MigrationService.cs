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
        var query = _context.MigrationRecords.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.RdCode))
        {
            query = query.Where(r => r.RdCode == request.RdCode);
        }

        if (!string.IsNullOrWhiteSpace(request.RequestNumber))
        {
            var term = request.RequestNumber.Trim().ToLower();
            query = query.Where(r => r.RequestNumber.ToLower().Contains(term));
        }

        if (!string.IsNullOrWhiteSpace(request.EntryNumbersCsv))
        {
            var term = request.EntryNumbersCsv.Trim().ToLower();
            query = query.Where(r => r.EntryNumbersCsv != null && r.EntryNumbersCsv.ToLower().Contains(term));
        }

        // Title Number is searched through the Associated Title Records relationship (sibling
        // MigrationRecords sharing this row's RD Code + Range Entry Number, corrected 2026-11-27
        // from EntryNumbersCsv - see GetByIdAsync's identical Associated Title Records grouping key
        // for why), not as a direct field on this row - a match returns every row in that Entry's
        // group, not just the matching Title itself (task section 2.C/4 Scenario 3). EXISTS-based
        // (not a join), so this can never fan out duplicate rows for the same MigrationRecords.Id.
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var term = request.Title.Trim().ToLower();
            query = query.Where(r => _context.MigrationRecords.Any(t =>
                t.RdCode == r.RdCode &&
                t.RangeEntryNumber == r.RangeEntryNumber &&
                t.Title != null && t.Title.ToLower().Contains(term)));
        }

        // Filters by the same consolidated status values ConsolidatedMigrationStatus computes
        // for display (Index.cshtml's dropdown offers exactly these literal strings) - expressed
        // directly as a SQL-translatable Where on the underlying columns rather than re-parsing a
        // MigrationStatus enum value, since the consolidated model spans both ProcessingStatus and
        // MigrationStatus (and, for "All Duplicate", SdStatus too).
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
                (r.ProcessingStatus == null && (r.MigrationStatus == MigrationStatus.MigratedToExisting || r.MigrationStatus == MigrationStatus.MigratedAsNew))),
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
                (r.ProcessingStatus == null && r.MigrationStatus == MigrationStatus.ReadyForMigration)),
            // Client spec, item (b), 2026-12-04: also matches a completed record whose Target
            // System Validation is "Existing" (no migration was actually required), not just the
            // pre-existing "never attempted at all" case - excluding SdStatus Failed, which now
            // takes priority and filters under "Failed Migration" instead.
            "N/A" => query.Where(r =>
                (r.ProcessingStatus == MigrationProcessingStatus.Completed && r.SdStatus != SupportingDocumentStatus.AllDuplicate && r.SdStatus != SupportingDocumentStatus.Failed && r.TargetSystemValidation == "Existing") ||
                (r.ProcessingStatus == null && r.MigrationStatus == null)),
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

        // One row per (RdCode, RangeEntryNumber, MigrationBatchId) group, not one row per
        // MigrationRecords.Id (2026-12-04, client-confirmed: Titles sharing an Entry Number now go
        // out in a single CreateSDConversion call - see ProcessMigrationGroupAsync - so they must
        // not appear as separate list rows either, only as separate entries nested in that one
        // row's Associated Title Records table, same grouping key GetByIdAsync already uses).
        // MigrationBatchId added to the key 2026-12-05 (client-confirmed): a later resubmission of
        // the same (RdCode, RangeEntryNumber) with different documents creates rows stamped with a
        // NEW MigrationBatchId (see MigrationRecord.MigrationBatchId), and must show as its own
        // separate record here, not merged into/hidden behind the earlier submission's row -
        // Reprocess/Insert as New Image/Confirm Duplicate never change this column, so retrying an
        // existing row never splits it away from its own group. Two-phase so this stays a single,
        // simple, EF-translatable query rather than a fragile "first row per group" window-function
        // pattern: page over the group keys first (cheap aggregate projection), then fetch just the
        // representative (lowest Id) row per paged group. Every field MapToListItem reads ends up
        // identical across a group's members once they're processed together (see
        // ProcessMigrationGroupAsync), so the lowest-Id row alone is a faithful stand-in for the
        // whole group - no new aggregation logic needed here.
        var groupKeysQuery = query
            .GroupBy(r => new { r.RdCode, r.RangeEntryNumber, r.MigrationBatchId })
            .Select(g => new
            {
                g.Key.RdCode,
                g.Key.RangeEntryNumber,
                g.Key.MigrationBatchId,
                MinId = g.Min(r => r.Id),
                MaxDate = g.Max(r => r.MigrationDate),
            });

        var totalCount = await groupKeysQuery.CountAsync(cancellationToken);
        var pageKeys = await groupKeysQuery
            .OrderByDescending(g => g.MaxDate)
            .ThenBy(g => g.MinId)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var representativeIds = pageKeys.Select(k => k.MinId).ToList();
        var items = await _context.MigrationRecords.AsNoTracking()
            .Where(r => representativeIds.Contains(r.Id))
            .ToListAsync(cancellationToken);

        // Re-apply the page's own ordering - the representative-row fetch above has no ORDER BY
        // of its own, and a plain "WHERE Id IN (...)" is not guaranteed to come back in that list's
        // order.
        var orderedItems = pageKeys
            .Join(items, k => k.MinId, r => r.Id, (k, r) => r)
            .ToList();

        return new PagedResult<MigrationListItemDto>
        {
            Items = orderedItems.Select(MapToListItem).ToArray(),
            TotalCount = totalCount,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    private static MigrationListItemDto MapToListItem(MigrationRecord r)
    {
        var consolidatedStatus = ConsolidatedMigrationStatus(r);
        return new()
        {
            Id = r.Id,
            RequestNumber = r.RequestNumber,
            MigrationDate = r.MigrationDate,
            RdCode = r.RdCode,
            RdName = r.RdName,
            EntryNumbersCsv = r.EntryNumbersCsv,
            Title = r.Title,
            TitleType = r.TitleType?.ToString(),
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
            // disable View/Reprocess identically - there is no "Initiate Migration" button left
            // anywhere on this page for a human to act on either one from here.
            CanView = consolidatedStatus is not ("Ready for Migration" or "Migrating"),
            // Also true when SdStatus is Failed (changed 2026-12-01) - see Details.cshtml's
            // canReprocess for why: a record already showing "Migrated" (partial document
            // success) can still have a document that needs retrying.
            CanReprocess = r.ProcessingStatus is MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending
                || r.SdStatus == SupportingDocumentStatus.Failed,
        };
    }

    // Consolidated Migration Status (spec: Migration Monitoring page) - every Entry Record (and
    // each Associated Title Record sibling, which is the same entity) displays exactly one of 5
    // values, replacing the raw ProcessingStatus/MigrationStatus enum text this used to show
    // directly (e.g. "RetryPending"/"Migrated to Existing Title/Entry Record" never actually
    // appear to the user now - only this consolidated set does). This is presentation-only: the
    // underlying MigrationStatus/MigrationProcessingStatus enums and their own StatusDisplay maps
    // are unchanged and still drive DB storage (MigrationRecordConfiguration's HasConversion) and
    // the Action History table's per-row status text.
    private static string ConsolidatedMigrationStatus(MigrationRecord r) =>
        ConsolidatedMigrationStatus(r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, r.MigrationStatus);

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
    private static string? TitleLevelMigrationStatus(MigrationRecord t, string alreadyAssociatedValue)
    {
        if (t.TitleTargetSystemValidation == alreadyAssociatedValue)
        {
            return "N/A";
        }

        if (t.ProcessingStatus.HasValue)
        {
            return t.ProcessingStatus.Value switch
            {
                MigrationProcessingStatus.Completed => "Migrated",
                MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending => "Failed Migration",
                _ => null,
            };
        }

        return t.MigrationStatus switch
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
            .Include(r => r.Documents).ThenInclude(d => d.CodeLookup)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // Associated Title Records: LEVEL 1 ONLY (2026-11-16, Entry Number-based consolidation
        // across processing instances - supersedes the same-day folder-wise grouping fix, which
        // incorrectly made FolderPath part of this key). Every MigrationRecords row sharing the
        // same RdCode + RangeEntryNumber as this one (corrected 2026-11-27 from EntryNumbersCsv,
        // which is now the preserved, display-only original CSV and no longer varies per entry
        // number - RangeEntryNumber is the real per-combination split value) - each row already represents exactly one
        // Title (Title/TitleSequence are scalar per-row fields), so siblings under the same Entry
        // Number are the "other Titles" associated with this Entry Record, spanning every
        // processing instance (physical source folder) that Entry Number was ever processed
        // under, not just this one record's own instance. FolderPath is deliberately NOT part of
        // this key: the same Entry Number can legitimately be processed multiple times under
        // different folders, and every one of those processing instances must consolidate into
        // this SAME Associated Title Records list, never split into separate ones just because the
        // folder changed. Mirrors ManualValidationService.GetEntryNumberGroupAsync's identical
        // Level-1 key. Sorted by Title Sequence (numerically where it parses as a number, non-
        // numeric/blank values last) rather than insertion order - TitleSequence is a free-text
        // NVARCHAR column, so this can't be translated to SQL and is applied after materializing
        // the small sibling set.
        //
        // Supporting Documents (built in MapToDetail from record.Documents + titleRecords' own
        // Documents) now aggregates across every sibling sharing this Level-1 group too (client
        // requirement, 2026-12-04 - same reasoning as Associated Title Records above: nothing
        // should be silently discarded just because it belongs to a different sibling). Each
        // sibling MigrationRecord independently owns its own MigrationDocuments and goes through
        // Initiate Migration/Reprocess on its own schedule, so every document here keeps its own
        // real per-document outcome and carries MigrationRecordDto.MigrationRecordId pointing at
        // its true owning row - nothing is merged/averaged across siblings, only pooled for
        // display, and every per-document action is routed back to that real owner.
        // Only siblings actually attempted so far (Migrating/Migrated/Failed Migration) belong
        // here - one still sitting at "Ready for Migration" hasn't been sent yet and has no real
        // response to show, so listing it alongside an already-migrated sibling falsely implies
        // it was part of that outcome (client bug report, 2026-12-01: a combination not yet sent
        // was shown next to one that had already migrated, under the same Entry Record).
        //
        // MigrationBatchId added to this match 2026-12-05 (client-confirmed): a later resubmission
        // of this same (RdCode, RangeEntryNumber) with different documents is stamped with a NEW
        // MigrationBatchId and must show as its own separate Entry Record here, not consolidated
        // into this one's Associated Title Records/Supporting Documents - see
        // MigrationRecord.MigrationBatchId. EF translates this as a null-safe comparison, so legacy
        // rows (MigrationBatchId still null) keep consolidating by (RdCode, RangeEntryNumber) alone,
        // same as before this column existed.
        var titleRecords = (await _context.MigrationRecords.AsNoTracking()
            .Include(m => m.Documents).ThenInclude(d => d.CodeLookup)
            .Where(m => m.RdCode == record.RdCode && m.RangeEntryNumber == record.RangeEntryNumber && m.MigrationBatchId == record.MigrationBatchId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken))
            .Where(m => ConsolidatedMigrationStatus(m) != "Ready for Migration")
            .OrderBy(m => decimal.TryParse(m.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var seq) ? seq : decimal.MaxValue)
            .ThenBy(m => m.TitleSequence)
            .ToList();

        // Action History now aggregates across the same batch-scoped Associated Title Records group
        // as titleRecords above (2026-12-05, client-confirmed) - a sibling-propagated change (e.g.
        // Confirm Duplicate/Insert as New Image resolving another Title's identical document copy -
        // see FindSiblingDuplicateDocumentsAsync) writes its own RecordHistory/trigger-log entries
        // under that sibling's own Id, which were otherwise unreachable: Associated Title Records
        // rows aren't clickable, and the List page only ever surfaces one representative row per
        // group, so a non-representative sibling's own Details page/history was never actually
        // reachable. A later resubmission's rows carry a different MigrationBatchId and are
        // excluded here exactly like titleRecords excludes them above - this never crosses that
        // boundary.
        var batchMemberIds = new[] { record.Id }.Concat(titleRecords.Select(t => t.Id)).Distinct().ToList();

        // Action History: reads the existing MigrationRecords_Log audit trail (populated entirely
        // by trg_MigrationRecords_I/U/D - dct_sd_main.sql Section 23), not a new write path.
        var history = await _context.MigrationRecordLogEntries.AsNoTracking()
            .Where(h => h.Id.HasValue && batchMemberIds.Contains(h.Id.Value))
            .OrderByDescending(h => h.Log_Date)
            .ToListAsync(cancellationToken);

        // record.Documents always has one row per supporting document from the moment this record
        // entered Migration Monitoring (Status = Pending until the SD Auto Conversion API
        // responds) - no JSON-blob fallback needed anymore; MapToDetail maps straight from these
        // real rows exactly as it always has for a record that had already been attempted.
        var isTargetRdNotIdentified = await IsTargetRdNotIdentifiedAsync(record.RdCode, cancellationToken);
        // Keyed directly on RD Code resolution now (not ProcessingStatus - there is no more batch
        // queue distinguishing "resolved, auto-queued" from "unresolved, null"; every
        // System-Migration row starts at ProcessingStatus = null regardless, same as a
        // Manual-Validation row). ProcessingStatus is
        // still checked here (mirroring MarkReadyForMigrationAsync's own guard) so a record that
        // has already entered the queue/been processed never shows "Ready for Migration" again,
        // even in the edge case where its RD Code's CodeLookup is later deactivated.
        var canMarkReadyForMigration = record.MigrationType == MigrationType.SystemMigration
            && record.ProcessingStatus is null
            && isTargetRdNotIdentified;

        // New "Ready for Migration" trigger (client requirement, 2026-11-27), independent of the
        // legacy System-Migration RD-Code-fix gate above - shown ONLY when this Entry Record's own
        // Supporting Document Status is "Supporting Documents Migrated with N/A" AND its own
        // Migration Status is anything other than "Migrated" (see the client's own worked example:
        // 4 "Others" documents all N/A, SdStatus = MigratedWithNA, but Migration Status already
        // "Migrated" - button must stay hidden there). Mutually exclusive with
        // canMarkReadyForMigration in practice (the legacy gate only ever applies to a
        // never-yet-processed row, which can't have a non-null SdStatus - see
        // RecalculateSupportingDocumentStatusAsync's own early-return while any document is still
        // Pending) - canMarkReadyForMigration still takes precedence if both were ever somehow true.
        var canTriggerReadyForMigration = !canMarkReadyForMigration
            && record.SdStatus == SupportingDocumentStatus.MigratedWithNA
            && ConsolidatedMigrationStatus(record) != "Migrated";

        // Shows the unified "Ready for Migration" button for AutomatedOcr ("System") records
        // specifically (added 2026-12-01, simplified 2026-12-02 per direct client clarification:
        // this button's entire purpose is the "Others" document correction + resubmit flow - it has
        // nothing to do with overall Migration Status/SdStatus). VISIBILITY is simply "this record
        // has at least one document that's still correctable" - the exact same condition each
        // document's own CanChangeDocumentType uses below (CodeLookupId is null - never classified
        // at all - OR it was originally Others and hasn't actually migrated successfully yet). This
        // naturally covers every stage of the flow: an uncorrected Others document keeps the button
        // visible (but client-side disabled until corrected - see
        // migration-details.js/hasPendingDocumentType), a just-corrected-but-not-yet-resubmitted one
        // keeps it visible AND enabled, and once that document actually succeeds
        // (Migrated/DuplicateSd/InsertedAsNew/ConfirmedDuplicate) it no longer counts, so the button
        // disappears once nothing is left to correct - regardless of what the overall record status
        // displays. Deliberately separate from canMarkReadyForMigration/canTriggerReadyForMigration
        // above (both stay exactly as they were, for legacy SystemMigration rows only) - Manual
        // Validation keeps relying solely on Reprocess, this stays AutomatedOcr-only.
        var canReadyForMigrationSystem = record.MigrationType == MigrationType.AutomatedOcr
            && record.Documents.Any(d => d.CodeLookupId is null
                || (d.WasOriginallyOthers && d.Status is not (MigrationDocumentStatus.Migrated
                    or MigrationDocumentStatus.DuplicateSd
                    or MigrationDocumentStatus.InsertedAsNew
                    or MigrationDocumentStatus.ConfirmedDuplicate)));

        // Action History (spec section 10): merges the existing trigger-based MigrationRecords_Log
        // audit trail (`history` above - system-level processing transitions) with user-initiated
        // actions (Save / Insert as New Image / Confirm Duplicate / Ready for Migration), written
        // via the generic RecordHistory mechanism exactly like Manual Validation already does -
        // MigrationRecordLogEntry/MigrationRecords_Log is read-only (populated solely by DB
        // triggers), so user actions can never be written there.
        var userActions = await _context.RecordHistory.AsNoTracking()
            .Where(h => h.TableName == RecordHistoryTables.MigrationRecords && h.RecordId.HasValue && batchMemberIds.Contains(h.RecordId.Value))
            .OrderByDescending(h => h.CreatedAt)
            .ToListAsync(cancellationToken);

        var alreadyAssociatedTitleValue = _configuration["TargetSystemValidation:ExistingTitleValue"] ?? "Already Associated";
        return MapToDetail(record, titleRecords, history, isTargetRdNotIdentified, canMarkReadyForMigration, canTriggerReadyForMigration, canReadyForMigrationSystem, userActions, alreadyAssociatedTitleValue);
    }

    // Streams a supporting document's image straight from disk, using SourceImagePath - the
    // real DCT-SD path submitted to the SD Auto Conversion API - never a client-supplied path.
    // documentId + migrationId are both checked together so a document can only ever be resolved
    // against the Entry Record it actually belongs to. There is no equivalent local path for the
    // PHILARIS-RD (target) side - DestinationPath is a path on that external system, which this
    // app has no filesystem access to; only the source image can be served.
    public async Task<string?> GetDocumentImagePathAsync(int migrationId, int documentId, CancellationToken cancellationToken = default) =>
        await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.Id == documentId && d.MigrationRecordId == migrationId)
            .Select(d => d.SourceImagePath)
            .FirstOrDefaultAsync(cancellationToken);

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
    // Deliberately never touches OcrExtractionRecords - every input (RdCode, TitleSequence,
    // EntryNumbersCsv, record.Documents) comes straight off the MigrationRecord itself, which
    // already has its own copy of each from the moment it was created.
    public async Task InitiateMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords.AsNoTracking()
            .Include(r => r.Documents)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        if (record.ProcessingStatus is not (null or MigrationProcessingStatus.RetryPending))
        {
            throw new ConflictException("This Entry Record is already being migrated or has already completed.");
        }

        // record.Documents is the sole source of truth for this record's supporting documents -
        // one row per document, created (Status = Pending) the moment this record was marked
        // Ready for Migration (see ManualValidationService.MarkReadyForMigrationAsync), no longer
        // re-parsed from Document_Json on every attempt.
        if (record.Documents.Count == 0)
        {
            throw new BusinessValidationException("No supporting documents found for this Entry Record.");
        }

        if (!decimal.TryParse(record.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var titleSeq))
        {
            throw new BusinessValidationException("Title Sequence is missing or invalid for this Entry Record.");
        }

        // Atomic claim via EF Core's ExecuteUpdateAsync, so the comparison goes through the real
        // MigrationProcessingStatus enum rather than a hand-written string literal (ProcessingStatus
        // is stored as its display text, e.g. "Retry Pending" with a space - a literal 'RetryPending'
        // would silently never match). Prevents two near-simultaneous clicks on this button from
        // both calling the external API for the same Entry Record. An external HTTP call must not
        // hold a DB transaction open while it runs, so the claim is its own statement/SaveChanges,
        // not wrapped around the API call.
        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecords
            .Where(m => m.Id == id && (m.ProcessingStatus == null || m.ProcessingStatus == MigrationProcessingStatus.RetryPending))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(m => m.ProcessingStartedAt, claimedAt)
                .SetProperty(m => m.LastAttemptAt, claimedAt)
                .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                // Cleared on every new attempt (not just on success) - otherwise a retry's own
                // "Processing" log row still shows the PREVIOUS attempt's failure message, since
                // this column isn't touched again until/unless this attempt itself fails too.
                .SetProperty(m => m.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            throw new ConflictException("This Entry Record is already being migrated or has already completed.");
        }

        var tracked = await _context.MigrationRecords
            .Include(r => r.Documents)
            .FirstAsync(r => r.Id == id, cancellationToken);

        await ProcessMigrationGroupAsync(new[] { (tracked, titleSeq) }, isExplicitReprocess: false, cancellationToken);
    }

    // Claims and submits every member of a (RdCode, RangeEntryNumber) group together in ONE
    // CreateSDConversion call (2026-12-04, client-confirmed - see ProcessMigrationGroupAsync),
    // used by ProcessEntryNumbersSequentiallyAsync whenever a group has more than one member.
    // Unlike InitiateMigrationAsync (which throws for a single bad record, since that's a direct
    // user-reachable action), a member that fails validation here is marked Failed individually
    // and excluded from the group's own API call - one bad Title must not block its siblings from
    // being submitted together.
    private async Task InitiateMigrationGroupAsync(IReadOnlyList<int> groupIds, CancellationToken cancellationToken)
    {
        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecords
            .Where(m => groupIds.Contains(m.Id) && (m.ProcessingStatus == null || m.ProcessingStatus == MigrationProcessingStatus.RetryPending))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(m => m.ProcessingStartedAt, claimedAt)
                .SetProperty(m => m.LastAttemptAt, claimedAt)
                .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                .SetProperty(m => m.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            // Nothing in this group was actually ours to claim (e.g. everything already claimed
            // or completed by something else) - same as a single id's ConflictException, just a
            // no-op rather than a throw since there's no one caller-reachable action to surface
            // this to.
            return;
        }

        var trackedRecords = await _context.MigrationRecords
            .Include(r => r.Documents)
            .Where(m => groupIds.Contains(m.Id) && m.ProcessingStatus == MigrationProcessingStatus.Processing && m.ProcessingStartedAt == claimedAt)
            .ToListAsync(cancellationToken);

        var trackedGroup = new List<(MigrationRecord Record, decimal TitleSeq)>();
        foreach (var tracked in trackedRecords)
        {
            if (tracked.Documents.Count == 0)
            {
                tracked.ProcessingStatus = MigrationProcessingStatus.Failed;
                tracked.LastFailureReason = "No supporting documents found for this Entry Record.";
                continue;
            }

            if (!decimal.TryParse(tracked.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var titleSeq))
            {
                tracked.ProcessingStatus = MigrationProcessingStatus.Failed;
                tracked.LastFailureReason = "Title Sequence is missing or invalid for this Entry Record.";
                continue;
            }

            trackedGroup.Add((tracked, titleSeq));
        }

        if (trackedGroup.Count != trackedRecords.Count)
        {
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (trackedGroup.Count == 0)
        {
            return;
        }

        await ProcessMigrationGroupAsync(trackedGroup, isExplicitReprocess: false, cancellationToken);
    }

    // Drives migration for every entry number a single Manual Validation "Ready for Migration"
    // confirm just created (client requirement, 2026-11-27: each entry number is submitted to the
    // external API individually and sequentially - never in parallel, never as one combined
    // request - and one entry failing must never stop the others). Called from a background work
    // item enqueued by ManualValidationController.ReadyForMigration via IBackgroundTaskQueue, so
    // this never runs on the request thread and the user's Confirm click returns immediately.
    //
    // Groups the given ids by (RdCode, RangeEntryNumber) first (2026-12-04, client-confirmed:
    // Titles sharing an Entry Number now go out in a single CreateSDConversion call, not one call
    // per id as this loop used to make) - group order preserves each group's first appearance in
    // the input list, so this stays "sequential" in the same spirit as before: one Entry Number's
    // call completes before the next starts. A group of exactly 1 goes through the exact same
    // InitiateMigrationAsync/ProcessMigrationGroupAsync path a manual "Initiate Migration" click
    // used to use - its atomic claim already makes a second call for the same id a safe no-op, so
    // this loop needs no additional duplicate-prevention of its own. InitiateMigrationAsync only
    // ever throws BEFORE that claim (NotFoundException, BusinessValidationException for no
    // documents/invalid Title Sequence, or ConflictException if something else already claimed
    // it) - everything after the claim is caught internally by ProcessMigrationGroupAsync and
    // always leaves the record in a terminal/retryable status with LastFailureReason set. A
    // pre-claim throw does NOT update the record at all, so one is recorded here (guarded to never
    // clobber a status InitiateMigrationAsync itself already set) - otherwise that entry would sit
    // at ProcessingStatus = null forever with no failure reason shown anywhere on Migration
    // Monitoring.
    public async Task ProcessEntryNumbersSequentiallyAsync(IReadOnlyList<int> migrationRecordIds, CancellationToken cancellationToken = default)
    {
        var keys = await _context.MigrationRecords.AsNoTracking()
            .Where(m => migrationRecordIds.Contains(m.Id))
            .Select(m => new { m.Id, m.RdCode, m.RangeEntryNumber })
            .ToListAsync(cancellationToken);

        var keyById = keys.ToDictionary(k => k.Id, k => (k.RdCode, k.RangeEntryNumber));
        var groups = migrationRecordIds
            .Where(id => keyById.ContainsKey(id))
            .GroupBy(id => keyById[id])
            .Select(g => g.ToList())
            .ToList();

        foreach (var groupIds in groups)
        {
            try
            {
                if (groupIds.Count == 1)
                {
                    await InitiateMigrationAsync(groupIds[0], cancellationToken);
                }
                else
                {
                    await InitiateMigrationGroupAsync(groupIds, cancellationToken);
                }
            }
            catch (ConflictException)
            {
                // Already claimed/completed by something else (e.g. a duplicate Confirm click
                // racing this same loop) - nothing to do, move on to the next entry number.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sequential migration initiation failed for MigrationRecord(s) {Ids}.", string.Join(",", groupIds));
                await _context.MigrationRecords
                    .Where(m => groupIds.Contains(m.Id) && m.ProcessingStatus == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.ProcessingStatus, MigrationProcessingStatus.Failed)
                        .SetProperty(m => m.LastFailureReason, Truncate(ex.Message, 500))
                        .SetProperty(m => m.LastAttemptAt, DateTime.UtcNow)
                        .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1),
                        cancellationToken);
            }
        }
    }

    // Shared by InitiateMigrationAsync, InitiateMigrationGroupAsync and ReprocessAsync -
    // "trackedGroup" must already be claimed (ProcessingStatus = Processing) by the caller before
    // this is called; this only does the actual submit-and-process-response work and the
    // Processing -> terminal-status transition, identically regardless of which origin (Manual
    // Validation or System Migration) or which action (first attempt or Reprocess) claimed it.
    //
    // Generalized 2026-12-04 (client-confirmed grouping) from a single-record method to a group of
    // 1+ records sharing the same (RdCode, RangeEntryNumber) - every Title Sequence sharing an
    // Entry Number now goes out in ONE CreateSDConversion call together, carrying the group's
    // shared supporting documents once. A group of exactly 1 (InitiateMigrationAsync's own call
    // site) behaves identically to the pre-grouping single-record method: the loops below all run
    // exactly once, over that one member.
    //
    // isExplicitReprocess suppresses this method's own "Attempt N completed successfully"
    // auto-logging (below) when the caller is ReprocessAsync, which always writes its own
    // "Reprocess Migration" entry (with the user's actual remarks) right after this returns -
    // without the flag, a Reprocess click would log two separate "Reprocess Migration" entries for
    // the same action.
    private async Task ProcessMigrationGroupAsync(IReadOnlyList<(MigrationRecord Record, decimal TitleSeq)> trackedGroup, bool isExplicitReprocess, CancellationToken cancellationToken)
    {
        // Sub-grouped by EntryNumbersCsv (2026-12-05, client-confirmed - documents are NOT always
        // identical across every member sharing (RdCode, RangeEntryNumber): two distinct
        // EntryNumbersCsv values under the same Entry Number Range can genuinely carry different
        // documents, same finding behind ManualValidationService's own EntryNumbersCsv-based
        // Supporting Documents consolidation (PartitionIntoProcessingInstances/
        // BuildCombinedDocuments). Every distinct EntryNumbersCsv value present gets its own
        // representative (lowest Id within that value) and its own documents; every sub-group's
        // documents are unioned into the ONE shared SupportingDocuments array sent in this group's
        // single API call below (matching exactly what Manual Validation's own consolidated display
        // already shows for this Entry Number), and the response is sliced back out per sub-group
        // further down so each sub-group's members only ever reflect their OWN real documents' own
        // real outcome - never a different sub-group's. A group where every member shares one
        // EntryNumbersCsv value (the common case) produces exactly one sub-group, behaving
        // identically to the single-representative logic this replaces.
        var records = trackedGroup.Select(x => x.Record).ToList();
        var representative = records.OrderBy(r => r.Id).First();

        var subGroups = records
            .GroupBy(r => !string.IsNullOrWhiteSpace(r.EntryNumbersCsv) ? $"csv:{r.EntryNumbersCsv.Trim()}" : $"solo:{r.Id}")
            .Select(g => g.OrderBy(r => r.Id).ToList())
            .Select(members => new
            {
                Members = members,
                // Changed 2026-12-01: a document still classified "Others" (CodeLookupId == null)
                // is now submitted to the SD Auto Conversion API too, same as any classified
                // document - sent with DocumentId = d.DocumentName (the literal "OTHERS" marker,
                // same value this column already holds for an unclassified document), and whatever
                // the API returns for it (Inserted/Duplicate SD/missing-unrecognized) is saved and
                // displayed exactly like any other document. Previously these were excluded
                // entirely and auto-marked N/A (client requirement at the time) - that exclusion no
                // longer applies.
                //
                // Still excludes anything already resolved by a PRIOR attempt (Migrated/DuplicateSd/
                // Overwritten/InsertedAsNew/ConfirmedDuplicate) - a Reprocess only resubmits
                // documents still Pending (never attempted) or Failed (missing/unrecognized last
                // time), not ones that already succeeded. On the very first attempt this is a no-op
                // (every document starts at Status = Pending, per
                // ManualValidationService.MarkReadyForMigrationAsync).
                DocumentsToSubmit = members[0].Documents
                    .OrderBy(d => d.Id)
                    .Where(d => d.Status is MigrationDocumentStatus.Pending or MigrationDocumentStatus.Failed)
                    .ToList(),
            })
            .ToList();

        // The one, combined list actually sent to the API - every sub-group's own representative
        // documents, concatenated in sub-group order. This is what makes the request carry every
        // genuinely distinct document set in the group, not just one representative's.
        var documentsToSubmit = subGroups.SelectMany(s => s.DocumentsToSubmit).ToList();

        try
        {
            if (documentsToSubmit.Count == 0)
            {
                // Nothing left eligible to resubmit (every document already resolved from a prior
                // attempt) - defensive only, since InitiateMigrationAsync/InitiateMigrationGroupAsync/
                // ReprocessAsync all already reject a record with zero documents before reaching
                // here, and Reprocess itself is only reachable while something is still
                // Pending/Failed. No API call to make here; just leave every document exactly as
                // it already is, for every group member.
                var finalizedAt = DateTime.UtcNow;
                foreach (var (tracked, _) in trackedGroup)
                {
                    tracked.ProcessingStatus = MigrationProcessingStatus.Completed;
                    tracked.ProcessingCompletedAt = finalizedAt;
                    tracked.MigratedToRdName = tracked.RdName;
                    tracked.TargetSystemActivationStatus = "Activated";
                    // No fresh API response exists in this no-call branch to read a per-title
                    // status from (see MapTitleTargetSystemValidation, used in the branch below
                    // that actually calls the API) - falls back to DCT's own migration-history
                    // check instead, same idea the old pre-2026-12-04 logic used for every branch.
                    tracked.TitleTargetSystemValidation = await ComputeTitleTargetSystemValidationAsync(tracked, cancellationToken);
                }

                await _context.SaveChangesAsync(cancellationToken);
                foreach (var (tracked, _) in trackedGroup)
                {
                    await RecalculateSupportingDocumentStatusAsync(tracked.Id, cancellationToken);
                }

                foreach (var requestNumber in trackedGroup.Select(x => x.Record.RequestNumber).Distinct())
                {
                    await MarkManualValidationRequestMigratedIfCompleteAsync(requestNumber, cancellationToken);
                }

                return;
            }

            var request = new SdAutoConversionRequest
            {
                RdCode = representative.RdCode,
                // One entry per group member (client-confirmed request shape, 2026-12-04) - a
                // group of 1 (InitiateMigrationAsync's own call site) sends a single-item array,
                // identical to the pre-grouping behavior.
                TitleSeq = trackedGroup.Select(x => x.TitleSeq).ToList(),
                // RangeEntryNumber (corrected 2026-11-27), not EntryNumbersCsv - the latter is the
                // preserved, display-only original Entry Number CSV and must never reach the
                // external API.
                EntryNumber = representative.RangeEntryNumber ?? string.Empty,
                SupportingDocuments = documentsToSubmit
                    .Select(d => new SdAutoConversionDocumentRequest
                    {
                        DocumentId = d.DocumentName,
                        ImagePath = d.SourceImagePath!,
                    })
                    .ToList(),
            };

            var result = await _sdAutoConversionClient.CreateSdConversionAsync(request, cancellationToken);
            var now = DateTime.UtcNow;
            foreach (var (tracked, _) in trackedGroup)
            {
                tracked.ApiResponseJson = result.RawResponseJson;
                tracked.ApiResponseAt = now;
            }

            if (!result.IsSuccess || result.Response is null)
            {
                // Section 5.5: never overwrite Document_Json with an empty/invalid response -
                // leave it exactly as it was.
                foreach (var (tracked, _) in trackedGroup)
                {
                    tracked.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                    tracked.LastFailureReason = Truncate(result.ErrorMessage ?? "The SD Auto Conversion service returned an unexpected empty response.", 500);
                    tracked.TargetSystemActivationStatus = "Not Activated";
                }

                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            // Entry Record Target System Validation (spec: "Display Target System Validation Based
            // on Business Rules and Migration API Response") - comes from this same successful
            // response, regardless of whether every submitted document ends up recognized below,
            // so it's set unconditionally here rather than only on a fully-Completed outcome. Same
            // value for every group member, since they share one Entry Number and one response.
            var entryTargetSystemValidation = MapEntryTargetSystemValidation(result.Response.EntryStatus);
            foreach (var (tracked, _) in trackedGroup)
            {
                tracked.TargetSystemValidation = entryTargetSystemValidation;
            }

            // Positional correlation - same rationale as the former SystemMigrationService
            // .ProcessOneAsync (the API's documentId/sequence are not reliable per-item keys; see
            // that history for the confirmed real-world example). documentsToSubmit[i] <->
            // request.SupportingDocuments[i] <-> images[i], same order as submitted (sub-group by
            // sub-group, in the same order they were concatenated into documentsToSubmit above).
            var images = result.Response.Images;

            // More response images than were submitted - a genuine "unmatched" case. Logged for
            // investigation, never inserted (client requirement, 2026-11-12). Logged once for the
            // whole group, not once per sub-group/member.
            if (images.Count > documentsToSubmit.Count)
            {
                for (var i = documentsToSubmit.Count; i < images.Count; i++)
                {
                    _logger.LogWarning(
                        "InitiateMigration: MigrationRecords.Id {Id} - response contained an extra image at position {Position} (documentId {DocumentId}, sequence {Sequence}, fileName {FileName}) with no corresponding submitted document - ignored, not inserted.",
                        representative.Id, i, images[i].DocumentId, images[i].Sequence, images[i].FileName);
                }
            }

            // Changed 2026-12-01: the Entry/Title combination now shows "Migrated" as soon as AT
            // LEAST ONE submitted document succeeds, not only when every document succeeds - only
            // a complete wipeout (recognizedCount == 0) still counts as this combination's own
            // attempt failing outright. A still-failed document isn't silently dropped though -
            // LastFailureReason keeps recording it, and the Reprocess button's own visibility now
            // comes from SdStatus == Failed (RecalculateSupportingDocumentStatusAsync below, set
            // whenever any document is Failed) rather than from this ProcessingStatus, specifically
            // so a document can still be retried after the record itself already reads "Migrated".
            //
            // recognizedCount/missingOrUnrecognized (2026-12-05) are now computed PER SUB-GROUP,
            // from that sub-group's own slice of images - no longer shared across the whole
            // trackedGroup, since two sub-groups can now genuinely submit different documents and
            // get genuinely different outcomes. Only TargetSystemValidation (entry-level, above)
            // and TitleTargetSystemValidation (looked up per member's own TitleSeq, below) are the
            // two values that were always correctly independent of this.
            var offset = 0;
            foreach (var subGroup in subGroups)
            {
                var count = subGroup.DocumentsToSubmit.Count;
                var ownImages = images.Skip(offset).Take(count).ToList();
                offset += count;

                var recognizedCount = 0;
                var missingOrUnrecognized = new List<string>();
                for (var i = 0; i < subGroup.DocumentsToSubmit.Count; i++)
                {
                    var submitted = subGroup.DocumentsToSubmit[i];
                    var image = i < ownImages.Count ? ownImages[i] : null;

                    // An "Others"/unclassified document (sent with DocumentId "OTHERS" - see
                    // DocumentsToSubmit above) is expected to come back with Status "N/A" rather
                    // than Inserted/Duplicate SD, since the API never actually filed it anywhere -
                    // this is a genuine, expected outcome, not a failure, so it doesn't count
                    // toward missingOrUnrecognized and doesn't block the record from reading
                    // "Migrated". (Unconfirmed against a real response sample as of 2026-12-01 -
                    // verify the exact status string once the client's Dev environment actually
                    // returns one.)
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

                // Apply this sub-group's own per-document outcome to every one of its own
                // members' own copy of these rows (each member keeps its own
                // independently-tracked MigrationDocuments rows, even though their content is a
                // guaranteed-identical copy within this ONE sub-group).
                foreach (var tracked in subGroup.Members)
                {
                    var memberDocumentsToSubmit = tracked.Documents
                        .OrderBy(d => d.Id)
                        .Where(d => d.Status is MigrationDocumentStatus.Pending or MigrationDocumentStatus.Failed)
                        .ToList();

                    for (var i = 0; i < memberDocumentsToSubmit.Count; i++)
                    {
                        var document = memberDocumentsToSubmit[i];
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
                    // preserving the original supporting-document information rather than
                    // overwriting it. Each member keeps its own DocumentJson column, now updated
                    // from the same shared response (the full response, same as before - this
                    // column is a raw audit copy, not filtered per sub-group).
                    tracked.DocumentJson = MergeDocumentJsonWithApiResponse(tracked.DocumentJson, result.Response);
                }

                var subGroupTracked = trackedGroup.Where(x => subGroup.Members.Contains(x.Record)).ToList();
                if (recognizedCount > 0)
                {
                    foreach (var (tracked, titleSeq) in subGroupTracked)
                    {
                        tracked.ProcessingStatus = MigrationProcessingStatus.Completed;
                        tracked.ProcessingCompletedAt = now;
                        tracked.MigratedToRdName = tracked.RdName;
                        tracked.TargetSystemActivationStatus = "Activated";
                        // Looked up per member by its own TitleSeq, not assumed to be
                        // TitleStatus[0] - a group carries more than one entry here
                        // (client-confirmed, 2026-12-04).
                        tracked.TitleTargetSystemValidation = MapTitleTargetSystemValidation(result.Response, titleSeq);
                        tracked.LastFailureReason = recognizedCount < subGroup.DocumentsToSubmit.Count
                            ? Truncate(
                                $"{missingOrUnrecognized.Count} of {subGroup.DocumentsToSubmit.Count} supporting document(s) missing or unrecognized in the API response: {string.Join(", ", missingOrUnrecognized)}",
                                500)
                            : null;
                    }
                }
                else
                {
                    foreach (var (tracked, _) in subGroupTracked)
                    {
                        tracked.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                        tracked.LastFailureReason = Truncate(
                            $"{missingOrUnrecognized.Count} of {subGroup.DocumentsToSubmit.Count} supporting document(s) missing or unrecognized in the API response: {string.Join(", ", missingOrUnrecognized)}",
                            500);
                        tracked.TargetSystemActivationStatus = "Not Activated";
                    }
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            foreach (var (tracked, _) in trackedGroup)
            {
                await RecalculateSupportingDocumentStatusAsync(tracked.Id, cancellationToken);
            }

            // No longer gated on trackedGroup[0].Record.ProcessingStatus (2026-12-05) - ProcessingStatus
            // can now genuinely differ across sub-groups within the same trackedGroup, so that single
            // check is no longer a reliable stand-in for "is everything done". Calling this per distinct
            // RequestNumber unconditionally is safe and correct either way: it re-queries the database
            // itself for whether EVERY MigrationRecord under that RequestNumber is actually Completed
            // (see MarkManualValidationRequestMigratedIfCompleteAsync), exactly as the no-call branch
            // above already does unconditionally.
            foreach (var requestNumber in trackedGroup.Select(x => x.Record.RequestNumber).Distinct())
            {
                await MarkManualValidationRequestMigratedIfCompleteAsync(requestNumber, cancellationToken);
            }

            // Reprocess Migration (spec section 10.2) - re-clicking Initiate Migration on a record
            // that already failed at least once IS that reprocess attempt (for a RetryPending row
            // claimed via InitiateMigrationAsync), so it's logged under that name specifically when
            // this isn't the first attempt. Suppressed for ReprocessAsync's own explicit Reprocess
            // action (for a Failed row), which writes its own RecordHistory entry separately. One
            // entry per group member (keeps today's "one row per MigrationRecords.Id" audit model).
            if (!isExplicitReprocess)
            {
                var loggedAny = false;
                foreach (var (tracked, _) in trackedGroup)
                {
                    if (tracked.AttemptCount > 1 && tracked.ProcessingStatus == MigrationProcessingStatus.Completed)
                    {
                        var reprocessDisplayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
                        _context.RecordHistory.Add(new RecordHistory
                        {
                            TableName = RecordHistoryTables.MigrationRecords,
                            RecordId = tracked.Id,
                            RefNo = tracked.RequestNumber,
                            Action = "Reprocess Migration",
                            Remarks = $"Attempt {tracked.AttemptCount} completed successfully.",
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
            // Never leave a record stuck in "Processing" forever.
            var message = Truncate(ex.Message, 500);
            foreach (var (tracked, _) in trackedGroup)
            {
                tracked.ProcessingStatus = MigrationProcessingStatus.RetryPending;
                tracked.LastFailureReason = message;
                tracked.TargetSystemActivationStatus = "Not Activated";
            }

            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    // Client requirement, 2026-11-28: once every Entry-Number-Range x Title-Sequence combination
    // generated for one Manual Validation sibling (one ManualValidationRequests row, identified by
    // RequestNumber) has genuinely finished migrating (ProcessingStatus = Completed - never just
    // "attempted"), stamp that sibling's MigratedAt so it drops out of Manual Validation's own
    // listing (BuildSearchQuery's base query already filters MigratedAt IS NOT NULL - it was
    // simply never populated before this). Deliberately touches ONLY ManualValidationRequests -
    // MigrationRecords/MigrationDocuments/RecordHistory (Migration Monitoring's own data and
    // history) are never modified or hidden by this. A no-op for a non-Manual-Validation-origin
    // record (no matching RequestNumber row) or one already stamped.
    private async Task MarkManualValidationRequestMigratedIfCompleteAsync(string requestNumber, CancellationToken cancellationToken)
    {
        var allCompleted = await _context.MigrationRecords.AsNoTracking()
            .Where(m => m.RequestNumber == requestNumber)
            .AllAsync(m => m.ProcessingStatus == MigrationProcessingStatus.Completed, cancellationToken);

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
    // (client-confirmed, 2026-11-13: there is no separate PHILARIS-RD write endpoint - submitting
    // this one document to CreateSDConversion again, under a renamed file name, IS how it gets
    // additionally registered in PHILARIS-RD without replacing the existing image there) -
    // submitting only this one document, with the same RdCode/TitleSeq/EntryNumber already used
    // for this Entry Record's own migration. The file is renamed first (continuing this document
    // type's own sequence, same convention as ApplyRealDocumentCorrectionsAsync) so the API sees a
    // genuinely new file rather than the one it already flagged as a duplicate.
    public async Task<MigrationDetailDto> InsertAsNewDocumentAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default)
    {
        var trimmedRemarks = ValidateRemarks(remarks);
        var document = await GetDuplicateDocumentForActionAsync(migrationId, documentId, cancellationToken);
        var record = document.MigrationRecord;

        if (!decimal.TryParse(record.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var titleSeq))
        {
            throw new BusinessValidationException("Title Sequence is missing or invalid for this Entry Record.");
        }

        var originalPath = document.SourceImagePath;
        if (string.IsNullOrWhiteSpace(originalPath) || !System.IO.File.Exists(originalPath))
        {
            throw new BusinessValidationException($"The original image file for '{document.FileName}' could not be found on disk.");
        }

        var siblingDocuments = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.MigrationRecordId == migrationId)
            .ToListAsync(cancellationToken);

        var code = document.CodeLookup?.Code ?? document.DocumentName;
        var name = document.CodeLookup?.Name ?? document.DocumentName;

        var directory = Path.GetDirectoryName(originalPath)!;
        var extension = Path.GetExtension(originalPath);
        var sequence = NextSequenceForRealDocuments(siblingDocuments, code, name);
        var newFileName = $"{SanitizeForFileName(code)}_{SanitizeForFileName(name)}_{sequence}{extension}";
        var newPath = Path.Combine(directory, newFileName);

        var renamed = !string.Equals(newPath, originalPath, StringComparison.OrdinalIgnoreCase);
        if (renamed)
        {
            try
            {
                System.IO.File.Move(originalPath, newPath);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // A rename on a network share can genuinely succeed on the file server even when
                // the acknowledgment back to this call is lost or times out - .NET then reports a
                // failure here even though the file is already sitting at newPath (confirmed
                // 2026-12-04: visibly renamed in File Explorer despite this exact exception).
                // Blindly treating that as a failure would leave this document's SourceImagePath
                // pointing at originalPath, which no longer exists under that name - breaking the
                // very next Exists check (on this or any other action) on this document. Checking
                // whether the rename actually landed before giving up avoids that stuck state.
                if (!System.IO.File.Exists(newPath))
                {
                    throw;
                }
            }
        }

        try
        {
            var request = new SdAutoConversionRequest
            {
                RdCode = record.RdCode,
                // One-element list - see ProcessMigrationGroupAsync's identical TitleSeq construction.
                TitleSeq = new[] { titleSeq },
                // RangeEntryNumber (corrected 2026-11-27), not EntryNumbersCsv - see
                // ProcessMigrationGroupAsync's identical request construction for why.
                EntryNumber = record.RangeEntryNumber ?? string.Empty,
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
                if (renamed)
                {
                    System.IO.File.Move(newPath, originalPath);
                }

                throw new BusinessValidationException("Unable to insert the image as a new image. Please review the failure reason.");
            }

            if (image.Status == "Duplicate SD")
            {
                // The API itself still recognized this as a duplicate even under the renamed
                // file - the insertion did not actually happen, so this stays Duplicate SD
                // (spec: retain the Duplicate SD status on failure), not InsertedAsNew.
                document.ReasonForFailing = "The SD Auto Conversion API still reported this document as a duplicate after renaming.";
                await _context.SaveChangesAsync(cancellationToken);
                if (renamed)
                {
                    System.IO.File.Move(newPath, originalPath);
                }

                throw new BusinessValidationException("Unable to insert the image as a new image. Please review the failure reason.");
            }

            document.FileName = !string.IsNullOrWhiteSpace(image.FileName) ? image.FileName : newFileName;
            document.SourceImagePath = newPath;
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
            // A file-system error surfacing from inside the try block above (most commonly
            // SdAutoConversionClient.CreateSdConversionAsync's own File.OpenRead on the renamed
            // path, e.g. an unreachable network share) still needs to persist a Reason for
            // Failing like every other failure branch in this method (spec: "Display the failure
            // reason in the Reason for Failing column") - it was previously just rethrown raw,
            // which left the column blank and the file renamed on disk.
            document.ReasonForFailing = Truncate(ex.Message, 500);
            if (renamed && System.IO.File.Exists(newPath) && !System.IO.File.Exists(originalPath))
            {
                System.IO.File.Move(newPath, originalPath);
            }

            await _context.SaveChangesAsync(cancellationToken);
            throw new BusinessValidationException("Unable to insert the image as a new image. Please review the failure reason.");
        }

        document.PerformedByUserId = _currentUserService.UserId;
        document.ActionDate = DateTime.UtcNow;

        // "Performed By" (Associated Title Records' own document detail pane, spec, 2026-12-05):
        // FirstName_LastName, the same display name Action History's own ByUsername already shows
        // (GetDisplayNameAsync), not the raw login username/email - falls back to that raw username
        // only if the user's name can't be resolved (e.g. the account was since deleted).
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        document.PerformedByUsername = displayName ?? _currentUserService.Username;
        var affectedRecordIds = new HashSet<int> { migrationId };
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = migrationId,
            RefNo = record.RequestNumber,
            Action = "Insert as New Image",
            Remarks = $"Image File Name: {document.FileName} | Remarks: {trimmedRemarks}",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        // Propagates to every sub-group sibling's own guaranteed-identical copy of this exact
        // document (2026-12-05) - same reasoning as ConfirmDuplicateAsync above. The physical file
        // was only ever renamed ONCE (originalPath -> newPath is the same file on disk every
        // sub-group sibling's own row already referenced) - this only updates each sibling's own
        // bookkeeping columns to point at that same renamed file and outcome, never a second
        // physical rename or a second API submission.
        foreach (var (sibling, siblingRecord) in await FindSiblingDuplicateDocumentsAsync(record, originalPath, cancellationToken))
        {
            sibling.FileName = document.FileName;
            sibling.SourceImagePath = document.SourceImagePath;
            sibling.DestinationPath = document.DestinationPath;
            sibling.SizeBytes = document.SizeBytes;
            sibling.Sequence = document.Sequence;
            sibling.ReasonForFailing = null;
            sibling.Status = MigrationDocumentStatus.InsertedAsNew;
            sibling.TargetSystemValidation = document.TargetSystemValidation;
            sibling.PerformedByUserId = document.PerformedByUserId;
            sibling.PerformedByUsername = document.PerformedByUsername;
            sibling.ActionDate = document.ActionDate;
            affectedRecordIds.Add(siblingRecord.Id);

            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.MigrationRecords,
                RecordId = siblingRecord.Id,
                RefNo = siblingRecord.RequestNumber,
                Action = "Insert as New Image",
                Remarks = $"Image File Name: {sibling.FileName} | Remarks: {trimmedRemarks} (same document, also inserted via another Title Record)",
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });
        }

        await _context.SaveChangesAsync(cancellationToken);
        foreach (var affectedId in affectedRecordIds)
        {
            await RecalculateSupportingDocumentStatusAsync(affectedId, cancellationToken);
        }

        return await GetByIdAsync(migrationId, cancellationToken);
    }

    public async Task<MigrationDetailDto> ConfirmDuplicateAsync(int migrationId, int documentId, string remarks, CancellationToken cancellationToken = default)
    {
        var trimmedRemarks = ValidateRemarks(remarks);
        var document = await GetDuplicateDocumentForActionAsync(migrationId, documentId, cancellationToken);
        var originalSourceImagePath = document.SourceImagePath;

        document.Status = MigrationDocumentStatus.ConfirmedDuplicate;
        document.PerformedByUserId = _currentUserService.UserId;
        document.ActionDate = DateTime.UtcNow;

        // "Performed By" - FirstName_LastName, same as InsertAsNewDocumentAsync's own comment above.
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        document.PerformedByUsername = displayName ?? _currentUserService.Username;
        var affectedRecordIds = new HashSet<int> { migrationId };
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = migrationId,
            RefNo = document.MigrationRecord.RequestNumber,
            Action = "Confirm Duplicate",
            Remarks = $"Image File Name: {document.FileName} | Remarks: {trimmedRemarks}",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        // Propagates to every sub-group sibling's own guaranteed-identical copy of this exact
        // document (2026-12-05) - same reasoning as ManualValidationService's own duplicate-flag
        // propagation - so resolving one Title's copy doesn't leave an identical twin under
        // another Title still sitting at Duplicate SD.
        foreach (var (sibling, siblingRecord) in await FindSiblingDuplicateDocumentsAsync(document.MigrationRecord, originalSourceImagePath, cancellationToken))
        {
            sibling.Status = MigrationDocumentStatus.ConfirmedDuplicate;
            sibling.PerformedByUserId = document.PerformedByUserId;
            sibling.PerformedByUsername = document.PerformedByUsername;
            sibling.ActionDate = document.ActionDate;
            affectedRecordIds.Add(siblingRecord.Id);

            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.MigrationRecords,
                RecordId = siblingRecord.Id,
                RefNo = siblingRecord.RequestNumber,
                Action = "Confirm Duplicate",
                Remarks = $"Image File Name: {sibling.FileName} | Remarks: {trimmedRemarks} (same document, also confirmed via another Title Record)",
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });
        }

        await _context.SaveChangesAsync(cancellationToken);
        foreach (var affectedId in affectedRecordIds)
        {
            await RecalculateSupportingDocumentStatusAsync(affectedId, cancellationToken);
        }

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
        // SdStatus at all while any of them haven't been attempted yet (e.g. a Document Type
        // correction on a still-unsubmitted record also calls this), or an all-Pending set would
        // otherwise fall into the "nothing duplicate/N-A" else branch below and be wrongly
        // reported as fully migrated before any attempt was ever made.
        if (documents.Any(s => s == MigrationDocumentStatus.Pending))
        {
            return;
        }

        // Priority order per the client's written Supporting Document Status acceptance criteria
        // (2026-12-04), highest to lowest - each condition's own exclusions (e.g. (c)/(d) both
        // require zero N/A/Failed, not just "at least one of X") are checked explicitly rather than
        // inferred, so a genuine three-way mix (e.g. Migrated + Duplicate SD + N/A together) falls
        // through to (f) Mixed instead of being misread as (c) or (d).
        var duplicateCount = documents.Count(s => s == MigrationDocumentStatus.DuplicateSd);
        var notApplicableCount = documents.Count(s => s == MigrationDocumentStatus.NotApplicable);
        var resolvedOrMigratedCount = documents.Count(s =>
            s is MigrationDocumentStatus.Migrated or MigrationDocumentStatus.InsertedAsNew or MigrationDocumentStatus.ConfirmedDuplicate);

        SupportingDocumentStatus newStatus;
        if (documents.Any(s => s == MigrationDocumentStatus.Failed))
        {
            // (a) Failed - highest priority, regardless of how everything else resolved.
            newStatus = SupportingDocumentStatus.Failed;
        }
        else if (duplicateCount == documents.Count)
        {
            // (b) All Supporting Documents are Duplicate SD - every document is a duplicate, none
            // migrated/resolved/N-A.
            newStatus = SupportingDocumentStatus.AllDuplicate;
        }
        else if (resolvedOrMigratedCount > 0 && duplicateCount > 0 && notApplicableCount == 0)
        {
            // (c) Supporting Documents Migrated with Duplicate SD - at least one migrated and at
            // least one duplicate, no N/A (checked explicitly, not just "duplicate present").
            newStatus = SupportingDocumentStatus.PartiallyDuplicate;
        }
        else if (resolvedOrMigratedCount > 0 && notApplicableCount > 0 && duplicateCount == 0)
        {
            // (d) Supporting Documents Migrated with N/A - at least one migrated and at least one
            // N/A, no duplicate.
            newStatus = SupportingDocumentStatus.MigratedWithNA;
        }
        else if (resolvedOrMigratedCount == documents.Count)
        {
            // (e) All Supporting Documents Migrated - every document migrated/resolved, no
            // duplicate/N-A.
            newStatus = SupportingDocumentStatus.AllMigrated;
        }
        else
        {
            // (f) Mixed Supporting Document Status - catch-all for any combination not satisfying
            // (a)-(e) above (e.g. Migrated + Duplicate SD + N/A together, or every document N/A
            // with nothing ever actually migrated).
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
            .Include(d => d.MigrationRecord)
            .Include(d => d.CodeLookup)
            .FirstOrDefaultAsync(d => d.Id == documentId && d.MigrationRecordId == migrationId, cancellationToken)
            ?? throw new NotFoundException("Supporting document", documentId);

        if (document.Status != MigrationDocumentStatus.DuplicateSd)
        {
            throw new ConflictException("This supporting document has already been resolved.");
        }

        return document;
    }

    // Finds every OTHER MigrationRecord sharing `record`'s own EntryNumbersCsv value (its sub-group
    // sibling, per ProcessMigrationGroupAsync's own EntryNumbersCsv-based grouping - see that
    // method's comment) and, within each, the document that is a guaranteed-identical copy of the
    // one being resolved - matched by `originalSourceImagePath` (must be captured by the caller
    // BEFORE any rename, since that's the one value every sub-group sibling's own copy was created
    // with identically - see ManualValidationService.DocumentIdentityKey's equivalent reasoning).
    // Only a sibling copy still sitting at Duplicate SD itself is matched - one already resolved
    // (independently, or by a previous call to this same propagation) is left untouched, never
    // re-resolved. A blank EntryNumbersCsv never matches anything (solo instance, same convention
    // ProcessMigrationGroupAsync's own sub-grouping uses).
    private async Task<List<(MigrationDocument Document, MigrationRecord Record)>> FindSiblingDuplicateDocumentsAsync(
        MigrationRecord record, string? originalSourceImagePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.EntryNumbersCsv) || string.IsNullOrWhiteSpace(originalSourceImagePath))
        {
            return [];
        }

        var trimmedCsv = record.EntryNumbersCsv.Trim();
        var siblingRecords = await _context.MigrationRecords
            .Include(m => m.Documents)
            .Where(m => m.Id != record.Id
                && m.RdCode == record.RdCode
                && m.RangeEntryNumber == record.RangeEntryNumber
                // Added 2026-12-05 (client-confirmed): also scoped to the same MigrationBatchId, so
                // a resubmission that happens to carry the same EntryNumbersCsv as an earlier,
                // separate batch never reaches back and resolves that earlier batch's own document
                // - propagation must stay inside the one record/batch the acted-upon document
                // belongs to. Null-safe (EF translates == on a nullable column correctly), so
                // legacy rows (MigrationBatchId still null) keep matching each other exactly as
                // before this column existed.
                && m.MigrationBatchId == record.MigrationBatchId
                && m.EntryNumbersCsv != null && m.EntryNumbersCsv.Trim() == trimmedCsv)
            .ToListAsync(cancellationToken);

        return siblingRecords
            .SelectMany(m => m.Documents
                .Where(d => d.Status == MigrationDocumentStatus.DuplicateSd
                    && string.Equals(d.SourceImagePath, originalSourceImagePath, StringComparison.OrdinalIgnoreCase))
                .Select(d => (Document: d, Record: m)))
            .ToList();
    }

    // Manual corrections Save (spec section 4): persists RD Code (only when this record is
    // currently "Target RD Not Identified") and/or Others -> real Document Type corrections
    // together, in one transaction (a single SaveChangesAsync call), and records one "Save" Action
    // History entry listing only the fields that actually changed.
    public async Task<MigrationDetailDto> SaveCorrectionsAsync(int id, SaveMigrationCorrectionsRequestDto request, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords
            .Include(r => r.Documents).ThenInclude(d => d.CodeLookup)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        var changeDescriptions = new List<string>();

        // The hidden RdCode field always carries the record's current value, whether or not the
        // user actually touched the RD Code combobox (it isn't cleared like DocumentCorrectionsJson
        // is) - only an ACTUAL change counts as a correction request, otherwise every Save on an
        // already-identified record would incorrectly hit the "already identified" guard below.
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

        try
        {
            if (documentCorrections.Count > 0)
            {
                // record.Documents always has one row per supporting document from the moment
                // this record entered Migration Monitoring - there is no longer a "pending,
                // Document_Json-only" case to route to separately.
                await ApplyRealDocumentCorrectionsAsync(record, documentCorrections, renamesToRollBack, changeDescriptions, cancellationToken);
            }

            var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.MigrationRecords,
                RecordId = record.Id,
                RefNo = record.RequestNumber,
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
    // its RD Code didn't resolve at creation time - the only realistic scenario this gate applies
    // to, since a Manual Validation-origin row already requires a resolved RD Code and no "Others"
    // documents before ManualValidationService ever creates it in the first place (see
    // MigrationDetailDto.CanMarkReadyForMigration for the exact visibility rule). Note: fixing RD
    // Code here no longer leads anywhere further automatically, since "Initiate Migration" has been
    // removed from this page (client requirement, 2026-11-27) - an accepted limitation for any
    // already-stuck legacy System-Migration row, since this origin is being retired.
    public async Task MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords
            .Include(r => r.Documents).ThenInclude(d => d.CodeLookup)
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

        // record.Documents always has one row per supporting document from the moment this record
        // entered Migration Monitoring - there is no longer a "pending, Document_Json-only" case.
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

        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = record.Id,
            RefNo = record.RequestNumber,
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
    // "Supporting Documents Migrated with N/A" but not yet "Migrated" overall - see
    // GetByIdAsync's canTriggerReadyForMigration computation for the exact gate, re-checked here
    // server-side since a client can't be trusted to enforce it. Only records the Action History
    // entry and returns - the caller (MigrationsController) enqueues the actual background
    // processing via the same IBackgroundTaskQueue + ProcessEntryNumbersSequentiallyAsync path
    // Manual Validation's own Ready for Migration uses, so the logic itself is never duplicated.
    public async Task TriggerReadyForMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await _context.MigrationRecords.AsNoTracking()
            .Include(r => r.Documents)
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

        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.MigrationRecords,
            RecordId = record.Id,
            RefNo = record.RequestNumber,
            Action = "Ready for Migration",
            Remarks = "This Entry Record is now ready to migrate.",
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
    }

    // Reprocess (Migration Details button, shown when ProcessingStatus = Failed or RetryPending -
    // both display as the same "Failed Migration" consolidated status, see
    // ConsolidatedMigrationStatus, so the user can't otherwise tell them apart) - a record nothing
    // automatically retries. Now that "Initiate Migration" no longer exists on Migration Monitoring
    // (client requirement, 2026-11-27), this is the ONLY way left to retry a RetryPending row (an
    // API-call-level failure - network/timeout/incomplete response - as opposed to Failed, reserved
    // for genuinely bad data: no supporting documents, an invalid Title Sequence) - without this,
    // such a row would be stuck forever with no way to resubmit it.
    //
    // Generalized 2026-12-04 (client-confirmed grouping): resubmits the WHOLE (RdCode,
    // RangeEntryNumber) group together, not just the clicked id - every sibling Title currently
    // eligible for Reprocess (same CanReprocess predicate the button's own visibility already
    // uses) goes out in the same CreateSDConversion call this time, since that's what would happen
    // for a fresh "Ready for Migration" dispatch too. A sibling that's already clean/Completed is
    // left untouched, not resubmitted. A group of 1 (today's common case) behaves exactly as
    // before. Claims the eligible group atomically (same atomic-claim shape as
    // InitiateMigrationAsync/InitiateMigrationGroupAsync) and reuses the same
    // ProcessMigrationGroupAsync core. Only documents still Pending/Failed are resubmitted (see
    // ProcessMigrationGroupAsync's documentsToSubmit filter) - a document that already succeeded on
    // a prior attempt (Migrated/DuplicateSd/etc.) is left untouched, not resent.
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
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            ?? throw new NotFoundException("Migration record", id);

        // Every sibling sharing this record's own (RdCode, RangeEntryNumber) that's ALSO currently
        // satisfying the Reprocess button's own visibility rule (Details.cshtml's canReprocess /
        // MapToListItem's CanReprocess - also claims a Completed record whose SdStatus is Failed,
        // changed 2026-12-01, now that partial document success already shows "Migrated" instead of
        // waiting for every document to succeed).
        var eligibleIds = await _context.MigrationRecords.AsNoTracking()
            .Where(m => m.RdCode == preCheck.RdCode && m.RangeEntryNumber == preCheck.RangeEntryNumber
                && (m.ProcessingStatus == MigrationProcessingStatus.Failed
                    || m.ProcessingStatus == MigrationProcessingStatus.RetryPending
                    || (m.ProcessingStatus == MigrationProcessingStatus.Completed && m.SdStatus == SupportingDocumentStatus.Failed)))
            .Select(m => m.Id)
            .ToListAsync(cancellationToken);

        // The clicked record must itself be eligible - defensive only, since the query above
        // already matches it whenever CanReprocess (the button's own visibility rule) is true,
        // which is the only way this action is reachable.
        if (!eligibleIds.Contains(id))
        {
            throw new ConflictException("This Entry Record is not currently in a Failed Migration status, or is already being processed.");
        }

        // Captured before the claim below clears LastFailureReason - spec: "keep old message in
        // Log" when a Reprocess attempt fails again, so the previous failure reason isn't silently
        // discarded, only the live Reason for Failing column is overwritten with the latest one.
        var previousFailureReasonById = await _context.MigrationRecords.AsNoTracking()
            .Where(m => eligibleIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.LastFailureReason, cancellationToken);

        var claimedAt = DateTime.UtcNow;
        var claimed = await _context.MigrationRecords
            .Where(m => eligibleIds.Contains(m.Id) && (m.ProcessingStatus == MigrationProcessingStatus.Failed
                || m.ProcessingStatus == MigrationProcessingStatus.RetryPending
                || (m.ProcessingStatus == MigrationProcessingStatus.Completed && m.SdStatus == SupportingDocumentStatus.Failed)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.ProcessingStatus, MigrationProcessingStatus.Processing)
                .SetProperty(m => m.ProcessingStartedAt, claimedAt)
                .SetProperty(m => m.LastAttemptAt, claimedAt)
                .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                .SetProperty(m => m.LastFailureReason, (string?)null),
                cancellationToken);

        if (claimed == 0)
        {
            throw new ConflictException("This Entry Record is not currently in a Failed Migration status, or is already being processed.");
        }

        var trackedRecords = await _context.MigrationRecords
            .Include(r => r.Documents)
            .Where(m => eligibleIds.Contains(m.Id) && m.ProcessingStatus == MigrationProcessingStatus.Processing && m.ProcessingStartedAt == claimedAt)
            .ToListAsync(cancellationToken);

        var trackedGroup = new List<(MigrationRecord Record, decimal TitleSeq)>();
        foreach (var tracked in trackedRecords)
        {
            if (tracked.Documents.Count == 0)
            {
                tracked.ProcessingStatus = MigrationProcessingStatus.Failed;
                tracked.LastFailureReason = "No supporting documents found for this Entry Record.";
                continue;
            }

            if (!decimal.TryParse(tracked.TitleSequence, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var memberTitleSeq))
            {
                tracked.ProcessingStatus = MigrationProcessingStatus.Failed;
                tracked.LastFailureReason = "Title Sequence is missing or invalid for this Entry Record.";
                continue;
            }

            trackedGroup.Add((tracked, memberTitleSeq));
        }

        if (trackedGroup.Count != trackedRecords.Count)
        {
            await _context.SaveChangesAsync(cancellationToken);
        }

        if (trackedGroup.Count > 0)
        {
            await ProcessMigrationGroupAsync(trackedGroup, isExplicitReprocess: true, cancellationToken);
        }

        var claimedIds = trackedRecords.Select(t => t.Id).ToList();
        var updatedRecords = await _context.MigrationRecords.AsNoTracking()
            .Where(m => claimedIds.Contains(m.Id))
            .ToListAsync(cancellationToken);

        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        foreach (var record in updatedRecords)
        {
            var previousFailureReason = previousFailureReasonById.GetValueOrDefault(record.Id);
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.MigrationRecords,
                RecordId = record.Id,
                RefNo = record.RequestNumber,
                Action = "Reprocess Migration",
                // Checks SdStatus, not just ProcessingStatus == Completed (changed 2026-12-01) - a
                // reprocess attempt that resubmitted 2 still-failed documents and only fixed 1 of them
                // now leaves the record at ProcessingStatus = Completed (partial success already shows
                // "Migrated"), but SdStatus stays Failed for the one that's still broken - that attempt
                // did NOT fully complete, so it must still log the "did not complete" outcome (spec:
                // "record the failed reprocessing attempt in Action History"), not a clean success line.
                Remarks = record.ProcessingStatus == MigrationProcessingStatus.Completed && record.SdStatus != SupportingDocumentStatus.Failed
                    ? trimmedRemarks
                    : Truncate($"{trimmedRemarks} | Outcome: Reprocess attempt did not complete. Previous failure reason: {(string.IsNullOrWhiteSpace(previousFailureReason) ? "(none)" : previousFailureReason)} | Latest failure reason: {record.LastFailureReason}", 500),
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });
        }

        await _context.SaveChangesAsync(cancellationToken);

        foreach (var record in updatedRecords)
        {
            await RecalculateSupportingDocumentStatusAsync(record.Id, cancellationToken);
        }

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
    private async Task ApplyRealDocumentCorrectionsAsync(
        MigrationRecord record,
        List<DocumentCorrectionItemDto> corrections,
        List<(string NewPath, string OriginalPath)> rollbacks,
        List<string> changeDescriptions,
        CancellationToken cancellationToken)
    {
        var documentsById = record.Documents.ToDictionary(d => d.Id);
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

            if (!string.IsNullOrWhiteSpace(document.SourceImagePath))
            {
                if (!System.IO.File.Exists(document.SourceImagePath))
                {
                    throw new BusinessValidationException($"The original image file for '{originalFileName}' could not be found on disk. The Document Type change was not saved.");
                }

                var directory = Path.GetDirectoryName(document.SourceImagePath)!;
                var extension = Path.GetExtension(document.SourceImagePath);
                var sequence = NextSequenceForRealDocuments(record.Documents, newType.Code, newType.Name);
                var newFileName = $"{SanitizeForFileName(newType.Code)}_{SanitizeForFileName(newType.Name)}_{sequence}{extension}";
                var newPath = Path.Combine(directory, newFileName);

                if (!string.Equals(newPath, document.SourceImagePath, StringComparison.OrdinalIgnoreCase))
                {
                    System.IO.File.Move(document.SourceImagePath, newPath);
                    rollbacks.Add((newPath, document.SourceImagePath));
                }

                document.SourceImagePath = newPath;
                document.FileName = newFileName;
            }

            document.CodeLookupId = newType.Id;
            // Kept in sync with CodeLookupId - submission (InitiateMigrationAsync) now sources
            // DocumentId straight from this row's own DocumentName, so without this a later
            // (re)submission would still send the stale "OTHERS" value to the external API even
            // after a successful correction.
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
        }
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
        IReadOnlyList<MigrationRecord> titleRecords,
        IReadOnlyList<MigrationRecordLogEntry> history,
        bool isTargetRdNotIdentified,
        bool canMarkReadyForMigration,
        bool canTriggerReadyForMigration,
        bool canReadyForMigrationSystem,
        IReadOnlyList<RecordHistory> userActions,
        string alreadyAssociatedTitleValue) => new()
    {
        Id = r.Id,
        RequestNumber = r.RequestNumber,
        MigrationDate = r.MigrationDate,
        RdCode = r.RdCode,
        RdName = r.RdName,
        EntryNumbersCsv = r.EntryNumbersCsv,
        Title = r.Title,
        TitleType = r.TitleType?.ToString(),
        Plan = r.Plan,
        Block = r.Block,
        Lot = r.Lot,
        TitleSequence = r.TitleSequence,
        MigrationStatus = ConsolidatedMigrationStatus(r),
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
        // Images table and the viewer's Previous/Next navigation share this exact same order
        // (the JS simply walks the array this DTO list is rendered from), so they can never
        // disagree. Nulls (unresolved Document Type) sort first.
        //
        // Deduped by distinct EntryNumbersCsv (2026-12-05) - a raw union of every sibling's own
        // Documents (2026-12-04's first version of this) double-listed two Titles that share one
        // EntryNumbersCsv value, since each keeps its own, separately-tracked but
        // guaranteed-identical copy of the same documents (same invariant
        // ProcessMigrationGroupAsync's own sub-grouping now relies on for submission - see its
        // comment). One representative (lowest Id) per distinct EntryNumbersCsv value found across
        // r + every sibling in titleRecords is picked, and only THAT representative's own Documents
        // are shown - r's own EntryNumbersCsv value is never excluded/special-cased here (unlike
        // the old raw-union version), since it's just one more value in the same grouping.
        Documents = new[] { r }.Concat(titleRecords.Where(t => t.Id != r.Id))
            .GroupBy(m => !string.IsNullOrWhiteSpace(m.EntryNumbersCsv) ? $"csv:{m.EntryNumbersCsv.Trim()}" : $"solo:{m.Id}")
            .Select(g => g.OrderBy(m => m.Id).First())
            .SelectMany(owner => owner.Documents.Select(d => (Document: d, Owner: owner)))
            .OrderBy(x => x.Document.CodeLookup?.Name)
            .ThenBy(x => x.Document.FileName)
            .Select(x => new MigrationDocumentDto
            {
                Id = x.Document.Id,
                MigrationRecordId = x.Owner.Id,
                DocumentName = x.Document.DocumentName,
                FileName = x.Document.FileName,
                Status = x.Document.Status.ToString(),
                ExistingFileName = x.Document.ExistingFileName,
                PerformedBy = x.Document.PerformedByUsername,
                ActionDate = x.Document.ActionDate,
                DestinationPath = x.Document.DestinationPath,
                SizeBytes = x.Document.SizeBytes,
                DocumentType = x.Document.CodeLookup?.Name,
                SourceImagePath = x.Document.SourceImagePath,
                // Document-level value (MigrationDocuments.TargetSystemValidation) - independent
                // of the parent record's own value at r.TargetSystemValidation, used for the
                // Entry/Title level displays instead (see those two mappings).
                TargetSystemValidation = x.Document.TargetSystemValidation,
                ReasonForFailing = x.Document.ReasonForFailing,
                // Editable while still unresolved (CodeLookupId null - "Others") - see
                // MigrationService.ApplyRealDocumentCorrectionsAsync - OR, changed 2026-12-01,
                // while it WAS originally Others and hasn't actually migrated successfully yet:
                // a correction that's still Pending/Failed/NotApplicable can still be fixed again
                // (and is what Reprocess resubmits); only a genuine success locks it permanently.
                // Restricted to x.Owner.Id == r.Id (2026-12-04): Document Type correction is
                // submitted through Save, which only ever targets the opened record's own id -
                // a pooled-in sibling's document stays view-only here; open that sibling's own
                // Details page to correct it.
                CanChangeDocumentType = x.Owner.Id == r.Id && (x.Document.CodeLookupId is null
                    || (x.Document.WasOriginallyOthers && x.Document.Status is not (MigrationDocumentStatus.Migrated
                        or MigrationDocumentStatus.DuplicateSd
                        or MigrationDocumentStatus.InsertedAsNew
                        or MigrationDocumentStatus.ConfirmedDuplicate))),
                IsUnclassified = x.Document.CodeLookupId is null,
            })
            .ToArray(),
        TitleRecords = titleRecords.Select(t => new MigrationTitleRecordDto
        {
            Id = t.Id,
            Title = t.Title,
            TitleSequence = t.TitleSequence,
            MigrationType = t.MigrationType?.ToString(),
            MigrationStatus = TitleLevelMigrationStatus(t, alreadyAssociatedTitleValue) ?? string.Empty,
            // Associated Title-level value ("Already Associated"/"Associated") - distinct from
            // t.TargetSystemValidation, which is this same row's own Entry Record-level value
            // ("Existing"/"Not Existing"). Every sibling here (including the currently-opened
            // record itself, which is always included in titleRecords) has both values on its own
            // row - see MigrationRecord.TitleTargetSystemValidation.
            TargetSystemValidation = t.TitleTargetSystemValidation,
            ReasonForFailing = t.LastFailureReason,
        }).ToArray(),
        ActionHistory = history.Select(h => new MigrationActionHistoryDto
        {
            ActionDate = h.Log_Date,
            Activity = DisplayLogActivity(h.Log_Activity),
            MigrationType = h.MigrationType,
            Status = !string.IsNullOrEmpty(h.ProcessingStatus)
                ? h.ProcessingStatus
                : h.MigrationStatus ?? string.Empty,
            PerformedBy = h.ProcessedByUsername,
            Remarks = h.LastFailureReason,
        })
        .Concat(userActions.Select(h => new MigrationActionHistoryDto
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
    // resubmit" branch finalizes a record without making a fresh API call (so there's no response
    // to read a per-title status from). Every branch that DOES make a live call instead reads the
    // outcome straight from the response - see MapTitleTargetSystemValidation below. Before
    // 2026-12-04 this was the only mechanism, for every branch: the external API's old singular
    // titleStatus field was client-confirmed (2026-11-28) to always just report success/
    // association generically, never reliably distinguishing "already associated before" from
    // "associated for the first time" - that limitation no longer applies to the new per-title
    // TitleStatus list, which is why this fallback is now this narrow.
    private async Task<string> ComputeTitleTargetSystemValidationAsync(MigrationRecord tracked, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tracked.TitleSequence))
        {
            // No reliable identity to match "this same Title" against another row - can't tell
            // whether it was previously associated, so treat as a first-time association rather
            // than risk a false "Already Associated" match.
            return _configuration["TargetSystemValidation:TitleNewValue"] ?? "Associated";
        }

        var previouslyMigrated = await _context.MigrationRecords.AsNoTracking()
            .AnyAsync(m => m.Id != tracked.Id
                && m.RdCode == tracked.RdCode
                && m.TitleSequence == tracked.TitleSequence
                && m.ProcessingStatus == MigrationProcessingStatus.Completed,
                cancellationToken);

        return previouslyMigrated
            ? _configuration["TargetSystemValidation:ExistingTitleValue"] ?? "Already Associated"
            : _configuration["TargetSystemValidation:TitleNewValue"] ?? "Associated";
    }

    // Associated Title-level Target System Validation, read directly from this same call's own
    // response (client-confirmed 2026-12-04 - see SdAutoConversionResponseDto.TitleStatus).
    // Matched by TitleSeq rather than assumed to be response.TitleStatus[0], since a future
    // grouped-by-RangeEntryNumber call will carry more than one entry here. Falls back to the same
    // default a brand-new title gets (TargetSystemValidation:TitleNewValue) if this record's own
    // TitleSeq is unexpectedly missing from the list - logged, since every submitted TitleSeq
    // should have its own entry in a well-formed response.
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

    // FileName is saved as whatever the SD Auto Conversion API itself returned for this image, not
    // the name we submitted - mirrors SystemMigrationService.UpsertMigrationDocument exactly (same
    // rationale: the API is free to alter the filename it echoes back). Matching an existing row
    // across retries is done by POSITION (see the caller), not by this value.
    // FileName is saved as whatever the SD Auto Conversion API itself returned for this image -
    // not the name we submitted, even though the API is free to alter it. Falls back to our own
    // submitted name only if the response omits fileName entirely. "document" is always a
    // pre-existing, already-tracked MigrationDocuments row (created when this record was marked
    // Ready for Migration - see ManualValidationService.MarkReadyForMigrationAsync) - this only
    // ever UPDATES it in place, never inserts (client requirement, 2026-11-12).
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
        // time). image.Status is only ever "Duplicate SD" or "Inserted" by this point - the caller
        // only reaches here for a recognized status (see the missing/unrecognized branch above,
        // which routes to UpsertFailedMigrationDocument instead) - but the fallback null still
        // guards against an unrecognized third value appearing in a future API response.
        document.TargetSystemValidation = image.Status switch
        {
            "Duplicate SD" => "Existing",
            "Inserted" => "Not Existing",
            _ => null,
        };
    }

    // An "Others"/unclassified document the API itself reported "N/A" for (never actually filed
    // anywhere on PHILARIS-RD) - not a failure, so no ReasonForFailing, but nothing was really
    // filed either, so no DestinationPath/TargetSystemValidation (there's nothing to compare
    // against for the Duplicate SD viewer, and no "Existing"/"Not Existing" concept applies).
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
