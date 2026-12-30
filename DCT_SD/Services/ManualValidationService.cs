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
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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

    // STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) - reuses
    // ASP.NET Core's own Data Protection infrastructure (already configured in Program.cs, keys
    // persisted to disk - the same mechanism antiforgery tokens use) instead of inventing new
    // signing/storage infrastructure, per the explicit instruction to investigate reusing existing
    // mechanisms first. See ProtectRetrievalContext/UnprotectRetrievalContext below.
    private readonly ITimeLimitedDataProtector _titleSequenceRetrievalProtector;

    // STEP 11B (2026-12-22, Server-Protected Whole-Group Editing Snapshot) - its own, separate
    // Data Protection purpose from _titleSequenceRetrievalProtector above, so the two kinds of
    // token can never be cross-accepted by each other's validation (see
    // ValidateWholeGroupEditingSnapshotAsync's own comment and this step's S11B-19).
    private readonly ITimeLimitedDataProtector _editingSnapshotProtector;

    public ManualValidationService(ApplicationDbContext context, ICurrentUserService currentUserService, IRdFetchApiClient rdFetchApiClient, ISdAutoConversionClient sdAutoConversionClient, IMigrationService migrationService, ILogger<ManualValidationService> logger, IDataProtectionProvider dataProtectionProvider)
    {
        _context = context;
        _currentUserService = currentUserService;
        _rdFetchApiClient = rdFetchApiClient;
        _sdAutoConversionClient = sdAutoConversionClient;
        _migrationService = migrationService;
        _logger = logger;
        _titleSequenceRetrievalProtector = dataProtectionProvider
            .CreateProtector("DCT_SD.ManualValidation.LogicalTitleRecordTitleSequenceRetrieval.v1")
            .ToTimeLimitedDataProtector();
        _editingSnapshotProtector = dataProtectionProvider
            .CreateProtector("DCT_SD.ManualValidation.WholeGroupEditingSnapshot.v1")
            .ToTimeLimitedDataProtector();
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
        // RetrieveTitleSequenceForLogicalTitleRecordAsync).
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
        var detail = MapToDetail(record, group);

        // STEP 11D (2026-12-23) - the consolidated logical view and the protected editing snapshot
        // are both built from this SAME already-materialized `group`/`record` MapToDetail itself
        // just used, not a separate later query - guarantees TitleRecords, LogicalTitleRecords,
        // Documents and the snapshot's own protected membership all describe the exact same group
        // state (Section 3's "must originate from the same consistent group state" requirement).
        detail.LogicalTitleRecords = BuildLogicalTitleRecords(group);
        var snapshot = MintEditingSnapshot(record, group);
        detail.EditingSnapshotToken = snapshot.Token;
        detail.EditingSnapshotExpiresAtUtc = snapshot.ExpiresAtUtc;

        return detail;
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
    // STEP 11F (2026-12-23, Ready for Migration Integration and Confirmed Group Protection) -
    // `editingSnapshotToken` is the protected whole-group editing snapshot the caller received back
    // from its own most recent successful SaveManualValidationUnifiedAsync call (never a stale,
    // pre-Save one - the JS only ever sends the freshly-refreshed token doSave() just stored). This
    // is the "server-issued migration confirmation context" Section 3 requires: it independently
    // re-proves authenticated user, anchor record, RD Code, EntryNumberRange, complete eligible
    // physical membership, and supporting-document identity/state - a fresh DB group query alone
    // (what this method used to rely on exclusively) cannot prove "this is the exact group the user
    // reviewed and just saved," only "this is whatever group currently matches this RdCode/
    // EntryNumberRange." A new AI submission landing after the Save but before this call changes
    // live membership, so ValidateWholeGroupEditingSnapshotAsync's GroupMembershipChanged check
    // rejects it below - the batch is never silently built around an unreviewed record.
    public async Task<ReadyForMigrationBatch?> MarkReadyForMigrationAsync(int id, string editingSnapshotToken, CancellationToken cancellationToken = default)
    {
        var anchor = await GetActiveRecordAsync(id, cancellationToken);
        EnsureNotLockedByAnotherUser(anchor);

        var snapshot = await ValidateWholeGroupEditingSnapshotAsync(id, editingSnapshotToken, cancellationToken);
        EnsureEditingSnapshotValid(snapshot);

        // Section 4 - reuses the exact SQL Server group-protection strategy Step 11C.1 introduced
        // for SaveManualValidationUnifiedAsync: a full-predicate COUNT_BIG(*) WITH (UPDLOCK,
        // HOLDLOCK) lock scoped to the snapshot's OWN protected (RdCode, EntryNumberRange) identity
        // (or the anchor's own Id for a still-blank-identity group), ChangeTracker.Clear() to force a
        // genuinely fresh post-lock read, then a SECOND snapshot re-validation to close the window
        // between this method's first validation above and the lock actually being held. The
        // transaction is committed (or rolled back) before this method returns - never held open
        // across the external Title Sequence/migration API calls or background processing that
        // ProcessReadyForMigrationBatchAsync performs afterward, per Section 4's explicit
        // instruction. No SQL Server instance was available in this environment to verify the real
        // lock-contention behaviour end-to-end; under EF Core InMemory/SQLite this whole block is a
        // no-op by design, same caveat as SaveManualValidationUnifiedAsync's own locking.
        IDbContextTransaction? transaction = null;
        var committed = false;
        ReadyForMigrationBatch? resultBatch;

        try
        {
            if (_context.Database.IsSqlServer())
            {
                transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                var readyForMigrationDisplay = StatusDisplay.ManualValidationStatusToDisplay(ManualValidationStatus.ReadyForMigration.ToString());
                var rdCode = snapshot.RdCode ?? string.Empty;
                var entryNumberRange = snapshot.EntryNumberRange ?? string.Empty;

                if (string.IsNullOrWhiteSpace(rdCode) || string.IsNullOrWhiteSpace(entryNumberRange))
                {
                    await _context.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT COUNT_BIG(*) FROM ManualValidationRequests WITH (UPDLOCK, HOLDLOCK) WHERE Id = {id}",
                        cancellationToken);
                }
                else
                {
                    await _context.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT COUNT_BIG(*) FROM ManualValidationRequests WITH (UPDLOCK, HOLDLOCK) WHERE MigratedAt IS NULL AND Status <> {readyForMigrationDisplay} AND RdCode = {rdCode} AND EntryNumberRange = {entryNumberRange}",
                        cancellationToken);
                }

                _context.ChangeTracker.Clear();
                anchor = await GetActiveRecordAsync(id, cancellationToken);
                EnsureNotLockedByAnotherUser(anchor);

                snapshot = await ValidateWholeGroupEditingSnapshotAsync(id, editingSnapshotToken, cancellationToken);
                EnsureEditingSnapshotValid(snapshot);
            }

            var group = await GetEntryNumberGroupAsync(anchor, cancellationToken);

            // Section 3 - "relevant saved Title identities and Title Sequences" / "relevant General
            // Information and supporting document state": ValidateWholeGroupEditingSnapshotAsync
            // above already re-proves membership and the document set/state match the snapshot
            // baseline; this is the one check it deliberately leaves to its callers (see its own
            // comment) - per-member Title/TitleType/Plan/Block/Lot/TitleSequence scalar drift since
            // the snapshot was minted. Since the snapshot is always the FRESHLY-refreshed one
            // SaveManualValidationUnifiedAsync just returned, its baseline already equals exactly
            // what was committed - a mismatch here means some OTHER change landed in the gap between
            // that Save and this click (S11F-19), which must also be rejected and refreshed, not
            // silently migrated.
            foreach (var member in group)
            {
                if (!snapshot.OriginalMemberValuesByRecordId.TryGetValue(member.Id, out var baseline)
                    || !string.Equals(baseline.Title ?? string.Empty, member.Title ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(baseline.TitleType ?? string.Empty, member.TitleType?.ToString() ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(baseline.Plan ?? string.Empty, member.Plan ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(baseline.Block ?? string.Empty, member.Block ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(baseline.Lot ?? string.Empty, member.Lot ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(baseline.TitleSequence ?? string.Empty, member.TitleSequence ?? string.Empty, StringComparison.Ordinal))
                {
                    throw new ConflictException("The Title information for this Entry Number group has changed since you saved. Please refresh and try again.");
                }
            }

            // Section 6 - precise, per-logical-Title-Record missing-field gate (reuses the Step 6
            // helper verbatim - see BuildLogicalMissingFieldsResults's own comment), replacing the
            // old group-wide, no-detail message this gate used to raise. Still fails the whole click
            // before changing anything, exactly as before - a half-migrated group would be worse
            // than rejecting the click.
            var currentLogicalRecords = BuildLogicalTitleRecords(group);
            var missingResults = BuildLogicalMissingFieldsResults(group, currentLogicalRecords);
            if (missingResults.Count > 0)
            {
                throw new BusinessValidationException(missingResults[0].Message);
            }

            // Client requirement, 2026-12-05: block the whole click if any sibling still has a
            // supporting document classified "Others" - same "fail before changing anything" gate
            // as the mandatory-fields check above. Unchanged by Step 11F.
            foreach (var sibling in group)
            {
                if (HasUnclassifiedDocument(sibling))
                {
                    throw new BusinessValidationException("Please select a valid document type for all supporting documents classified as \"Others\" before proceeding.");
                }
            }

            resultBatch = await BuildReadyForMigrationBatchAsync(group, cancellationToken);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            committed = true;
        }
        catch
        {
            _context.ChangeTracker.Clear();

            if (transaction != null && !committed)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            throw;
        }
        finally
        {
            if (transaction != null)
            {
                await transaction.DisposeAsync();
            }
        }

        return resultBatch;
    }

    // STEP 11F (2026-12-23) - the original body of MarkReadyForMigrationAsync from this point on,
    // extracted unchanged so the method above can commit its protection transaction around exactly
    // this logic without an early `return null`/`return batch` escaping before that commit. No
    // business behavior changed: same per-combination existing-check, same byRangeValue grouping,
    // same in-place "nothing missing, just flip Status" safety net.
    private async Task<ReadyForMigrationBatch?> BuildReadyForMigrationBatchAsync(List<ManualValidationRequest> group, CancellationToken cancellationToken)
    {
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

        // STEP 11G.1 (2026-12-23) - moved here from ProcessReadyForMigrationBatchAsync, now that
        // persistence itself happens in this method instead of in the background.
        var documentTypeLookup = await _context.CodeLookups.AsNoTracking()
            .Where(c => c.LookupType == CodeLookupTypes.DocumentType)
            .ToDictionaryAsync(c => c.Code, c => c.Id, cancellationToken);

        // Grouped by rangeValue up front (redesigned 2026-12-06, finalized requirements:
        // "Independent and Sequential Processing") - still a pure in-memory snapshot of what's
        // still missing at this point; persisted immediately below, synchronously, before this
        // method (and MarkReadyForMigrationAsync's own lock) returns - see that method's own STEP
        // 11G.1 comment.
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

        // STEP 11G.1 (2026-12-23, Durable Ready for Migration claim) - persist every still-missing
        // combination's MigrationRecord/Titles/Documents graph NOW, synchronously, inside
        // MarkReadyForMigrationAsync's own SQL Server lock (and its ambient transaction) - this IS
        // the durable claim Step 11G Section 3 found missing: the existing UK_MigrationRecordTitles_01
        // unique index makes a second concurrent attempt for the same combination fail HERE, not
        // later in a background work item that might never even run, and the row is immediately
        // visible on Migration Monitoring the instant this transaction commits - even if the
        // background staging/submission phase below is lost entirely (process crash/restart before
        // it runs). See MigrationService.MapToListItem's widened CanReprocess for how that specific
        // "lost background task" case recovers: a durably-persisted, never-attempted record is now
        // reprocessable from Migration Monitoring, the same as one that's already failed once -
        // otherwise it would sit permanently stuck with no actionable button, worse than today's
        // behavior (nothing persisted yet, so a later click just retries from scratch). Only the
        // actual staging/external-API call (MigrationService.InitiateMigrationAsync, via
        // ProcessEntryNumbersSequentiallyAsync below) stays deferred to the background - per Step
        // 11F Section 4's explicit "do not hold transactions open across external API calls."
        //
        // A persist failure here is the SAME "retain the originating Manual Validation request"
        // case PrepareAndSubmitSplitValueAsync's own leading comment already documents (a genuine
        // concurrent-submission conflict or transient DB error) - captured as the same
        // "Migration Preparation Failed" RecordHistory entry this used to log from the background
        // phase, now logged here instead, and processing continues with the next range value
        // exactly as before (never rolling back a sibling value over another's failure).
        var persistedMigrationRecordIds = new List<int>();
        foreach (var kv in byRangeValue)
        {
            var builtRecord = BuildMigrationRecordForRangeValue(
                kv.Key,
                kv.Value,
                migrationBatchId,
                Models.Enums.MigrationType.ManualValidation,
                _currentUserService.UserId,
                displayName,
                documentTypeLookup,
                excludeOthersFromSubmission: false);

            var persistResult = await _migrationService.PersistSplitValueRecordAsync(builtRecord, cancellationToken);
            if (!persistResult.Success)
            {
                var affectedRequestNumbers = kv.Value.Select(t => t.RequestNumber).Distinct().ToList();
                _logger.LogWarning(
                    "BuildReadyForMigrationBatchAsync: preparation failed for Entry Number '{RangeValue}' (RequestNumbers {RequestNumbers}): {Reason}",
                    kv.Key, string.Join(',', affectedRequestNumbers), persistResult.FailureReason);

                var affectedSiblings = group.Where(g => affectedRequestNumbers.Contains(g.RequestNumber)).ToList();
                foreach (var affectedSibling in affectedSiblings)
                {
                    _context.RecordHistory.Add(new RecordHistory
                    {
                        TableName = RecordHistoryTables.ManualValidationRequests,
                        RecordId = affectedSibling.Id,
                        RefNo = affectedSibling.RequestNumber,
                        Action = "Migration Preparation Failed",
                        Remarks = $"Entry Number '{kv.Key}': {persistResult.FailureReason}",
                        ByUserId = _currentUserService.UserId,
                        ByUsername = displayName ?? "system",
                        CreatedAt = DateTime.UtcNow,
                    });
                }

                await _context.SaveChangesAsync(cancellationToken);
                continue;
            }

            persistedMigrationRecordIds.Add(persistResult.MigrationRecordId!.Value);
        }

        if (persistedMigrationRecordIds.Count == 0)
        {
            // Every missing combination failed to persist (and whatever had nothing missing was
            // already flipped, synchronously, above) - nothing left for the background phase to do.
            return null;
        }

        var siblingIds = group.Select(g => g.Id).ToList();

        return new ReadyForMigrationBatch(migrationBatchId, _currentUserService.UserId, displayName, persistedMigrationRecordIds, siblingIds);
    }

    public async Task ProcessReadyForMigrationBatchAsync(ReadyForMigrationBatch batch, CancellationToken cancellationToken = default)
    {
        // STEP 11G.1 (2026-12-23) - persistence already happened synchronously inside
        // MarkReadyForMigrationAsync/BuildReadyForMigrationBatchAsync; every id here already
        // durably exists as a MigrationRecord (visible on Migration Monitoring) before this
        // background phase ever starts. This now only drives the remaining staging/external-API
        // phase, reusing MigrationService's own existing sequential driver - the same one Auto
        // Migration's recovery path and Migration Monitoring's "re-trigger Ready for Migration"
        // action already use, rather than a second hand-rolled rebuild-and-persist loop. A
        // staging/API failure is recorded directly on its own MigrationRecord
        // (RetryPending/Failed + LastFailureReason) by InitiateMigrationAsync/
        // ProcessMigrationGroupAsync exactly as for any other migration, recoverable via Migration
        // Monitoring's Reprocess - never rolling back a sibling value over another's failure.
        await _migrationService.ProcessEntryNumbersSequentiallyAsync(batch.PersistedMigrationRecordIds, cancellationToken);

        // Only once every id has been attempted: re-check each sibling's own remaining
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

    // STEP 1 (2026-12-22, Repeated Title Record Consolidation and Comma-Separated Display) - a
    // read-only preview of the proposed consolidated Title Record display model, built and
    // verified in isolation per the client's own staged rollout instruction. Deliberately NOT
    // called from OpenForEditAsync/MapToDetail (the live Details page) and NOT consumed by
    // SaveAsync/Title Sequence retrieval/Action History/Ready for Migration - none of those are
    // touched in this step. Reuses GetEntryNumberGroupAsync's existing eligibility (RdCode +
    // EntryNumberRange match, excludes MigratedAt/ReadyForMigration) unchanged - no separate
    // eligibility logic is introduced here, and FolderPath never participates (same as every
    // other grouping/partitioning method in this file).
    public async Task<IReadOnlyList<ManualValidationLogicalTitleRecordDto>> GetLogicalTitleRecordsAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        var group = await GetEntryNumberGroupAsync(record, cancellationToken);
        return BuildLogicalTitleRecords(group);
    }

    // STEP 6 (2026-12-22, Migration Table Compatibility and Ready for Migration Validation) -
    // a logical-Title-Record-aware Ready for Migration missing-field gate. As of STEP 11F
    // (2026-12-23), this IS wired into the live MarkReadyForMigrationAsync below (via the shared
    // BuildLogicalMissingFieldsResults helper just under this method) - it is no longer an isolated
    // preview.
    //
    // Reuses ComputeMissingFields VERBATIM, per physical member, exactly as MarkReadyForMigrationAsync
    // already does - this never weakens, bypasses, or duplicates that validation's own rules; it
    // only re-surfaces the SAME per-member result at the LOGICAL Title Record granularity the
    // consolidated display now uses, so the Details page can tell the user WHICH logical Title
    // Record (and which of its underlying physical Request Numbers) is still incomplete, instead of
    // the old group-wide, no-detail message MarkReadyForMigrationAsync used to raise.
    //
    // Motivating scenario (Step 6 Section 4): a logical Title Record's own Title Sequence display
    // can be fully populated (aggregated from just ONE member - see BuildLogicalTitleRecords' own
    // "0/1 distinct populated value" merge rule) while another member's OWN physical TitleSequence
    // column is still blank, because propagating it there requires an explicit Retrieve/Save (Step
    // 3A Section 4) that simply has not happened yet. ComputeMissingFields correctly still flags
    // that member as incomplete - this helper's only job is to say WHICH logical Title Record (and
    // which physical Request Number) that incompleteness belongs to. A fully-complete logical
    // Title Record never appears in the result at all.
    public async Task<IReadOnlyList<LogicalTitleRecordMissingFieldsResult>> ValidateLogicalTitleRecordsForReadyForMigrationPreviewAsync(int id, CancellationToken cancellationToken = default)
    {
        var record = await GetActiveRecordAsync(id, cancellationToken);
        var group = await GetEntryNumberGroupAsync(record, cancellationToken);
        var currentLogicalRecords = BuildLogicalTitleRecords(group);
        return BuildLogicalMissingFieldsResults(group, currentLogicalRecords);
    }

    // STEP 11F (2026-12-23, Ready for Migration Integration and Confirmed Group Protection) -
    // extracted out of ValidateLogicalTitleRecordsForReadyForMigrationPreviewAsync (whose own
    // behavior is unchanged - it just calls this with its own freshly-queried group) so
    // MarkReadyForMigrationAsync below can reuse the EXACT SAME per-logical-Title-Record missing-
    // field gate (Section 6: "integrate the existing verified logical missing-field helper where
    // appropriate") instead of the old group-wide, no-detail message it used to raise. Pure/
    // synchronous - no I/O, never mutates anything.
    private static List<LogicalTitleRecordMissingFieldsResult> BuildLogicalMissingFieldsResults(
        List<ManualValidationRequest> group,
        IReadOnlyList<ManualValidationLogicalTitleRecordDto> currentLogicalRecords)
    {
        var results = new List<LogicalTitleRecordMissingFieldsResult>();
        for (var i = 0; i < currentLogicalRecords.Count; i++)
        {
            var cluster = currentLogicalRecords[i];
            var label = $"Title Record {i + 1}";
            var memberIdSet = new HashSet<int>(cluster.MemberRecordIds);
            var members = group.Where(r => memberIdSet.Contains(r.Id)).ToList();

            var incompleteMembers = members
                .Select(m => (Member: m, Missing: ComputeMissingFields(m)))
                .Where(x => x.Missing.Length > 0)
                .ToList();

            if (incompleteMembers.Count == 0)
            {
                continue;
            }

            var missingFieldCodes = incompleteMembers.SelectMany(x => x.Missing).Distinct().ToArray();
            var missingFieldNames = missingFieldCodes.Select(c => MissingFieldDisplayNames.TryGetValue(c, out var name) ? name : c).ToArray();
            var affectedRequestNumbers = incompleteMembers.Select(x => x.Member.RequestNumber).ToArray();

            // The spec's own proposed wording is used verbatim for the common case this feature
            // exists for (every incomplete member is missing ONLY Title Sequence confirmation); any
            // other combination of missing mandatory fields falls back to a generic, still
            // per-logical-Title-Record message naming exactly which fields are missing.
            var message = missingFieldCodes.Length == 1 && missingFieldCodes[0] == "titleSequence"
                ? $"{label}: Title Sequence confirmation is pending for one or more underlying records. Please retrieve the Title Sequence and save before proceeding with migration."
                : $"{label}: Please complete all mandatory fields ({string.Join(", ", missingFieldNames)}) for the underlying record(s) before proceeding with migration.";

            results.Add(new LogicalTitleRecordMissingFieldsResult(
                label,
                cluster.MemberRecordIds,
                affectedRequestNumbers,
                missingFieldNames,
                message));
        }

        return results;
    }

    private static readonly Dictionary<string, string> MissingFieldDisplayNames = new()
    {
        ["rdCode"] = "RD Code",
        ["rdName"] = "RD Name",
        ["entry"] = "Entry Number",
        ["title"] = "Title Number",
        ["titleType"] = "Title Type",
        ["titleSequence"] = "Title Sequence",
    };

    // Clusters `group` (already ordered ascending by Id - GetEntryNumberGroupAsync) into logical
    // Title Records in three nested levels - Title Number, then Title Type, then Title Sequence.
    // STEP 3 (2026-12-22, Logical Title Record Identity and Title Sequence Retrieval) replaced
    // Step 1's original "one cluster per Title Number, with an in-cluster HasTitleTypeConflict/
    // HasTitleSequenceConflict flag" model with this one, per explicit client direction: "Do not
    // assume that identical Title Numbers always represent the same actual title" - two members
    // sharing a Title Number but a genuinely different, POPULATED Title Type or Title Sequence are
    // not the same title at all (Title Sequence specifically exists to disambiguate otherwise-
    // identical titles - see RetrieveTitleSequenceForLogicalTitleRecordAsync's own "Repeating
    // Title Number" comment),
    // so they must now become SEPARATE logical Title Records instead of one conflict-flagged one.
    //
    // Level 1 (Title Number) is unchanged from Step 1: a blank/whitespace Title Number never
    // clusters with another blank one - each forms its own singleton, keyed by its own RecordId -
    // mirroring GetEntryNumberGroupAsync's own rule that a blank RdCode/EntryNumberRange never
    // groups either.
    //
    // Levels 2 and 3 (Title Type, then Title Sequence) both apply the exact same rule, via
    // SplitByIdentityField: 0 or 1 DISTINCT POPULATED value among the members being considered
    // means there is no genuine disagreement yet (most records have no Title Sequence at all, and
    // many have no ambiguity in Title Type either) - they all stay together, matching today's
    // default/common case (S3-01). Only once 2+ DISTINCT POPULATED values exist does a real
    // identity question arise, and splitting (not flagging) is the answer: one bucket per distinct
    // populated value, PLUS a separate bucket for any member whose own value is still blank - a
    // blank value is NEVER arbitrarily folded into one specific populated bucket over another
    // (S3-11 - "a third record with a blank sequence must not be arbitrarily assigned to either
    // group"). Because splitting is exhaustive down to at most one distinct populated value per
    // final bucket, HasTitleTypeConflict/HasTitleSequenceConflict on the DTOs this method produces
    // will not actually be true in practice any more (ResolveSingleValueOrConflict only reports a
    // conflict when 2+ distinct values remain, which can no longer happen after splitting) - the
    // fields themselves are kept on the DTO for shape stability and because SaveLogicalTitleRecord-
    // PreviewAsync still defensively checks them.
    private static List<ManualValidationLogicalTitleRecordDto> BuildLogicalTitleRecords(List<ManualValidationRequest> group)
    {
        var byTitleNumber = PartitionByBlankAwareKey(group, r => r.Title);

        var result = new List<ManualValidationLogicalTitleRecordDto>();
        foreach (var titleNumberBucket in byTitleNumber)
        {
            foreach (var titleTypeBucket in SplitByIdentityField(titleNumberBucket, r => r.TitleType?.ToString()))
            {
                foreach (var finalBucket in SplitByIdentityField(titleTypeBucket, r => r.TitleSequence))
                {
                    result.Add(BuildOneLogicalTitleRecord(finalBucket));
                }
            }
        }

        return result;
    }

    // Level 1 grouping key, factored out unchanged from Step 1's own inline logic: trimmed,
    // ordinal case-insensitive value, except a blank/whitespace value always forms its own
    // singleton (keyed by RecordId so two blanks never collide), never merged with another blank.
    private static List<List<ManualValidationRequest>> PartitionByBlankAwareKey(List<ManualValidationRequest> members, Func<ManualValidationRequest, string?> selector)
    {
        var bucketsByKey = new Dictionary<string, List<ManualValidationRequest>>(StringComparer.OrdinalIgnoreCase);
        var keyOrder = new List<string>();

        foreach (var r in members)
        {
            var raw = selector(r);
            var key = string.IsNullOrWhiteSpace(raw) ? $"__blank:{r.Id}" : raw.Trim();
            if (!bucketsByKey.TryGetValue(key, out var bucket))
            {
                bucket = [];
                bucketsByKey[key] = bucket;
                keyOrder.Add(key);
            }

            bucket.Add(r);
        }

        return keyOrder.Select(k => bucketsByKey[k]).ToList();
    }

    // Levels 2/3 grouping rule (Title Type, then Title Sequence - see BuildLogicalTitleRecords'
    // own comment for the business reasoning): 0 or 1 distinct POPULATED value among `members`
    // keeps everyone together in a single bucket (a blank value here is simply "no information
    // yet", not a disagreement). 2+ distinct populated values are a genuine identity split: one
    // bucket per distinct value (first-seen order), plus one separate trailing bucket for every
    // member whose own value is blank - that blank bucket is never merged into any of the
    // specific populated buckets, since there is no way to know which one it actually belongs to.
    private static List<List<ManualValidationRequest>> SplitByIdentityField(List<ManualValidationRequest> members, Func<ManualValidationRequest, string?> selector)
    {
        var distinctPopulated = new List<string>();
        var seenPopulated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in members)
        {
            var value = selector(r)?.Trim();
            if (!string.IsNullOrEmpty(value) && seenPopulated.Add(value))
            {
                distinctPopulated.Add(value);
            }
        }

        if (distinctPopulated.Count <= 1)
        {
            return [members];
        }

        var bucketsByValue = new Dictionary<string, List<ManualValidationRequest>>(StringComparer.OrdinalIgnoreCase);
        List<ManualValidationRequest>? blankBucket = null;

        foreach (var r in members)
        {
            var value = selector(r)?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                blankBucket ??= [];
                blankBucket.Add(r);
                continue;
            }

            if (!bucketsByValue.TryGetValue(value, out var bucket))
            {
                bucket = [];
                bucketsByValue[value] = bucket;
            }

            bucket.Add(r);
        }

        var result = distinctPopulated.Select(v => bucketsByValue[v]).ToList();
        if (blankBucket != null)
        {
            result.Add(blankBucket);
        }

        return result;
    }

    private static ManualValidationLogicalTitleRecordDto BuildOneLogicalTitleRecord(List<ManualValidationRequest> members)
    {
        var (titleType, titleTypeConflict, conflictingTitleTypes) = ResolveSingleValueOrConflict(members.Select(m => m.TitleType?.ToString()));
        var (titleSequence, titleSequenceConflict, conflictingTitleSequences) = ResolveSingleValueOrConflict(members.Select(m => m.TitleSequence));

        return new ManualValidationLogicalTitleRecordDto
        {
            Title = members[0].Title?.Trim(),
            TitleType = titleType,
            HasTitleTypeConflict = titleTypeConflict,
            ConflictingTitleTypes = conflictingTitleTypes,
            Plan = AggregateDistinctCsv(members.Select(m => m.Plan)),
            Block = AggregateDistinctCsv(members.Select(m => m.Block)),
            Lot = AggregateDistinctCsv(members.Select(m => m.Lot)),
            TitleSequence = titleSequence,
            HasTitleSequenceConflict = titleSequenceConflict,
            ConflictingTitleSequences = conflictingTitleSequences,
            MemberRecordIds = members.Select(m => m.Id).ToArray(),
            Members = members.Select(m => new ManualValidationTitleRecordDto
            {
                RecordId = m.Id,
                Title = m.Title,
                TitleType = m.TitleType?.ToString(),
                Plan = m.Plan,
                Block = m.Block,
                Lot = m.Lot,
                TitleSequence = m.TitleSequence,
                MissingFields = ComputeMissingFields(m)
                    .Where(f => f is "title" or "titleType" or "plan" or "block" or "lot" or "titleSequence")
                    .ToArray(),
            }).ToArray(),
        };
    }

    // Distinct, de-duplicated, comma-joined display value for Plan/Block/Lot (business
    // requirement: "Display distinct comma-separated values"). STEP 1A (2026-12-22): Plan/Block/
    // Lot are HasMaxLength(255) (vs. Title/TitleSequence's 50) and already legitimately store more
    // than one comma-separated sub-value per physical row (e.g. a single extraction's own Plan
    // already being "100, 200") - so each raw value is first split on "," into individual tokens
    // before de-duplication, not treated as one opaque string; this is what makes "100, 100" + "100"
    // correctly collapse to "100" instead of becoming "100, 100, 100". Tokens are trimmed and empty
    // ones dropped (ignore empty when populated values exist); duplicates are removed across ALL
    // members' tokens together (ordinal case-insensitive, so "ABC"/"abc" count as the same value);
    // surviving tokens are never reformatted/reparsed (requirement: preserve leading zeros and
    // meaningful identifier formatting - e.g. "010" is preserved exactly, never parsed as a number,
    // and "001"/"1" are kept as two distinct values since they are different strings); order is
    // first-occurrence order across the cluster's own member order (ascending Id). Title Number and
    // Title Sequence deliberately do NOT use this helper - see ResolveSingleValueOrConflict, which
    // never splits its input.
    private static string? AggregateDistinctCsv(IEnumerable<string?> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinct = new List<string>();

        foreach (var raw in values)
        {
            if (raw is null)
            {
                continue;
            }

            foreach (var token in raw.Split(','))
            {
                var trimmed = token.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                if (seen.Add(trimmed))
                {
                    distinct.Add(trimmed);
                }
            }
        }

        return distinct.Count == 0 ? null : string.Join(", ", distinct);
    }

    // Title Type/Title Sequence must never be silently merged or arbitrarily picked when a
    // cluster's members genuinely disagree (requirement: do not silently treat genuinely
    // different titles as identical). When every non-blank value across the cluster agrees, that
    // single value is returned; when more than one DISTINCT non-blank value exists, Value is null
    // and HasConflict/ConflictingValues surface every distinct value found, for the caller to
    // resolve explicitly rather than this method picking one on its own.
    private static (string? Value, bool HasConflict, IReadOnlyList<string> ConflictingValues) ResolveSingleValueOrConflict(IEnumerable<string?> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinct = new List<string>();

        foreach (var raw in values)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (seen.Add(trimmed))
            {
                distinct.Add(trimmed);
            }
        }

        return distinct.Count switch
        {
            0 => (null, false, Array.Empty<string>()),
            1 => (distinct[0], false, Array.Empty<string>()),
            _ => (null, true, distinct),
        };
    }

    // Column limits mirrored from ManualValidationRequestConfiguration.cs (single source of
    // truth) - checked explicitly here so a too-long consolidated value is rejected with a clear
    // message instead of being silently truncated by the database provider.
    private const int TitleMaxLength = 50;
    private const int PlanBlockLotMaxLength = 255;
    private const int TitleSequenceMaxLength = 50;

    // STEP 2 (2026-12-22, Consolidated Title Record Editing and Save Behaviour), strengthened by
    // STEP 2A (2026-12-22, Consolidated Title Record Save Safeguards) - persists an edit made to
    // ONE logical (consolidated) Title Record, built and verified in isolation per the client's
    // own staged rollout instruction. Deliberately NOT added to IManualValidationService and NOT
    // called from ManualValidationController - not reachable from the live Details page yet; the
    // existing production SaveAsync (single-physical-row payload) is completely untouched and
    // remains the only Save path in actual use.
    //
    // Flow: re-locate the live RdCode/EntryNumberRange group from AnchorRecordId, recompute the
    // CURRENT server-side logical clusters via BuildLogicalTitleRecords (never trust the client's
    // own remembered clustering), and find the cluster that still contains AnchorRecordId. The
    // request's own MemberRecordIds must then match that cluster's current membership EXACTLY
    // (same set, both directions) - any mismatch (a sibling migrated/went to Ready for Migration
    // since the page opened, a brand-new AI submission landed with the same Title Number, a
    // stale/forged/overlapping id list) throws ConflictException rather than silently applying
    // part of the request, so the caller is forced to reload and retry against the live group.
    //
    // STEP 2A #1 (group member locking): the production SaveAsync only ever checked its own
    // primary record's lock and deliberately let group siblings be written regardless of their
    // own lock state (RD Code/Entry Number are "shared by design" fields - see SaveAsync's own
    // comment). A consolidated Title Record Save is different: it is INTENTIONALLY writing to
    // every member, so every member's own lock is checked here, in addition to the anchor's -
    // EnsureNotLockedByAnotherUser itself is unchanged (reused as-is), only called more broadly,
    // isolated to this method.
    //
    // STEP 2A #2 (concurrent field modification): Original* on the request is the baseline the
    // client is editing FROM - exactly what GetLogicalTitleRecordsAsync returned the last
    // time this page was opened/reloaded (same "stable snapshot" principle as MemberRecordIds,
    // never rediscovered or trusted blindly - see below). For each field: "did the user actually
    // edit it" is (normalized submitted value) != (normalized Original* baseline), and "did it
    // drift underneath them" is (normalized Original* baseline) != (that field's CURRENT live
    // aggregate, recomputed fresh above). A field the user never touched is never written,
    // regardless of drift - nothing to reconcile, the live value already reflects whatever
    // happened concurrently. A field the user DID edit, but whose baseline no longer matches the
    // live value, throws ConflictException before anything is mutated - this is what stops "User
    // A submits their original, now-stale 'Plan=100, 200' over User B's already-saved
    // 'Plan=100, 400'" (the spec's own example) instead of silently reverting User B's save.
    // Everything here is an APPLICATION-level check-then-act validation, not a database-enforced
    // one: ManualValidationRequestConfiguration.cs does not mark Title/Plan/Block/Lot/TitleType as
    // EF Core concurrency tokens, so SaveChangesAsync's own UPDATE statement has no WHERE-clause
    // protection against a second write landing in the narrow window between this method's own
    // read and its own SaveChangesAsync call. Closing that residual window for real would need a
    // concurrency-token (e.g. rowversion) column - a schema change, explicitly out of scope here -
    // so this is reported as a known, accepted limitation rather than masked with speculative code
    // that could not actually close it (see the Step 2A report for the written-up version of this
    // paragraph).
    //
    // Each field is normalized first (Plan/Block/Lot via the same AggregateDistinctCsv used for
    // display - Step 1A), only a field whose normalized value actually differs from its baseline
    // is written, and it is written identically (the whole normalized string) to every member -
    // never redistributed across members by token position. This is what makes "Save without
    // modifications" and "change Plan, leave Block/Lot alone" both preserve the originals exactly
    // as the business example requires. STEP 2A #4 (Title Type conflict): while
    // ResolveSingleValueOrConflict reports a conflict for this cluster, a BLANK submitted Title
    // Type is accepted as a no-op (it matches what the conflicted display itself shows), but any
    // NON-blank submitted Title Type is an explicit attempted correction that Step 2 cannot yet
    // apply safely (which member's value would it overwrite, and does it even resolve the
    // disagreement?) - that now throws BusinessValidationException instead of being silently
    // dropped; real conflict-resolution UX is Step 3's job. All property mutations happen before
    // the single SaveChangesAsync call, and only when at least one field actually changed - so a
    // no-op Save never touches the database at all, and a partially invalid/conflicting request
    // never persists anything, matching the production SaveAsync's own group-wide +
    // single-SaveChangesAsync pattern.
    //
    // STEP 3 (2026-12-22, Logical Title Record Identity and Title Sequence Retrieval), REVISED by
    // STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) - Title
    // Sequence is NO LONGER governed solely by the generic submitted-vs-baseline-vs-live pattern
    // used for every other field (Step 3's original design): that comparison alone cannot tell
    // "the user never touched this field" apart from "the user explicitly re-retrieved/selected a
    // value that happens to equal what was already displayed" (Step 3A Section 4), and Step 3's
    // blanket rejection of any simultaneous identity + sequence change (its old Section 5 rule)
    // turned out to block a legitimate workflow (Step 3A Section 2 - corrected Title Number/Type
    // together with a freshly-retrieved sequence for that SAME new identity). Both are replaced by
    // TitleSequenceRetrievalToken - a server-signed (Data Protection), time-limited context minted
    // by Retrieve/Select and re-validated here against the member set, current user, RD Code
    // (proxied via the live anchor record - see below), and the CURRENT Title/TitleType actually
    // being saved. A valid token always applies its Sequence (even if it equals the baseline -
    // this is what satisfies "explicit same-value confirmation"); without one, a differing
    // non-blank submission is rejected outright, and any identity change clears a previously
    // persisted sequence that no fresh token vouches for, so a stale value can never survive into
    // Ready for Migration. Changing RD Code remains outside this method's own input surface
    // entirely - a flagged, documented remaining dependency, not fully enforceable here today.
    // Plan/Block/Lot changes never interact with any of this, since they are not part of the
    // retrieval request to begin with. See the decision tree inline below for the exact logic.
    // STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) - the
    // server-verifiable "retrieval/selection context" required by Section 3, instead of a bare
    // client boolean. Minted by Retrieve/Select (below) via Data Protection (ASP.NET Core's own
    // existing mechanism - already configured in Program.cs for antiforgery tokens, reused here
    // rather than hand-rolling new signing infrastructure), carried verbatim by the client into
    // SelectTitleSequenceForLogicalTitleRecordAsync and/or
    // ApplyLogicalTitleRecordChanges, and re-validated there against whatever is actually
    // being saved. MemberRecordIds is the logical membership this retrieval was performed for;
    // RdCode/Title/TitleType are exactly what was sent to the external API (the CURRENT edited
    // identity, per Section 1); Sequence is the single resolved value (null while still
    // IsAmbiguous); CandidateSequences is only populated for an ambiguous retrieval, and only the
    // Select step consumes it; UserId binds the context to whoever performed the retrieval.
    private sealed class TitleSequenceRetrievalContext
    {
        public List<int> MemberRecordIds { get; set; } = [];
        public string RdCode { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string TitleType { get; set; } = string.Empty;
        public string? Sequence { get; set; }
        public List<string>? CandidateSequences { get; set; }
        public int? UserId { get; set; }
    }

    private string ProtectRetrievalContext(TitleSequenceRetrievalContext context)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(context);
        return _titleSequenceRetrievalProtector.Protect(json, TimeSpan.FromHours(1));
    }

    private TitleSequenceRetrievalContext UnprotectRetrievalContext(string token)
    {
        try
        {
            var json = _titleSequenceRetrievalProtector.Unprotect(token);
            return System.Text.Json.JsonSerializer.Deserialize<TitleSequenceRetrievalContext>(json)
                ?? throw new InvalidOperationException("Empty retrieval context.");
        }
        catch (Exception ex) when (ex is not BusinessValidationException)
        {
            throw new BusinessValidationException("Your Title Sequence retrieval has expired or is invalid. Please retrieve it again.");
        }
    }

    // STEP 11B (2026-12-22, Server-Protected Whole-Group Editing Snapshot) - a signed, time-limited
    // baseline of the COMPLETE eligible Entry Number group as it exists at the moment the Details
    // page is opened, so a later unified Save (Step 11C) can prove nothing about that group's
    // physical membership, logical Title Record clustering, or supporting-document mapping drifted
    // between open and Save - without ever trusting an arbitrary client-submitted "Original" value
    // (the server-issued payload below IS the authoritative baseline). Uses its own, SEPARATE Data
    // Protection purpose (_editingSnapshotProtector) from the Title Sequence retrieval token above -
    // the two must never cross-validate (verified by this step's own S11B-19). Deliberately NOT
    // called from OpenForEditAsync/the live Details page yet, and NOT consumed by any Save path -
    // isolated and harness-tested only, per the client's own staged rollout instruction (same
    // pattern as every other STEP already in this file).
    //
    // Original RD Code/EntryNumberRange are captured here so a later legitimate General Information
    // correction can still be told apart from a genuine external drift (Step 11C's own job) - this
    // step only captures and re-verifies the baseline, it never judges "is this change intentional."
    private sealed class EditingSnapshotDocumentContext
    {
        public int Index { get; set; }
        public int OwnerRecordId { get; set; }
        public string IdentityKey { get; set; } = string.Empty;

        // STEP 11C (2026-12-22, Unified Manual Validation Save and Transaction Integration) -
        // extends Step 11B's identity/position-only protection with the document's own mutable
        // classification/rename state and its full original source path, so a classification or
        // rename-only drift (identity/index/ownership unchanged) is independently detectable
        // (ValidateWholeGroupEditingSnapshotAsync's new DocumentStateChanged check) instead of
        // silently passing as "unchanged" the way Step 11B's own narrower check intentionally did.
        public string? SourceImagePath { get; set; }
        public string? DocumentTypeCode { get; set; }
        public string? DocumentId { get; set; }
        public string? DocumentName { get; set; }
        public string? RenamedFileName { get; set; }
    }

    private sealed class WholeGroupEditingSnapshotContext
    {
        public int? UserId { get; set; }
        public int AnchorRecordId { get; set; }
        public string RdCode { get; set; } = string.Empty;
        public string EntryNumberRange { get; set; } = string.Empty;

        // STEP 11C (2026-12-22) - captured purely as the baseline "original" value for the unified
        // Save's response/Action History use; never itself a hard-reject trigger (RdName is a
        // derived, read-only lookup off RdCode, re-resolved fresh at Save time from CodeLookups,
        // exactly as production SaveAsync already does - a legitimate external CodeLookups
        // correction must never block an otherwise-valid Save).
        public string? RdName { get; set; }
        public List<int> MemberRecordIds { get; set; } = [];
        public List<List<int>> LogicalRecordMemberIdGroups { get; set; } = [];
        public List<ManualValidationTitleRecordDto> Members { get; set; } = [];
        public List<EditingSnapshotDocumentContext> Documents { get; set; } = [];
        public DateTime IssuedAtUtc { get; set; }
    }

    private string ProtectEditingSnapshotContext(WholeGroupEditingSnapshotContext context)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(context);
        return _editingSnapshotProtector.Protect(json, TimeSpan.FromHours(1));
    }

    private WholeGroupEditingSnapshotContext UnprotectEditingSnapshotContext(string token)
    {
        try
        {
            var json = _editingSnapshotProtector.Unprotect(token);
            return System.Text.Json.JsonSerializer.Deserialize<WholeGroupEditingSnapshotContext>(json)
                ?? throw new InvalidOperationException("Empty editing snapshot context.");
        }
        catch (Exception ex) when (ex is not BusinessValidationException)
        {
            throw new BusinessValidationException("Your editing snapshot has expired or is invalid. Please refresh and try again.");
        }
    }

    // Same identity-keyed document list BuildCombinedDocuments/DocumentIdentityKey already produce
    // for display/correction purposes, reduced to just the (position, owning physical record,
    // physical identity) triple this snapshot needs to protect - never the document's own mutable
    // fields (DocumentTypeCode/RenamedFileName/IsDuplicate), since those are allowed to change
    // without invalidating the snapshot (only identity and position/ownership are protected here).
    private static List<EditingSnapshotDocumentContext> BuildEditingSnapshotDocuments(List<ManualValidationRequest> group) =>
        BuildCombinedDocuments(group).Select((d, index) => new EditingSnapshotDocumentContext
        {
            Index = index,
            OwnerRecordId = d.OwnerRecordId,
            IdentityKey = DocumentIdentityKey(d.Item),
            SourceImagePath = d.Item.ImagePath,
            DocumentTypeCode = d.Item.DocumentTypeCode,
            DocumentId = d.Item.DocumentId,
            DocumentName = d.Item.DocumentName,
            RenamedFileName = d.Item.RenamedFileName,
        }).ToList();

    // Mints the snapshot. Read-only - reuses GetActiveRecordAsync/GetEntryNumberGroupAsync/
    // BuildLogicalTitleRecords/BuildCombinedDocuments exactly as every other preview method here
    // does, never mutates anything, never calls SaveChangesAsync (verified by S11B-20).
    public async Task<WholeGroupEditingSnapshotResult> CreateWholeGroupEditingSnapshotAsync(int anchorRecordId, CancellationToken cancellationToken = default)
    {
        var anchor = await GetActiveRecordAsync(anchorRecordId, cancellationToken);
        var group = await GetEntryNumberGroupAsync(anchor, cancellationToken);
        return MintEditingSnapshot(anchor, group);
    }

    // STEP 11C.1 (2026-12-22, Unified Save Final Backend Safeguards) - extracted out of
    // CreateWholeGroupEditingSnapshotAsync (whose own behavior is unchanged - it just calls this
    // with its own freshly-queried anchor/group) so SaveManualValidationUnifiedAsync's own
    // post-commit response can mint its NEW snapshot from the EXACT SAME already-materialized
    // `group` list its refreshed Detail/LogicalTitleRecords are built from, instead of issuing a
    // SEPARATE fresh query that could - in a narrow race with another transaction arriving in the
    // gap between the commit and this read - describe a membership slightly different from what
    // was just shown to the caller (Section 6: "document mapping and document state in the
    // refreshed snapshot match the displayed Details model"). Pure/synchronous - no I/O.
    private WholeGroupEditingSnapshotResult MintEditingSnapshot(ManualValidationRequest anchor, List<ManualValidationRequest> group)
    {
        var logicalRecords = BuildLogicalTitleRecords(group);
        var issuedAt = DateTime.UtcNow;

        var context = new WholeGroupEditingSnapshotContext
        {
            UserId = _currentUserService.UserId,
            AnchorRecordId = anchor.Id,
            RdCode = anchor.RdCode ?? string.Empty,
            EntryNumberRange = anchor.EntryNumberRange ?? string.Empty,
            RdName = anchor.RdName,
            MemberRecordIds = group.Select(r => r.Id).OrderBy(id => id).ToList(),
            LogicalRecordMemberIdGroups = logicalRecords.Select(l => l.MemberRecordIds.OrderBy(id => id).ToList()).ToList(),
            Members = group.Select(r => new ManualValidationTitleRecordDto
            {
                RecordId = r.Id,
                Title = r.Title,
                TitleType = r.TitleType?.ToString(),
                Plan = r.Plan,
                Block = r.Block,
                Lot = r.Lot,
                TitleSequence = r.TitleSequence,
            }).ToList(),
            Documents = BuildEditingSnapshotDocuments(group),
            IssuedAtUtc = issuedAt,
        };

        var token = ProtectEditingSnapshotContext(context);
        return new WholeGroupEditingSnapshotResult(token, issuedAt, issuedAt.AddHours(1));
    }

    // Same exact eligibility/query GetEntryNumberGroupAsync's own body uses, but keyed on an
    // explicit (RdCode, EntryNumberRange) identity captured earlier by a snapshot, rather than a
    // live ManualValidationRequest's CURRENT values - lets snapshot validation re-check the
    // group's ORIGINAL identity even after the anchor's own RdCode/EntryNumberRange has since been
    // legitimately corrected by this same Save (General Information corrections stay supported -
    // distinguishing "legitimate correction" from "external drift" is Step 11C's own job; this
    // helper only ever re-reads, it never judges). No "insert primary if missing" fallback (unlike
    // GetEntryNumberGroupAsync) - there is no single "primary" record in this identity-keyed lookup.
    private async Task<List<ManualValidationRequest>> GetGroupByIdentityAsync(string rdCode, string entryNumberRange, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rdCode) || string.IsNullOrWhiteSpace(entryNumberRange))
        {
            return [];
        }

        return await _context.ManualValidationRequests
            .Where(r => r.MigratedAt == null
                && r.Status != ManualValidationStatus.ReadyForMigration
                && r.RdCode == rdCode && r.EntryNumberRange == entryNumberRange)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
    }

    // Validates a previously-issued snapshot against the group's CURRENT live state. Checks, in
    // order: token authenticity/expiration (UnprotectEditingSnapshotContext itself), the anchor
    // record this snapshot was issued for, the authenticated user it was issued to, the exact
    // eligible physical membership (a newly arrived sibling under the SAME RdCode/EntryNumberRange -
    // whatever Title Number it carries - or an existing sibling that became migrated/
    // ReadyForMigration, both change this set and fail the check; an unrelated submission under a
    // different RdCode/EntryNumberRange never appears in this query at all, so it can never
    // invalidate an unrelated snapshot), and the supporting-document identity mapping (position,
    // owning physical record, and physical identity - never a document's own mutable fields).
    // Deliberately does NOT compare individual members' Title/TitleType/Plan/Block/Lot/TitleSequence
    // values against the snapshot's own baseline copies - detecting/arbitrating a genuine field-level
    // edit-vs-drift conflict for those is Step 11C's job (ApplyLogicalTitleRecordChanges's own
    // existing edited/drifted logic, reused there); this method only answers "is the group this
    // snapshot describes still the SAME eligible group with the SAME documents," and returns the
    // snapshot's own protected baseline values for Step 11C to use as its authoritative source -
    // never anything a caller supplies.
    public async Task<WholeGroupEditingSnapshotValidationResult> ValidateWholeGroupEditingSnapshotAsync(int anchorRecordId, string token, CancellationToken cancellationToken = default)
    {
        WholeGroupEditingSnapshotContext context;
        try
        {
            context = UnprotectEditingSnapshotContext(token);
        }
        catch (BusinessValidationException ex)
        {
            return WholeGroupEditingSnapshotValidationResult.Invalid(anchorRecordId, WholeGroupEditingSnapshotFailureReason.InvalidOrExpiredToken, ex.Message);
        }

        if (context.AnchorRecordId != anchorRecordId)
        {
            return WholeGroupEditingSnapshotValidationResult.Invalid(anchorRecordId, WholeGroupEditingSnapshotFailureReason.AnchorMismatch,
                "This editing snapshot belongs to a different Manual Validation record. Please refresh and try again.");
        }

        if (context.UserId != _currentUserService.UserId)
        {
            return WholeGroupEditingSnapshotValidationResult.Invalid(anchorRecordId, WholeGroupEditingSnapshotFailureReason.UserMismatch,
                "This editing snapshot belongs to a different user. Please refresh and try again.");
        }

        // STEP 11C (2026-12-22) - a blank original RdCode/EntryNumberRange (e.g. a
        // TargetRdNotIdentified record that has never had a real RD Code yet) is NOT a group
        // identity GetGroupByIdentityAsync can ever re-match (it deliberately returns [] for a
        // blank key - see its own comment, so a blank key can never accidentally match every other
        // blank-RdCode row in the whole table). GetEntryNumberGroupAsync's own long-standing rule
        // for this exact case is "a blank RdCode/EntryNumberRange never groups - forms a singleton
        // of itself" (see its own comment) - mirrored here so a General Information correction
        // starting from a genuinely blank RD Code (the unified Save's own documented, expected
        // "assign a real RD Code" scenario) can still re-validate correctly instead of always
        // failing as GroupMembershipChanged.
        List<ManualValidationRequest> liveGroup;
        if (string.IsNullOrWhiteSpace(context.RdCode) || string.IsNullOrWhiteSpace(context.EntryNumberRange))
        {
            var liveAnchor = await _context.ManualValidationRequests
                .FirstOrDefaultAsync(r => r.Id == context.AnchorRecordId && r.MigratedAt == null, cancellationToken);
            liveGroup = liveAnchor == null ? [] : await GetEntryNumberGroupAsync(liveAnchor, cancellationToken);
        }
        else
        {
            liveGroup = await GetGroupByIdentityAsync(context.RdCode, context.EntryNumberRange, cancellationToken);
        }

        var liveMemberIds = liveGroup.Select(r => r.Id).OrderBy(id => id).ToList();

        if (!liveMemberIds.SequenceEqual(context.MemberRecordIds))
        {
            return WholeGroupEditingSnapshotValidationResult.Invalid(anchorRecordId, WholeGroupEditingSnapshotFailureReason.GroupMembershipChanged,
                "This Entry Number group has changed since you opened it (a new submission arrived, or an existing record left the group). Please refresh and try again.");
        }

        var liveDocuments = BuildEditingSnapshotDocuments(liveGroup);
        var documentsMatch = liveDocuments.Count == context.Documents.Count
            && liveDocuments.Zip(context.Documents, (live, snap) =>
                live.Index == snap.Index
                && live.OwnerRecordId == snap.OwnerRecordId
                && string.Equals(live.IdentityKey, snap.IdentityKey, StringComparison.OrdinalIgnoreCase))
                .All(matches => matches);

        if (!documentsMatch)
        {
            return WholeGroupEditingSnapshotValidationResult.Invalid(anchorRecordId, WholeGroupEditingSnapshotFailureReason.DocumentMappingChanged,
                "The supporting documents for this Entry Number group have changed since you opened it. Please refresh and try again.");
        }

        // STEP 11C (2026-12-22) - a SEPARATE check from documentsMatch above: identity/position/
        // ownership can stay exactly the same while a document's own mutable classification/rename
        // state still drifted (e.g. another session already corrected its Document Type) - this
        // must be its own distinct failure reason (DocumentStateChanged), not folded into
        // DocumentMappingChanged, so a caller can tell "the document set itself changed" apart from
        // "the same documents are still here, but one was reclassified/renamed since you opened it."
        var documentsStateMatch = liveDocuments.Zip(context.Documents, (live, snap) =>
            string.Equals(live.SourceImagePath, snap.SourceImagePath, StringComparison.Ordinal)
            && string.Equals(live.DocumentTypeCode, snap.DocumentTypeCode, StringComparison.Ordinal)
            && string.Equals(live.DocumentId, snap.DocumentId, StringComparison.Ordinal)
            && string.Equals(live.DocumentName, snap.DocumentName, StringComparison.Ordinal)
            && string.Equals(live.RenamedFileName, snap.RenamedFileName, StringComparison.Ordinal))
            .All(matches => matches);

        if (!documentsStateMatch)
        {
            return WholeGroupEditingSnapshotValidationResult.Invalid(anchorRecordId, WholeGroupEditingSnapshotFailureReason.DocumentStateChanged,
                "A supporting document's classification or file name for this Entry Number group has changed since you opened it. Please refresh and try again.");
        }

        return new WholeGroupEditingSnapshotValidationResult(
            true,
            WholeGroupEditingSnapshotFailureReason.None,
            null,
            context.AnchorRecordId,
            context.RdCode,
            context.EntryNumberRange,
            context.RdName,
            context.MemberRecordIds,
            context.LogicalRecordMemberIdGroups.Select(g => (IReadOnlyList<int>)g).ToList(),
            context.Members.ToDictionary(m => m.RecordId));
    }

    // STEP 4 (2026-12-22, Consolidated Title Record Action History) - the field-level core used by
    // SaveManualValidationUnifiedAsync (the live, production Save path). Mutates `group`'s tracked
    // entities in place but never calls SaveChangesAsync itself - the caller decides when (and
    // whether, alongside what else) to persist. `label` is this logical Title Record's own "Title
    // Record N" display label (matching the existing production SaveAsync convention for per-row
    // labels), used to prefix every change line this call appends to the shared `changeDescriptions`
    // list.
    // STEP 11C.1 (2026-12-22, Unified Save Final Backend Safeguards) - `originalRdCode`/
    // `effectiveRdCode` are now EXPLICIT parameters, never inferred from a tracked entity's
    // current property value - see this method's own Title Sequence token check and
    // `identityChanging` below for why: reading a live `anchor.RdCode` after a caller has already
    // mutated it would silently "hide" a genuine RD Code change from this method's own
    // edited-identity detection (the caller's mutation ordering could never be trusted to
    // communicate that reliably). The unified
    // Save (SaveManualValidationUnifiedAsync) passes the Step 11B snapshot's PROTECTED
    // original RdCode and the NEW value actually being persisted this Save - an authoritative,
    // tamper-evident comparison, never a live read that could itself already reflect this same
    // Save's own pending edit.
    private LogicalTitleRecordSaveResult ApplyLogicalTitleRecordChanges(
        List<ManualValidationRequest> group,
        ManualValidationLogicalTitleRecordDto serverCluster,
        ManualValidationLogicalTitleRecordSaveRequestDto request,
        string label,
        List<string> changeDescriptions,
        string originalRdCode,
        string effectiveRdCode)
    {
        var submittedIds = new HashSet<int>(request.MemberRecordIds);
        var serverIds = new HashSet<int>(serverCluster.MemberRecordIds);
        if (submittedIds.Count == 0 || !submittedIds.SetEquals(serverIds))
        {
            throw new ConflictException("This Title Record's group membership has changed since it was opened. Please refresh and try again.");
        }

        var members = group.Where(r => submittedIds.Contains(r.Id)).ToList();

        // STEP 2A #1 - every affected member's own lock, not just the anchor's (see this method's
        // own leading comment for why this intentionally differs from SaveAsync's precedent).
        foreach (var member in members)
        {
            EnsureNotLockedByAnotherUser(member);
        }

        var newTitle = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim();
        if (newTitle != null && newTitle.Length > TitleMaxLength)
        {
            throw new BusinessValidationException($"Title Number cannot exceed {TitleMaxLength} characters.");
        }

        var newPlan = AggregateDistinctCsv([request.Plan]);
        if (newPlan != null && newPlan.Length > PlanBlockLotMaxLength)
        {
            throw new BusinessValidationException($"Plan cannot exceed {PlanBlockLotMaxLength} characters.");
        }

        var newBlock = AggregateDistinctCsv([request.Block]);
        if (newBlock != null && newBlock.Length > PlanBlockLotMaxLength)
        {
            throw new BusinessValidationException($"Block cannot exceed {PlanBlockLotMaxLength} characters.");
        }

        var newLot = AggregateDistinctCsv([request.Lot]);
        if (newLot != null && newLot.Length > PlanBlockLotMaxLength)
        {
            throw new BusinessValidationException($"Lot cannot exceed {PlanBlockLotMaxLength} characters.");
        }

        // STEP 2A #4 - a conflicted Title Type cannot be silently corrected by this step. STEP 3
        // extends the identical defensive check to Title Sequence - under the new splitting
        // algorithm neither conflict flag should ever actually be true any more (splitting
        // produces separate clusters instead - see BuildLogicalTitleRecords' own comment), but
        // both checks are kept as defense-in-depth in case that invariant is ever changed.
        TitleType? newTitleType = null;
        if (serverCluster.HasTitleTypeConflict && !string.IsNullOrWhiteSpace(request.TitleType))
        {
            throw new BusinessValidationException("This Title Record's Title Type could not be determined because its members disagree. Resolving a Title Type conflict is not yet supported.");
        }

        if (!serverCluster.HasTitleTypeConflict)
        {
            if (!string.IsNullOrWhiteSpace(request.TitleType))
            {
                if (!Enum.TryParse<TitleType>(request.TitleType, ignoreCase: true, out var parsedTitleType))
                {
                    throw new BusinessValidationException($"'{request.TitleType}' is not a valid Title Type.");
                }

                newTitleType = parsedTitleType;
            }
        }

        var newTitleSequence = string.IsNullOrWhiteSpace(request.TitleSequence) ? null : request.TitleSequence.Trim();
        if (newTitleSequence != null && newTitleSequence.Length > TitleSequenceMaxLength)
        {
            throw new BusinessValidationException($"Title Sequence cannot exceed {TitleSequenceMaxLength} characters.");
        }

        if (serverCluster.HasTitleSequenceConflict && newTitleSequence != null)
        {
            throw new BusinessValidationException("This Title Record's Title Sequence could not be determined because its members disagree. Resolving a Title Sequence conflict is not yet supported.");
        }

        // STEP 2A #2 - baseline (Original*) normalized the same way as the live/submitted values,
        // so all three are compared on equal terms.
        var baselineTitle = string.IsNullOrWhiteSpace(request.OriginalTitle) ? null : request.OriginalTitle.Trim();
        var baselineTitleType = string.IsNullOrWhiteSpace(request.OriginalTitleType) ? null : request.OriginalTitleType.Trim();
        var baselinePlan = AggregateDistinctCsv([request.OriginalPlan]);
        var baselineBlock = AggregateDistinctCsv([request.OriginalBlock]);
        var baselineLot = AggregateDistinctCsv([request.OriginalLot]);
        var baselineTitleSequence = string.IsNullOrWhiteSpace(request.OriginalTitleSequence) ? null : request.OriginalTitleSequence.Trim();

        var titleEdited = !string.Equals(newTitle, baselineTitle, StringComparison.Ordinal);
        var titleTypeEdited = !string.Equals(newTitleType?.ToString(), baselineTitleType, StringComparison.Ordinal);
        var planEdited = !string.Equals(newPlan, baselinePlan, StringComparison.Ordinal);
        var blockEdited = !string.Equals(newBlock, baselineBlock, StringComparison.Ordinal);
        var lotEdited = !string.Equals(newLot, baselineLot, StringComparison.Ordinal);
        var titleSequenceEdited = !string.Equals(newTitleSequence, baselineTitleSequence, StringComparison.Ordinal);

        // STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) -
        // TitleSequenceRetrievalToken is the actual proof that a submitted Title Sequence came
        // from an explicit Retrieve/Select action, since a plain submitted-vs-baseline text
        // comparison cannot distinguish "the user never touched this field" from "the user
        // explicitly re-retrieved/re-selected a value that happens to equal what was already
        // displayed" (Section 4). When present, the token is matched against: the SAME member
        // set being saved; the user performing this Save; the CURRENT identity actually being
        // persisted (the NEW Title/TitleType if those are also changing in this Save - this is
        // what allows Section 2's "corrected identity + new sequence together" case instead of
        // Step 3's old blanket rejection); and the submitted Title Sequence value itself. Any
        // mismatch means the token does not actually vouch for what is being saved, so it is
        // rejected outright rather than silently falling back to the no-token path.
        var hasRetrievalToken = !string.IsNullOrWhiteSpace(request.TitleSequenceRetrievalToken);
        var titleSequenceConfirmedByToken = false;

        if (hasRetrievalToken)
        {
            var tokenContext = UnprotectRetrievalContext(request.TitleSequenceRetrievalToken!);

            if (tokenContext.Sequence == null)
            {
                throw new BusinessValidationException("Please select a Title Sequence from the retrieved candidates before saving.");
            }

            var tokenMemberIds = new HashSet<int>(tokenContext.MemberRecordIds);
            if (tokenContext.MemberRecordIds.Count == 0 || !tokenMemberIds.SetEquals(serverIds))
            {
                throw new BusinessValidationException("Your Title Sequence retrieval no longer matches this Title Record's membership. Please retrieve it again.");
            }

            if (tokenContext.UserId != _currentUserService.UserId)
            {
                throw new BusinessValidationException("Your Title Sequence retrieval could not be verified. Please retrieve it again.");
            }

            // STEP 11C.1 - validated against `effectiveRdCode`, the RD Code actually being
            // persisted by THIS Save (an explicit parameter - see this method's own leading
            // comment), not a live tracked-entity read.
            if (!string.Equals(tokenContext.RdCode, effectiveRdCode, StringComparison.Ordinal))
            {
                throw new BusinessValidationException("RD Code has changed since this Title Sequence was retrieved. Please retrieve it again.");
            }

            var confirmedTitle = newTitle ?? string.Empty;
            var confirmedTitleType = newTitleType?.ToString() ?? string.Empty;
            if (!string.Equals(tokenContext.Title, confirmedTitle, StringComparison.Ordinal)
                || !string.Equals(tokenContext.TitleType, confirmedTitleType, StringComparison.Ordinal))
            {
                throw new BusinessValidationException("Title Number or Title Type has changed since this Title Sequence was retrieved. Please retrieve it again for the new identity.");
            }

            if (!string.Equals(tokenContext.Sequence, newTitleSequence, StringComparison.Ordinal))
            {
                throw new BusinessValidationException("The submitted Title Sequence does not match what was retrieved. Please retrieve or select it again.");
            }

            titleSequenceConfirmedByToken = true;
        }

        // A submitted Title Sequence that differs from the baseline with no retrieval token
        // cannot have come from a genuine Retrieve/Select - reject it outright rather than
        // silently applying unproven text. Clearing the field (submitting blank) needs no proof
        // and is handled generically below, same as every other field.
        if (!titleSequenceConfirmedByToken && titleSequenceEdited && newTitleSequence != null)
        {
            throw new BusinessValidationException("Title Sequence can only be changed via Retrieve or the Repeating Title Number picker.");
        }

        // Genuine concurrency protection (Step 2A's pattern) must still apply independently of
        // the token's own identity-matching job above - a token only proves THIS request's
        // retrieval was genuine, not that nobody else already changed the live value since this
        // user's baseline was captured.
        var titleSequenceEffectivelyEdited = titleSequenceEdited || titleSequenceConfirmedByToken;

        var titleDrifted = !string.Equals(baselineTitle, serverCluster.Title, StringComparison.Ordinal);
        var titleTypeDrifted = !serverCluster.HasTitleTypeConflict && !string.Equals(baselineTitleType, serverCluster.TitleType, StringComparison.Ordinal);
        var planDrifted = !string.Equals(baselinePlan, serverCluster.Plan, StringComparison.Ordinal);
        var blockDrifted = !string.Equals(baselineBlock, serverCluster.Block, StringComparison.Ordinal);
        var lotDrifted = !string.Equals(baselineLot, serverCluster.Lot, StringComparison.Ordinal);
        var titleSequenceDrifted = !serverCluster.HasTitleSequenceConflict && !string.Equals(baselineTitleSequence, serverCluster.TitleSequence, StringComparison.Ordinal);

        if ((titleEdited && titleDrifted) || (titleTypeEdited && titleTypeDrifted) || (planEdited && planDrifted) || (blockEdited && blockDrifted) || (lotEdited && lotDrifted) || (titleSequenceEffectivelyEdited && titleSequenceDrifted))
        {
            throw new ConflictException("One or more fields you edited were changed by another user since this record was opened. Please refresh and try again.");
        }

        var titleChanged = titleEdited;
        var titleTypeChanged = titleTypeEdited;
        var planChanged = planEdited;
        var blockChanged = blockEdited;
        var lotChanged = lotEdited;

        // STEP 11C.1 - RD Code is part of the Title Sequence's own bound identity (see
        // TitleSequenceRetrievalContext.RdCode and the token check just above) exactly the same
        // way Title/TitleType are - a Title Sequence retrieved under the OLD RD Code must never
        // silently survive onto a Save that corrects RD Code, even when this cluster's own Title/
        // TitleType/Plan/Block/Lot are left completely untouched. Compared against the EXPLICIT
        // originalRdCode/effectiveRdCode parameters (never a live tracked-entity read - see this
        // method's own leading comment), so a caller's own mutation ordering can never hide this.
        var rdCodeChanged = !string.Equals(originalRdCode, effectiveRdCode, StringComparison.Ordinal);
        var identityChanging = titleChanged || titleTypeChanged || rdCodeChanged;

        // STEP 3A Section 5 - a Title Sequence retrieved for the OLD Title Number/Title Type must
        // never survive onto a NEW one. Without a fresh token proving THIS identity change, any
        // already-persisted sequence is cleared rather than carried forward (so it can never
        // reach Ready for Migration stale) - this applies whether the user left the field exactly
        // as displayed or it was never touched at all, since either way nothing proves it is
        // still valid for the new identity. A fresh token (Section 2) overrides this entirely:
        // the new sequence has already been proven to belong to the new identity above. STEP 11C.1
        // extends this same rule to a RD Code correction (rdCodeChanged, above).
        var titleSequenceAutoCleared = identityChanging && !titleSequenceConfirmedByToken && !string.IsNullOrWhiteSpace(serverCluster.TitleSequence);
        if (titleSequenceAutoCleared)
        {
            newTitleSequence = null;
        }

        var titleSequenceChanged = titleSequenceConfirmedByToken || titleSequenceEdited || titleSequenceAutoCleared;

        if (!titleChanged && !titleTypeChanged && !planChanged && !blockChanged && !lotChanged && !titleSequenceChanged)
        {
            return new LogicalTitleRecordSaveResult(Array.Empty<int>(), false, false, false, false, false, false);
        }

        // STEP 4 (2026-12-22, Consolidated Title Record Action History) - captured BEFORE any
        // mutation below, per member, ONLY for Title Sequence: Title/TitleType/Plan/Block/Lot are
        // always written identically to every member (never redistributed - see this method's own
        // leading Step 2/2A comment), so the request's own Original* baseline is already an
        // accurate "before" for those fields (Section 4 - aggregate before/after is fine there).
        // Title Sequence is different: within one cluster, members can disagree at the PHYSICAL
        // level even though the baseline's own aggregate display does not (Step 3's "0/1 distinct
        // populated value" merge rule - see BuildLogicalTitleRecords' own comment) - a member whose
        // own value silently changes (e.g. blank -> the value another member already had) must
        // still be captured even when the aggregate before/after pair looks unchanged (Step 4
        // Section 5's explicit special scenario).
        var originalTitleSequenceByMemberId = members.ToDictionary(m => m.Id, m => m.TitleSequence);

        AddFieldChange(changeDescriptions, $"{label} - Title Number", baselineTitle, newTitle);
        AddFieldChange(changeDescriptions, $"{label} - Title Type", baselineTitleType, newTitleType?.ToString());
        AddFieldChange(changeDescriptions, $"{label} - Plan Number", baselinePlan, newPlan);
        AddFieldChange(changeDescriptions, $"{label} - Block Number", baselineBlock, newBlock);
        AddFieldChange(changeDescriptions, $"{label} - Lot Number", baselineLot, newLot);

        if (titleSequenceChanged)
        {
            // Only members whose OWN physical value actually differs from what is about to be
            // written are real changes - grouped by their own distinct original value, so a
            // uniform change (the common case - every touched member started from the same value,
            // usually all blank) still produces ONE clean line (Section 4 - "do not duplicate
            // identical logical field-change descriptions"), while a genuinely mixed case (Section
            // 5's special scenario) produces one line PER distinct original value, each naming the
            // actual physical Request Number(s) it applies to - never relying solely on the
            // aggregate before/after pair, which can be identical in exactly that scenario.
            var actuallyChangedGroups = members
                .Where(m => !string.Equals(originalTitleSequenceByMemberId[m.Id], newTitleSequence, StringComparison.Ordinal))
                .GroupBy(m => originalTitleSequenceByMemberId[m.Id], StringComparer.Ordinal)
                .ToList();

            if (actuallyChangedGroups.Count == 1)
            {
                AddFieldChange(changeDescriptions, $"{label} - Title Sequence", actuallyChangedGroups[0].Key, newTitleSequence);
            }
            else
            {
                foreach (var memberGroup in actuallyChangedGroups)
                {
                    var requestNumbers = string.Join(", ", memberGroup.Select(m => m.RequestNumber));
                    AddFieldChange(changeDescriptions, $"{label} - Title Sequence [Request {requestNumbers}]", memberGroup.Key, newTitleSequence);
                }
            }
        }

        foreach (var member in members)
        {
            if (titleChanged)
            {
                member.Title = newTitle;
            }

            if (titleTypeChanged)
            {
                member.TitleType = newTitleType;
            }

            if (planChanged)
            {
                member.Plan = newPlan;
            }

            if (blockChanged)
            {
                member.Block = newBlock;
            }

            if (lotChanged)
            {
                member.Lot = newLot;
            }

            if (titleSequenceChanged)
            {
                member.TitleSequence = newTitleSequence;
            }
        }

        return new LogicalTitleRecordSaveResult(members.Select(m => m.Id).ToArray(), titleChanged, titleTypeChanged, planChanged, blockChanged, lotChanged, titleSequenceChanged);
    }

    // STEP 11C (2026-12-22, Unified Manual Validation Save and Transaction Integration) - combines
    // General Information (RD Code/Entry Number) editing, one or more logical Title Record edits
    // (reusing ApplyLogicalTitleRecordChanges verbatim - STEP 4), Supporting Document Type/rename
    // corrections (reusing ApplyDocumentTypeChanges/ApplyDocumentRenames verbatim), and ONE combined
    // Action History entry into a SINGLE atomic Save. As of STEP 11D/11E (2026-12-23), this is the
    // live, production Save path: exposed on IManualValidationService, called by the controller's
    // SaveUnified action, and the only Save the Details page's JS calls. The older per-physical-row
    // SaveAsync/Save action remain on the controller/service for backward compatibility (Step 11G
    // confirmed they still have no other caller), but are no longer reachable from this page.
    //
    // Unlike a live re-cluster (re-validating the client's own remembered MemberRecordIds against a
    // freshly recomputed grouping), this method instead validates every submitted logical cluster's own
    // MemberRecordIds against the STEP 11B editing snapshot's protected LogicalRecordMemberIdGroups
    // baseline - the authoritative "what this edit session actually started from" - never a live
    // re-cluster, so a Title edit submitted for one logical cluster in this SAME batch can never
    // retroactively change which members another cluster submitted in the same batch is allowed to
    // target. Every submitted cluster's MemberRecordIds must exactly (HashSet.SetEquals) match
    // exactly one snapshot-protected group; anything else - a duplicate target, a partial/overlapping
    // set, or a set matching no snapshot group at all - is rejected before ANY cluster is applied
    // (validate-all-then-apply-all), so a Save is never left half-applied by a later cluster's own
    // rejection.
    //
    // General Information (RD Code/Entry Number/RD Name) is written to every group member FIRST,
    // before any logical Title Record cluster is processed.
    //
    // STEP 11C.1 (2026-12-22, Unified Save Final Backend Safeguards) - CORRECTED: identity-change
    // detection for Title Sequence auto-clear purposes no longer relies on `anchor` being the same
    // tracked entity instance as its own row inside `group` (the STEP 11C approach, which depended
    // on mutation ORDERING - mutate `anchor.RdCode` before Title processing so a later read would
    // "see" the new value). That was flagged as fragile/hiding the original RD Code change. Instead,
    // `originalRdCode` (the snapshot-protected baseline, captured once below, BEFORE any mutation)
    // and `newRdCode` (the value actually being persisted this Save) are both passed as EXPLICIT
    // parameters into ApplyLogicalTitleRecordChanges, which never infers an identity change from a
    // live tracked-entity read.
    //
    // Section 5 - a corrected destination that collides with an already-existing, UNRELATED eligible
    // group is a flagged business decision, not something this method silently resolves - this
    // method's behaviour is to REJECT such a Save outright with a clear BusinessValidationException
    // rather than silently merging the two groups. Automatic consolidation remains a separate,
    // future business decision. This check now runs strictly AFTER both the original and (if
    // applicable) destination identity locks are held, below, so it can never go stale before commit.
    //
    // Database transaction/concurrency (Section 1): gated on Database.IsSqlServer() - the same
    // precedent ApplicationDbContext.SetSessionContextAsync already established for SQL-Server-only
    // syntax, so this exact code path runs unchanged (as a correctly-skipped no-op) against EF Core's
    // InMemory/SQLite providers in every harness in this file. Under SQL Server:
    //   - A `SELECT COUNT_BIG(*) ... WITH (UPDLOCK, HOLDLOCK) WHERE <full group eligibility
    //     predicate>` is used, not a `TOP (1)` lock - `TOP (1)` only locks ONE arbitrary matching
    //     row, not every row matching the predicate, and does not reliably protect the predicate's
    //     own "gap" against a concurrent phantom insert. COUNT_BIG(*) forces a scan/lock of every
    //     row the predicate matches, a standard SQL Server pattern for serializable predicate
    //     protection. No composite index exists on (RdCode, EntryNumberRange) today - without one,
    //     SQL Server will likely escalate to a broader lock under this pattern, which is heavier but
    //     still correctly blocks phantoms; adding that index is a recommended follow-up performance
    //     improvement, not a blocking defect.
    //   - A snapshot whose ORIGINAL RdCode/EntryNumberRange is blank (e.g. a TargetRdNotIdentified
    //     record) is never a shared-identity group - GetEntryNumberGroupAsync's own "blank key - never
    //     groups" rule - so it is locked by `WHERE Id = {anchorId}` instead of the identity predicate.
    //   - When General Information is changing (`destinationChanged`), the DESTINATION identity is
    //     ALSO locked (when non-blank), so a concurrent Save cannot slip a colliding row into the
    //     destination between this check and commit. Both locks are acquired in a single, canonical,
    //     deterministic order (sorted lock keys, never submission order) so two concurrent Saves that
    //     "swap" the same two identities can never deadlock by acquiring in opposite orders.
    //   - Once locks are held, `_context.ChangeTracker.Clear()` detaches every pre-lock tracked
    //     entity (including `anchor`) so the mandated re-validation/re-fetch below is a genuinely
    //     fresh, lock-protected read, never a cached pre-lock value.
    //   - The snapshot/membership/lock validation is then re-run a second time while holding the
    //     lock(s) - closing the window between this method's FIRST validation and the lock actually
    //     being acquired - before any mutation below is applied.
    //   - Execution strategy: confirmed (ServiceCollectionExtensions.cs) that EnableRetryOnFailure is
    //     NOT configured for this DbContext, so no retrying execution strategy is in play today and
    //     this manual BeginTransactionAsync/CommitAsync/RollbackAsync code is not currently subject to
    //     the "user-initiated transactions aren't supported with a retrying execution strategy"
    //     restriction. If retries are ever enabled in the future, this method's manual transaction
    //     handling would need to move inside `Database.CreateExecutionStrategy().ExecuteAsync(...)` -
    //     flagged here as a forward-looking note, not applied now to avoid combining an untested
    //     wrapping with a manually-scoped transaction that doesn't need it today.
    // No SQL Server instance was available in this environment to verify the real lock-contention
    // BEHAVIOUR end-to-end (acquisition order under genuine concurrent load, actual deadlock
    // avoidance, actual phantom-insert blocking) - flagged as an outstanding, unverified requirement;
    // the code itself compiles and is exercised here only under EF Core InMemory/SQLite, where the
    // whole locking block above is a no-op by design.
    public async Task<ManualValidationUnifiedSaveResult> SaveManualValidationUnifiedAsync(
        ManualValidationUnifiedSaveRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var anchor = await GetActiveRecordAsync(request.AnchorRecordId, cancellationToken);
        EnsureNotLockedByAnotherUser(anchor);

        var snapshot = await ValidateWholeGroupEditingSnapshotAsync(request.AnchorRecordId, request.EditingSnapshotToken, cancellationToken);
        EnsureEditingSnapshotValid(snapshot);

        // The snapshot's OWN original identity - never the anchor's current, possibly-about-to-be-
        // corrected RdCode/EntryNumberRange - is what this Save's row-range lock, the Title Sequence
        // identity-change comparison, and the destination-collision check below are all scoped to;
        // this is the exact same group the snapshot already proved is still intact.
        var originalRdCode = snapshot.RdCode ?? string.Empty;
        var originalEntryNumberRange = snapshot.EntryNumberRange ?? string.Empty;
        var newRdCode = request.RdCode?.Trim() ?? string.Empty;
        var newEntryNumberRange = request.EntryNumbersCsv?.Trim() ?? string.Empty;
        var destinationChanged = !string.Equals(newRdCode, originalRdCode, StringComparison.Ordinal)
            || !string.Equals(newEntryNumberRange, originalEntryNumberRange, StringComparison.Ordinal);

        IDbContextTransaction? transaction = null;
        var committed = false;
        var renamesToRollBack = new List<(string NewPath, string OriginalPath)>();
        string remarks;

        try
        {
            if (_context.Database.IsSqlServer())
            {
                transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

                var readyForMigrationDisplay = StatusDisplay.ManualValidationStatusToDisplay(ManualValidationStatus.ReadyForMigration.ToString());
                var lockTargets = new List<(string SortKey, Func<Task> AcquireAsync)>();

                var originalIsBlank = string.IsNullOrWhiteSpace(originalRdCode) || string.IsNullOrWhiteSpace(originalEntryNumberRange);
                if (originalIsBlank)
                {
                    var anchorId = request.AnchorRecordId;
                    lockTargets.Add(($"ID:{anchorId:D19}", () => _context.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT COUNT_BIG(*) FROM ManualValidationRequests WITH (UPDLOCK, HOLDLOCK) WHERE Id = {anchorId}",
                        cancellationToken)));
                }
                else
                {
                    lockTargets.Add(($"RD:{originalRdCode}|EN:{originalEntryNumberRange}", () => _context.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT COUNT_BIG(*) FROM ManualValidationRequests WITH (UPDLOCK, HOLDLOCK) WHERE MigratedAt IS NULL AND Status <> {readyForMigrationDisplay} AND RdCode = {originalRdCode} AND EntryNumberRange = {originalEntryNumberRange}",
                        cancellationToken)));
                }

                var destinationIsBlank = string.IsNullOrWhiteSpace(newRdCode) || string.IsNullOrWhiteSpace(newEntryNumberRange);
                if (destinationChanged && !destinationIsBlank)
                {
                    lockTargets.Add(($"RD:{newRdCode}|EN:{newEntryNumberRange}", () => _context.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT COUNT_BIG(*) FROM ManualValidationRequests WITH (UPDLOCK, HOLDLOCK) WHERE MigratedAt IS NULL AND Status <> {readyForMigrationDisplay} AND RdCode = {newRdCode} AND EntryNumberRange = {newEntryNumberRange}",
                        cancellationToken)));
                }

                // Canonical, globally-consistent lock ACQUISITION order (never submission order) - a
                // concurrent Save "swapping" the same two identities in opposite directions can then
                // never deadlock, since both transactions always take these same two locks in the
                // same order.
                foreach (var target in lockTargets.OrderBy(t => t.SortKey, StringComparer.Ordinal))
                {
                    await target.AcquireAsync();
                }

                // The lock(s) above are now held, but this DbContext may still hold pre-lock tracked
                // entities (including `anchor` itself) with values read before any lock existed -
                // clearing the tracker forces every read from this point on to be a genuinely fresh,
                // lock-protected read, never a cached pre-lock value.
                _context.ChangeTracker.Clear();
                anchor = await GetActiveRecordAsync(request.AnchorRecordId, cancellationToken);
                EnsureNotLockedByAnotherUser(anchor);

                // Re-validate inside the now-acquired lock window - something may have changed in the
                // gap between this method's FIRST validation, above, and the lock actually being held.
                snapshot = await ValidateWholeGroupEditingSnapshotAsync(request.AnchorRecordId, request.EditingSnapshotToken, cancellationToken);
                EnsureEditingSnapshotValid(snapshot);
            }

            var group = await GetEntryNumberGroupAsync(anchor, cancellationToken);
            var groupIds = group.Select(r => r.Id).ToHashSet();

            // Section 5 - runs AFTER both locks (above) are held and AFTER the re-validated,
            // lock-protected group fetch above, so this check itself can never go stale before
            // commit.
            if (destinationChanged && !string.IsNullOrWhiteSpace(newRdCode) && !string.IsNullOrWhiteSpace(newEntryNumberRange))
            {
                var destinationGroup = await GetGroupByIdentityAsync(newRdCode, newEntryNumberRange, cancellationToken);
                if (destinationGroup.Any(r => !groupIds.Contains(r.Id)))
                {
                    throw new BusinessValidationException(
                        $"RD Code '{newRdCode}' and Entry Number '{newEntryNumberRange}' already has other, unrelated Manual Validation submissions. Merging into an existing group is not yet supported and requires a business decision.");
                }
            }

            // Section 3 - physical member-level audit traceability: snapshot every group member's
            // relevant physical scalar fields BEFORE any mutation below, diffed against the same
            // snapshot taken AFTER all mutations (General Information, Title Record, and the
            // RdCode/RdName/MissingFieldsCsv housekeeping below) to produce member-level
            // OldValuesJson/NewValuesJson. Deliberately scoped to physical-row scalar fields only -
            // Supporting Document changes remain covered by the existing textual Remarks only, same
            // as STEP 11C shipped it.
            var beforeAudit = CaptureMemberAuditFields(group);

            var commonChanges = new List<string>();
            var newRdName = string.IsNullOrWhiteSpace(newRdCode)
                ? null
                : await _context.CodeLookups.AsNoTracking()
                    .Where(c => c.LookupType == CodeLookupTypes.RegistryOffice && c.Code == newRdCode)
                    .Select(c => c.Name)
                    .FirstOrDefaultAsync(cancellationToken);

            var preEditRdCode = anchor.RdCode;
            var preEditEntryNumberRange = anchor.EntryNumberRange;

            foreach (var r in group)
            {
                r.RdCode = newRdCode;
                r.EntryNumberRange = newEntryNumberRange;
                r.RdName = newRdName;
            }

            AddFieldChange(commonChanges, "RD Code", preEditRdCode, newRdCode);
            AddFieldChange(commonChanges, "Entry Number", preEditEntryNumberRange, newEntryNumberRange);

            if (anchor.Status == ManualValidationStatus.TargetRdNotIdentified && !string.IsNullOrWhiteSpace(newRdCode))
            {
                var originalStatus = anchor.Status;
                anchor.Status = ManualValidationStatus.IncompleteExtraction;
                AddFieldChange(commonChanges, "Status", originalStatus.ToString(), anchor.Status.ToString());
            }


            // Every submitted logical cluster's MemberRecordIds is matched against the SNAPSHOT's
            // own protected LogicalRecordMemberIdGroups baseline - see this method's own leading
            // comment. snapshotIndex (not submission order) also becomes this cluster's stable
            // "Title Record N" Action History label, matching the ordering the user actually saw
            // when the snapshot was issued, regardless of the order clusters happen to be submitted
            // in or how a concurrent edit elsewhere might otherwise reshuffle a live re-cluster.
            var snapshotGroups = snapshot.LogicalRecordMemberIdGroups
                .Select(g => new HashSet<int>(g))
                .ToList();
            var usedSnapshotGroupIndices = new HashSet<int>();
            var matchedClusters = new List<(int SnapshotIndex, ManualValidationLogicalTitleRecordSaveRequestDto Request)>();

            foreach (var logicalRequest in request.LogicalTitleRecords)
            {
                var submitted = new HashSet<int>(logicalRequest.MemberRecordIds);
                var snapshotIndex = snapshotGroups.FindIndex(g => g.SetEquals(submitted));
                if (submitted.Count == 0 || snapshotIndex < 0)
                {
                    throw new ConflictException("This Title Record's group membership no longer matches what was opened. Please refresh and try again.");
                }

                if (!usedSnapshotGroupIndices.Add(snapshotIndex))
                {
                    throw new BusinessValidationException("The same Title Record was submitted more than once in this Save.");
                }

                matchedClusters.Add((snapshotIndex, logicalRequest));
            }

            var logicalChanges = new List<string>();
            foreach (var (snapshotIndex, logicalRequest) in matchedClusters.OrderBy(x => x.SnapshotIndex))
            {
                var memberIds = snapshotGroups[snapshotIndex];
                var liveMembers = group.Where(r => memberIds.Contains(r.Id)).ToList();
                // Built directly from this Save's own snapshot-validated member set - sidesteps a
                // live BuildLogicalTitleRecords re-cluster entirely (see this method's own leading
                // comment), so a Title edit elsewhere in this same batch can never shift which
                // members THIS cluster's own drift/conflict comparison is based on.
                var serverCluster = BuildOneLogicalTitleRecord(liveMembers);
                var label = $"Title Record {snapshotIndex + 1}";

                // The PROTECTED original RD Code (from the snapshot baseline captured before this
                // Save began, never a live tracked-entity read) versus the RD Code actually being
                // persisted this Save - see ApplyLogicalTitleRecordChanges's own updated signature
                // comment. This is what correctly detects "RD Code changed" for Title Sequence
                // auto-clear purposes even when the tracked anchor's RdCode has already been mutated
                // above, and even when Title/TitleType themselves are unchanged for this cluster.
                ApplyLogicalTitleRecordChanges(group, serverCluster, logicalRequest, label, logicalChanges, originalRdCode, newRdCode ?? string.Empty);
            }

            var displayName = await _currentUserService.GetDisplayNameAsync(cancellationToken);
            foreach (var r in group)
            {
                r.MissingFieldsCsv = string.Join(',', ComputeMissingFields(r));
                r.UpdatedByUserId = _currentUserService.UserId;
                r.UpdatedByUsername = displayName;
                r.UpdatedAt = DateTime.UtcNow;
            }

            // Supporting Document Type/rename corrections - reused completely unchanged from
            // production SaveAsync (same combined pre-Save snapshot, same rollback bookkeeping).
            var changeDescriptionsByRecordId = new Dictionary<int, List<string>>();
            var touchedRecordIds = new HashSet<int>();
            var combined = BuildCombinedDocuments(group);

            if (!string.IsNullOrWhiteSpace(request.DocumentChangesJson))
            {
                var documentChanges = (JsonSerializer.Deserialize<List<DocumentChangeItemDto>>(request.DocumentChangesJson, JsonOptions) ?? [])
                    .Where(c => c.Index > 0 && !string.IsNullOrWhiteSpace(c.Code) && !string.IsNullOrWhiteSpace(c.Name))
                    .ToList();

                if (documentChanges.Count > 0)
                {
                    ApplyDocumentTypeChanges(anchor, group, combined, documentChanges, renamesToRollBack, changeDescriptionsByRecordId, touchedRecordIds);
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

            // ONE combined RecordHistory row for the whole Save - common (General Information)
            // changes first, then every logical Title Record's own changes (stable snapshot order),
            // then every physical member's own Supporting Document changes (ascending Id) - same
            // "common first, then per-row in ascending Id order" convention production SaveAsync's
            // own Remarks assembly already uses.
            var combinedChanges = new List<string>(commonChanges);
            combinedChanges.AddRange(logicalChanges);
            foreach (var r in group)
            {
                if (changeDescriptionsByRecordId.TryGetValue(r.Id, out var list))
                {
                    combinedChanges.AddRange(list);
                }
            }

            // Section 3 - the AFTER half of the member-level audit diff, taken once every mutation
            // above (General Information, Title Record, MissingFieldsCsv housekeeping) has been
            // applied but BEFORE SaveChangesAsync, then diffed against `beforeAudit` captured above.
            // Never includes TitleSequenceRetrievalToken/EditingSnapshotToken values - those aren't
            // part of the diffed scalar field set at all.
            var afterAudit = CaptureMemberAuditFields(group);
            var (oldValuesJson, newValuesJson) = BuildMemberAuditDiff(beforeAudit, afterAudit);

            remarks = BuildChangeRemarks(combinedChanges);
            _context.RecordHistory.Add(new RecordHistory
            {
                TableName = RecordHistoryTables.ManualValidationRequests,
                RecordId = anchor.Id,
                RefNo = anchor.RequestNumber,
                Action = RemarkAction.Saved.ToString(),
                Remarks = remarks,
                OldValuesJson = oldValuesJson,
                NewValuesJson = newValuesJson,
                ByUserId = _currentUserService.UserId,
                ByUsername = displayName ?? "system",
                CreatedAt = DateTime.UtcNow,
            });

            await _context.SaveChangesAsync(cancellationToken);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            // Section 4 - once SaveChangesAsync and (if applicable) the transaction commit above have
            // both succeeded, the Save itself is DONE and irreversible from here on - this flag is
            // what tells the catch block below never to attempt a rollback of an already-committed
            // transaction.
            committed = true;
        }
        catch
        {
            // Section 4 - each rollback attempt is isolated in its own try/catch so a failure
            // restoring one file can never mask the ORIGINAL failure reason, and every failed path is
            // collected so it can be reported rather than silently dropped.
            var failedRollbackPaths = new List<string>();
            foreach (var rollback in renamesToRollBack)
            {
                try
                {
                    if (System.IO.File.Exists(rollback.NewPath))
                    {
                        System.IO.File.Move(rollback.NewPath, rollback.OriginalPath);
                    }
                }
                catch (Exception rollbackEx)
                {
                    _logger.LogError(rollbackEx,
                        "Failed to roll back renamed Manual Validation supporting document file {NewPath} to {OriginalPath} after a failed unified Save.",
                        rollback.NewPath, rollback.OriginalPath);
                    failedRollbackPaths.Add(rollback.OriginalPath);
                }
            }

            // Section 4 - EF Core does NOT automatically revert in-memory property mutations on a
            // failed SaveChangesAsync; without this, a caller that reuses this same service/DbContext
            // instance for a later, unrelated Save could silently carry this failed attempt's stale,
            // partially-applied mutations into that later SaveChangesAsync call.
            _context.ChangeTracker.Clear();

            if (transaction != null && !committed)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            if (failedRollbackPaths.Count > 0)
            {
                throw new BusinessValidationException(
                    $"The Save failed and no changes were committed to the database, but the following supporting document file(s) could not be restored to their original name/location and require manual cleanup: {string.Join(", ", failedRollbackPaths)}.");
            }

            throw;
        }
        finally
        {
            if (transaction != null)
            {
                await transaction.DisposeAsync();
            }
        }

        // Section 4/6 - everything from here on only runs after a fully committed Save (the inner
        // try/catch above either returned normally with `committed == true`, or threw and this line
        // is never reached). There is nothing left to roll back - the transaction, if any, is already
        // committed and disposed above - so a failure in this stage is a RESPONSE-GENERATION failure
        // only, never mistakenly reported as the Save itself having failed/rolled back.
        //
        // Section 6 - reuses MintEditingSnapshot directly against this SAME freshly-fetched
        // `refreshedGroup`, rather than calling CreateWholeGroupEditingSnapshotAsync (which would
        // issue its own, separate query), so the refreshed Detail model, the refreshed
        // LogicalTitleRecords, and the new snapshot's own protected membership are all guaranteed to
        // describe the exact same committed state - none of the three can race a concurrent insert
        // relative to one another.
        try
        {
            var refreshedGroup = await GetEntryNumberGroupAsync(anchor, cancellationToken);
            var detail = MapToDetail(anchor, refreshedGroup);
            var refreshedLogicalRecords = BuildLogicalTitleRecords(refreshedGroup);
            var newSnapshot = MintEditingSnapshot(anchor, refreshedGroup);

            return new ManualValidationUnifiedSaveResult(detail, refreshedLogicalRecords, newSnapshot, remarks);
        }
        catch (Exception ex)
        {
            throw new BusinessValidationException(
                $"The Save completed successfully and your changes were committed to the database, but preparing the refreshed response failed: {ex.Message}. Please refresh the page to see your saved changes.");
        }
    }

    // Section 3 - the scalar, physical-row fields a member-level audit diff is computed over. Never
    // includes TitleSequenceRetrievalToken/EditingSnapshotToken or any other protected editing token.
    private sealed record ManualValidationMemberAuditFields(
        string? Title,
        string? TitleType,
        string? Plan,
        string? Block,
        string? Lot,
        string? TitleSequence,
        string? RdCode,
        string? EntryNumberRange,
        string? RdName);

    private static Dictionary<int, ManualValidationMemberAuditFields> CaptureMemberAuditFields(List<ManualValidationRequest> group) =>
        group.ToDictionary(r => r.Id, r => new ManualValidationMemberAuditFields(
            r.Title, r.TitleType?.ToString(), r.Plan, r.Block, r.Lot, r.TitleSequence, r.RdCode, r.EntryNumberRange, r.RdName));

    // Section 3 - diffs a per-member BEFORE/AFTER audit snapshot and serializes only the records and
    // fields that actually changed into compact JSON arrays (e.g. [{"recordId":101,"plan":"100"}] /
    // [{"recordId":101,"plan":"100, 300"}]), scoped to physical-row scalar fields only. Returns
    // (null, null) when nothing in this diffed field set changed for any member - RecordHistory's own
    // OldValuesJson/NewValuesJson columns have no HasMaxLength configured (confirmed via
    // RecordHistoryConfiguration.cs - unbounded nvarchar(max)), so no truncation risk exists here.
    private static (string? OldValuesJson, string? NewValuesJson) BuildMemberAuditDiff(
        Dictionary<int, ManualValidationMemberAuditFields> before,
        Dictionary<int, ManualValidationMemberAuditFields> after)
    {
        var oldEntries = new List<Dictionary<string, object?>>();
        var newEntries = new List<Dictionary<string, object?>>();

        foreach (var (recordId, beforeFields) in before)
        {
            if (!after.TryGetValue(recordId, out var afterFields))
            {
                continue;
            }

            var oldChanged = new Dictionary<string, object?>();
            var newChanged = new Dictionary<string, object?>();

            void Compare(string field, string? oldValue, string? newValue)
            {
                if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                {
                    oldChanged[field] = oldValue;
                    newChanged[field] = newValue;
                }
            }

            Compare("title", beforeFields.Title, afterFields.Title);
            Compare("titleType", beforeFields.TitleType, afterFields.TitleType);
            Compare("plan", beforeFields.Plan, afterFields.Plan);
            Compare("block", beforeFields.Block, afterFields.Block);
            Compare("lot", beforeFields.Lot, afterFields.Lot);
            Compare("titleSequence", beforeFields.TitleSequence, afterFields.TitleSequence);
            Compare("rdCode", beforeFields.RdCode, afterFields.RdCode);
            Compare("entryNumberRange", beforeFields.EntryNumberRange, afterFields.EntryNumberRange);
            Compare("rdName", beforeFields.RdName, afterFields.RdName);

            if (oldChanged.Count > 0)
            {
                oldChanged["recordId"] = recordId;
                newChanged["recordId"] = recordId;
                oldEntries.Add(oldChanged);
                newEntries.Add(newChanged);
            }
        }

        if (oldEntries.Count == 0)
        {
            return (null, null);
        }

        return (JsonSerializer.Serialize(oldEntries, JsonOptions), JsonSerializer.Serialize(newEntries, JsonOptions));
    }

    // Maps a snapshot validation failure to the same two exception types every other STEP in this
    // file already uses for this exact distinction: an invalid/expired/tampered TOKEN is a
    // BusinessValidationException (same convention as UnprotectRetrievalContext/
    // UnprotectEditingSnapshotContext's own "please refresh" messages); anything else (anchor/user/
    // membership/document-mapping/document-state mismatch) is a ConflictException, since the
    // snapshot itself was genuine but what it describes is no longer current.
    private static void EnsureEditingSnapshotValid(WholeGroupEditingSnapshotValidationResult snapshot)
    {
        if (snapshot.IsValid)
        {
            return;
        }

        if (snapshot.FailureReason == WholeGroupEditingSnapshotFailureReason.InvalidOrExpiredToken)
        {
            throw new BusinessValidationException(snapshot.Message ?? "Your editing snapshot has expired or is invalid. Please refresh and try again.");
        }

        throw new ConflictException(snapshot.Message ?? "This Entry Number group has changed since you opened it. Please refresh and try again.");
    }

    // STEP 3 (2026-12-22, Logical Title Record Identity and Title Sequence Retrieval), CORRECTED
    // by STEP 3A (2026-12-22, Correct Logical Title Sequence Retrieval and Save Behaviour) - the
    // consolidated-model counterpart of the old single-record Retrieve Title Sequence flow (removed
    // in STEP 11G.1; exposed on IManualValidationService and the controller since STEP 11D/11E).
    // Reuses the EXACT SAME external request/response contract
    // (SdTitleSequenceRequest/SdTitleSequenceResult, TitleSequenceCandidateDto) - RD Code + Title
    // Number + Title Type only, never Plan/Block/Lot - and performs exactly ONE external call per
    // retrieval, for the cluster as a whole rather than once per physical member.
    //
    // STEP 3A Section 1 fix - Title Number and Title Type are now taken from request.Title/
    // request.TitleType (the user's CURRENT, possibly just-edited, on-screen values), never from
    // the server's own persisted cluster identity as Step 3 originally did - that broke the
    // existing "edit Title Number/Type, then retrieve against the NEW value before Save" workflow.
    // Logical MEMBERSHIP is still validated separately against the server's own persisted
    // RdCode/EntryNumberRange group (never rediscovered from the edited Title Number) - exactly as
    // Step 3 already did, and exactly as Section 1 requires it to continue doing.
    //
    // Returns the dedicated ManualValidationLogicalTitleSequenceDto carrying a minted
    // RetrievalToken - a server-signed, time-limited context
    // (Data Protection) binding this retrieval's member set, RdCode/Title/TitleType actually used,
    // the resolved (or, if ambiguous, candidate) sequence(s), and the current user - which
    // ApplyLogicalTitleRecordChanges (and, for an ambiguous result,
    // SelectTitleSequenceForLogicalTitleRecordAsync) re-validates before trusting any
    // submitted Title Sequence value (see ApplyLogicalTitleRecordChanges's own comment for
    // why). Never persists anything - same non-persisting contract the old single-record
    // Retrieve Title Sequence flow had (2026-12-18 fix, preserved here).
    public async Task<ManualValidationLogicalTitleSequenceDto> RetrieveTitleSequenceForLogicalTitleRecordAsync(ManualValidationLogicalTitleRecordRetrieveSequenceRequestDto request, CancellationToken cancellationToken = default)
    {
        // STEP 11D (2026-12-23) - the protected editing context (Step 11B snapshot) is validated
        // FIRST, as an ADDITIONAL gate alongside this method's own pre-existing live-re-cluster
        // check just below - neither replaces the other. "Original logical membership" here means
        // the submitted MemberRecordIds must exactly match one of the SNAPSHOT's own protected
        // LogicalRecordMemberIdGroups baselines (the same comparison the unified Save itself makes),
        // not merely a live re-cluster, which could itself have silently shifted since the snapshot
        // was issued.
        var snapshot = await ValidateWholeGroupEditingSnapshotAsync(request.AnchorRecordId, request.EditingSnapshotToken, cancellationToken);
        EnsureEditingSnapshotValid(snapshot);

        var snapshotSubmittedIds = new HashSet<int>(request.MemberRecordIds);
        if (snapshotSubmittedIds.Count == 0 || !snapshot.LogicalRecordMemberIdGroups.Any(g => new HashSet<int>(g).SetEquals(snapshotSubmittedIds)))
        {
            throw new ConflictException("This Title Record's group membership no longer matches what was opened. Please refresh and try again.");
        }

        var anchor = await GetActiveRecordAsync(request.AnchorRecordId, cancellationToken);
        var group = await GetEntryNumberGroupAsync(anchor, cancellationToken);
        var currentLogicalRecords = BuildLogicalTitleRecords(group);
        var serverCluster = currentLogicalRecords.First(c => c.MemberRecordIds.Contains(request.AnchorRecordId));

        var submittedIds = new HashSet<int>(request.MemberRecordIds);
        var serverIds = new HashSet<int>(serverCluster.MemberRecordIds);
        if (submittedIds.Count == 0 || !submittedIds.SetEquals(serverIds))
        {
            throw new ConflictException("This Title Record's group membership has changed since it was opened. Please refresh and try again.");
        }

        var rdCode = request.RdCode?.Trim() ?? string.Empty;
        var titleNo = request.Title?.Trim() ?? string.Empty;
        var titleType = request.TitleType?.Trim() ?? string.Empty;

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
                "GetTitleSequence failed for logical Title Record (AnchorRecordId {AnchorRecordId}), RdCode {RdCode}, TitleNo {TitleNo}: {Error}",
                request.AnchorRecordId, rdCode, titleNo, result.ErrorMessage);
            throw new NotFoundException(result.ErrorMessage ?? "No Title Sequence record was found.");
        }

        if (result.Results.Count == 0)
        {
            throw new NotFoundException("No Title Sequence record was found.");
        }

        var userId = _currentUserService.UserId;

        if (result.Results.Count == 1)
        {
            var sequence = result.Results[0].TitleSeq.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var confirmedContext = new TitleSequenceRetrievalContext
            {
                MemberRecordIds = request.MemberRecordIds.ToList(),
                RdCode = rdCode,
                Title = titleNo,
                TitleType = titleType,
                Sequence = sequence,
                UserId = userId,
            };

            return new ManualValidationLogicalTitleSequenceDto
            {
                Sequence = sequence,
                RetrievalToken = ProtectRetrievalContext(confirmedContext),
            };
        }

        var candidates = result.Results.Select(x => new TitleSequenceCandidateDto
        {
            RdCode = x.RdCode,
            Title = x.TitleNo ?? titleNo,
            TitleType = x.TitleType ?? titleType,
            Pbl = x.Pbl,
            Sequence = x.TitleSeq.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).ToArray();

        var pendingContext = new TitleSequenceRetrievalContext
        {
            MemberRecordIds = request.MemberRecordIds.ToList(),
            RdCode = rdCode,
            Title = titleNo,
            TitleType = titleType,
            CandidateSequences = candidates.Select(c => c.Sequence).ToList(),
            UserId = userId,
        };

        return new ManualValidationLogicalTitleSequenceDto
        {
            IsAmbiguous = true,
            Candidates = candidates,
            RetrievalToken = ProtectRetrievalContext(pendingContext),
        };
    }

    // STEP 3A (2026-12-22) - Selecting a candidate from the "Repeating Title Number" picker, for a
    // consolidated Title Record - the counterpart of the old single-record Select Title Sequence
    // flow (removed in STEP 11G.1). Accepts the PENDING
    // token minted by the ambiguous-result branch of RetrieveTitleSequenceForLogicalTitleRecordAsync
    // above, plus the user's chosen sequence, and validates: membership still matches the live
    // cluster (same check every other method here performs); the token belongs to the current user
    // and this same member set; and the chosen value is literally one of the token's own embedded
    // candidate sequences (never an arbitrary/fabricated value - Section 3's "repeating-picker
    // selections must correspond to genuinely-returned candidates"). Never persists - returns a new
    // CONFIRMED token (same RdCode/Title/TitleType/user, now with the chosen Sequence) for the
    // caller to carry into ApplyLogicalTitleRecordChanges, exactly like the single-match
    // Retrieve path already does.
    public async Task<ManualValidationLogicalTitleSequenceDto> SelectTitleSequenceForLogicalTitleRecordAsync(int anchorRecordId, IReadOnlyList<int> memberRecordIds, string editingSnapshotToken, string pendingToken, string selectedSequence, CancellationToken cancellationToken = default)
    {
        // STEP 11D (2026-12-23) - same additional protected-editing-context gate as
        // RetrieveTitleSequenceForLogicalTitleRecordAsync's own leading comment explains - never a
        // replacement for the live-re-cluster membership check just below.
        var snapshot = await ValidateWholeGroupEditingSnapshotAsync(anchorRecordId, editingSnapshotToken, cancellationToken);
        EnsureEditingSnapshotValid(snapshot);

        var snapshotSubmittedIds = new HashSet<int>(memberRecordIds);
        if (snapshotSubmittedIds.Count == 0 || !snapshot.LogicalRecordMemberIdGroups.Any(g => new HashSet<int>(g).SetEquals(snapshotSubmittedIds)))
        {
            throw new ConflictException("This Title Record's group membership no longer matches what was opened. Please refresh and try again.");
        }

        var anchor = await GetActiveRecordAsync(anchorRecordId, cancellationToken);
        var group = await GetEntryNumberGroupAsync(anchor, cancellationToken);
        var currentLogicalRecords = BuildLogicalTitleRecords(group);
        var serverCluster = currentLogicalRecords.First(c => c.MemberRecordIds.Contains(anchorRecordId));

        var submittedIds = new HashSet<int>(memberRecordIds);
        var serverIds = new HashSet<int>(serverCluster.MemberRecordIds);
        if (submittedIds.Count == 0 || !submittedIds.SetEquals(serverIds))
        {
            throw new ConflictException("This Title Record's group membership has changed since it was opened. Please refresh and try again.");
        }

        var pendingContext = UnprotectRetrievalContext(pendingToken);

        var tokenMemberIds = new HashSet<int>(pendingContext.MemberRecordIds);
        if (pendingContext.MemberRecordIds.Count == 0 || !tokenMemberIds.SetEquals(serverIds))
        {
            throw new BusinessValidationException("Your Title Sequence retrieval no longer matches this Title Record's membership. Please retrieve it again.");
        }

        if (pendingContext.UserId != _currentUserService.UserId)
        {
            throw new BusinessValidationException("Your Title Sequence retrieval could not be verified. Please retrieve it again.");
        }

        var chosenSequence = selectedSequence?.Trim() ?? string.Empty;
        if (pendingContext.CandidateSequences == null || !pendingContext.CandidateSequences.Contains(chosenSequence, StringComparer.Ordinal))
        {
            throw new BusinessValidationException("The selected Title Sequence does not match any of the retrieved candidates. Please retrieve again.");
        }

        var confirmedContext = new TitleSequenceRetrievalContext
        {
            MemberRecordIds = pendingContext.MemberRecordIds,
            RdCode = pendingContext.RdCode,
            Title = pendingContext.Title,
            TitleType = pendingContext.TitleType,
            Sequence = chosenSequence,
            UserId = pendingContext.UserId,
        };

        return new ManualValidationLogicalTitleSequenceDto
        {
            Sequence = chosenSequence,
            RetrievalToken = ProtectRetrievalContext(confirmedContext),
        };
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

// Outcome of one ApplyLogicalTitleRecordChanges call (Step 2, 2026-12-22) - mirrors
// SplitValuePreparationResult's placement (a small result type living beside the service it
// belongs to, not in Models/Dtos, since it is not yet consumed outside this file).
// UpdatedMemberRecordIds is empty when nothing actually changed (a true no-op Save); the
// per-field *Changed flags are forward-looking only - Step 4 (Action History) will use them to
// build its change descriptions instead of recomputing the same diff a second time.
public sealed record LogicalTitleRecordSaveResult(
    IReadOnlyList<int> UpdatedMemberRecordIds,
    bool TitleChanged,
    bool TitleTypeChanged,
    bool PlanChanged,
    bool BlockChanged,
    bool LotChanged,
    bool TitleSequenceChanged);

// Outcome of one ValidateLogicalTitleRecordsForReadyForMigrationPreviewAsync call (Step 6,
// 2026-12-22) - one entry per logical Title Record that has at least one incomplete physical
// member (ComputeMissingFields - unchanged); a fully-complete logical Title Record never appears.
public sealed record LogicalTitleRecordMissingFieldsResult(
    string Label,
    IReadOnlyList<int> MemberRecordIds,
    IReadOnlyList<string> AffectedRequestNumbers,
    IReadOnlyList<string> MissingFields,
    string Message);

// Outcome of one CreateWholeGroupEditingSnapshotAsync call (Step 11B, 2026-12-22) - the protected
// token itself, plus its issue/expiry timestamps purely for display/logging (the token's own
// expiration is independently enforced by ITimeLimitedDataProtector regardless of whether a
// caller even reads ExpiresAtUtc).
public sealed record WholeGroupEditingSnapshotResult(string Token, DateTime IssuedAtUtc, DateTime ExpiresAtUtc);

// Every way ValidateWholeGroupEditingSnapshotAsync can refuse a snapshot - kept as a distinct
// enum (rather than a bare bool) so a future caller (Step 11C) can show a tailored message per
// category, and so this step's own verification harness can assert on exactly WHY a given
// scenario was rejected, not just THAT it was.
public enum WholeGroupEditingSnapshotFailureReason
{
    None,
    InvalidOrExpiredToken,
    AnchorMismatch,
    UserMismatch,
    GroupMembershipChanged,
    DocumentMappingChanged,

    // STEP 11C (2026-12-22) - identity/position/ownership unchanged, but a document's own mutable
    // classification/rename state (or its full source path) drifted since the snapshot was issued -
    // see ValidateWholeGroupEditingSnapshotAsync's own documentsStateMatch check.
    DocumentStateChanged,
}

// Outcome of one ValidateWholeGroupEditingSnapshotAsync call. When IsValid, the remaining
// properties ARE the server's own authoritative baseline (sourced entirely from the protected
// token this method just verified, never from any value a caller supplied) - Step 11C's unified
// Save is expected to treat OriginalMemberValuesByRecordId as its one source of truth for
// "Original" field comparisons, never whatever a client-submitted Original* DTO field claims.
public sealed record WholeGroupEditingSnapshotValidationResult(
    bool IsValid,
    WholeGroupEditingSnapshotFailureReason FailureReason,
    string? Message,
    int AnchorRecordId,
    string? RdCode,
    string? EntryNumberRange,
    string? OriginalRdName,
    IReadOnlyList<int> MemberRecordIds,
    IReadOnlyList<IReadOnlyList<int>> LogicalRecordMemberIdGroups,
    IReadOnlyDictionary<int, ManualValidationTitleRecordDto> OriginalMemberValuesByRecordId)
{
    public static WholeGroupEditingSnapshotValidationResult Invalid(int anchorRecordId, WholeGroupEditingSnapshotFailureReason reason, string message) =>
        new(false, reason, message, anchorRecordId, null, null, null, Array.Empty<int>(), Array.Empty<IReadOnlyList<int>>(), new Dictionary<int, ManualValidationTitleRecordDto>());
}

// Outcome of one SaveManualValidationUnifiedAsync call (Step 11C, 2026-12-22) - the
// refreshed flat detail view (same shape MapToDetail/OpenForEditAsync already return), the same
// Save's refreshed CONSOLIDATED logical view (same shape GetLogicalTitleRecordsAsync already
// returns - a successful Save can itself change clustering, e.g. a Title Number correction that
// consolidates or splits logical records, so this is only ever meaningful AFTER the Save, never
// computed from stale pre-Save data), a freshly-minted editing snapshot for the caller's next edit
// session (the one just used is stale the instant this Save succeeds), and the exact Remarks text
// written to the single combined RecordHistory row, so a caller (or this step's own verification
// harness) can assert on it without a second database read.
public sealed record ManualValidationUnifiedSaveResult(
    ManualValidationDetailDto Detail,
    IReadOnlyList<ManualValidationLogicalTitleRecordDto> LogicalTitleRecords,
    WholeGroupEditingSnapshotResult NewEditingSnapshot,
    string Remarks);
