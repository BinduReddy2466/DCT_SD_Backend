using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DCT_SD.Configuration;
using DCT_SD.Helpers;
using DCT_SD.Helpers.Exceptions;
using DCT_SD.Models;
using DCT_SD.Models.Dtos.ManualValidation;
using DCT_SD.Models.Dtos.SdAutoConversion;
using DCT_SD.Models.Entities;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace DCT_SD.Services;

public class ManualValidationService : IManualValidationService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // How long a record stays locked to the user who opened it before it's treated as
    // abandoned (browser closed, network drop, etc.) and released automatically. Without this,
    // a lock nobody ever explicitly releases would block that record forever for everyone else.
    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(15);

    private readonly ApplicationDbContext _context;
    private readonly ICurrentUserService _currentUserService;
    private readonly IRdFetchApiClient _rdFetchApiClient;
    private readonly ISdAutoConversionClient _sdAutoConversionClient;
    private readonly IMigrationService _migrationService;
    private readonly ILogger<ManualValidationService> _logger;

    public ManualValidationService(ApplicationDbContext context, ICurrentUserService currentUserService, IRdFetchApiClient rdFetchApiClient, ISdAutoConversionClient sdAutoConversionClient, IMigrationService migrationService, ILogger<ManualValidationService> logger)
    {
        _context = context;
        _currentUserService = currentUserService;
        _rdFetchApiClient = rdFetchApiClient;
        _sdAutoConversionClient = sdAutoConversionClient;
        _migrationService = migrationService;
        _logger = logger;
    }

    private IQueryable<ManualValidationRequest> BuildSearchQuery(ManualValidationSearchRequestDto request, bool excludeReadyForMigration = false)
    {
        var query = _context.ManualValidationRequests.AsNoTracking().Where(r => r.MigratedAt == null);

        if (excludeReadyForMigration)
        {
            // Status flips to ReadyForMigration for every sibling in the Entry-Number group the
            // moment ANY of them gets its first combination created (MarkReadyForMigrationAsync
            // creates every missing combination for the WHOLE group on one click), not once every
            // combination across the group has actually been queued - with N combinations that's
            // still true after just the first of N "Ready for Migration" clicks. Status alone
            // would hide the record from this list long before the remaining combinations are
            // even attempted, so also keep it visible while ANY sibling sharing this row's
            // (RdCode, EntryNumberRange) group still has a MigrationRecord sitting at
            // ProcessingStatus == null (not yet claimed for processing) - the same group scope,
            // and the same "still eligible" definition, MarkReadyForMigrationAsync itself uses to
            // decide whether there's a next combination to queue (see GetEntryNumberGroupAsync).
            // A blank RdCode/EntryNumberRange never groups (see GroupMatchingRecords), so that
            // case falls back to the row's own RequestNumber only. Works for any number of
            // combinations and any number of siblings; the record only drops off once every
            // combination across the whole group has at least been claimed/attempted.
            query = query.Where(r => r.Status != ManualValidationStatus.ReadyForMigration
                || _context.MigrationRecordTitles.Any(t => t.MigrationRecord.ProcessingStatus == null
                    && (t.RequestNumber == r.RequestNumber
                        || (r.RdCode != null && r.EntryNumberRange != null
                            && _context.ManualValidationRequests.Any(sib =>
                                sib.RequestNumber == t.RequestNumber
                                && sib.RdCode == r.RdCode
                                && sib.EntryNumberRange == r.EntryNumberRange)))));
        }

        if (!string.IsNullOrWhiteSpace(request.RdCode))
        {
            query = query.Where(r => r.RdCode == request.RdCode);
        }

        if (!string.IsNullOrWhiteSpace(request.RequestNumber))
        {
            var term = request.RequestNumber.Trim().ToLower();
            query = query.Where(r => r.RequestNumber.ToLower().Contains(term));
        }

        // The "Entry Number" search box and the Results list column both filter/display
        // EntryNumberRange now (2026-11-03, per client request) - not EntryNumbersCsv - so a
        // search always matches the same value the grouping itself and the list column show,
        // instead of searching one field while rows are grouped/displayed by a different one.
        // The request/query-string field name stays EntryNumbersCsv (no URL/JS contract change);
        // only which database column it searches against has moved.
        //
        // Exact match only (client requirement, 2026-11-30: Manual Validation's own Entry Number
        // filter must return only the exact match, not a partial/substring match - this used to be
        // Contains(term), the same LIKE '%term%' behavior every other text filter on this page
        // still deliberately keeps; Entry Number alone was called out to change, so this is the
        // only filter in this method affected). Still trimmed/case-insensitive, matching every
        // other filter's comparison style in this method - only Contains -> == changed.
        if (!string.IsNullOrWhiteSpace(request.EntryNumbersCsv))
        {
            var term = request.EntryNumbersCsv.Trim().ToLower();
            query = query.Where(r => r.EntryNumberRange != null && r.EntryNumberRange.ToLower() == term);
        }

        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var term = request.Title.Trim().ToLower();
            query = query.Where(r => r.Title != null && r.Title.ToLower().Contains(term));
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && Enum.TryParse<ManualValidationStatus>(request.Status, true, out var status))
        {
            query = query.Where(r => r.Status == status);
        }

        if (request.DateFrom.HasValue)
        {
            query = query.Where(r => r.ExtractionDate >= DateRangeFilter.StartOfDayUtc(request.DateFrom.Value));
        }

        if (request.DateTo.HasValue)
        {
            query = query.Where(r => r.ExtractionDate < DateRangeFilter.EndOfDayExclusive(request.DateTo.Value));
        }

        return query;
    }

    // Level 1 (changed 2026-11-30, per explicit client direction: group key is now (RdCode,
    // EntryNumberRange), not EntryNumbersCsv): rows sharing the exact same (RdCode,
    // EntryNumberRange) pair become one UI row - never EntryNumberRange alone (the same Entry
    // Number can recur under a different RD) and never RdCode alone (one RD has many unrelated
    // Entry Numbers). A blank/whitespace EntryNumberRange, or a blank RdCode, never groups - each
    // such row is identified independently by its own Id.
    //
    // NOTE: EntryNumberRange is the Details page's own editable "Entry Number" field (see
    // SaveAsync) and can also vary slightly between separate OCR processing runs of the same real
    // entry - using it here means an edit to that field, or a differently-OCR'd re-extraction, can
    // now change which rows group together (this is a known, accepted tradeoff of this change, not
    // an oversight).
    //
    // FolderPath is still deliberately NOT part of this key: the same Entry Number can legitimately
    // be processed multiple times under different physical folders (different OcrExtractionRecords
    // rows), and every one of those processing instances must still consolidate into this SAME
    // overall group, not split into separate ones just because the folder changed. See
    // GetEntryNumberGroupAsync/PartitionIntoProcessingInstances for how EntryNumbersCsv (changed
    // 2026-12-05 from OcrExtractionRecordId - see PartitionIntoProcessingInstances' own comment) is
    // instead used as a SECOND, narrower level - which processing instance (and therefore which
    // DocumentsJson) a given row's documents come from - entirely within this broader group, never
    // to decide what belongs in it.
    private static List<List<ManualValidationRequest>> GroupMatchingRecords(List<ManualValidationRequest> matchingRecords) =>
        matchingRecords
            .GroupBy(r => string.IsNullOrWhiteSpace(r.RdCode) || string.IsNullOrWhiteSpace(r.EntryNumberRange)
                ? $"__row:{r.Id}"
                : $"{r.RdCode}|{r.EntryNumberRange}")
            .Select(g => g.OrderBy(r => r.Id).ToList())
            .ToList();

    public async Task<PagedResult<ManualValidationListItemDto>> SearchAsync(ManualValidationSearchRequestDto request, bool excludeReadyForMigration = false, CancellationToken cancellationToken = default)
    {
        // Every filter above still runs server-side exactly as before; only the grouping/paging
        // step below happens in memory, over the already-filtered set. Manual Validation is a
        // human review queue (bounded, not a bulk data table), so this trades a small, predictable
        // amount of extra memory for grouping logic that's simple to read and audit - the same
        // pragmatic in-memory-filter approach already used elsewhere in this service (see
        // RetrieveTitleSequenceAsync).
        var matchingRecords = await BuildSearchQuery(request, excludeReadyForMigration).ToListAsync(cancellationToken);
        var groups = GroupMatchingRecords(matchingRecords);

        var pageNumber = request.PageNumber < 1 ? 1 : request.PageNumber;
        var pageSize = request.PageSize is < 1 or > 100 ? 25 : request.PageSize;

        var totalCount = groups.Count;
        // Each group's earliest (lowest Id) row is its representative for every displayed column
        // and for the View link's target id - the same "Title Record 1" row Details.cshtml already
        // treats as the group's primary record, so View immediately expands back to the full group.
        var pageItems = groups
            .OrderByDescending(g => g[0].ExtractionDate)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .Select(g => MapToListItem(g[0]))
            .ToArray();

        return new PagedResult<ManualValidationListItemDto>
        {
            Items = pageItems,
            TotalCount = totalCount,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    public async Task<List<ManualValidationListItemDto>> SearchAllAsync(ManualValidationSearchRequestDto request, bool excludeReadyForMigration = false, CancellationToken cancellationToken = default)
    {
        var matchingRecords = await BuildSearchQuery(request, excludeReadyForMigration).ToListAsync(cancellationToken);
        var groups = GroupMatchingRecords(matchingRecords);

        return groups
            .OrderByDescending(g => g[0].ExtractionDate)
            .Select(g => MapToListItem(g[0]))
            .ToList();
    }

    public async Task<PagedResult<ManualValidationRemarkDto>> GetRemarksHistoryAsync(int id, int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        // 2026-12-18 defect fix - SaveAsync writes one RecordHistory row PER Entry Number group
        // member (see its own comment), each keyed to THAT member's own RecordId: a change made
        // to a sibling Title Record (any row other than the one whose id happens to be open) was
        // previously invisible here, since this query only ever matched RecordId == id, making the
        // panel wrongly show "No changes were made during manual validation." whenever only a
        // sibling, not the opened record itself, actually changed. Matching every group member's
        // RecordId (not just id) shows the group's full combined history regardless of which
        // Title Record happens to be open.
        var groupRecordIds = await GetEntryNumberGroupRecordIdsAsync(id, cancellationToken);

        var query = _context.RecordHistory.AsNoTracking()
            .Where(r => r.TableName == RecordHistoryTables.ManualValidationRequests && r.RecordId.HasValue && groupRecordIds.Contains(r.RecordId.Value));

        pageNumber = pageNumber < 1 ? 1 : pageNumber;
        pageSize = pageSize is < 1 or > 100 ? 25 : pageSize;

        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(r => r.CreatedAt)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<ManualValidationRemarkDto>
        {
            Items = items.Select(MapToRemarkDto).ToArray(),
            TotalCount = totalCount,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    private static ManualValidationListItemDto MapToListItem(ManualValidationRequest r) => new()
    {
        Id = r.Id,
        RequestNumber = r.RequestNumber,
        RdCode = r.RdCode,
        RdName = r.RdName,
        // The Results list's "ENTRY NUMBER" column shows EntryNumberRange now (2026-11-03, per
        // client request), not EntryNumbersCsv - the DTO property keeps its existing name
        // (EntryNumbersCsv) to avoid an unrelated rename across the view/JS, but the value it
        // carries is EntryNumberRange, the same field the row grouping above is based on.
        EntryNumbersCsv = r.EntryNumberRange,
        Title = r.Title,
        TitleType = r.TitleType?.ToString(),
        Status = r.Status.ToString(),
        MissingFields = r.MissingFieldsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        ExtractionDate = r.ExtractionDate,
        UpdatedBy = r.UpdatedByUsername,
        UpdatedDate = r.UpdatedAt,
    };

    private static ManualValidationRemarkDto MapToRemarkDto(RecordHistory r) => new()
    {
        Id = r.Id,
        UpdatedAt = r.CreatedAt,
        By = r.ByUsername ?? string.Empty,
        Remarks = r.Remarks ?? string.Empty,
        Action = r.Action,
    };

    public async Task<ManualValidationDetailDto> OpenForEditAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        EnsureNotLockedByAnotherUser(record);

        record.LockedByUserId = _currentUserService.UserId;
        record.LockedByUsername = _currentUserService.Username;
        record.LockedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        var group = await GetEntryNumberGroupAsync(record, cancellationToken);
        return MapToDetail(record, group);
    }

    public async Task<ManualValidationDetailDto> SaveAsync(int id, SaveManualValidationRequestDto request, CancellationToken cancellationToken = default)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        EnsureNotLockedByAnotherUser(record);

        // Every row sharing this record's RdCode + EntryNumberRange - the Level-1 Entry Number
        // group (see GetEntryNumberGroupAsync), spanning every processing instance/folder, not
        // just this record's own. Locking stays scoped to `record` alone
        // (EnsureNotLockedByAnotherUser above only checked that one row); group siblings are
        // written here regardless of their own lock state, same as today's single-record Save
        // never checked a second row's lock.
        var group = await GetEntryNumberGroupAsync(record, cancellationToken);
        var groupIds = group.Select(r => r.Id).ToHashSet();

        var changeDescriptionsByRecordId = new Dictionary<int, List<string>>();
        List<string> ChangesFor(int recordId) =>
            changeDescriptionsByRecordId.TryGetValue(recordId, out var list) ? list : changeDescriptionsByRecordId[recordId] = [];

        // Change descriptions that apply to the WHOLE group at once (RD Code/Entry Number/Status
        // below), as opposed to one specific Title Record - recorded exactly ONCE here, never once
        // per group member (see the RD Code/Entry Number block below for why), and merged into the
        // group's single combined Action History entry alongside each Title Record's own changes.
        var commonChanges = new List<string>();

        // RD Code / RD Name / Entry Number are shown once in General Information, not per Title
        // Record, so an edit there applies to every row in the group. RdCode is overwritten
        // uniformly here, which keeps the group's RdCode half of the (RdCode, EntryNumberRange)
        // key consistent.
        //
        // The "Entry Number" field (posted as request.EntryNumbersCsv - the form/DTO property
        // name is unchanged to avoid an unrelated rename across the view/JS) is now written into
        // EntryNumberRange, not EntryNumbersCsv (2026-11-03, per client request: the Details page
        // displays and edits EntryNumberRange directly, since that's the same field the grouping
        // itself uses - editing "Entry Number" now directly changes which group a record belongs
        // to, instead of changing a separate display-only field that never affected grouping).
        // EntryNumberRange is NOT NULL in the database, so a cleared field is written as "" (an
        // empty string still satisfies "blank/whitespace means independent" in GetGroupRecordsAsync/
        // GroupMatchingRecords), never null. EntryNumbersCsv itself is no longer written by this
        // Save - it keeps whatever value it already had (set only at record-creation time by the
        // external extraction pipeline).
        var newRdCode = request.RdCode?.Trim();
        var newEntryNumberRange = request.EntryNumbersCsv?.Trim() ?? string.Empty;
        var newRdName = string.IsNullOrWhiteSpace(newRdCode)
            ? null
            : await _context.CodeLookups.AsNoTracking()
                .Where(c => c.LookupType == CodeLookupTypes.RegistryOffice && c.Code == newRdCode)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(cancellationToken);

        // Every group member shares the identical PRE-Save RdCode/EntryNumberRange (that's what
        // makes them a group - see GetEntryNumberGroupAsync), so `record`'s own original value
        // here is the same "before" every other row would also report - capturing it once (not
        // once per row) is what lets the change description below be recorded exactly once too.
        var originalRdCode = record.RdCode;
        var originalEntryNumberRange = record.EntryNumberRange;

        foreach (var r in group)
        {
            r.RdCode = newRdCode;
            r.EntryNumberRange = newEntryNumberRange;
            r.RdName = newRdName;
        }

        AddFieldChange(commonChanges, "RD Code", originalRdCode, newRdCode);
        AddFieldChange(commonChanges, "Entry Number", originalEntryNumberRange, newEntryNumberRange);

        // Required change: once a record flagged "Target RD Not Identified" (the status the
        // external fetch service assigns when it can't match a target RD) gets a real RD Code from
        // this Save, it no longer belongs in that status - move it to "Incomplete Extraction"
        // instead, since the rest of its data may still be incomplete. Scoped to `record` alone,
        // never other rows in `group`. Set on the tracked entity here (not via a separate
        // SaveChangesAsync), so it commits atomically with everything else below - if this Save
        // throws before the SaveChangesAsync call further down, nothing is persisted, including
        // this, matching "if saving fails, do not update the status."
        if (record.Status == ManualValidationStatus.TargetRdNotIdentified && !string.IsNullOrWhiteSpace(newRdCode))
        {
            var originalStatus = record.Status;
            record.Status = ManualValidationStatus.IncompleteExtraction;
            AddFieldChange(commonChanges, "Status", originalStatus.ToString(), record.Status.ToString());
        }

        // Each Title Record targets exactly one underlying row by RecordId - never by position/
        // order - and only a RecordId that is actually a member of this group is honored, so a
        // stale or tampered payload can never write Title Record fields to an unrelated record.
        var titleRecordLabelByRecordId = group
            .Select((r, index) => (r.Id, Label: $"Title Record {index + 1}"))
            .ToDictionary(x => x.Id, x => x.Label);

        foreach (var item in request.TitleRecords)
        {
            if (!groupIds.Contains(item.RecordId))
            {
                continue;
            }

            var r = group.First(x => x.Id == item.RecordId);
            var label = titleRecordLabelByRecordId[r.Id];

            var originalTitle = r.Title;
            var originalTitleType = r.TitleType;
            var originalPlan = r.Plan;
            var originalBlock = r.Block;
            var originalLot = r.Lot;
            var originalTitleSequence = r.TitleSequence;

            r.Title = item.Title?.Trim();
            r.TitleType = Enum.TryParse<TitleType>(item.TitleType, true, out var titleType) ? titleType : null;
            r.Plan = item.Plan?.Trim();
            r.Block = item.Block?.Trim();
            r.Lot = item.Lot?.Trim();
            r.TitleSequence = item.TitleSequence?.Trim();

            var changes = ChangesFor(r.Id);
            AddFieldChange(changes, $"{label} - Title Number", originalTitle, r.Title);
            AddFieldChange(changes, $"{label} - Title Type", originalTitleType?.ToString(), r.TitleType?.ToString());
            AddFieldChange(changes, $"{label} - Plan Number", originalPlan, r.Plan);
            AddFieldChange(changes, $"{label} - Block Number", originalBlock, r.Block);
            AddFieldChange(changes, $"{label} - Lot Number", originalLot, r.Lot);
            AddFieldChange(changes, $"{label} - Title Sequence", originalTitleSequence, r.TitleSequence);
        }

        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        foreach (var r in group)
        {
            r.MissingFieldsCsv = string.Join(',', ComputeMissingFields(r));
            r.UpdatedByUserId = _currentUserService.UserId;
            r.UpdatedByUsername = displayName;
            r.UpdatedAt = DateTime.UtcNow;
        }

        // Others -> real Document Type correction(s): the physical file(s) are renamed (never the
        // containing folder) and DocumentsJson updated only here, as part of Save itself - never
        // when a dropdown selection changes. renamesToRollBack is populated as each rename
        // actually happens (not just returned at the end) and this whole block - including
        // ApplyDocumentTypeChanges itself, not only the SaveChangesAsync call after it - is
        // covered by the catch below, so a rename that fails partway through a multi-change Save
        // still correctly undoes whichever earlier renames in this same Save already succeeded,
        // and if the database save then fails for some other reason every rename applied in this
        // Save is undone too - the file(s), DocumentsJson, and imagePath(s) stay consistent either way.
        var renamesToRollBack = new List<(string NewPath, string OriginalPath)>();
        var touchedRecordIds = new HashSet<int>();
        try
        {
            // Computed once, shared by both ApplyDocumentTypeChanges and ApplyDocumentRenames
            // below (see the comment on ApplyDocumentTypeChanges for why) - both resolve their
            // own change.Index against this SAME pre-Save snapshot.
            var combined = BuildCombinedDocuments(group);

            if (!string.IsNullOrWhiteSpace(request.DocumentChangesJson))
            {
                var documentChanges = (JsonSerializer.Deserialize<List<DocumentChangeItemDto>>(request.DocumentChangesJson, JsonOptions) ?? [])
                    .Where(c => c.Index > 0 && !string.IsNullOrWhiteSpace(c.Code) && !string.IsNullOrWhiteSpace(c.Name))
                    .ToList();

                if (documentChanges.Count > 0)
                {
                    ApplyDocumentTypeChanges(record, group, combined, documentChanges, renamesToRollBack, changeDescriptionsByRecordId, touchedRecordIds);
                }
            }

            if (!string.IsNullOrWhiteSpace(request.DocumentRenamesJson))
            {
                var documentRenames = (JsonSerializer.Deserialize<List<DocumentRenameItemDto>>(request.DocumentRenamesJson, JsonOptions) ?? [])
                    .Where(c => c.Index > 0 && !string.IsNullOrWhiteSpace(c.FileName))
                    .ToList();

                if (documentRenames.Count > 0)
                {
                    ApplyDocumentRenames(group, combined, documentRenames, changeDescriptionsByRecordId, touchedRecordIds);
                }
            }

            // Built last, once every scalar and Supporting Document change has been recorded.
            // 2026-12-18 defect fix - a single Save action is a single Action History entry: this
            // used to write one RecordHistory row PER group member, each keyed to that member's
            // own RecordId and containing only THAT member's own changes, which
            // GetRemarksHistoryAsync(id) - keyed to a single RecordId - could never show together.
            // A change made only to a sibling Title Record (never the one whose id happened to be
            // open) therefore looked like "No changes were made during manual validation." even
            // though a real change had just been saved. Every change across the whole group -
            // common fields first, then each Title Record's own changes in the SAME order
            // "Title Record N" labels are assigned (ascending Id) - is combined into ONE remarks
            // string instead, written under the OPENED record's own RecordId (`record.Id`) only,
            // same as a single-Title-Record Save always has. GetRemarksHistoryAsync now also reads
            // every group member's RecordId, so this one entry is visible regardless of which
            // Title Record's Details page is open when it's viewed.
            var combinedChanges = new List<string>(commonChanges);
            foreach (var r in group)
            {
                if (changeDescriptionsByRecordId.TryGetValue(r.Id, out var list))
                {
                    combinedChanges.AddRange(list);
                }
            }

            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.ManualValidationRequests,
                RecordId = record.Id,
                RefNo = record.RequestNumber,
                Action = RemarkAction.Saved.ToString(),
                Remarks = BuildChangeRemarks(combinedChanges),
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

        return MapToDetail(record, group);
    }

    // Appends "<label>: Previous = '<before>', Current = '<after>'" to `changes` - but only when
    // the value actually changed, per the acceptance criteria ("do not record fields that did not
    // change"). Null/blank values are shown as "Empty" so the history entry never looks like it's
    // missing data.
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

    // RecordHistory.Remarks is capped at 500 characters (see RecordHistoryConfiguration) - a Save
    // touching many fields/documents could otherwise generate a message long enough to make the
    // audit log itself the reason a legitimate Save fails, so this always fits within that limit.
    private const int RemarksMaxLength = 500;

    private static string BuildChangeRemarks(List<string> changeDescriptions)
    {
        if (changeDescriptions.Count == 0)
        {
            return "No changes were made during manual validation.";
        }

        var combined = string.Join('\n', changeDescriptions);
        if (combined.Length <= RemarksMaxLength)
        {
            return combined;
        }

        const string suffix = "...";
        return combined[..(RemarksMaxLength - suffix.Length)] + suffix;
    }

    // Applies one or more pending Others -> real Document Type corrections in a single Save.
    // Every change's target document is resolved up front, against ONE pre-change sorted snapshot
    // of the group's consolidated Supporting Documents list (see MapToDetail/BuildCombinedDocuments
    // - the exact same source/sort that assigned each document's client-facing Id) - because
    // renaming a document changes its RenamedFileName (Image File Name), which is
    // the sort key, resolving each change's index one at a time as it's applied would let an
    // earlier rename in this same batch shift the sort order and cause a later change to silently
    // target the wrong document.
    // rollbacks is populated in place as each rename succeeds - if a later change in this same call throws,
    // the caller still has every rollback recorded so far. changeDescriptions gets one "Supporting
    // Document '<original file name>' - Document Type: Previous = '...', Current = '...'" line,
    // recorded against whichever underlying row actually owns that document, for the same
    // RecordHistory.Remarks audit trail as the scalar field changes.
    private static void ApplyDocumentTypeChanges(
        ManualValidationRequest primary,
        List<ManualValidationRequest> group,
        List<(DocumentJsonItem Item, int OwnerRecordId)> combined,
        List<DocumentChangeItemDto> changes,
        List<(string NewPath, string OriginalPath)> rollbacks,
        Dictionary<int, List<string>> changeDescriptionsByRecordId,
        HashSet<int> touchedRecordIds)
    {
        // `combined` is passed in (not recomputed here) and shared with ApplyDocumentRenames below
        // - both resolve change.Index against the SAME one pre-Save snapshot (must match
        // MapToDetail's displayDocuments ordering EXACTLY). Recomputing it independently in each
        // method would let one method's mutations (either can change RenamedFileName, the sort
        // key) shift the list's order out from under the other's already-captured Index values
        // within this same Save, silently targeting the wrong document.
        var instances = PartitionIntoProcessingInstances(group);
        var instanceByRepresentativeId = instances.ToDictionary(inst => inst[0].Id, inst => inst);

        var targets = new List<(DocumentJsonItem Target, int OwnerRecordId, DocumentChangeItemDto Change)>();
        foreach (var change in changes)
        {
            if (change.Index - 1 < combined.Count)
            {
                var (item, ownerRecordId) = combined[change.Index - 1];
                targets.Add((item, ownerRecordId, change));
            }
        }

        foreach (var (target, ownerRecordId, change) in targets)
        {
            // Save always resubmits every document's CURRENT Document Type selection, not just the
            // ones the user actually changed (the page has no way to tell "touched" apart from
            // "still showing its existing value") - so without this check, saving a page that
            // merely has an Others-eligible document on it (DocumentTypeCode permanently marked
            // "OTHERS" - see ApplyDocumentTypeChange) would re-run the full correction below every
            // time, bumping NextDocumentSequenceNumber and renaming the physical file even though
            // nothing was actually chosen differently. Skip entirely when the submitted Code/Name
            // already match this document's current classification - no rename, no sequence bump,
            // no RecordHistory line, no propagation to sibling rows, because nothing changed.
            if (string.Equals(target.DocumentId, change.Code.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(target.DocumentName, change.Name.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A correction never crosses a processing-instance boundary: it only ever propagates
            // to the SAME instance's own sibling rows (every one of which is guaranteed to carry
            // an identical copy of this exact document - spec: "identical DocumentsJson values are
            // repeated across sibling records"), never into a different instance's distinct,
            // unrelated document set, even though both instances sit in the same broader Entry
            // Number group.
            var instanceMembers = instanceByRepresentativeId[ownerRecordId];
            var perRecordItems = instanceMembers.Select(r => (RecordId: r.Id, Items: ParseDocumentItems(r.DocumentsJson))).ToList();
            var instanceItemsFlat = perRecordItems.SelectMany(x => x.Items).ToList();

            var originalIdentityKey = DocumentIdentityKey(target);

            // Every item across this ONE processing instance that shares this document's identity
            // (DocumentIdentityKey - RD Code/Entry Folder/Document Type Folder/File Name) - always
            // includes `target` itself. Grouped by each item's ORIGINAL absolute ImagePath
            // (captured now, before any renames below): a physical rename only ever needs to
            // happen ONCE per distinct physical file. Two rows from the SAME instance commonly
            // cite the literal same file (e.g. a shared "Others" bucket file, which is why
            // `target` can itself share its original path with another member) - renaming that
            // file a second time would fail (it's already been moved by the first rename), so
            // only ONE member per path group is actually renamed (preferring `target`'s own row
            // when it's a member of that group, so the plain, unsuffixed audit line still lands
            // on the row the user directly edited); every other member in that same group just
            // gets its fields copied from whichever one was actually renamed.
            var allMatching = perRecordItems
                .SelectMany(x => x.Items.Select(item => (RecordId: x.RecordId, Item: item)))
                .Where(x => ReferenceEquals(x.Item, target) || string.Equals(DocumentIdentityKey(x.Item), originalIdentityKey, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var pathGroup in allMatching.GroupBy(x => x.Item.ImagePath ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                var members = pathGroup.ToList();
                var renameIndex = members.FindIndex(x => ReferenceEquals(x.Item, target));
                if (renameIndex < 0)
                {
                    renameIndex = 0;
                }

                var renamedItem = members[renameIndex].Item;
                // Captured before ApplyDocumentTypeChange mutates `renamedItem` in place, so the
                // audit line below always identifies the document by its ORIGINAL file name and
                // shows its ORIGINAL classification - never the values already being changed to.
                var groupOriginalFileName = renamedItem.RenamedFileName;
                var groupOriginalName = renamedItem.DocumentName;

                // Sequence numbers are scanned across every document in THIS processing instance
                // (instanceItemsFlat), not just this document's own owning row and never a
                // different instance's own, otherwise-unrelated files - two genuinely different
                // physical files reclassified to the same Document Type in one Save never collide
                // on the same sequence number, and two different instances' own "Others" buckets
                // never interfere with each other's numbering either.
                var groupRollback = ApplyDocumentTypeChange(instanceItemsFlat, renamedItem, change.Code.Trim(), change.Name.Trim());
                if (groupRollback is { } gr)
                {
                    rollbacks.Add(gr);
                }

                // ApplyDocumentTypeChange leaves `renamedItem` untouched (documentName included)
                // when there was nothing to apply (e.g. a missing ImagePath) - comparing
                // before/after here is the simplest way to only record documents that were
                // actually reclassified.
                if (!string.Equals(renamedItem.DocumentName, groupOriginalName, StringComparison.Ordinal))
                {
                    for (var i = 0; i < members.Count; i++)
                    {
                        if (i == renameIndex)
                        {
                            continue;
                        }

                        var dupItem = members[i].Item;
                        dupItem.DocumentId = renamedItem.DocumentId;
                        dupItem.DocumentName = renamedItem.DocumentName;
                        dupItem.RenamedFileName = renamedItem.RenamedFileName;
                        dupItem.ImagePath = renamedItem.ImagePath;
                        dupItem.DocumentTypeCode = renamedItem.DocumentTypeCode;
                    }

                    foreach (var (memberRecordId, memberItem) in members)
                    {
                        touchedRecordIds.Add(memberRecordId);
                        var descriptions = changeDescriptionsByRecordId.TryGetValue(memberRecordId, out var list) ? list : changeDescriptionsByRecordId[memberRecordId] = [];
                        var suffix = ReferenceEquals(memberItem, target) ? string.Empty : " (same document, also reclassified via another Title Record)";
                        descriptions.Add(
                            $"Supporting Document '{groupOriginalFileName}' - Document Type: Previous = '{FormatValueForHistory(groupOriginalName)}', Current = '{renamedItem.DocumentName}'{suffix}");
                    }
                }
            }

            // Only this instance's touched member rows are re-serialized/written back here - a
            // document never targeted, or belonging to a row nothing in THIS instance touched, is
            // left completely alone; a different processing instance's own rows are never even
            // considered, let alone written to.
            foreach (var (recordId, items) in perRecordItems)
            {
                if (!touchedRecordIds.Contains(recordId))
                {
                    continue;
                }

                var owner = instanceMembers.First(r => r.Id == recordId);
                owner.DocumentsJson = JsonSerializer.Serialize(items, JsonOptions);
            }
        }
    }

    // Applies zero or more pending Image File Name edits in a single Save (client requirement,
    // 2026-11-30: Edit just makes the name editable - no separate Save/Cancel per row - and this
    // page's own existing Save button is what actually persists it, same deferred-until-Save
    // convention ApplyDocumentTypeChanges already uses). Much simpler than that method: only ever
    // changes the JSON label (RenamedFileName), never the physical file/ImagePath and never the
    // Duplicate flag, so there's no rollback bookkeeping, no sequence-number scan, and no
    // cross-instance path-grouping to worry about - just find every copy of the document within
    // its own processing instance (DocumentIdentityKey, same mechanism ApplyDocumentTypeChanges
    // uses) and set the new name on each.
    private static void ApplyDocumentRenames(
        List<ManualValidationRequest> group,
        List<(DocumentJsonItem Item, int OwnerRecordId)> combined,
        List<DocumentRenameItemDto> changes,
        Dictionary<int, List<string>> changeDescriptionsByRecordId,
        HashSet<int> touchedRecordIds)
    {
        var instances = PartitionIntoProcessingInstances(group);
        var instanceByRepresentativeId = instances.ToDictionary(inst => inst[0].Id, inst => inst);

        foreach (var change in changes)
        {
            if (change.Index - 1 < 0 || change.Index - 1 >= combined.Count)
            {
                continue;
            }

            var trimmed = change.FileName?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            var (target, ownerRecordId) = combined[change.Index - 1];
            if (string.Equals(target.RenamedFileName, trimmed, StringComparison.Ordinal))
            {
                continue;
            }

            var instanceMembers = instanceByRepresentativeId[ownerRecordId];
            var perRecordItems = instanceMembers.Select(r => (RecordId: r.Id, Items: ParseDocumentItems(r.DocumentsJson))).ToList();

            var identityKey = DocumentIdentityKey(target);
            var originalFileName = target.RenamedFileName;
            var matchingMembers = perRecordItems
                .SelectMany(x => x.Items.Select(item => (RecordId: x.RecordId, Item: item)))
                .Where(x => string.Equals(DocumentIdentityKey(x.Item), identityKey, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var (recordId, item) in matchingMembers)
            {
                item.RenamedFileName = trimmed;
                touchedRecordIds.Add(recordId);
                var descriptions = changeDescriptionsByRecordId.TryGetValue(recordId, out var list) ? list : changeDescriptionsByRecordId[recordId] = [];
                descriptions.Add($"Supporting Document - Image File Name: Previous = '{FormatValueForHistory(originalFileName)}', Current = '{trimmed}'");
            }

            foreach (var (recordId, items) in perRecordItems)
            {
                if (!touchedRecordIds.Contains(recordId))
                {
                    continue;
                }

                var owner = instanceMembers.First(r => r.Id == recordId);
                owner.DocumentsJson = JsonSerializer.Serialize(items, JsonOptions);
            }
        }
    }

    // Renames one document's physical image file to
    // "<DocumentID>_<DocumentName>_<SequenceNumber><extension>" - SequenceNumber is always one
    // past the highest existing sequence number already used by this record's OTHER documents
    // that share this exact Document ID + Document Name (or 1 if none do; see
    // NextDocumentSequenceNumber) - and updates the matching item's
    // documentId/documentName/renamedFileName/imagePath in `items` (the caller re-serializes
    // `items` back into record.DocumentsJson once every requested change has been applied, so a
    // second change targeting the same Document Type in this same batch sees the first change's
    // rename and is assigned the next number after it).
    private static (string NewPath, string OriginalPath)? ApplyDocumentTypeChange(List<DocumentJsonItem> items, DocumentJsonItem target, string newCode, string newName)
    {
        if (string.IsNullOrWhiteSpace(target.ImagePath))
        {
            return null;
        }

        if (!System.IO.File.Exists(target.ImagePath))
        {
            throw new BusinessValidationException("The original image file could not be found on disk. The Document Type change was not saved.");
        }

        var directory = Path.GetDirectoryName(target.ImagePath)!;
        var extension = Path.GetExtension(target.ImagePath);
        var sequence = NextDocumentSequenceNumber(items, newCode, newName);
        var newFileName = $"{SanitizeForFileName(newCode)}_{SanitizeForFileName(newName)}_{sequence}{extension}";
        var newPath = Path.Combine(directory, newFileName);

        (string NewPath, string OriginalPath)? rollback = null;
        if (!string.Equals(newPath, target.ImagePath, StringComparison.OrdinalIgnoreCase))
        {
            System.IO.File.Move(target.ImagePath, newPath);
            rollback = (newPath, target.ImagePath);
        }

        target.DocumentId = newCode;
        target.DocumentName = newName;
        target.RenamedFileName = newFileName;
        target.ImagePath = newPath;

        // Permanent "this document was corrected from Others" marker, so it stays correctable
        // through this same dropdown even after being reclassified and saved - if the user picks
        // the wrong type, they can still fix it later without needing to go back to "Others"
        // first (which is no longer possible once it's been renamed away from it). Reuses
        // documentTypeCode - already part of DocumentsJson's shape but never otherwise populated
        // or read by this app - rather than adding a new field. See IsOthersEligible.
        target.DocumentTypeCode = "OTHERS";

        return rollback;
    }

    // A document is correctable through the Document Type dropdown when it's still "OTHERS"
    // (needs its first correction) or was ever corrected from "OTHERS" in the past (marked via
    // DocumentTypeCode - see ApplyDocumentTypeChange) - never for a document that was extracted
    // as a real type directly and has never been "OTHERS".
    private static bool IsOthersEligible(DocumentJsonItem item) =>
        string.Equals(item.DocumentId, "OTHERS", StringComparison.OrdinalIgnoreCase)
        || string.Equals(item.DocumentTypeCode, "OTHERS", StringComparison.OrdinalIgnoreCase);

    // Resolves the document shown at `documentId` (1-based position in the combined Supporting
    // Documents list - same position BuildCombinedDocuments/MapDocuments assign) to every copy of
    // that exact physical document (DocumentIdentityKey) within its own processing instance - the
    // same identity/instance-scoping ApplyDocumentTypeChanges already uses for Document Type
    // corrections, reused here for the Duplicate-flag and filename auto-save actions below (never
    // crosses into a different processing instance, same reasoning as ApplyDocumentTypeChanges).
    // PerRecordItems is every row in that instance paired with its own freshly parsed item list
    // (the same object instances Matches points into) - the caller mutates matched items in place,
    // then re-serializes every row in PerRecordItems back into its own DocumentsJson.
    private static (List<DocumentJsonItem> Matches, List<(int RecordId, List<DocumentJsonItem> Items)> PerRecordItems) ResolveDocumentInstance(
        List<ManualValidationRequest> group, int documentId)
    {
        var combined = BuildCombinedDocuments(group);
        if (documentId < 1 || documentId > combined.Count)
        {
            throw new NotFoundException("Supporting document", documentId);
        }

        var (target, ownerRecordId) = combined[documentId - 1];
        var instanceMembers = PartitionIntoProcessingInstances(group).First(inst => inst[0].Id == ownerRecordId);
        var perRecordItems = instanceMembers.Select(r => (RecordId: r.Id, Items: ParseDocumentItems(r.DocumentsJson))).ToList();

        var identityKey = DocumentIdentityKey(target);
        var matches = perRecordItems
            .SelectMany(x => x.Items)
            .Where(item => string.Equals(DocumentIdentityKey(item), identityKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            throw new NotFoundException("Supporting document", documentId);
        }

        return (matches, perRecordItems);
    }

    private static void SaveInstanceDocuments(List<ManualValidationRequest> group, List<(int RecordId, List<DocumentJsonItem> Items)> perRecordItems)
    {
        foreach (var (recordId, items) in perRecordItems)
        {
            var owner = group.First(r => r.Id == recordId);
            owner.DocumentsJson = JsonSerializer.Serialize(items, JsonOptions);
        }
    }

    // Immediate auto-save (client requirement, 2026-11-30) - unlike Document Type corrections,
    // this is never deferred to the page's own Save button: it loads, mutates, and persists in one
    // call. Flips every copy of this document within its processing instance (see
    // ResolveDocumentInstance) so the "identical DocumentsJson across sibling rows" invariant other
    // code relies on (BuildCombinedDocuments only ever reads the representative's copy) stays true.
    // Never touches RenamedFileName - a pending filename edit (deferred to the page's own Save
    // button - see ApplyDocumentRenames) is never clobbered by this.
    public async Task<ManualValidationDocumentDto[]> SetDocumentDuplicateFlagAsync(int id, int documentId, bool isDuplicate, CancellationToken cancellationToken = default)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        EnsureNotLockedByAnotherUser(record);

        var group = await GetEntryNumberGroupAsync(record, cancellationToken);
        var (matches, perRecordItems) = ResolveDocumentInstance(group, documentId);

        var wasDuplicate = matches[0].IsDuplicate == 1;
        if (wasDuplicate != isDuplicate)
        {
            foreach (var item in matches)
            {
                item.IsDuplicate = isDuplicate ? 1 : 0;
            }

            var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.ManualValidationRequests,
                RecordId = record.Id,
                RefNo = record.RequestNumber,
                Action = RemarkAction.Saved.ToString(),
                Remarks = $"Supporting Document '{matches[0].RenamedFileName}' - Duplicate: Previous = '{(wasDuplicate ? "Yes" : "No")}', Current = '{(isDuplicate ? "Yes" : "No")}'",
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });

            SaveInstanceDocuments(group, perRecordItems);
            await _context.SaveChangesAsync(cancellationToken);
        }

        return MapDocuments(group);
    }

    // Scans every supporting document across the WHOLE processing instance (every Title Record
    // sharing this document's own EntryNumbersCsv value - see ApplyDocumentTypeChanges's
    // `instanceItemsFlat` - never a different processing instance in the same broader Entry
    // Number group) for ones already classified under the exact same Document ID + Document Name,
    // extracts the trailing "_<number>" sequence from their renamedFileName (matching
    // "<DocumentID>_<DocumentName>_<N>.<extension>"), and returns the highest one found, plus 1 -
    // or 1 if none match. Gaps are preserved on purpose (existing _1 and _4 -> next is _5, not
    // _2) since this always takes the true maximum, never the first free slot.
    //
    // Deliberately scans the whole instance, not just the file's own folder: a document being
    // corrected from Others always renames within the "Others" bucket folder, which is a
    // different folder than a genuine document of the same real type that was extracted directly
    // (each Document Type gets its own folder) - scoping the scan to one folder would miss that
    // existing document entirely and could generate a filename that already exists elsewhere,
    // which is exactly the wrong-sequence-number/visible-collision bug this must avoid. Never
    // scans beyond this one instance - a different processing instance's own "Others" bucket is a
    // physically different folder and must never influence this instance's own numbering.
    private static int NextDocumentSequenceNumber(List<DocumentJsonItem> items, string code, string name)
    {
        var pattern = new Regex("^" + Regex.Escape(SanitizeForFileName(code)) + "_" + Regex.Escape(SanitizeForFileName(name)) + @"_(\d+)\.[^.]+$", RegexOptions.IgnoreCase);
        var max = 0;
        foreach (var item in items)
        {
            if (!string.Equals(item.DocumentId, code, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(item.DocumentName, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = pattern.Match(item.RenamedFileName);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var n) && n > max)
            {
                max = n;
            }
        }

        return max + 1;
    }

    // A CodeLookups Document Name can contain characters that are invalid in a file name (e.g.
    // "Tax Declaration on Improvement (Certified Copy)/Certificate of No Improvement" has a "/"),
    // so the generated renamedFileName replaces them with "_" - matching the same substitution
    // the OCR pipeline's own file names already use for these exact document types. Only the
    // physical/generated file name is sanitized this way; the documentName value stored in
    // DocumentsJson keeps the original, unmodified CodeLookups Name.
    private static string SanitizeForFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    public async Task CloseAsync(int id, string remarks, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(remarks))
        {
            throw new BusinessValidationException("Remarks is required.");
        }

        var record = await GetActiveRecordAsync(id, cancellationToken);
        EnsureNotLockedByAnotherUser(record);

        // Closing is itself a save on the record (it's the action that finalizes it), so it
        // must update Updated By/Date the same way SaveAsync does - otherwise a record closed
        // without ever going through the separate Save button keeps showing whatever (possibly
        // stale, possibly never-set) values it had before.
        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
        record.UpdatedByUserId = _currentUserService.UserId;
        record.UpdatedByUsername = displayName;
        record.UpdatedAt = DateTime.UtcNow;

        // Closing releases the "opened for edit" lock (OpenForEditAsync sets it on every Details
        // view) - without this, a record the closing user simply viewed and then closed stays
        // reported as locked to them for the rest of the 15-minute LockTimeout, blocking any
        // other user from opening it even though nobody is actually still editing it.
        record.LockedByUserId = null;
        record.LockedByUsername = null;
        record.LockedAt = null;

        _context.RecordHistory.Add(new RecordHistory
        {
            TableName = RecordHistoryTables.ManualValidationRequests,
            RecordId = record.Id,
            RefNo = record.RequestNumber,
            Action = RemarkAction.Closed.ToString(),
            Remarks = remarks.Trim(),
            ByUserId = _currentUserService.UserId,
            ByUsername = displayName ?? "system",
            CreatedAt = DateTime.UtcNow,
        });

        await _context.SaveChangesAsync(cancellationToken);
    }

    // Releases every Manual Validation review lock currently held by this user, regardless of
    // which record it's on - called from AccountController.Logout so a user who logs out without
    // explicitly clicking Close doesn't leave records reported as locked to them for the rest of
    // the LockTimeout window. Uses the exact same LockedByUserId/LockedByUsername/LockedAt fields
    // CloseAsync already clears - no new locking mechanism, just the existing one applied at a
    // different point in the flow. A record already past LockTimeout is naturally already
    // unlocked from EnsureNotLockedByAnotherUser's perspective, but clearing it here too keeps the
    // stored state honest rather than leaving stale values around until someone else opens it.
    public async Task ReleaseLocksForUserAsync(int userId, CancellationToken cancellationToken = default)
    {
        var lockedRecords = await _context.ManualValidationRequests
            .Where(r => r.LockedByUserId == userId && r.MigratedAt == null)
            .ToListAsync(cancellationToken);

        if (lockedRecords.Count == 0)
        {
            return;
        }

        foreach (var record in lockedRecords)
        {
            record.LockedByUserId = null;
            record.LockedByUsername = null;
            record.LockedAt = null;
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    // Replaces the old "Migrate" action. Flags the record as ready, then creates its own
    // MigrationRecords row(s) (MigrationType=ManualValidation, one per entry number) so the Entry
    // Record immediately becomes visible on Migration Monitoring - this app's only writer into
    // that table now (client requirement, 2026-11-27: Migration Monitoring is view-only and no
    // longer fed directly from OcrExtractionRecords). Returns the newly created rows' ids so the
    // caller can kick off migration for each of them right away, in the background - see
    // ManualValidationController.ReadyForMigration and MigrationService.
    // ProcessEntryNumbersSequentiallyAsync. MigrationStatus/SdStatus/TargetSystemValidation/
    // TargetSystemActivationStatus stay at their "awaiting outcome" values (ReadyForMigration /
    // null / null / null) here - the actual outcome isn't known until that background processing
    // (or a later Reprocess) completes. Deliberately never sets MigratedAt itself (that's reserved
    // for when a real migration outcome exists). Processes the WHOLE Entry Number group the clicked record belongs to
    // (RdCode + EntryNumberRange, spanning every processing instance/folder - see
    // GetEntryNumberGroupAsync/GroupMatchingRecords), not just the single selected record - fixed
    // 2026-11-16: once the list page started collapsing a group's sibling Title Records into one
    // visible row, a sibling that isn't the group's representative row had no way to be
    // individually selected from the list anymore, so leaving this single-record would have
    // silently orphaned those siblings in Manual Validation forever. Each sibling still gets its
    // own independent MigrationRecord + MigrationDocuments, copying that sibling's own
    // Title/TitleType/Plan/Block/Lot/TitleSequence/DocumentsJson (its OWN processing instance's
    // document set, never a different instance's) - this does NOT merge or delete any underlying
    // ManualValidationRequests row, and does NOT change how MigrationService processes/submits
    // each resulting MigrationRecord afterward (that stays entirely per-record, unchanged).
    // Returns every not-yet-attempted Entry-Number-Range x Title-Sequence combination id across the
    // whole group (empty if every combination for this group has already been created and attempted
    // - Migrated/Migrating/Failed-RetryPending, the last of which is only retried through Migration
    // Monitoring's Reprocess action, never by clicking this again) - changed 2026-12-01 so the
    // caller can queue the whole group's remaining combinations in one click instead of one click
    // per combination. Combination creation itself stays idempotent/incremental (safe to call
    // again) so this single method serves both the very first call (nothing exists yet) and every
    // later one (some/all combinations already exist, e.g. a retry after a partial failure).
    public async Task<ReadyForMigrationBatch?> MarkReadyForMigrationAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        EnsureNotLockedByAnotherUser(record);

        // Locking stays scoped to `record` alone, same precedent as SaveAsync's own group handling
        // above - group siblings are read regardless of their own lock state.
        var group = await GetEntryNumberGroupAsync(record, cancellationToken);

        // Same mandatory-fields gate the old Migrate action used, now applied to every member of
        // the group up front (fail the whole click before changing anything if any sibling isn't
        // fully validated yet) - a half-migrated group would be worse than rejecting the click.
        foreach (var sibling in group)
        {
            if (ComputeMissingFields(sibling).Length > 0)
            {
                throw new BusinessValidationException("Please complete all mandatory fields before marking this record as Ready for Migration.");
            }

            // Client requirement, 2026-12-05: block the whole click if any sibling still has a
            // supporting document classified "Others" - same "fail before changing anything" gate
            // as the mandatory-fields check above.
            if (HasUnclassifiedDocument(sibling))
            {
                throw new BusinessValidationException("Please select a valid document type for all supporting documents classified as \"Others\" before proceeding.");
            }
        }

        // Added 2026-12-01 (automated migration of successfully extracted OCR records): if
        // OcrAutoMigrationHostedService has already claimed (Processing) or finished
        // (Completed) any sibling's originating OcrExtractionRecord, refuse the whole click -
        // the same real-world combination must never be migrated through both paths at once.
        // Deliberately excludes a permanently Failed automated attempt (bad/incomplete source
        // data) - that's not retried automatically, so a human correcting and migrating it here
        // afterward is the intended recovery path for that case.
        var ocrExtractionRecordIds = group.Select(g => g.OcrExtractionRecordId).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        if (ocrExtractionRecordIds.Count > 0)
        {
            var alreadyAutoMigrating = await _context.OcrExtractionRecords.AsNoTracking()
                .AnyAsync(o => ocrExtractionRecordIds.Contains(o.Id)
                    && (o.AutoMigrationStatus == MigrationProcessingStatus.Processing || o.AutoMigrationStatus == MigrationProcessingStatus.Completed),
                    cancellationToken);
            if (alreadyAutoMigrating)
            {
                throw new BusinessValidationException("This record is already being migrated automatically and cannot be processed through Manual Validation.");
            }
        }

        // Per-COMBINATION existing check (RequestNumber + the specific split Range Entry Number
        // value), not per-sibling (client requirement, 2026-11-27 - fixes a pre-existing bug: a
        // sibling can legitimately have SOME of its split Entry Number Range values already
        // migrated and others still missing; only the missing combinations are prepared below,
        // every click is safe to call again without duplicating what already exists). Redesigned
        // 2026-12-05: RequestNumber/RangeEntryNumber now live on MigrationRecordTitles, not
        // MigrationRecords.
        var requestNumbers = group.Select(g => g.RequestNumber).ToList();
        var existingCombinations = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => requestNumbers.Contains(t.RequestNumber))
            .Select(t => new { t.RequestNumber, t.RangeEntryNumber })
            .ToListAsync(cancellationToken))
            .Select(e => (e.RequestNumber, RangeValue: e.RangeEntryNumber ?? string.Empty))
            .ToHashSet();

        var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);

        // One shared id for every MigrationRecord row this single click eventually prepares
        // (2026-12-05, client-confirmed) - distinguishes this submission from an earlier or later
        // one for the SAME (RdCode, RangeEntryNumber) combination, so each shows as its own
        // separate record in Migration Monitoring (see MigrationRecord.MigrationBatchId) instead of
        // being merged into/hidden behind another submission's row.
        var migrationBatchId = Guid.NewGuid();

        // Grouped by rangeValue up front (redesigned 2026-12-06, finalized requirements:
        // "Independent and Sequential Processing") - no DB writes happen here at all; this is a
        // pure in-memory snapshot of what's still missing, handed to the background orchestrator
        // (ProcessReadyForMigrationBatchAsync) which prepares and submits each rangeValue on its
        // own, sequentially, only after which it decides whether to flip each sibling's Status.
        var byRangeValue = new Dictionary<string, List<TitleSubmission>>();

        foreach (var sibling in group)
        {
            // The real operative entry-number axis is EntryNumberRange (client-confirmed,
            // 2026-11-27 - this used to incorrectly split the preserved, display-only
            // EntryNumbersCsv instead; see MigrationRecordTitle.EntryNumbersCsv's own comment
            // for why that field must stay unsplit/verbatim).
            var siblingRangeValues = EntryNumberCsvParser.Split(sibling.EntryNumberRange);
            var missingRangeValues = siblingRangeValues
                .Where(v => !existingCombinations.Contains((sibling.RequestNumber, v ?? string.Empty)))
                .ToList();

            if (missingRangeValues.Count == 0)
            {
                // Safety net: every combination for this sibling already exists (e.g. a prior
                // click's background orchestrator created them all but the process was interrupted
                // before it reached its own final Status-flip pass) - flip it right here, since
                // this needs no file I/O/external API call, only a DB check already in hand.
                // Without this, a sibling could be left permanently stuck pending a background pass
                // that will never run again (the next click would find nothing missing and return
                // null before ever reaching ProcessReadyForMigrationBatchAsync's own flip logic).
                if (sibling.Status != ManualValidationStatus.ReadyForMigration)
                {
                    var originalStatus = sibling.Status;
                    sibling.Status = ManualValidationStatus.ReadyForMigration;
                    sibling.UpdatedByUserId = _currentUserService.UserId;
                    sibling.UpdatedByUsername = displayName;
                    sibling.UpdatedAt = DateTime.UtcNow;

                    _context.RecordHistory.Add(new RecordHistory
                    {
                        TableName = RecordHistoryTables.ManualValidationRequests,
                        RecordId = sibling.Id,
                        RefNo = sibling.RequestNumber,
                        Action = "Ready for Migration",
                        Remarks = $"Status: Previous = '{FormatValueForHistory(StatusDisplay.ManualValidationStatusToDisplay(originalStatus.ToString()))}', Current = 'Ready for Migration'",
                        ByUserId = _currentUserService.UserId,
                        ByUsername = displayName ?? "system",
                        CreatedAt = DateTime.UtcNow,
                    });

                    await _context.SaveChangesAsync(cancellationToken);
                }

                continue;
            }

            var titleSubmission = new TitleSubmission(
                RequestNumber: sibling.RequestNumber,
                OcrExtractionRecordId: sibling.OcrExtractionRecordId,
                RdCode: sibling.RdCode!,
                RdName: sibling.RdName!,
                EntryNumberRangeCsv: sibling.EntryNumberRange,
                EntryNumbersCsv: sibling.EntryNumbersCsv,
                Title: sibling.Title,
                TitleType: sibling.TitleType,
                Plan: sibling.Plan,
                Block: sibling.Block,
                Lot: sibling.Lot,
                TitleSequence: sibling.TitleSequence,
                DocumentsJson: sibling.DocumentsJson);

            foreach (var rangeValue in missingRangeValues)
            {
                var key = rangeValue ?? string.Empty;
                if (!byRangeValue.TryGetValue(key, out var list))
                {
                    list = new List<TitleSubmission>();
                    byRangeValue[key] = list;
                }

                list.Add(titleSubmission);
            }
        }

        if (byRangeValue.Count == 0)
        {
            return null;
        }

        var batches = byRangeValue.Select(kv => new ReadyForMigrationRangeValueBatch(kv.Key, kv.Value)).ToList();
        var siblingIds = group.Select(g => g.Id).ToList();

        return new ReadyForMigrationBatch(migrationBatchId, _currentUserService.UserId, displayName, batches, siblingIds);
    }

    public async Task ProcessReadyForMigrationBatchAsync(ReadyForMigrationBatch batch, CancellationToken cancellationToken = default)
    {
        // Pre-resolved once (not per rangeValue/title/document) - used below to populate each new
        // MigrationDocument's CodeLookupId immediately, same shape as
        // MigrationService.GetDocumentTypeLookupAsync.
        var documentTypeLookup = await _context.CodeLookups.AsNoTracking()
            .Where(c => c.LookupType == CodeLookupTypes.DocumentType)
            .ToDictionaryAsync(c => c.Code, c => c.Id, cancellationToken);

        foreach (var rangeBatch in batch.Batches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Re-checked fresh immediately before staging (added 2026-12-06, finalized
            // requirements verification: "if the user clicks Mark Ready for Migration multiple
            // times while background preparation is running, ensure concurrent processing cannot
            // create duplicate records, copy duplicate images or submit duplicate API requests") -
            // `batch` itself is a snapshot taken when the click happened, which can go stale if
            // another overlapping click (or this same batch's own earlier range values) already
            // completed some of these combinations by the time this rangeValue's own turn comes up.
            // Narrows the window before the unique-constraint/DbUpdateException catch inside
            // PrepareAndSubmitSplitValueAsync (the actual, final correctness guarantee against a
            // duplicate row/API submission) - this is a cheap, purely load-shedding skip, not a
            // substitute for that guarantee.
            var stillMissingTitles = await FilterStillMissingTitlesAsync(rangeBatch.RangeValue, rangeBatch.Titles, cancellationToken);
            if (stillMissingTitles.Count == 0)
            {
                continue;
            }

            var builtRecord = BuildMigrationRecordForRangeValue(
                rangeBatch.RangeValue,
                stillMissingTitles,
                batch.MigrationBatchId,
                Models.Enums.MigrationType.ManualValidation,
                batch.ProcessedByUserId,
                batch.ProcessedByUsername,
                documentTypeLookup,
                excludeOthersFromSubmission: false);

            var result = await _migrationService.PrepareAndSubmitSplitValueAsync(builtRecord, cancellationToken);

            if (!result.Success)
            {
                var affectedRequestNumbers = rangeBatch.Titles.Select(t => t.RequestNumber).Distinct().ToList();
                _logger.LogWarning(
                    "ProcessReadyForMigrationBatchAsync: preparation failed for Entry Number '{RangeValue}' (RequestNumbers {RequestNumbers}): {Reason}",
                    rangeBatch.RangeValue, string.Join(',', affectedRequestNumbers), result.FailureReason);

                var affectedSiblings = await _context.ManualValidationRequests
                    .Where(v => batch.SiblingIds.Contains(v.Id) && affectedRequestNumbers.Contains(v.RequestNumber))
                    .ToListAsync(cancellationToken);

                foreach (var sibling in affectedSiblings)
                {
                    _context.RecordHistory.Add(new RecordHistory
                    {
                        TableName = RecordHistoryTables.ManualValidationRequests,
                        RecordId = sibling.Id,
                        RefNo = sibling.RequestNumber,
                        Action = "Migration Preparation Failed",
                        Remarks = $"Entry Number '{rangeBatch.RangeValue}': {result.FailureReason}",
                        ByUserId = batch.ProcessedByUserId,
                        ByUsername = batch.ProcessedByUsername ?? "system",
                        CreatedAt = DateTime.UtcNow,
                    });
                }

                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        // Only once every batch has been attempted: re-check each sibling's own remaining
        // combinations and flip Status to ReadyForMigration only for one with nothing missing left
        // - a sibling with a still-outstanding value (this attempt's failure, or a pre-existing one
        // from an earlier click) keeps its current Status and stays on the Manual Validation list.
        var siblings = await _context.ManualValidationRequests
            .Where(v => batch.SiblingIds.Contains(v.Id))
            .ToListAsync(cancellationToken);

        var requestNumbersInBatch = siblings.Select(s => s.RequestNumber).Distinct().ToList();
        var stillExistingCombinations = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => requestNumbersInBatch.Contains(t.RequestNumber))
            .Select(t => new { t.RequestNumber, t.RangeEntryNumber })
            .ToListAsync(cancellationToken))
            .Select(e => (e.RequestNumber, RangeValue: e.RangeEntryNumber ?? string.Empty))
            .ToHashSet();

        var displayNameForFlip = batch.ProcessedByUsername;
        foreach (var sibling in siblings)
        {
            var stillMissing = EntryNumberCsvParser.Split(sibling.EntryNumberRange)
                .Any(v => !stillExistingCombinations.Contains((sibling.RequestNumber, v ?? string.Empty)));

            if (stillMissing || sibling.Status == ManualValidationStatus.ReadyForMigration)
            {
                continue;
            }

            var originalStatus = sibling.Status;
            sibling.Status = ManualValidationStatus.ReadyForMigration;
            sibling.UpdatedByUserId = batch.ProcessedByUserId;
            sibling.UpdatedByUsername = displayNameForFlip;
            sibling.UpdatedAt = DateTime.UtcNow;

            // Action History entry via the existing RecordHistory mechanism - no new table/column.
            // Action is stored as the literal display string (not an enum .ToString()) because,
            // unlike Saved/Closed, "Ready for Migration" has spaces that a plain enum name can't
            // produce; the same string is what <status-badge> renders for this action.
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.ManualValidationRequests,
                RecordId = sibling.Id,
                RefNo = sibling.RequestNumber,
                Action = "Ready for Migration",
                Remarks = $"Status: Previous = '{FormatValueForHistory(StatusDisplay.ManualValidationStatusToDisplay(originalStatus.ToString()))}', Current = 'Ready for Migration'",
                ByUserId = batch.ProcessedByUserId,
                ByUsername = displayNameForFlip ?? "system",
                CreatedAt = DateTime.UtcNow,
            });
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    // Fresh re-check (added 2026-12-06, concurrency verification pass) - re-queries
    // MigrationRecordTitles right now for exactly the (RequestNumber, rangeValue) combinations
    // `titles` represents, returning only the ones that still don't have a row. Used immediately
    // before staging/building a split value's graph, to skip a title a concurrent, overlapping
    // attempt already finished since the batch snapshot was taken.
    private async Task<List<TitleSubmission>> FilterStillMissingTitlesAsync(string rangeValue, IReadOnlyList<TitleSubmission> titles, CancellationToken cancellationToken)
    {
        var requestNumbers = titles.Select(t => t.RequestNumber).Distinct().ToList();
        var existingNow = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => requestNumbers.Contains(t.RequestNumber) && t.RangeEntryNumber == rangeValue)
            .Select(t => t.RequestNumber)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        return titles.Where(t => !existingNow.Contains(t.RequestNumber)).ToList();
    }

    // Builds the in-memory MigrationRecord + MigrationRecordTitles + MigrationDocuments graph for
    // ONE split Entry Number Range value, reusing GetOrCreateMigrationRecordWithTitle's existing
    // per-title field-mapping logic for every title landing on it - NOT yet added to the DbContext
    // (deferred until MigrationService.PrepareAndSubmitSplitValueAsync's own staging succeeds).
    // Shared by both origins: ProcessReadyForMigrationBatchAsync (Manual Validation) and
    // CreateMigrationRecordsForOcrExtractionGroupAsync (Auto Migration) below.
    private MigrationRecord BuildMigrationRecordForRangeValue(
        string rangeValue,
        IReadOnlyList<TitleSubmission> titles,
        Guid migrationBatchId,
        Models.Enums.MigrationType migrationType,
        int? processedByUserId,
        string? processedByUsername,
        Dictionary<string, int> documentTypeLookup,
        bool excludeOthersFromSubmission)
    {
        var parentsByRangeValue = new Dictionary<string, MigrationRecord>();
        // InstanceKey (client bug report, 2026-12-07) - see GetOrCreateMigrationRecordWithTitle's
        // own comment for why EntryNumbersCsv alone is no longer a sufficient identity here.
        var createdGroups = new HashSet<(string RangeValue, string InstanceKey, string EntryNumbersCsv)>();

        // Confirmed 2026-12-06 (client bug report): RdFetchApiClient.MergeEntryAsync writes an
        // identical, already-combined DocumentsJson onto every sibling row in a merge while
        // leaving each row's own EntryNumbersCsv distinct, so two "distinct EntryNumbersCsv"
        // groups under this same rangeValue can hold the same physical documents. Scanning every
        // title's flags up front - rather than only the group being processed - means a document
        // flagged duplicate on just ONE merged sibling's own copy (SetDocumentDuplicateFlagAsync
        // only ever writes back to the single owning instance, by design) is excluded from
        // submission everywhere it appears under this rangeValue, not only from that one sibling's
        // own group.
        var duplicateFlaggedIdentityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var title in titles)
        {
            foreach (var item in ParseDocumentItems(title.DocumentsJson))
            {
                if (item.IsDuplicate == 1)
                {
                    var key = DocumentIdentityKey(item);
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        duplicateFlaggedIdentityKeys.Add(key);
                    }
                }
            }
        }

        // Same physical-identity dedup as the display side's BuildCombinedDocuments, scoped to
        // this one rangeValue call - keeps the same merge artifact above from creating a second
        // MigrationDocument row (and a second staged file copy) for a document that's already been
        // materialized under an earlier group sharing this rangeValue.
        var addedDocumentIdentityKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var title in titles)
        {
            GetOrCreateMigrationRecordWithTitle(
                parentsByRangeValue,
                createdGroups,
                duplicateFlaggedIdentityKeys,
                addedDocumentIdentityKeys,
                rdCode: title.RdCode,
                rdName: title.RdName,
                rangeValue: rangeValue,
                entryNumberRangeCsv: title.EntryNumberRangeCsv,
                migrationBatchId: migrationBatchId,
                migrationType: migrationType,
                processedByUserId: processedByUserId,
                processedByUsername: processedByUsername,
                title: title,
                documentTypeLookup: documentTypeLookup,
                excludeOthersFromSubmission: excludeOthersFromSubmission);
        }

        return parentsByRangeValue[rangeValue];
    }

    // Finds (within this one call's own in-memory dictionary) or
    // creates the one MigrationRecord parent row for `rangeValue`, then adds one
    // MigrationRecordTitle for `title`, tagged with `title`'s own EntryNumbersCsv submission-group
    // value. A brand-new (rangeValue, InstanceKey, EntryNumbersCsv) combination also gets its own
    // document set created once here (never per Title - every Title sharing this same group shares
    // these SAME MigrationDocuments rows, no duplication), seeded with `title.DocumentsJson` merged
    // into the parent's own DocumentJson under this group's own EntryNumbersCsv key (preserves
    // isDuplicate-flagged entries, which never get their own MigrationDocuments row - see
    // ParseDocumentItems/DocumentJsonItem) so DocumentJson stays a real source document, never
    // something rebuilt purely from MigrationDocuments rows.
    //
    // InstanceKey (client bug report, 2026-12-07: "After merging 2 records I have total of 4
    // images but in migration details I only have 2 images") - the dedup key used to be just
    // (rangeValue, EntryNumbersCsv): two Titles originating from DIFFERENT, independently active
    // OCR extraction instances that coincidentally share the same EntryNumbersCsv text (not a
    // merge - a genuine text coincidence) were wrongly treated as "already created," so the second
    // Title's own DocumentsJson was never parsed and its documents never got their own
    // MigrationDocuments rows at all - permanently lost, not just a display gap. InstanceKey
    // (OcrExtractionRecordId when present, else this Title's own RequestNumber - never assumed
    // identical to another title just because both lack a link) distinguishes that case while
    // still correctly consolidating Titles that genuinely share one extraction instance AND one
    // EntryNumbersCsv value (same behavior as before for that case - still only one document-
    // creation pass, same existing addedDocumentIdentityKeys/duplicateFlaggedIdentityKeys dedup
    // still applies per physical document within each pass, so a genuine merge-duplication artifact
    // - see BuildMigrationRecordForRangeValue's own comment - still never creates duplicate rows).
    // Simplified 2026-12-06 (MigrationRecordInstances removal): `createdGroups` tracks the same
    // dedup key the old instancesByKey dictionary used, now just a "has this instance's documents
    // already been created in this call" guard. Redesigned again 2026-12-06 (finalized
    // requirements: "Independent and Sequential Processing") - deliberately does NOT add `parent`
    // to the DbContext itself anymore: the caller (BuildMigrationRecordForRangeValue) only builds
    // the in-memory graph; MigrationService.PrepareAndSubmitSplitValueAsync adds and saves it, but
    // only after this split value's own image staging has already succeeded.
    private void GetOrCreateMigrationRecordWithTitle(
        Dictionary<string, MigrationRecord> parentsByRangeValue,
        HashSet<(string RangeValue, string InstanceKey, string EntryNumbersCsv)> createdGroups,
        HashSet<string> duplicateFlaggedIdentityKeys,
        HashSet<string> addedDocumentIdentityKeys,
        string rdCode,
        string rdName,
        string rangeValue,
        string? entryNumberRangeCsv,
        Guid migrationBatchId,
        Models.Enums.MigrationType migrationType,
        int? processedByUserId,
        string? processedByUsername,
        TitleSubmission title,
        Dictionary<string, int> documentTypeLookup,
        bool excludeOthersFromSubmission)
    {
        if (!parentsByRangeValue.TryGetValue(rangeValue, out var parent))
        {
            parent = new MigrationRecord
            {
                MigrationDate = DateTime.UtcNow,
                RdCode = rdCode,
                RdName = rdName,
                // The per-combination split value (client requirement, 2026-11-27) - this is
                // what's unique per submission, sent to the external API.
                RangeEntryNumber = rangeValue,
                // The full EntryNumberRange string this rangeValue was split from, copied verbatim
                // (added 2026-12-01).
                EntryNumberRangeCsv = entryNumberRangeCsv,
                MigrationType = migrationType,
                ProcessedByUserId = processedByUserId,
                ProcessedByUsername = processedByUsername,
                MigrationBatchId = migrationBatchId,
            };
            parentsByRangeValue[rangeValue] = parent;
        }

        // Preserved verbatim (never split) - the client's "Original Entry Number CSV" reference
        // value, never sent to the external API (RangeEntryNumber is, on the parent, above). "" is
        // the sentinel group key for a null value, matching MigrationService's own convention.
        var groupKey = title.EntryNumbersCsv ?? string.Empty;
        // See this method's own comment for why InstanceKey is needed alongside groupKey here.
        var instanceKey = title.OcrExtractionRecordId.HasValue
            ? $"ocr:{title.OcrExtractionRecordId.Value}"
            : $"req:{title.RequestNumber}";
        var groupIdentity = (rangeValue, instanceKey, groupKey);
        if (createdGroups.Add(groupIdentity))
        {
            // Merged into (never overwrites) whatever is already stored under this same
            // EntryNumbersCsv key - a DIFFERENT instance sharing that same EntryNumbersCsv text may
            // already have seeded its own DocumentsJson here first (client bug report, 2026-12-07);
            // both instances' original source documents must survive in this audit copy, not just
            // whichever ran last. ProcessingStatus starts null ("not yet initiated") on the parent.
            var existingGroupJson = MigrationRecordDocumentJsonHelper.GetGroupDocumentJson(parent.DocumentJson, groupKey);
            var seedGroupJson = string.IsNullOrWhiteSpace(existingGroupJson)
                ? title.DocumentsJson
                : JsonSerializer.Serialize(ParseDocumentItems(existingGroupJson).Concat(ParseDocumentItems(title.DocumentsJson)).ToList(), JsonOptions);
            parent.DocumentJson = MigrationRecordDocumentJsonHelper.SetGroupDocumentJson(parent.DocumentJson, groupKey, seedGroupJson);

            // One MigrationDocuments row per supporting document, created immediately - not
            // deferred until the SD Auto Conversion API responds (client requirement, 2026-11-12:
            // the API response must UPDATE these rows, never INSERT new ones). Duplicate-flagged
            // documents (client requirement, 2026-11-30) are excluded here - the one place this
            // app actually prepares the migration payload - while staying untouched in the source's
            // own DocumentsJson and in the verbatim DocumentJson copy above. CodeLookupId is left
            // null exactly when DocumentName is still "OTHERS".
            var documentItems = ParseDocumentItems(title.DocumentsJson);
            foreach (var item in documentItems)
            {
                var identityKey = DocumentIdentityKey(item);

                // Already materialized under this rangeValue by an earlier group (the
                // merge-duplication artifact documented above, in BuildMigrationRecordForRangeValue)
                // - keep only the first MigrationDocument row for this physical document.
                if (!string.IsNullOrWhiteSpace(identityKey) && !addedDocumentIdentityKeys.Add(identityKey))
                {
                    continue;
                }

                // Excluded if flagged duplicate on THIS group's own copy, or on any other merged
                // sibling's copy of the same physical document (see duplicateFlaggedIdentityKeys'
                // own comment).
                if (item.IsDuplicate == 1 || (!string.IsNullOrWhiteSpace(identityKey) && duplicateFlaggedIdentityKeys.Contains(identityKey)))
                {
                    continue;
                }

                var documentName = item.DocumentId ?? item.DocumentTypeCode ?? string.Empty;
                var resolvedCodeLookupId = documentTypeLookup.TryGetValue(documentName, out var codeLookupId) ? codeLookupId : (int?)null;
                var isOthers = resolvedCodeLookupId is null;
                // excludeOthersFromSubmission (Automated/OCR path only, client-confirmed
                // 2026-12-05): an "Others" document is recorded but excluded from the Migration API
                // request - NotApplicable keeps it out of ProcessMigrationGroupAsync's
                // documentsToSubmit filter (Pending/Failed only), same filter
                // ApplyRealDocumentCorrectionsAsync relies on to pick it back up once a real
                // Document Type is assigned. Manual Validation's own path (excludeOthersFromSubmission:
                // false) instead submits an Others document to the API like any other (changed
                // 2026-12-01) - this divergence between the two origins is pre-existing, not
                // introduced by this redesign.
                parent.Documents.Add(new MigrationDocument
                {
                    EntryNumbersCsv = title.EntryNumbersCsv,
                    DocumentName = documentName,
                    FileName = item.RenamedFileName,
                    SourceImagePath = item.ImagePath,
                    CodeLookupId = resolvedCodeLookupId,
                    WasOriginallyOthers = isOthers,
                    Status = isOthers && excludeOthersFromSubmission ? MigrationDocumentStatus.NotApplicable : MigrationDocumentStatus.Pending,
                    TargetSystemValidation = isOthers && excludeOthersFromSubmission ? "Not Existing" : null,
                });
            }
        }

        parent.Titles.Add(new MigrationRecordTitle
        {
            EntryNumbersCsv = title.EntryNumbersCsv,
            RequestNumber = title.RequestNumber,
            RangeEntryNumber = rangeValue,
            OcrExtractionRecordId = title.OcrExtractionRecordId,
            Title = title.Title,
            TitleType = title.TitleType,
            Plan = title.Plan,
            Block = title.Block,
            Lot = title.Lot,
            TitleSequence = title.TitleSequence,
            MigrationStatus = Models.Enums.MigrationStatus.ReadyForMigration,
        });
    }

    // Added 2026-12-01 (automated migration of successfully extracted OCR records) - see
    // IManualValidationService's own comment. Deliberately reuses ParseDocumentItems,
    // EntryNumberCsvParser.Split, and the same CodeLookups-based document-type resolution as
    // MarkReadyForMigrationAsync above, instead of duplicating that logic, while leaving that
    // method's own Manual-Validation-specific behavior (sibling grouping, Status flips, Action
    // History) completely untouched - this is a parallel, independent path, not a refactor of it.
    //
    // Redesigned 2026-12-05 (Entry-Number-level MigrationRecords): takes a GROUP of
    // OcrExtractionRecords instead of a single one - OcrAutoMigrationHostedService now batches
    // every still-eligible record sharing one (RdCode, EntryNumberRange) within one poll tick
    // before calling this, mirroring MarkReadyForMigrationAsync's own sibling-group pattern, so
    // multiple automated Titles landing on the same Entry Number in one tick collapse into one
    // shared MigrationRecord parent too, exactly like the Manual Validation path. Every member of
    // `group` is assumed already individually validated by the
    // caller (OcrAutoMigrationHostedService marks an invalid member Failed on its own and excludes
    // it before calling this) - mandatory-field validation does not happen here.
    //
    // Redesigned again 2026-12-06 (finalized requirements: "Independent and Sequential Processing",
    // "Both Manual Validation and Auto Migration should use the same common preparation logic") -
    // each still-missing split rangeValue is now prepared and submitted one at a time via
    // MigrationService.PrepareAndSubmitSplitValueAsync, the exact same shared preparation path
    // ProcessReadyForMigrationBatchAsync (Manual Validation) uses. A preparation failure for one
    // rangeValue is logged and simply excluded from the returned ids - it never throws, so it never
    // blocks any other rangeValue in this same group from being created/submitted, and the
    // OcrExtractionRecord it belongs to stays eligible for an automatic retry on a later poll tick
    // (see OcrAutoMigrationHostedService.FinalizeOneAsync's own "still missing" check).
    public async Task<IReadOnlyList<int>> CreateMigrationRecordsForOcrExtractionGroupAsync(IReadOnlyList<OcrExtractionRecord> group, CancellationToken cancellationToken = default)
    {
        if (group.Count == 0)
        {
            return Array.Empty<int>();
        }

        // Scoped to this group's own RequestNumbers - same idempotent "only create what's missing"
        // shape as MarkReadyForMigrationAsync, so a retry after a partial failure (or a later tick
        // re-batching a still-RetryPending member alongside new arrivals) is always safe to call
        // again.
        var requestNumbers = group.Select(o => o.RequestNumber).Distinct().ToList();
        var existingCombinations = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => requestNumbers.Contains(t.RequestNumber))
            .Select(t => new { t.RequestNumber, t.RangeEntryNumber })
            .ToListAsync(cancellationToken))
            .Select(e => (e.RequestNumber, RangeValue: e.RangeEntryNumber ?? string.Empty))
            .ToHashSet();

        var documentTypeLookup = await _context.CodeLookups.AsNoTracking()
            .Where(c => c.LookupType == CodeLookupTypes.DocumentType)
            .ToDictionaryAsync(c => c.Code, c => c.Id, cancellationToken);

        // One shared id for every MigrationRecord row this call creates (2026-12-05, client-
        // confirmed) - see MigrationRecord.MigrationBatchId. A later automated-migration attempt
        // for any of these same OcrExtractionRecords (e.g. after a correction) creates a fresh set
        // of rows with their own new id here, so it shows as its own separate record in Migration
        // Monitoring rather than merging into this one.
        var migrationBatchId = Guid.NewGuid();

        var byRangeValue = new Dictionary<string, List<TitleSubmission>>();

        foreach (var ocrRecord in group)
        {
            var missingRangeValues = EntryNumberCsvParser.Split(ocrRecord.EntryNumberRange)
                .Where(v => !existingCombinations.Contains((ocrRecord.RequestNumber, v ?? string.Empty)))
                .ToList();

            if (missingRangeValues.Count == 0)
            {
                continue;
            }

            var titleSubmission = new TitleSubmission(
                RequestNumber: ocrRecord.RequestNumber,
                OcrExtractionRecordId: ocrRecord.Id,
                RdCode: ocrRecord.RdCode!,
                RdName: ocrRecord.RdName!,
                EntryNumberRangeCsv: ocrRecord.EntryNumberRange,
                EntryNumbersCsv: ocrRecord.EntryNumbersCsv,
                Title: ocrRecord.TitleNumber,
                TitleType: ocrRecord.TitleType,
                Plan: ocrRecord.Plan,
                Block: ocrRecord.Block,
                Lot: ocrRecord.Lot,
                TitleSequence: ocrRecord.TitleSequence,
                DocumentsJson: ocrRecord.DocumentsJson);

            foreach (var rangeValue in missingRangeValues)
            {
                var key = rangeValue ?? string.Empty;
                if (!byRangeValue.TryGetValue(key, out var list))
                {
                    list = new List<TitleSubmission>();
                    byRangeValue[key] = list;
                }

                list.Add(titleSubmission);
            }
        }

        var touchedParentIds = new List<int>();
        foreach (var (rangeValue, titles) in byRangeValue)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var builtRecord = BuildMigrationRecordForRangeValue(
                rangeValue,
                titles,
                migrationBatchId,
                Models.Enums.MigrationType.AutomatedOcr,
                processedByUserId: null,
                // No logged-in user initiates this path (OcrAutoMigrationHostedService runs with
                // no HttpContext) - "Processed By" shows "System" rather than staying blank,
                // 2026-12-02.
                processedByUsername: "System",
                documentTypeLookup,
                // "Others" documents are recorded but excluded from the Migration API request
                // (client-confirmed, 2026-12-05) on this Automated/OCR path only.
                excludeOthersFromSubmission: true);

            var result = await _migrationService.PrepareAndSubmitSplitValueAsync(builtRecord, cancellationToken);
            if (result.Success)
            {
                touchedParentIds.Add(result.MigrationRecordId!.Value);
            }
            else
            {
                _logger.LogWarning(
                    "CreateMigrationRecordsForOcrExtractionGroupAsync: preparation failed for Entry Number '{RangeValue}' (RequestNumbers {RequestNumbers}): {Reason}",
                    rangeValue, string.Join(',', titles.Select(t => t.RequestNumber).Distinct()), result.FailureReason);
            }
        }

        return touchedParentIds;
    }

    // Matching is staged per the acceptance criteria:
    //   1. RD Code + Title Number + Title Type.
    //   2. If still ambiguous, narrow further using Plan/Block/Lot (TCT/OCT - the only two
    //      TitleType values this codebase has, see Models/Enums/TitleType.cs).
    //   3. If still ambiguous after that (a genuinely Repeating Title Number), return every
    //      remaining candidate for the caller to show a manual-selection window instead of
    //      picking one arbitrarily.
    // Calls the external GetTitleSequence API (PHILARIS-RD - the same external system as SD Auto
    // Conversion, see ISdAutoConversionClient) instead of matching against local CodeLookups
    // data. 2026-12-18 defect fix: a single match is now only RETURNED to the caller, never
    // persisted here - it must stay an unsaved modification (same as any other Title Record
    // field edit) until the user's own page Save, so a retrieval the user never saves doesn't
    // silently survive a Close/Back/refresh. (Superseded: this used to persist a single match
    // immediately via PersistTitleSequenceAsync, per an explicit 2026-11-12 instruction that is
    // now reversed.) request.RecordId is still validated against an active record (same
    // NotFoundException contract as before), just without writing to it. More than one match is
    // a genuine "Repeating Title Number" - every candidate is returned, not persisted, for the
    // user to pick from via SelectTitleSequenceAsync, which likewise now only validates and never
    // persists.
    public async Task<TitleSequenceDto> RetrieveTitleSequenceAsync(RetrieveTitleSequenceRequestDto request, CancellationToken cancellationToken = default)
    {
        var rdCode = request.RdCode.Trim();
        var titleType = request.TitleType.Trim();
        var titleNo = request.Title.Trim();

        if (titleNo.Length == 0 || titleType.Length == 0)
        {
            throw new NotFoundException("No Title Sequence record was found.");
        }

        var result = await _sdAutoConversionClient.GetTitleSequenceAsync(
            new SdTitleSequenceRequest { RdCode = rdCode, TitleType = titleType, TitleNo = titleNo },
            cancellationToken);

        if (!result.IsSuccess)
        {
            _logger.LogError(
                "GetTitleSequence failed for RecordId {RecordId}, RdCode {RdCode}, TitleNo {TitleNo}: {Error}",
                request.RecordId, rdCode, titleNo, result.ErrorMessage);
            throw new NotFoundException(result.ErrorMessage ?? "No Title Sequence record was found.");
        }

        if (result.Results.Count == 0)
        {
            throw new NotFoundException("No Title Sequence record was found.");
        }

        if (result.Results.Count == 1)
        {
            var sequence = result.Results[0].TitleSeq.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Validate request.RecordId still belongs to an active record (same NotFoundException
            // contract this call always had), but no longer write to it - see this method's own
            // doc comment above.
            await GetActiveRecordAsync(request.RecordId, cancellationToken);
            return new TitleSequenceDto { Sequence = sequence };
        }

        return new TitleSequenceDto
        {
            IsAmbiguous = true,
            Candidates = result.Results.Select(x => new TitleSequenceCandidateDto
            {
                RdCode = x.RdCode,
                Title = x.TitleNo ?? titleNo,
                TitleType = x.TitleType ?? titleType,
                Pbl = x.Pbl,
                Sequence = x.TitleSeq.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }).ToArray(),
        };
    }

    // Selecting a candidate from the "Repeating Title Number" picker is still part of Retrieve
    // Title Sequence, not a Save (2026-12-18 defect fix - see RetrieveTitleSequenceAsync's own
    // doc comment) - this must only validate recordId against an active record (same
    // NotFoundException contract as before, so a stale/missing RecordId still surfaces the same
    // error), never persist sequence itself. The caller (manual-validation-details.js) already
    // knows the exact value it asked the user to pick and keeps it as an unsaved modification
    // client-side until the page's own Save.
    public async Task SelectTitleSequenceAsync(int recordId, string sequence, CancellationToken cancellationToken = default)
    {
        await GetActiveRecordAsync(recordId, cancellationToken);
    }

    private async Task<ManualValidationRequest> GetActiveRecordAsync(int id, CancellationToken cancellationToken) =>
        await _context.ManualValidationRequests
            .FirstOrDefaultAsync(r => r.Id == id && r.MigratedAt == null, cancellationToken)
            ?? throw new NotFoundException("Manual validation record", id);

    // LEVEL 1 - the overall Entry Number group (changed 2026-11-30, per explicit client direction:
    // group key is now (RdCode, EntryNumberRange), not EntryNumbersCsv - matches GroupMatchingRecords'
    // key above, so the list page and this Details-page/Ready-for-Migration grouping stay
    // consistent with each other). Every active ManualValidationRequest sharing `primary`'s exact
    // RdCode AND EntryNumberRange, in ascending Id order (so "Title Record 1" is always the
    // earliest-created row) - never RdCode alone (one RD has many unrelated Entry Numbers), and
    // never RequestNumber or Id. A blank/whitespace EntryNumberRange (NULL included), or a blank
    // RdCode, never groups - each such row forms a group of one (itself), identified independently
    // by Id. Returns tracked entities (so SaveAsync/MarkReadyForMigrationAsync can mutate and
    // persist group siblings directly).
    //
    // NOTE: EntryNumberRange is user-editable (see SaveAsync) and can vary slightly between
    // separate OCR processing runs of the same real entry - using it here means an edit to that
    // field, or a differently-OCR'd re-extraction, can now change which rows group together (a
    // known, accepted tradeoff of this change, not an oversight).
    //
    // IMPORTANT: this key deliberately does NOT include FolderPath. An earlier fix tried
    // RdCode + EntryNumberRange + FolderPath as a single flat key - that was wrong: the same
    // Entry Number can legitimately be processed multiple times under different physical folders
    // (a different OcrExtractionRecords row each time), and every one of those processing
    // instances must still consolidate into this SAME overall group, never split into separate
    // ones just because the folder changed. EntryNumbersCsv instead identifies which PROCESSING
    // INSTANCE (and therefore which DocumentsJson) a row within this broader group belongs to -
    // see PartitionIntoProcessingInstances/BuildCombinedDocuments below.
    private async Task<List<ManualValidationRequest>> GetEntryNumberGroupAsync(ManualValidationRequest primary, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(primary.RdCode) || string.IsNullOrWhiteSpace(primary.EntryNumberRange))
        {
            return [primary];
        }

        var rdCode = primary.RdCode;
        var entryNumberRange = primary.EntryNumberRange;

        // Confirmed 2026-12-07 (client bug report): a sibling already at ReadyForMigration (or
        // physically Migrated, via MigratedAt) has already had its own MigrationRecords/Titles/
        // Documents created and must never be pulled back into an unrelated, still-incomplete
        // sibling's own grouping/display/submission - its EntryNumbersCsv, titles and DocumentsJson
        // belong to an already-submitted combination, not this one.
        var group = await _context.ManualValidationRequests
            .Include(r => r.OcrExtractionRecord)
            .Where(r => r.MigratedAt == null
                && r.Status != ManualValidationStatus.ReadyForMigration
                && r.RdCode == rdCode && r.EntryNumberRange == entryNumberRange)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        if (!group.Any(r => r.Id == primary.Id))
        {
            group.Insert(0, primary);
        }

        return group;
    }

    // GetRemarksHistoryAsync's own group lookup - mirrors GetEntryNumberGroupAsync's exact
    // grouping key and exclusions (RdCode + EntryNumberRange, excluding an already-migrated/
    // ReadyForMigration sibling - see that method's own comment), but reads only Id/RdCode/
    // EntryNumberRange with AsNoTracking: GetEntryNumberGroupAsync itself returns full TRACKED
    // entities deliberately, for SaveAsync/MarkReadyForMigrationAsync to mutate, which this
    // read-only history lookup must never attach to the context as a side effect.
    private async Task<List<int>> GetEntryNumberGroupRecordIdsAsync(int id, CancellationToken cancellationToken)
    {
        var primary = await _context.ManualValidationRequests.AsNoTracking()
            .Where(r => r.Id == id)
            .Select(r => new { r.RdCode, r.EntryNumberRange })
            .FirstOrDefaultAsync(cancellationToken);

        if (primary == null || string.IsNullOrWhiteSpace(primary.RdCode) || string.IsNullOrWhiteSpace(primary.EntryNumberRange))
        {
            return [id];
        }

        var ids = await _context.ManualValidationRequests.AsNoTracking()
            .Where(r => r.MigratedAt == null
                && r.Status != ManualValidationStatus.ReadyForMigration
                && r.RdCode == primary.RdCode && r.EntryNumberRange == primary.EntryNumberRange)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        if (!ids.Contains(id))
        {
            ids.Add(id);
        }

        return ids;
    }

    private void EnsureNotLockedByAnotherUser(ManualValidationRequest record)
    {
        var lockedByAnotherUser = record.LockedByUserId.HasValue
            && record.LockedByUserId != _currentUserService.UserId
            && record.LockedAt.HasValue
            && DateTime.UtcNow - record.LockedAt.Value < LockTimeout;

        if (lockedByAnotherUser)
        {
            throw new ForbiddenAppException("This record is currently being reviewed by another user.");
        }
    }

    // Plan/Block/Lot deliberately excluded (client requirement, 2026-11-30: these three are now
    // optional everywhere - never block Ready for Migration, never show the gold "missing" outline,
    // whether blank or filled). This is the single source of truth both the gold-outline styling
    // (MapToDetail/MapToListItem) and MarkReadyForMigrationAsync's mandatory-fields gate derive
    // from, so removing them here alone is sufficient - no other code path validates these fields.
    private static string[] ComputeMissingFields(ManualValidationRequest r)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(r.RdCode)) missing.Add("rdCode");
        if (string.IsNullOrWhiteSpace(r.RdName)) missing.Add("rdName");
        if (string.IsNullOrWhiteSpace(r.EntryNumberRange)) missing.Add("entry");
        if (string.IsNullOrWhiteSpace(r.Title)) missing.Add("title");
        if (r.TitleType is null) missing.Add("titleType");
        if (string.IsNullOrWhiteSpace(r.TitleSequence)) missing.Add("titleSequence");
        return missing.ToArray();
    }

    // Client requirement, 2026-12-05: a supporting document still classified "Others" must block
    // Ready for Migration - the user must select its real Document Type first. Checked against
    // DocumentId, the field that actually holds the literal "OTHERS" sentinel until corrected (see
    // DocumentJsonItem's own comment; DocumentName mirrors it, either would work). Excludes
    // Duplicate-flagged documents (IsDuplicate == 1) since those are never submitted to migration
    // at all - see MarkReadyForMigrationAsync's own identical `d.IsDuplicate != 1` filter below -
    // so an Others document the user has already marked Duplicate can't block the click.
    private static bool HasUnclassifiedDocument(ManualValidationRequest r) =>
        ParseDocumentItems(r.DocumentsJson)
            .Any(d => d.IsDuplicate != 1 && string.Equals(d.DocumentId, "OTHERS", StringComparison.OrdinalIgnoreCase));

    // LEVEL 2 - partitions a Level-1 Entry Number group (RdCode + EntryNumberRange) into individual
    // processing instances, each of which shares exactly one DocumentsJson (spec: "identical
    // DocumentsJson values are repeated across sibling records" within one instance). Keyed by BOTH
    // the original extraction instance identity (OcrExtractionRecordId) AND EntryNumbersCsv (client
    // bug report, 2026-12-07) - using EITHER one alone has its own failure mode:
    //   - OcrExtractionRecordId alone (the pre-2026-12-05 behavior) wrongly merged rows that share
    //     one OCR extraction but carry DIFFERENT EntryNumbersCsv splits (client bug report,
    //     2026-12-05: e.g. "2000" on two siblings and "2000,2001" on two others under one
    //     extraction - Supporting Documents only showed the first pair's 2 documents).
    //   - EntryNumbersCsv alone (the 2026-12-05 fix) wrongly merges the opposite case: two
    //     INDEPENDENT, separately active extraction instances (different folders, different
    //     OcrExtractionRecordId, genuinely different supporting documents) that coincidentally
    //     produced the identical EntryNumbersCsv text - that collision silently dropped one
    //     instance's entire document set.
    // Combining both keys fixes the second bug without reintroducing the first: two rows only ever
    // consolidate into one instance when they share BOTH the same extraction source AND the same
    // EntryNumbersCsv value. A row with no OcrExtractionRecordId, or a blank/whitespace
    // EntryNumbersCsv, falls back to a solo-by-Id instance - never assumed identical to another such
    // row just because both are unlinked/blank. Representative = lowest Id within each distinct
    // (OcrExtractionRecordId, EntryNumbersCsv) pair.
    private static List<List<ManualValidationRequest>> PartitionIntoProcessingInstances(List<ManualValidationRequest> group) =>
        group
            .GroupBy(r => r.OcrExtractionRecordId.HasValue && !string.IsNullOrWhiteSpace(r.EntryNumbersCsv)
                ? $"csv:{r.OcrExtractionRecordId.Value}:{r.EntryNumbersCsv.Trim()}"
                : $"solo:{r.Id}")
            .Select(g => g.OrderBy(r => r.Id).ToList())
            .ToList();

    // Builds the consolidated Supporting Documents list for an Entry Number group: one
    // representative DocumentsJson per distinct processing instance found in the group (see
    // PartitionIntoProcessingInstances - the lowest-Id sibling of each (OcrExtractionRecordId,
    // EntryNumbersCsv) pair; every other sibling in that same instance is guaranteed to carry an
    // identical copy, so only the representative's is ever parsed), UNIONED across every distinct
    // instance present - never just the single opened record's own value. Different instances'
    // document sets are combined, never overwritten or concatenated as raw JSON; identical documents
    // repeated across sibling rows within ONE instance are still only ever read once. Sorted
    // ascending by Document Type, then Image File Name, matching the single-instance ordering this
    // always used before consolidation existed. Each returned item carries which record actually
    // owns it (OwnerRecordId - always that instance's representative), so a correction later
    // resolves back to the correct instance without ever crossing into another instance's own,
    // distinct document set.
    private static List<(DocumentJsonItem Item, int OwnerRecordId)> BuildCombinedDocuments(List<ManualValidationRequest> group)
    {
        var combined = new List<(DocumentJsonItem Item, int OwnerRecordId)>();

        // Confirmed 2026-12-06 (client bug report): merging two records into one Entry Number via
        // Save's "Entry Number" field edit triggers RdFetchApiClient.MergeEntryAsync, which writes
        // an identical, already-combined DocumentsJson onto every row in the merge while leaving
        // each row's own EntryNumbersCsv value distinct/untouched - so two "distinct EntryNumbersCsv"
        // instances end up holding the same physical documents. A whole-DocumentsJson-string dedup
        // is too fragile for this: the instant any one item is edited on just one of the merged
        // rows' own copies (e.g. the Duplicate checkbox - SetDocumentDuplicateFlagAsync only writes
        // back to the single owning instance, by design, same as every other correction), that
        // row's DocumentsJson no longer matches the other's byte-for-byte and the double-count
        // returns. Deduping per DOCUMENT via DocumentIdentityKey instead (the document's own
        // physical ImagePath - see its own comment - which mutable fields like IsDuplicate never
        // touch) survives that: the same physical document staged under the same merged Entry
        // Number is recognized as one real document regardless of which row's copy of it is edited
        // later. Keeps the first instance encountered (lowest Id, same "representative" convention
        // used everywhere else here) for any identity key seen more than once, so every later
        // correction keeps consistently resolving against that same chosen copy.
        var seenDocumentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var instance in PartitionIntoProcessingInstances(group))
        {
            var representative = instance[0];
            foreach (var item in ParseDocumentItems(representative.DocumentsJson))
            {
                var key = DocumentIdentityKey(item);
                if (!string.IsNullOrWhiteSpace(key) && !seenDocumentKeys.Add(key))
                {
                    continue;
                }

                combined.Add((item, representative.Id));
            }
        }

        return combined
            .OrderBy(x => x.Item.DocumentName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Item.RenamedFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static ManualValidationDetailDto MapToDetail(ManualValidationRequest primary, List<ManualValidationRequest> group)
    {
        return new ManualValidationDetailDto
        {
            Id = primary.Id,
            RequestNumber = primary.RequestNumber,
            RdCode = primary.RdCode,
            RdName = primary.RdName,
            // Details page's editable "Entry Number" field reads/writes EntryNumberRange now
            // (2026-11-03, per client request) - see the Save-side comment in SaveAsync. The DTO
            // property keeps its existing name (EntryNumbersCsv) to avoid an unrelated rename
            // across Details.cshtml/manual-validation-details.js.
            EntryNumbersCsv = primary.EntryNumberRange,
            Title = primary.Title,
            TitleType = primary.TitleType?.ToString(),
            Plan = primary.Plan,
            Block = primary.Block,
            Lot = primary.Lot,
            TitleSequence = primary.TitleSequence,
            Status = primary.Status.ToString(),
            // Computed live from the record's actual field values (same rule the Save path already
            // uses) rather than trusting the stored MissingFieldsCsv - that column is populated by
            // the external OCR pipeline at record-creation time and doesn't reliably reflect which
            // Title Record fields are actually blank (e.g. leaves plan/block unflagged even when
            // empty, and carries unrelated keys like "documentClassification").
            MissingFields = ComputeMissingFields(primary),
            TitleRecords = group.Select(r => new ManualValidationTitleRecordDto
            {
                RecordId = r.Id,
                Title = r.Title,
                TitleType = r.TitleType?.ToString(),
                Plan = r.Plan,
                Block = r.Block,
                Lot = r.Lot,
                TitleSequence = r.TitleSequence,
                MissingFields = ComputeMissingFields(r)
                    .Where(f => f is "title" or "titleType" or "plan" or "block" or "lot" or "titleSequence")
                    .ToArray(),
            }).ToArray(),
            Documents = MapDocuments(group),
        };
    }

    // Supporting Documents are consolidated across every processing instance in the Level-1 Entry
    // Number group (2026-11-16) - see BuildCombinedDocuments. Extracted out of MapToDetail
    // (2026-11-30) so SetDocumentDuplicateFlagAsync can return the same freshly-recomputed shape
    // after its auto-save, without duplicating this projection.
    private static ManualValidationDocumentDto[] MapDocuments(List<ManualValidationRequest> group) =>
        BuildCombinedDocuments(group).Select((x, index) => new ManualValidationDocumentDto
        {
            Id = index + 1,
            DocumentId = x.Item.DocumentId,
            DocumentName = x.Item.DocumentName,
            RenamedFileName = x.Item.RenamedFileName,
            CanChangeDocumentType = IsOthersEligible(x.Item),
            IsDuplicate = x.Item.IsDuplicate == 1,
        }).ToArray();

    // Raw parse of one row's own DocumentsJson - {documentId, documentTypeCode, documentName,
    // originalFileName, renamedFileName, imagePath} per item - in storage order, unsorted.
    private static List<DocumentJsonItem> ParseDocumentItems(string? documentsJson)
    {
        if (string.IsNullOrWhiteSpace(documentsJson))
        {
            return [];
        }

        var items = JsonSerializer.Deserialize<List<DocumentJsonItem>>(documentsJson, JsonOptions) ?? [];

        // Recovers a record still carrying the OLD "duplicate" key (every row this app itself wrote
        // between 2026-11-30 and the 2026-12-05 IsDuplicate rename, plus any external producer still
        // using that name) - IsDuplicate itself binds only to "isDuplicate" now, so a record with
        // nothing under that name but something under the old "duplicate" name would otherwise
        // silently look un-flagged. Consumed (and removed from ExtensionData, so it doesn't linger
        // as dead weight once this item is next re-serialized under the current IsDuplicate shape)
        // only when IsDuplicate itself came back null - a genuinely present IsDuplicate value is
        // always authoritative and is never second-guessed by a leftover legacy key.
        foreach (var item in items)
        {
            if (item.IsDuplicate is not null || item.ExtensionData is null)
            {
                continue;
            }

            if (item.ExtensionData.Remove("duplicate", out var legacyValue))
            {
                item.IsDuplicate = ParseLegacyDuplicateFlag(legacyValue);
            }
        }

        return items;
    }

    // Mirrors FlexibleDuplicateFlagConverter.Read's own tolerance (current int, legacy yes/no
    // string, or a bare bool) against an already-parsed JsonElement instead of a raw
    // Utf8JsonReader - used solely by ParseDocumentItems' legacy "duplicate" key recovery above.
    private static int? ParseLegacyDuplicateFlag(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt32(out var number) ? number : null;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            case JsonValueKind.String:
                var text = element.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    return null;
                }

                if (int.TryParse(text, out var parsed))
                {
                    return parsed;
                }

                return text.Trim().ToLowerInvariant() switch
                {
                    "yes" or "y" or "true" => 1,
                    "no" or "n" or "false" => 0,
                    _ => null,
                };
            default:
                return null;
        }
    }

    // The last 4 path segments of ImagePath (RD Code / Entry Folder / Document Type Folder /
    // File Name) - stable across a re-fetch into a new Root Source Path folder, unlike the full
    // absolute path. Falls back to the full ImagePath, then RenamedFileName, when there aren't at
    // least 4 segments to work with (kept safe rather than throwing on an unexpected shape).
    //
    // Used solely to find every OTHER Title Record's own copy of the document a Document Type
    // change targets, WITHIN that document's own processing instance (see
    // ApplyDocumentTypeChanges's `allMatching`), so the same correction can be synchronized into
    // all of them on Save - never across a different processing instance, and never for display
    // (Supporting Documents display consolidates one representative per instance across the whole
    // Entry Number group; see BuildCombinedDocuments/MapToDetail).
    private static string DocumentIdentityKey(DocumentJsonItem item)
    {
        if (string.IsNullOrWhiteSpace(item.ImagePath))
        {
            return item.RenamedFileName ?? string.Empty;
        }

        // Explicit char[] (not a [...] collection expression) - some .NET 8 SDK patch versions
        // have a known overload-resolution ambiguity between Split(char[]?, StringSplitOptions)
        // and Split(string?, StringSplitOptions) when a collection expression is used here
        // instead, causing CS0121 on those SDKs even though it compiles fine on newer patches.
        var segments = item.ImagePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 4 ? string.Join('/', segments[^4..]) : item.ImagePath.Trim();
    }

    public async Task<string?> GetDocumentImagePathAsync(int id, int documentId, CancellationToken cancellationToken = default)
    {
        var record = await _context.ManualValidationRequests.AsNoTracking()
            .Where(r => r.Id == id && r.MigratedAt == null)
            .FirstOrDefaultAsync(cancellationToken);

        if (record is null)
        {
            return null;
        }

        // Same source and same build as MapToDetail's displayDocuments (the whole Entry Number
        // group's consolidated document list, not just this one record's own instance - 2026-11-16),
        // so a given documentId always resolves to the exact document shown at that position on
        // screen. Must match MapToDetail's BuildCombinedDocuments ordering EXACTLY - a mismatch
        // here would stream back a different document's image than the one actually clicked.
        var group = await GetEntryNumberGroupAsync(record, cancellationToken);
        var combined = BuildCombinedDocuments(group);

        var index = documentId - 1;
        return index >= 0 && index < combined.Count ? combined[index].Item.ImagePath : null;
    }

    private class DocumentJsonItem
    {
        public string? DocumentId { get; set; }
        public string? DocumentTypeCode { get; set; }
        public string DocumentName { get; set; } = string.Empty;
        public string? OriginalFileName { get; set; }
        public string RenamedFileName { get; set; } = string.Empty;
        public string? ImagePath { get; set; }

        // 1 = marked duplicate, 0/null = not (client requirement, 2026-11-30 - re-introduced after
        // an earlier "yes"/"no" version of this same idea, added 2026-10-08, was lost as a side
        // effect of the unrelated processing-instance-consolidation refactor on 2026-11-20; this is
        // a fresh int-typed implementation against the current architecture, not a revert). Set via
        // the Supporting Documents table's Duplicate checkbox (SetDocumentDuplicateFlagAsync) and
        // consumed by MarkReadyForMigrationAsync to exclude flagged documents from every migration
        // combination's MigrationDocuments, while leaving them in this JSON and in
        // MigrationRecord.DocumentJson's own verbatim copy untouched.
        //
        // Renamed Duplicate -> IsDuplicate (2026-12-05, client request) - JSON key changes from
        // "duplicate" to "isDuplicate" accordingly. This happens to collide with the name of the
        // OLDEST legacy shape (the 2026-10-08..2026-11-20 "isDuplicate" yes/no string - see
        // ExtensionData's own comment below) - a record still carrying that oldest shape now binds
        // straight to this property instead of falling into ExtensionData unread, which is a
        // harmless improvement (it was never read as authoritative before, now it correctly is).
        // The real risk is the OTHER direction: any record already written under the OLD "duplicate"
        // key (either by this app itself between 2026-11-30 and 2026-12-05, or by the external
        // producer using that same key) would silently stop binding and appear un-flagged - see
        // ParseDocumentItems' own fallback immediately after deserializing, which recovers a
        // leftover "duplicate" key from ExtensionData when IsDuplicate itself came back null.
        //
        // [JsonConverter] (2026-12-04): confirmed in real production data (ManualValidationRequests
        // .Id 13) that a record whose DocumentsJson predates the 2026-11-30 int-typed version can
        // still carry the OLD "yes"/"no" string here - this app never writes DocumentsJson itself
        // (every ManualValidationRequest row is created by an external process), so there is no
        // guarantee every record was ever normalized to the current int shape. A plain int? crashed
        // ParseDocumentItems (and therefore the whole Details page) the instant it hit one of these
        // - FlexibleDuplicateFlagConverter accepts the legacy string (or a bare bool, just in case)
        // alongside the current int, instead of throwing.
        [JsonConverter(typeof(FlexibleDuplicateFlagConverter))]
        public int? IsDuplicate { get; set; }

        // Every DocumentsJson property not modeled above (e.g. titleNumber, plan, block, lot) -
        // captured here purely so re-serializing this item (ApplyDocumentTypeChanges,
        // SetDocumentDuplicateFlagAsync, ApplyDocumentRenames) round-trips them unchanged instead
        // of silently dropping them. One exception: a leftover "duplicate" key (the property's OWN
        // name before the 2026-12-05 IsDuplicate rename) lands here too - see ParseDocumentItems'
        // own fallback immediately below, which is the one place this service does read out of this
        // bag directly, specifically to recover that one legacy key.
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    }

    // Reads Duplicate as whatever shape the external producer actually sent (current int 0/1,
    // legacy "yes"/"no" string, or a bare JSON bool) instead of crashing on anything but a clean
    // int - see DocumentJsonItem.IsDuplicate's own comment for the real-world example that forced
    // this. Always WRITES back as a plain int, so re-serializing a corrected item (Save,
    // SetDocumentDuplicateFlagAsync, etc.) normalizes a legacy string to the current shape going
    // forward instead of preserving it.
    private sealed class FlexibleDuplicateFlagConverter : JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null:
                    return null;
                case JsonTokenType.Number:
                    return reader.TryGetInt32(out var number) ? number : null;
                case JsonTokenType.True:
                    return 1;
                case JsonTokenType.False:
                    return 0;
                case JsonTokenType.String:
                    var text = reader.GetString();
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return null;
                    }

                    if (int.TryParse(text, out var parsed))
                    {
                        return parsed;
                    }

                    return text.Trim().ToLowerInvariant() switch
                    {
                        "yes" or "y" or "true" => 1,
                        "no" or "n" or "false" => 0,
                        _ => null,
                    };
                default:
                    return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
            {
                writer.WriteNumberValue(value.Value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }
}
