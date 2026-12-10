using System.Text.Json;
using DCT_SD.Configuration;
using DCT_SD.Helpers;
using DCT_SD.Models;
using DCT_SD.Models.Dtos.Dashboard;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace DCT_SD.Services;

// Aggregates existing per-RD data (OcrExtractionRecords, ManualValidationRequests,
// EmptyFolderRecords, FailedExtractionRecords, MigrationRecords/MigrationDocuments) into the
// two-row-per-RD (Folder / Images) statistics table the Dashboard displays. No new tables or
// columns - every count here is derived from data the app already tracks elsewhere.
public class DashboardService : IDashboardService
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<DashboardService> _logger;

    // STEP 5 safeguard (2026-12-09, client correction #5): process-lifetime, in-memory only -
    // logs a conflicting-legacy-parent warning ONCE per MigrationRecordId ever, not once per
    // Dashboard refresh (the page polls every ~20s). Resets on app pool recycle, which is
    // acceptable - this is a QA visibility aid, not an audit trail, and nothing is written to the
    // database (no schema change, no new table).
    private static readonly HashSet<int> _loggedConflictingLegacyParents = new();
    private static readonly object _loggedConflictingLegacyParentsLock = new();

    public DashboardService(ApplicationDbContext context, ILogger<DashboardService> logger)
    {
        _context = context;
        _logger = logger;
    }

    // STEP 1 correction (2026-12-09 Dashboard review) - Fetched Folder/Fetched Images ONLY.
    // Deliberately separate from the distinct-MigrationRecordId identity Steps 5-10 use for every
    // other post-creation Dashboard column (WIP/Ready for Migration/Migrated/Failed
    // Migration/Activated) - the old shared per-Title OCR-based FolderKey(int?, int) helper this
    // comment used to reference has since been fully removed (Step 10), its last reader
    // (Activated) now reusing migrationParentRows/folderMigrationOutcomes like the others.
    // OcrExtractionRecordId cannot be reused here:
    // confirmed against real production data (Entry 6000, RdCode 004) that one physical scanned
    // folder with 2 Titles produces 2 SEPARATE OcrExtractionRecords rows (different Ids/
    // OcrExtractionRecordId values) sharing the same FolderPath - using FolderKey's identity for
    // Fetched would keep the exact same over-counting bug this correction exists to fix.
    // FolderPath is the one field that genuinely identifies "the same physical folder on disk",
    // regardless of how many Title rows/fetch attempts/source tables reference it.

    // Normalizes a Windows/UNC path for identity comparison - trims whitespace, folds a forward
    // slash to the backslash convention these paths actually use, strips a trailing separator, and
    // case-folds (Windows file systems/shares are case-insensitive). Shared by both the Fetched
    // Folder (FolderPath) and Fetched Images (ImagePath) identity keys below. A blank/whitespace
    // input returns "" so callers can detect "no usable path" and fall back to a key that never
    // collapses with another such row, instead of treating every blank path as the same folder/image
    // (explicit requirement: never collapse unrelated records when a path is missing).
    private static string NormalizePathIdentity(string? path) =>
        string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : path.Trim().Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();

    // Fetched Folder's own identity key - combines OcrExtractionRecords, EmptyFolderRecords and
    // FailedExtractionRecords (the same 3 source tables the old row-count-sum used) under ONE
    // identity, so the SAME physical folder counts once even when it appears in more than one of
    // them (e.g. failed once, later succeeded) or produced multiple OcrExtractionRecords rows (one
    // per Title). `source`+`id` makes every "missing path" fallback key unique per row, so rows
    // with no FolderPath are never wrongly collapsed together just because they're all blank.
    private static string FetchedFolderKey(string source, int id, string? folderPath)
    {
        var normalized = NormalizePathIdentity(folderPath);
        return normalized.Length > 0 ? $"path:{normalized}" : $"missing:{source}:{id}";
    }

    // STEP 3 correction (2026-12-09 Dashboard review) - shared physical-folder identity for the
    // ManualValidationRequests-sourced columns (Ready for Migration / Manual Validation / Incomplete
    // Extraction). Corrects the same OcrExtractionRecordId-per-Title over-counting FolderKey has
    // (real production data, Entry 6000: 2 Titles from one scanned folder produced 2
    // OcrExtractionRecords rows, 2 different Ids, sharing one FolderPath), using FolderPath as the
    // primary identity instead (same NormalizePathIdentity convention as FetchedFolderKey above).
    // Adds one extra fallback tier FetchedFolderKey doesn't need: a ManualValidationRequest can
    // carry a real OcrExtractionRecordId link whose own linked OcrExtractionRecord.FolderPath is
    // unavailable/blank - falling straight to a per-record "self" key in that case would wrongly
    // treat 2 Titles sharing that one real OcrExtractionRecordId as 2 different folders, so
    // OcrExtractionRecordId itself is tried as a middle fallback tier before ever falling back to
    // the individual record's own identity (client requirement: ensure unrelated records are never
    // collapsed, but a record sharing a real, known link must not be wrongly split either).
    // Deliberately separate from FetchedFolderKey (Fetched Folder/Fetched Images, unaffected by
    // this change) - the old shared FolderKey(int?, int) helper this comment used to also
    // reference has since been fully removed (Step 10); Migrated/Failed Migration/WIP/Activated
    // all now use the distinct-MigrationRecordId identity instead.
    private static string ManualValidationFolderIdentity(string source, int id, int? ocrExtractionRecordId, string? folderPath)
    {
        var normalized = NormalizePathIdentity(folderPath);
        if (normalized.Length > 0)
        {
            return $"path:{normalized}";
        }

        return ocrExtractionRecordId.HasValue
            ? $"ocr:{ocrExtractionRecordId.Value}"
            : $"self:{source}:{id}";
    }

    // Minimal, Dashboard-local shape of one DocumentsJson entry - intentionally NOT
    // ManualValidationService's own (private) DocumentJsonItem type: that type carries legacy-key
    // reconciliation and fields (IsDuplicate, RenamedFileName, etc.) that belong to the Manual
    // Validation/Migration workflow, not to a Fetched count that must stay independent of later
    // Duplicate Resolution/Document Type correction changes (explicit requirement). System.Text.Json
    // ignores any JSON properties it doesn't declare, so this is safe against the real
    // DocumentsJson shape carrying more fields than just this one.
    private class FetchedImageJsonItem
    {
        public string? ImagePath { get; set; }
    }

    private static readonly JsonSerializerOptions FetchedImageJsonOptions = new(JsonSerializerDefaults.Web);

    // Fetched Images identity keys for ONE OcrExtractionRecords row.
    //
    // Verified against this app's own code (2026-12-09 review, no SQL executed): nothing anywhere
    // establishes or enforces "DocumentCount always equals DocumentsJson's own item count" -
    // OcrExtractionRecords is populated entirely by the external OCR/fetch pipeline (this app never
    // writes DocumentCount/DocumentsJson itself), and OcrExtractionStatus.PartiallyExtracted exists
    // specifically for a folder where something did not extract cleanly - consistent with (though
    // not confirmed to mean) DocumentCount reporting more images than DocumentsJson actually lists
    // for that row. KNOWN DATA LIMITATION: this cannot be confirmed without querying production data
    // directly (a read-only verification query can be run separately, by the user, outside this
    // change) - this method is written so that uncertainty is handled safely rather than guessed at:
    //
    //   - An item with a real, non-blank ImagePath becomes a "img:<normalized path>" key - this IS
    //     the identity that lets the SAME physical image dedupe correctly across sibling Title rows
    //     sharing one folder, while staying distinct from a different folder's same-named document
    //     (the full path differs between folders).
    //   - An item present in DocumentsJson but with a blank/missing ImagePath, or any image
    //     DocumentCount accounts for beyond what DocumentsJson actually lists (including when
    //     DocumentsJson is null/blank/malformed entirely), becomes a unique, NEVER-deduplicated key
    //     - still counted (never silently dropped), but never merged with any other document's
    //     count, since there is no path evidence to safely merge it on.
    private static List<string> ParseFetchedImageKeys(int ocrExtractionRecordId, int documentCount, string? documentsJson)
    {
        var keys = new List<string>();
        List<FetchedImageJsonItem>? items = null;

        if (!string.IsNullOrWhiteSpace(documentsJson))
        {
            try
            {
                items = JsonSerializer.Deserialize<List<FetchedImageJsonItem>>(documentsJson, FetchedImageJsonOptions);
            }
            catch (JsonException)
            {
                // Malformed DocumentsJson - handled as "no usable JSON" below, same as a null/blank
                // value; never thrown back to the Dashboard page.
                items = null;
            }
        }

        var accountedFor = 0;
        if (items is not null)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var normalized = NormalizePathIdentity(items[i].ImagePath);
                keys.Add(normalized.Length > 0 ? $"img:{normalized}" : $"unidentified:{ocrExtractionRecordId}:{i}");
            }

            accountedFor = items.Count;
        }

        var shortfall = documentCount - accountedFor;
        for (var i = 0; i < shortfall; i++)
        {
            keys.Add($"shortfall:{ocrExtractionRecordId}:{i}");
        }

        return keys;
    }

    public async Task<DashboardStatsDto> GetStatsAsync(string? rdCode, int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        // Ascending by RD Code (not Name) - per the Dashboard spec's explicit sort requirement.
        var registryOffices = await _context.CodeLookups.AsNoTracking()
            .Where(c => c.LookupType == CodeLookupTypes.RegistryOffice && c.IsActive)
            .OrderBy(c => c.Code)
            .Select(c => new { c.Code, c.Name })
            .ToListAsync(cancellationToken);

        // Pulls only the columns the Fetched Folder/Fetched Images corrections need from
        // OcrExtractionRecords in ONE query (reused below for both), instead of two separate
        // GroupBy/Count round trips the old ocrCounts/ocrDocumentCounts dictionaries used to make.
        var ocrFolderAndDocRows = await _context.OcrExtractionRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .Select(r => new { r.Id, RdCode = r.RdCode!, r.FolderPath, r.DocumentCount, r.DocumentsJson })
            .ToListAsync(cancellationToken);

        var emptyFolderCounts = await _context.EmptyFolderRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .GroupBy(r => r.RdCode!)
            .Select(g => new { RdCode = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.RdCode, g => g.Count, cancellationToken);

        // Only FolderPath/Id are needed here (for the Fetched Folder identity below) - the Empty
        // Folders DASHBOARD COLUMN itself still comes exclusively from emptyFolderCounts above,
        // unchanged.
        var emptyFolderPathRows = await _context.EmptyFolderRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .Select(r => new { r.Id, RdCode = r.RdCode!, r.FolderPath })
            .ToListAsync(cancellationToken);

        var failedExtractionPathRows = await _context.FailedExtractionRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .Select(r => new { r.Id, RdCode = r.RdCode!, r.FolderPath })
            .ToListAsync(cancellationToken);

        // Fetched Folder (STEP 1 correction) - distinct physical folders per RD, combining all 3
        // source tables under FetchedFolderKey (FolderPath-based, see that helper's own comment).
        var fetchedFolderCounts = ocrFolderAndDocRows.Select(r => (r.RdCode, Key: FetchedFolderKey("ocr", r.Id, r.FolderPath)))
            .Concat(emptyFolderPathRows.Select(r => (r.RdCode, Key: FetchedFolderKey("empty", r.Id, r.FolderPath))))
            .Concat(failedExtractionPathRows.Select(r => (r.RdCode, Key: FetchedFolderKey("failed", r.Id, r.FolderPath))))
            .GroupBy(r => r.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count());

        // Fetched Images (STEP 1 correction) - distinct original images per RD, from
        // OcrExtractionRecords.DocumentsJson only (never EmptyFolderRecords/FailedExtractionRecords
        // - neither carries document content; never MigrationDocuments - Fetched must stay
        // independent of migration/duplicate-resolution status, see ParseFetchedImageKeys' own
        // comment for the DocumentCount vs DocumentsJson limitation this works around safely).
        var fetchedImageCounts = ocrFolderAndDocRows
            .SelectMany(r => ParseFetchedImageKeys(r.Id, r.DocumentCount, r.DocumentsJson).Select(key => (r.RdCode, Key: key)))
            .GroupBy(r => r.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count());

        // ManualValidationStatus is a 3-way partition (every row is in exactly one) that lines
        // up with 3 dashboard columns: IncompleteExtraction -> "Incomplete Extraction",
        // TargetRdNotIdentified -> "Manual Validation" (still needs manual work before it can be
        // readied), ReadyForMigration -> "Ready for Migration".
        //
        // MigratedAt == null (2026-12-05 Dashboard spec review): Status itself never changes once
        // a folder reaches ReadyForMigration - MigratedAt is the only signal that a folder's
        // migration has since actually completed (set by MigrationService once it finishes with
        // it). Without this filter, every folder ever ready for migration would keep counting here
        // forever, on top of whatever its real current Migrated/Failed Migration status is -
        // ManualValidationService's own listing already filters on this same field for the same
        // reason (BuildSearchQuery's base query), this mirrors that.
        //
        // Counted per DISTINCT PHYSICAL FOLDER, not per ManualValidationRequest row (client-
        // confirmed, 2026-12-05): a folder with multiple Titles must only count once per status,
        // never once per Title. One folder CAN contribute to more than one status column if its
        // Titles disagree - no priority order between statuses is applied (client-confirmed: do not
        // invent one) - and this is explicitly preserved across independent submissions/fetch
        // attempts too, not just sibling Titles within one submission (STEP 3 client requirement:
        // never suppress an unresolved request just because another submission from the same
        // physical folder has since migrated).
        //
        // STEP 3 correction (2026-12-09): identity switched from FolderKey (OcrExtractionRecordId-
        // based) to ManualValidationFolderIdentity (FolderPath-based, see that helper's own
        // comment) for all 3 of Ready for Migration / Manual Validation / Incomplete Extraction
        // together - client-authorized as a shared identity correction. The STATUS FILTERING rules
        // (which Status value lands in which bucket) are unchanged.
        var mvRows = await _context.ManualValidationRequests.AsNoTracking()
            .Where(r => r.RdCode != null && r.MigratedAt == null)
            .Select(r => new
            {
                RdCode = r.RdCode!,
                r.Status,
                r.Id,
                r.OcrExtractionRecordId,
                r.RequestNumber,
                r.EntryNumberRange,
                OwnFolderPath = r.OcrExtractionRecord != null ? r.OcrExtractionRecord.FolderPath : null,
            })
            .ToListAsync(cancellationToken);

        var mvRowsWithKey = mvRows
            .Select(r => new
            {
                r.RdCode,
                r.Status,
                r.RequestNumber,
                r.EntryNumberRange,
                Key = ManualValidationFolderIdentity("mv", r.Id, r.OcrExtractionRecordId, r.OwnFolderPath),
            })
            .ToList();

        // Still serves Manual Validation unchanged (single source, status filter untouched, only
        // the identity above corrected). Incomplete Extraction is NOT read from this - see
        // incompleteExtractionCounts below. Ready for Migration is NOT read from this either as of
        // STEP 5 - see readyForMigrationCounts further below: RequestNumber is unique PER ROW
        // (ManualValidationRequestConfiguration.cs - unique index on RequestNumber alone), so a
        // folder-level distinct count here can no longer tell "already fully prepared, now sitting
        // at MigrationRecord-level Pending/Processing/Completed/Failed" apart from "genuinely never
        // attempted" - that distinction requires reading MigrationRecords/MigrationRecordTitles
        // directly, which mvStatusCounts alone cannot see.
        var mvStatusCounts = mvRowsWithKey
            .GroupBy(r => new { r.RdCode, r.Status })
            .Select(g => new { g.Key.RdCode, g.Key.Status, Count = g.Select(r => r.Key).Distinct().Count() })
            .ToList();

        // Incomplete Extraction's SECOND source (STEP 3 client-approved correction): a
        // PartiallyExtracted OcrExtractionRecords row that never got a ManualValidationRequest at
        // all was previously invisible from every status column except Fetched. Excluded here if it
        // already has ANY MigrationRecordTitles referencing it (client requirement: never count a
        // record that has already progressed through another migration path, however it got there -
        // OcrAutoMigrationHostedService's own eligibility query only ever claims
        // ExtractionStatus == FullyExtracted, never PartiallyExtracted, so this is an extra safety
        // check, not an expected everyday case).
        var lonePartialExtractionRows = await _context.OcrExtractionRecords.AsNoTracking()
            .Where(o => o.RdCode != null
                && o.ExtractionStatus == OcrExtractionStatus.PartiallyExtracted
                && !o.ManualValidationRequests.Any()
                && !_context.MigrationRecordTitles.Any(t => t.OcrExtractionRecordId == o.Id))
            .Select(o => new { RdCode = o.RdCode!, o.Id, o.FolderPath })
            .ToListAsync(cancellationToken);

        // Client correction: combine the RAW per-row identity keys from both sources into ONE set
        // first, then count distinct ONCE per RD - never mvStatusCounts' own IncompleteExtraction
        // number added to a separately-counted total (which would double count a folder present in
        // both sources - verified below, "same folder in both IE sources" scenario).
        var incompleteExtractionCounts = mvRowsWithKey
            .Where(r => r.Status == ManualValidationStatus.IncompleteExtraction)
            .Select(r => new { r.RdCode, r.Key })
            .Concat(lonePartialExtractionRows.Select(o => new { o.RdCode, Key = ManualValidationFolderIdentity("ocr-partial", o.Id, null, o.FolderPath) }))
            .GroupBy(r => r.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Key).Distinct().Count());

        // STEP 5 correction (2026-12-09 Dashboard review) - Ready for Migration, 2 independent
        // sources added together, never blended per-request:
        //
        // SOURCE A - outstanding Manual Validation work: a ManualValidationRequest row (one row =
        // one Title, RequestNumber is unique PER ROW - ManualValidationRequestConfiguration's own
        // unique index on RequestNumber confirms this, NOT shared across sibling Titles of one
        // physical submission) still has at least one of its own expected split EntryNumberRange
        // values with no MigrationRecordTitle yet. Evaluated and deduplicated by
        // ManualValidationFolderIdentity ACROSS THE WHOLE RD, never grouped by RequestNumber (a
        // folder with 2 Titles, 2 different RequestNumbers, both still fully unprepared, counts
        // once here, not twice).
        var rfmRows = mvRowsWithKey.Where(r => r.Status == ManualValidationStatus.ReadyForMigration).ToList();
        var rfmRequestNumbers = rfmRows.Select(r => r.RequestNumber).Distinct().ToList();

        // Mirrors ManualValidationService's OWN existing "already prepared?" check exactly
        // (ProcessReadyForMigrationBatchAsync/CreateMigrationRecordsForOcrExtractionGroupAsync,
        // both: (RequestNumber, RangeEntryNumber ?? string.Empty), default/ordinal string equality,
        // no extra trimming/casing) - not a new, wider rule. TitleSequence is deliberately NOT part
        // of this tuple, matching that existing code precisely: RequestNumber alone already pins
        // one specific Title/TitleSequence (per its own DB-enforced uniqueness), so adding
        // TitleSequence here would only duplicate what RequestNumber already guarantees.
        var existingCombosForRfm = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => rfmRequestNumbers.Contains(t.RequestNumber))
            .Select(t => new { t.RequestNumber, t.RangeEntryNumber })
            .ToListAsync(cancellationToken))
            .Select(e => (e.RequestNumber, RangeValue: e.RangeEntryNumber ?? string.Empty))
            .ToHashSet();

        // EntryNumberCsvParser.Split is reused as-is (same call, same null/blank fallback, same
        // comma-trim-dedupe behavior) - never reimplemented - so a blank/duplicate/invalid
        // EntryNumberRange is evaluated with EXACTLY the same expected-split-value set the real
        // migration preparation code itself would use for that same row, including its own
        // fallback of treating an unsplittable value as one single expected value. Nothing here
        // invents a new migration rule; every parsed value (even a de-duped or fallback one)
        // participates in the Any() check below, so a genuinely outstanding row is never silently
        // skipped.
        var outstandingFolderCounts = rfmRows
            .Where(r => EntryNumberCsvParser.Split(r.EntryNumberRange)
                .Select(v => v ?? string.Empty)
                .Any(v => !existingCombosForRfm.Contains((r.RequestNumber, v))))
            .GroupBy(r => r.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Key).Distinct().Count());

        // SOURCE B - prepared migration parents, Manual Migration and Auto Migration alike: read
        // directly from MigrationRecords, scoped ONLY by RdCode - never through
        // ManualValidationRequests/RequestNumber at all, so an Auto Migration parent (which never
        // has a ManualValidationRequest/RequestNumber counterpart - confirmed via
        // CreateMigrationRecordsForOcrExtractionGroupAsync, its TitleSubmission.RdCode/RequestNumber
        // come straight from the OcrExtractionRecord) is still included. Deduplicated by
        // MigrationRecord.Id ACROSS THE WHOLE RD (never within a RequestNumber group - one
        // MigrationRecord can legitimately hold MigrationRecordTitle rows from several DIFFERENT
        // RequestNumbers, confirmed in ManualValidationService's own batching code, which groups
        // strictly by split rangeValue, not by RequestNumber - counting per RequestNumber group
        // first and adding would double count that shared parent).
        // TargetSystemActivationStatus added (Step 10, 2026-12-09 Dashboard review) - same query,
        // one extra projected column, no new DB round trip.
        var migrationParentRows = await _context.MigrationRecords.AsNoTracking()
            .Where(m => m.RdCode != null)
            .Select(m => new { m.Id, RdCode = m.RdCode!, m.ProcessingStatus, m.SdStatus, m.TargetSystemValidation, m.TargetSystemActivationStatus })
            .ToListAsync(cancellationToken);

        // Legacy per-title status (MigrationRecordTitle.MigrationStatus) is only ever consulted
        // below when ProcessingStatus was never stamped at all (pre-redesign rows) - ConsolidatedMigrationStatus
        // itself already encodes that precedence. A parent with zero title rows, or none matching,
        // simply yields an empty list via GetValueOrDefault below - never a guess, never a crash.
        var legacyStatusesByParent = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.MigrationRecord.RdCode != null && t.MigrationRecord.ProcessingStatus == null)
            .Select(t => new { t.MigrationRecordId, t.MigrationStatus })
            .ToListAsync(cancellationToken))
            .GroupBy(t => t.MigrationRecordId)
            .ToDictionary(g => g.Key, g => g.Select(t => t.MigrationStatus).Distinct().ToList());

        // Client correction (#5): log a genuinely conflicting legacy parent for QA ONCE per
        // MigrationRecordId ever (see _loggedConflictingLegacyParents above), not once per
        // Dashboard refresh. Never resolved automatically, never written back - this is visibility
        // only, no historical data is modified.
        foreach (var (migrationRecordId, statuses) in legacyStatusesByParent)
        {
            if (statuses.Count <= 1)
            {
                continue;
            }

            bool shouldLog;
            lock (_loggedConflictingLegacyParentsLock)
            {
                shouldLog = _loggedConflictingLegacyParents.Add(migrationRecordId);
            }

            if (shouldLog)
            {
                _logger.LogWarning(
                    "Dashboard Ready for Migration: legacy MigrationRecord {MigrationRecordId} has conflicting title-level MigrationStatus values [{Statuses}] - review for QA.",
                    migrationRecordId,
                    string.Join(", ", statuses));
            }
        }

        var readyForMigrationParentCounts = migrationParentRows
            .Select(m => new
            {
                m.RdCode,
                m.Id,
                // ProcessingStatus (when populated) ALWAYS takes precedence over legacy title
                // statuses - client-confirmed (#4). The "any title ready" rule below only ever
                // applies in the null branch (genuine legacy rows), never alongside a real
                // ProcessingStatus value. A Pending parent with zero title rows still correctly
                // resolves true here (#3) - this branch never looks at titles at all.
                IsReady = m.ProcessingStatus.HasValue
                    ? MigrationService.ConsolidatedMigrationStatus(m.ProcessingStatus, m.SdStatus, m.TargetSystemValidation, null) == "Ready for Migration"
                    : (legacyStatusesByParent.GetValueOrDefault(m.Id) ?? new List<MigrationStatus?>())
                        .Any(s => MigrationService.ConsolidatedMigrationStatus(null, m.SdStatus, m.TargetSystemValidation, s) == "Ready for Migration"),
            })
            .Where(m => m.IsReady)
            .GroupBy(m => m.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Id).Distinct().Count());

        // STEP 6 correction (2026-12-09 Dashboard review) - Folder WIP, 2 sources, never blended:
        //
        // POST-CREATION: distinct MigrationRecordId (reusing Step 5's already-loaded
        // migrationParentRows, no new query) whose ProcessingStatus == Processing - replaces the
        // OLD per-Title OCR-based FolderKey identity (the folderProcessingCounts/migrationStatusBuckets
        // chain this used to defer to has since been fully removed - Step 10 - once its last reader,
        // Activated, was migrated to the same distinct-MigrationRecordId identity).
        var folderWipCounts = migrationParentRows
            .Where(m => m.ProcessingStatus == MigrationProcessingStatus.Processing)
            .GroupBy(m => m.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Id).Distinct().Count());

        // PRE-CREATION: an OcrExtractionRecord claimed by Auto Migration (AutoMigrationStatus ==
        // Processing) before any MigrationRecord exists for it yet at all (confirmed real window -
        // OcrAutoMigrationHostedService claims this BEFORE CreateMigrationRecordsForOcrExtractionGroupAsync
        // ever runs). Deduplicated by physical folder (FetchedFolderKey, Step 1's own FolderPath-based
        // identity - reused here, NOT as a cross-submission association, only to collapse multiple
        // Titles of the SAME still-unprepared folder into 1, exactly like Fetched Folder itself does).
        var autoProcessingOcrRows = await _context.OcrExtractionRecords.AsNoTracking()
            .Where(o => o.RdCode != null && o.AutoMigrationStatus == MigrationProcessingStatus.Processing)
            .Select(o => new { o.Id, RdCode = o.RdCode!, o.FolderPath, o.FetchRunId })
            .ToListAsync(cancellationToken);

        // Excluded only via THIS record's own id (covers the no-FolderPath fallback, where no
        // sibling match is even possible) - never via FolderPath alone (client correction): a
        // historical, already-migrated submission against the SAME physical folder (e.g. OCR 101,
        // FetchRunId 16, long since Completed) must never suppress a genuinely new, independent
        // Auto Migration submission against that same folder (e.g. OCR 102, FetchRunId 17, still
        // Processing) just because the folder path text matches. FolderPath identifies the
        // physical folder; it is never used here to associate unrelated submissions.
        var ownIdsAlreadyPrepared = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.OcrExtractionRecordId != null && autoProcessingOcrRows.Select(o => o.Id).Contains(t.OcrExtractionRecordId!.Value))
            .Select(t => t.OcrExtractionRecordId!.Value)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        // Excluded via a GENUINE SIBLING only - same RdCode, same FolderPath, AND same FetchRunId
        // (the actual batch/submission identity confirmed by real production data this session:
        // multiple Titles produced by ONE fetch of ONE physical folder share one FetchRunId).
        // Scoped only to the small candidate FolderPath set above, never a full-table scan.
        var candidateFolderPaths = autoProcessingOcrRows
            .Select(o => o.FolderPath).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
        var siblingBatchKeysAlreadyPrepared = (await _context.OcrExtractionRecords.AsNoTracking()
            .Where(o => o.RdCode != null && o.FolderPath != null && candidateFolderPaths.Contains(o.FolderPath)
                && _context.MigrationRecordTitles.Any(t => t.OcrExtractionRecordId == o.Id))
            .Select(o => new { RdCode = o.RdCode!, o.FolderPath, o.FetchRunId })
            .ToListAsync(cancellationToken))
            .Select(o => (o.RdCode, FolderPath: o.FolderPath!, o.FetchRunId))
            .ToHashSet();

        var autoMigrationPreCreationCounts = autoProcessingOcrRows
            .Where(o => !ownIdsAlreadyPrepared.Contains(o.Id)
                && !(o.FolderPath != null && siblingBatchKeysAlreadyPrepared.Contains((o.RdCode, o.FolderPath, o.FetchRunId))))
            .Select(o => (o.RdCode, Key: FetchedFolderKey("auto-pending", o.Id, o.FolderPath)))
            .GroupBy(x => x.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Key).Distinct().Count());

        // STEP 7 correction (2026-12-09 Dashboard review) - Folder Migrated/Failed Migration,
        // counted by distinct MigrationRecordId (reusing migrationParentRows/legacyStatusesByParent
        // from Step 5, no new top-level query for the populated-ProcessingStatus case) - replaces
        // the OLD per-Title OCR FolderKey identity (migratedFolderCounts/failedMigrationFolderCounts,
        // since fully removed along with the rest of that chain - Step 10).
        //
        // Client correction (2026-12-09): this is a DELIBERATELY DIFFERENT, Dashboard-specific
        // mapping from ConsolidatedMigrationStatus's own string output - Title Association status
        // (Existing/New), Migration Monitoring's own display status, and "the total number of
        // folders for which the applicable migration process has been successfully completed"
        // (the Dashboard's own acceptance-criteria definition) are 3 different concepts. In
        // particular: TargetSystemValidation == "Existing" no longer excludes a parent from
        // Migrated - an Existing-target parent whose supporting documents genuinely migrated
        // successfully (SdStatus != Failed, fully resolved) now counts as Migrated Folder = 1,
        // exactly like a New-target parent would (client example: existing target + 5 successfully
        // migrated documents -> Migrated Folder = 1, Migrated Images = 5).
        //
        // Verified (this session, MigrationService.cs) rather than assumed:
        //  - TargetSystemValidation is set unconditionally from the API's own EntryStatus response
        //    on ANY successful call (:836), independent of per-document outcomes - a reliable
        //    post-hoc fact, not a pre-submission guess.
        //  - RecalculateSupportingDocumentStatusAsync (:1621-1677) returns WITHOUT ever setting
        //    SdStatus if EITHER the record has zero linked documents OR at least one document is
        //    still Pending - meaning SdStatus can ONLY become a real non-null value (including
        //    AllDuplicate) once EVERY linked document has been fully resolved. A "New target +
        //    AllDuplicate" parent is therefore ALREADY PROVEN to have no stray unresolved document -
        //    it is safe to count as Migrated, not a risk requiring extra suspicion.
        //  - The ONLY genuinely ambiguous case is Completed + SdStatus == null: this can mean EITHER
        //    "zero documents ever existed" (a legitimate, successful no-documents outcome - still
        //    Migrated) OR "the confirmed invalid-TitleSequence/skipped-document-group gap left a
        //    document stuck Pending forever" (genuinely unresolved - must not be blindly called
        //    Migrated). Distinguished below via a direct, narrowly-scoped check against
        //    MigrationDocuments - never inferred from SdStatus alone.
        //
        //    Correction (Step 10 reverification, 2026-12-09): the claim-condition statement
        //    previously written here was WRONG and conflated two different methods.
        //    ReprocessAsync's actual claim (MigrationService.cs:1935) is
        //    `ProcessingStatus != Processing` - it does NOT exclude Completed; it is
        //    InitiateMigrationAsync's own, stricter claim (`null || RetryPending`,
        //    MigrationService.cs:496) that excludes Completed, and that method is no longer the
        //    UI's retry path (spec 2026-11-27 removed "Initiate Migration" from Migration
        //    Monitoring). ReprocessAsync deliberately DOES accept a Completed parent whose
        //    SdStatus == Failed (2026-12-01 change - see CanReprocess, MigrationService.cs:179-180,
        //    and Details.cshtml:22's matching canReprocess), so a "Migrated" (partial success)
        //    record CAN be retried from the UI. However, the SPECIFIC gap this comment is about
        //    (Completed + SdStatus == null + a document stuck Pending) is NOT covered by that same
        //    UI visibility condition, since SdStatus is null there, not Failed - so THIS particular
        //    gap genuinely has no button exposed to trigger it today, even though ReprocessAsync's
        //    own service-level claim condition would technically accept the record if invoked.
        //    Not changed here (workflow files are out of scope for the Dashboard) - retained only
        //    as a documented observation for regression testing.
        var completedNullSdStatusIds = migrationParentRows
            .Where(m => m.ProcessingStatus == MigrationProcessingStatus.Completed && m.SdStatus == null)
            .Select(m => m.Id)
            .ToList();

        var completedNullSdStatusIdsWithDocuments = completedNullSdStatusIds.Count == 0
            ? new HashSet<int>()
            : (await _context.MigrationDocuments.AsNoTracking()
                .Where(d => completedNullSdStatusIds.Contains(d.MigrationRecordId))
                .Select(d => d.MigrationRecordId)
                .Distinct()
                .ToListAsync(cancellationToken))
                .ToHashSet();

        // Legacy fallback (ProcessingStatus == null): client correction - inclusive "ANY applicable
        // title status" check per qualifying column (same pattern as Step 5's readyForMigrationParentCounts),
        // NEVER FirstOrDefault/one-representative-status selection, which would be order-dependent.
        // A legacy parent with conflicting title statuses can independently qualify for Migrated
        // and/or Failed Migration, with no priority between them - same "no priority order across
        // statuses" philosophy already applied to every other Dashboard column in this file.
        // Structural, carried-forward limitation (not fixed here, out of scope): the legacy
        // migrationStatus switch inside ConsolidatedMigrationStatus never returns "Failed Migration"
        // at all, so a legacy parent's IsFailedMigration below is always false - a genuinely failed
        // legacy migration has no way to surface here, exactly as already flagged in Step 5.
        var folderMigrationOutcomes = migrationParentRows
            .Select(m => new
            {
                m.RdCode,
                m.Id,
                IsMigrated = m.ProcessingStatus.HasValue
                    ? m.ProcessingStatus == MigrationProcessingStatus.Completed
                        && m.SdStatus != SupportingDocumentStatus.Failed
                        && !(m.SdStatus == null && completedNullSdStatusIdsWithDocuments.Contains(m.Id))
                    : (legacyStatusesByParent.GetValueOrDefault(m.Id) ?? new List<MigrationStatus?>())
                        .Any(s => MigrationService.ConsolidatedMigrationStatus(null, m.SdStatus, m.TargetSystemValidation, s) == "Migrated"),
                IsFailedMigration = m.ProcessingStatus.HasValue
                    ? m.ProcessingStatus is MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending
                        || (m.ProcessingStatus == MigrationProcessingStatus.Completed
                            && (m.SdStatus == SupportingDocumentStatus.Failed
                                || (m.SdStatus == null && completedNullSdStatusIdsWithDocuments.Contains(m.Id))))
                    : (legacyStatusesByParent.GetValueOrDefault(m.Id) ?? new List<MigrationStatus?>())
                        .Any(s => MigrationService.ConsolidatedMigrationStatus(null, m.SdStatus, m.TargetSystemValidation, s) == "Failed Migration"),
                // STEP 10 (2026-12-09 Dashboard review) - TargetSystemActivationStatus is a LOCAL
                // mirror of ProcessMigrationGroupAsync's own anyGroupSucceeded outcome (set in the
                // exact same branch as ProcessingStatus = Completed, MigrationService.cs:743/989),
                // never an independently re-confirmed external activation signal - no separate
                // "check activation on PHILARIS-RD" call exists anywhere. Confirmed this can be
                // "Activated" on a parent this file's own IsMigrated above correctly excludes: (a)
                // one submission group succeeds while a sibling group under the SAME
                // MigrationRecord fails entirely -> anyGroupSucceeded=true ("Activated") but
                // SdStatus=Failed -> IsMigrated=false/IsFailedMigration=true; (b) ReprocessAsync's
                // claim (ProcessingStatus != Processing, MigrationService.cs:1935) can reclaim an
                // already-Completed parent (e.g. after a Step 9 document-type correction) - its
                // ExecuteUpdateAsync only touches ProcessingStatus/attempt fields, never
                // TargetSystemActivationStatus, so a stale prior "Activated" value is visible for
                // the duration of that reprocess attempt while ProcessingStatus == Processing ->
                // IsMigrated=false there too. For a fully all-Others Auto Migration parent (every
                // document pre-marked NotApplicable at creation), documentsToSubmit is empty for
                // every group, so ProcessMigrationGroupAsync never calls the external API at all -
                // it takes the defensive "nothing left to submit" branch (MigrationService.cs:739-744)
                // and sets Completed/"Activated" unconditionally, with ZERO API round trip, an even
                // less externally-verified assignment than the normal recognizedCount>0 path. Combining
                // with IsMigrated below (never modifying IsMigrated/IsFailedMigration themselves,
                // client instruction) excludes cases (a)/(b) from Activated while still counting a
                // genuinely Migrated+locally-flagged-activated parent - this is the best available
                // signal in the current data model, not a true external verification.
                IsActivated = m.TargetSystemActivationStatus == "Activated",
            })
            .ToList();

        var migratedFolderCountsNew = folderMigrationOutcomes
            .Where(m => m.IsMigrated)
            .GroupBy(m => m.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Id).Distinct().Count());

        var failedMigrationFolderCountsNew = folderMigrationOutcomes
            .Where(m => m.IsFailedMigration)
            .GroupBy(m => m.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Id).Distinct().Count());

        // STEP 10 - Activated, counted by distinct MigrationRecordId, same identity as
        // Migrated/Failed Migration above (never OCR-based FolderKey). A folder only counts here
        // when it ALSO satisfies IsMigrated above (client rule #3) - this is what excludes the two
        // stale/mixed-outcome cases documented on IsActivated above. Always a subset of
        // migratedFolderCountsNew per RD - Activated can never exceed Migrated for any RD by
        // construction (IsMigrated is one of the two AND conditions).
        var activatedFolderCountsNew = folderMigrationOutcomes
            .Where(m => m.IsMigrated && m.IsActivated)
            .GroupBy(m => m.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Id).Distinct().Count());

        // STEP 10 (2026-12-09 Dashboard review) - the old per-Title, OCR-based FolderKey chain that
        // used to live here (rawMigrationRows/migrationStatusBuckets/folderProcessingCounts/
        // migratedFolderCounts/failedMigrationFolderCounts/activatedFolderCounts, plus the private
        // FolderKey(int?, int) helper) is now fully removed: Steps 6/7 already replaced
        // folderProcessingCounts/migratedFolderCounts/failedMigrationFolderCounts with
        // folderWipCounts/migratedFolderCountsNew/failedMigrationFolderCountsNew above, and
        // activatedFolderCounts (the chain's last live reader) is replaced by
        // activatedFolderCountsNew above. Confirmed via repo-wide grep immediately before removal
        // that nothing else reads any of these identifiers or FolderKey - removing them also drops
        // one full redundant MigrationRecordTitles query.

        // MigrationDocument (the "Images" entity) has no RdCode of its own - only reachable via
        // its parent MigrationRecord.RdCode - so this groups across the join rather than pulling
        // every document into memory. Also the source for Images "N/A" below (Status ==
        // NotApplicable) - see that field's own comment.
        var docStatusCounts = await _context.MigrationDocuments.AsNoTracking()
            .GroupBy(d => new { d.MigrationRecord.RdCode, d.Status })
            .Select(g => new { g.Key.RdCode, g.Key.Status, Count = g.Count() })
            .ToListAsync(cancellationToken);

        // STEP 6/7 - Image WIP and Failed Images, read from ONE combined query (client safeguard
        // #4): grouped by the PARENT'S OWN ProcessingStatus value (nullable enum - EF Core groups
        // NULL as its own distinct group, same as any other GROUP BY column; verified safe already
        // by Step 6's own successful `d.MigrationRecord.ProcessingStatus == MigrationProcessingStatus.Processing`
        // comparison, which SQL correctly evaluates false/non-matching when the column is NULL -
        // same three-valued-logic guarantee applies here), not just a boolean - needed because Step
        // 7 must distinguish Failed/RetryPending/Completed/null/Pending(enum) separately, not only
        // "Processing vs not". One query, one database round trip, so both figures are read from
        // the SAME set of rows rather than 2 independent queries that could each observe a
        // different state if a document transitions mid-way - this reduces, but does NOT guarantee,
        // perfect consistency: a single SELECT is not a serializable snapshot, and nothing here adds
        // explicit transactions/locking to force one (client safeguard #4 - no unnecessary DB
        // locking). The classification below (which group counts toward which figure) runs AFTER
        // materialization (ToListAsync) - plain in-memory C# nullable-enum comparisons from here on,
        // not EF-translated, so there is no further SQL-NULL-semantics risk for the trickier checks.
        var imageStatusParentRows = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.MigrationRecord.RdCode != null
                && (d.Status == MigrationDocumentStatus.Pending || d.Status == MigrationDocumentStatus.Failed))
            .GroupBy(d => new
            {
                RdCode = d.MigrationRecord.RdCode!,
                d.Status,
                ParentProcessingStatus = d.MigrationRecord.ProcessingStatus,
            })
            .Select(g => new { g.Key.RdCode, g.Key.Status, g.Key.ParentProcessingStatus, Count = g.Count() })
            .ToListAsync(cancellationToken);

        // Pending-and-Processing + Failed-and-Processing both count as WIP (client-approved, Step 6
        // unchanged).
        var imageWipCounts = imageStatusParentRows
            .Where(g => g.ParentProcessingStatus == MigrationProcessingStatus.Processing)
            .GroupBy(g => g.RdCode)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));

        // STEP 7 correction (client-approved): a Failed document counts whenever its parent is NOT
        // Processing - including a null (never-claimed) or Pending(enum) parent - never restricted
        // to only Failed/RetryPending/Completed, so a genuine historical failure is never hidden
        // just because its parent's own ProcessingStatus happens to be in an unexpected state. A
        // Pending document counts ONLY when its parent is Failed, RetryPending, or Completed (an
        // attempted-but-unresolved outcome) - NOT when the parent is null or Pending(enum), which
        // genuinely has not started processing yet (client correction - do not blindly classify
        // every Pending document under a non-Processing parent as failed). Already-resolved
        // statuses (Migrated/Overwritten/DuplicateSd/ConfirmedDuplicate/InsertedAsNew/NotApplicable)
        // never reach this query at all (WHERE filter above), so they keep their own categories
        // untouched.
        var imageFailedMigrationCounts = imageStatusParentRows
            .Where(g =>
                (g.Status == MigrationDocumentStatus.Failed && g.ParentProcessingStatus != MigrationProcessingStatus.Processing)
                || (g.Status == MigrationDocumentStatus.Pending && g.ParentProcessingStatus is MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending or MigrationProcessingStatus.Completed))
            .GroupBy(g => g.RdCode)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));

        var allRows = new List<DashboardRowDto>();
        foreach (var rd in registryOffices)
        {
            var mvForRd = mvStatusCounts.Where(x => x.RdCode == rd.Code).ToList();
            int MvCount(ManualValidationStatus status) => mvForRd.FirstOrDefault(x => x.Status == status)?.Count ?? 0;

            var folderFetched = fetchedFolderCounts.GetValueOrDefault(rd.Code);
            // STEP 5: no longer MvCount-based (see readyForMigrationParentCounts/outstandingFolderCounts
            // above for why) - Total's own formula below is untouched, it just keeps summing this
            // same local variable.
            var readyForMigration = outstandingFolderCounts.GetValueOrDefault(rd.Code) + readyForMigrationParentCounts.GetValueOrDefault(rd.Code);
            var manualValidation = MvCount(ManualValidationStatus.TargetRdNotIdentified);
            var incompleteExtraction = incompleteExtractionCounts.GetValueOrDefault(rd.Code);
            // STEP 7: no longer migratedFolderCounts/FolderKey-based (see migratedFolderCountsNew above).
            var migratedFolders = migratedFolderCountsNew.GetValueOrDefault(rd.Code);
            var emptyFolders = emptyFolderCounts.GetValueOrDefault(rd.Code);
            // STEP 6: no longer folderProcessingCounts/FolderKey-based (see folderWipCounts/
            // autoMigrationPreCreationCounts above).
            var folderWip = folderWipCounts.GetValueOrDefault(rd.Code) + autoMigrationPreCreationCounts.GetValueOrDefault(rd.Code);
            // STEP 7: no longer failedMigrationFolderCounts/FolderKey-based (see failedMigrationFolderCountsNew above).
            var folderFailedMigration = failedMigrationFolderCountsNew.GetValueOrDefault(rd.Code);
            // STEP 10: no longer activatedFolderCounts/FolderKey-based (see activatedFolderCountsNew above).
            var activatedFolders = activatedFolderCountsNew.GetValueOrDefault(rd.Code);

            allRows.Add(new DashboardRowDto
            {
                RdCode = rd.Code,
                RdName = rd.Name,
                RecordType = "Folder",
                Fetched = folderFetched,
                Wip = folderWip,
                ReadyForMigration = readyForMigration,
                ManualValidation = manualValidation,
                IncompleteExtraction = incompleteExtraction,
                Migrated = migratedFolders,
                FailedMigration = folderFailedMigration,
                EmptyFolders = emptyFolders,
                DuplicateSd = null,
                ConfirmedDuplicate = null,
                Inserted = null,
                NotApplicableOthers = null,
                Activated = activatedFolders,
                // Spec item (q): sum of every applicable Folder status, excluding Fetched -
                // Activated is excluded too (not one of the Folder row's 8 applicable statuses per
                // spec item 6). Per-column distinct-folder counting (see mvStatusCounts/
                // folderMigrationOutcomes above) means a folder whose Titles disagree (e.g. one
                // Migrated, another still WIP) is counted in BOTH of those columns - so this sum
                // can exceed the true number of distinct folders for an RD whenever that happens;
                // it is not a double-counting bug, it's the direct, client-confirmed consequence of
                // never forcing a single folder into just one status bucket.
                Total = folderWip + readyForMigration + manualValidation + incompleteExtraction + migratedFolders + folderFailedMigration + emptyFolders,
            });

            var docsForRd = docStatusCounts.Where(x => x.RdCode == rd.Code).ToList();
            int DocCount(MigrationDocumentStatus status) => docsForRd.FirstOrDefault(x => x.Status == status)?.Count ?? 0;

            var imagesFetched = fetchedImageCounts.GetValueOrDefault(rd.Code);
            // STEP 7 (client-approved): includes the historical/dead Overwritten status alongside
            // Migrated, so any surviving legacy row isn't invisible - InsertedAsNew deliberately
            // excluded, it has its own column.
            var migratedImages = DocCount(MigrationDocumentStatus.Migrated) + DocCount(MigrationDocumentStatus.Overwritten);
            // STEP 6 safeguard #3 (client-approved): excludes a Failed document whose parent is
            // currently Processing (counted as WIP instead, below).
            var failedImages = imageFailedMigrationCounts.GetValueOrDefault(rd.Code);
            var duplicateSd = DocCount(MigrationDocumentStatus.DuplicateSd);
            var confirmedDuplicate = DocCount(MigrationDocumentStatus.ConfirmedDuplicate);
            var inserted = DocCount(MigrationDocumentStatus.InsertedAsNew);
            // STEP 6: Pending or Failed documents under a currently-Processing parent (see
            // imageWipCounts above) - no longer a flat DocCount(Pending).
            var imagesWip = imageWipCounts.GetValueOrDefault(rd.Code);
            // "Others" (excluded from migration) - MigrationDocuments.Status == NotApplicable is
            // the real signal now (set at creation for an Auto Migration document still
            // classified "Others" - see ManualValidationService
            // .CreateMigrationRecordsForOcrExtractionAsync - and reset back to Pending the moment
            // it's corrected, so a resolved document stops counting here). Replaces the old
            // ManualValidationRequests.DocumentsJson scan, which predated that feature and only
            // ever reflected pre-migration classification, never whether the image was actually
            // excluded from a migration attempt.
            var others = DocCount(MigrationDocumentStatus.NotApplicable);

            allRows.Add(new DashboardRowDto
            {
                RdCode = rd.Code,
                RdName = rd.Name,
                RecordType = "Images",
                Fetched = imagesFetched,
                Wip = imagesWip,
                ReadyForMigration = null,
                ManualValidation = null,
                IncompleteExtraction = null,
                Migrated = migratedImages,
                FailedMigration = failedImages,
                EmptyFolders = null,
                DuplicateSd = duplicateSd,
                ConfirmedDuplicate = confirmedDuplicate,
                Inserted = inserted,
                NotApplicableOthers = others,
                Activated = null,
                // Spec item (q): sum of every applicable Images status, excluding Fetched.
                Total = imagesWip + migratedImages + failedImages + duplicateSd + confirmedDuplicate + inserted + others,
            });
        }

        // The RD Code filter is an exact match against the dropdown/search box's committed
        // value (the spec's own "matching RD Code from the list based on the entered value" is
        // the dropdown's own type-ahead search, a client-side concern - once a value is actually
        // submitted, it's one specific RD Code), applied only to the paged Table below, never to
        // AllRows (the KPI cards/charts always summarize every RD regardless of this filter).
        var filteredRegistryOffices = string.IsNullOrWhiteSpace(rdCode)
            ? registryOffices
            : registryOffices.Where(r => string.Equals(r.Code, rdCode, StringComparison.OrdinalIgnoreCase)).ToList();

        var totalRdCount = filteredRegistryOffices.Count;

        // STEP 13 (2026-12-09 Dashboard review) - page size must be validated BEFORE total pages
        // can be computed (totalPages depends on it). PageNumber is then clamped into [1,
        // totalPages] - not just floored at 1 - so a page number beyond the available range (asked
        // for directly, or left stale after the configured RD count shrinks while a user sits on
        // what used to be the last page) lands on the nearest valid page instead of coming back as
        // an empty "No records found" result despite matching RD records actually existing on
        // earlier pages. totalPages defaults to 1 when there are zero matching RDs (mirrors
        // _Pagination.cshtml's own Math.Max(TotalPages, 1) convention), and the clamp happens
        // BEFORE any arithmetic on pageNumber (Math.Clamp only compares, never multiplies it), so
        // an excessively large pageNumber (even int.MaxValue) can never overflow the
        // Skip((safePageNumber - 1) * safePageSize) calculation below the way the raw input could.
        var safePageSize = pageSize is 10 or 25 or 50 or 100 ? pageSize : 25;
        var totalPages = totalRdCount == 0 ? 1 : (int)Math.Ceiling(totalRdCount / (double)safePageSize);
        var safePageNumber = Math.Clamp(pageNumber, 1, totalPages);
        var pagedCodes = filteredRegistryOffices
            .Skip((safePageNumber - 1) * safePageSize)
            .Take(safePageSize)
            .Select(r => r.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pagedRows = allRows.Where(r => pagedCodes.Contains(r.RdCode)).ToList();

        return new DashboardStatsDto
        {
            AllRows = allRows,
            Table = new PagedResult<DashboardRowDto>
            {
                Items = pagedRows,
                TotalCount = totalRdCount,
                PageNumber = safePageNumber,
                PageSize = safePageSize,
            },
        };
    }
}
