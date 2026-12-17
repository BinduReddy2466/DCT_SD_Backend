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

    // Step 14 (2026-12-17 final table integration) diagnostic - same process-lifetime, log-once
    // dedup pattern as _loggedConflictingLegacyParents above.
    //
    // Final business rule correction (2026-12-19, "Unique Entry Record Counting"): Entry Record's
    // identity is now RdCode + individual Entry Number only (no FolderPath component at all - see
    // ComputeUniqueEntryRecordCounts's own comment), so _loggedAmbiguousEntryRecordFolderPaths
    // (which only ever existed to flag a MigrationRecord whose Titles disagreed on FolderPath, for
    // the OLD FolderPath-based Entry Record identity) and _loggedEntryRecordConflicts/
    // _loggedActivationConflicts (which only ever existed to flag two independent MigrationRecords
    // sharing one identity with disagreeing outcomes, under the OLD per-MigrationRecord.Id
    // identity that always produced a different identity per independent submission) are REMOVED -
    // confirmed via grep no other reader exists. Mixed outcomes across independent submissions
    // sharing one unique Entry Number are now an EXPECTED, resolved-by-precedence business state
    // (ComputeUniqueEntryRecordCounts's own Rule A-D), never an ambiguous conflict to report.
    // _loggedActivationDiscrepancies is RETAINED (still a useful, independent-of-grouping,
    // per-MigrationRecord diagnostic - a record's own ConsolidatedMigrationStatus disagreeing with
    // its own persisted TargetSystemActivationStatus) - now keyed by the simpler, sufficient
    // MigrationRecordId alone (globally unique) rather than a composite RdCode+Key string.
    private static readonly HashSet<int> _loggedActivationDiscrepancies = new();
    private static readonly object _loggedActivationDiscrepanciesLock = new();

    // Final business rule correction (2026-12-19) diagnostic - a historical MigrationRecord with no
    // usable RangeEntryNumber can never be reconciled into the new RdCode+Entry Number identity;
    // logged once per MigrationRecordId ever, same dedup pattern as the fields above. Deliberately a
    // separate set from _loggedConflictingLegacyParents (a different diagnostic concept - that one
    // flags disagreeing legacy title-level MigrationStatus values, not a missing Entry Number).
    private static readonly HashSet<int> _loggedUnresolvedLegacyEntryRecords = new();
    private static readonly object _loggedUnresolvedLegacyEntryRecordsLock = new();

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

    // Step 15A (2026-12-18, CL-07 finalization) - adds two per-RdCode count dictionaries together,
    // used to merge a base provisional count with its own "promoted" (MigrationRecord-based)
    // replacement contribution for combos that have reached migration (see GetStatsAsync's
    // promotedEntryFetchedByRd/promotedImageFetchedByRd). Not a Dictionary extension method since
    // this file is the only caller.
    private static Dictionary<string, int> MergeCounts(Dictionary<string, int> a, Dictionary<string, int> b) =>
        a.Keys.Concat(b.Keys)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(k => k, k => a.GetValueOrDefault(k) + b.GetValueOrDefault(k));

    // SUPERSEDED (2026-12-19, "Unique Entry Record Counting" business rule correction) -
    // ComputeFetchedEntryRecordCounts (the old FolderPath+EntryNumber provisional identity) and the
    // old per-MigrationRecord.Id-based ComputeEntryRecordMigrationCounts/
    // ComputeActivatedEntryRecordCounts (STEP 9/13, which applied CL-07 independent-submission
    // counting to Entry Record - confirmed, by explicit client business decision, to be WRONG for
    // Entry Record going forward, though it remains correct and unchanged for Images) are REMOVED -
    // confirmed via grep no other caller existed. Entry Record Fetched/Migrated/Failed
    // Migration/Activated are now ALL computed together by ComputeUniqueEntryRecordCounts below,
    // under the single confirmed identity RdCode + individual Entry Number (no FolderPath, no
    // MigrationRecord.Id component at all - see that method's own comment for the full design and
    // its Rule A-D status precedence). This is a genuine business-rule reversal, not a refinement -
    // the previous "two independent submissions against the same Entry Number count as 2 Entry
    // Records" tables are explicitly superseded; see this change's own report for the full
    // before/after reconciliation. Images' own CL-07 independent-submission counting
    // (representedOcrEntryPairs/migrationRecordIdsByOcrEntryPair/
    // migrationDocumentImageKeysByMigrationRecordId/the Step 15A.2 Fetched Images reconciliation/
    // the Step 17A Others correction) is entirely UNCHANGED - representedOcrEntryPairs itself is
    // reused as-is below, repurposed (never modified) as the "reliably identifiable pending source
    // association" signal Rule B needs.

    // Step 4 REVISION (2026-12-16, client-corrected) - resolves the EFFECTIVE EntryNumberRange per
    // OcrExtractionRecords row, substituting the Manual-Validation-corrected value(s) IN PLACE OF
    // (never in addition to) the OCR row's own original value, per the explicit client
    // requirement: "do not blindly union original and corrected Entry Numbers, because a
    // correction may remove or replace an incorrect Entry Number."
    //
    // Relationship used: ManualValidationRequest.OcrExtractionRecordId - a real, EF-modeled
    // one-to-many FK (OcrExtractionRecordConfiguration/ManualValidationRequestConfiguration:
    // HasOne(...).WithMany(o => o.ManualValidationRequests), confirmed NOT unique - one OCR row can
    // legitimately have more than one linked ManualValidationRequest). `correctedRangesByOcrId`
    // (built by the caller from ManualValidationRequests, deliberately NOT filtered by MigratedAt
    // or Status) is looked up per OCR row's own Id.
    //
    // Selection logic per OCR row:
    //   - No linked ManualValidationRequest at all, OR every linked one has a null/blank/whitespace
    //     EntryNumberRange -> effective = the OCR row's own original value, unchanged. A blank
    //     linked EntryNumberRange is treated as "not yet corrected" (ComputeMissingFields already
    //     treats a blank EntryNumberRange as a missing/incomplete field on that workflow, never a
    //     deliberate wipe-to-zero), so an incompletely-populated Manual Validation row can never
    //     zero out an otherwise genuinely fetched folder's count - this is a deliberate, documented
    //     assumption, not a confirmed business rule.
    //   - Exactly one DISTINCT non-blank linked value -> effective = that corrected value, fully
    //     replacing the original (so a correction that REMOVES or REPLACES Entry Numbers is
    //     reflected exactly, never padded back out with the original's own entries - mandatory
    //     scenarios 3/4). This stays effective even once MigratedAt is later set on that same
    //     ManualValidationRequest (client requirement) - the lookup is never filtered on that
    //     field, so nothing here can silently revert after migration.
    //   - More than one DISTINCT non-blank linked value (mandatory scenario 15: several sibling
    //     ManualValidationRequests - e.g. different Titles - reference the SAME OcrExtractionRecordId
    //     with genuinely different corrected ranges) -> every distinct value is kept, each
    //     expanded into its own row sharing this OCR row's Id/RdCode/FolderPath. No precedence is
    //     invented between them (client requirement: "do not invent a precedence rule if the
    //     persisted data is ambiguous") - they are consolidated the same way mandatory scenario 6
    //     already requires for different Titles with different effective ranges: downstream
    //     ComputeFetchedEntryRecordCounts Distinct()s by the shared per-folder key anyway, so this
    //     never double-counts an Entry Number two sibling corrections happen to agree on.
    public static IEnumerable<(int Id, string RdCode, string? FolderPath, string? EntryNumberRange)> ComputeEffectiveEntryNumberRangeRows(
        IEnumerable<(int Id, string RdCode, string? FolderPath, string? EntryNumberRange)> ocrRows,
        ILookup<int, string?> correctedRangesByOcrId)
    {
        foreach (var r in ocrRows)
        {
            var corrections = correctedRangesByOcrId[r.Id]
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (corrections.Count == 0)
            {
                yield return r;
                continue;
            }

            foreach (var corrected in corrections)
            {
                yield return (r.Id, r.RdCode, r.FolderPath, corrected);
            }
        }
    }

    // FINAL APPROVED BUSINESS RULE (2026-12-19, "Unique Entry Record Counting" correction) -
    // supersedes STEP 9/13's own per-MigrationRecord.Id CL-07 identity for Entry Record (which
    // counted two independent submissions against the same Entry Number as 2 separate Entry
    // Records - confirmed, by explicit client business decision, to be WRONG going forward for
    // Entry Record specifically; Images' own independent-submission counting is UNCHANGED and
    // remains correct - see ComputeFetchedImageCounts/ComputeFetchedOthersImageCounts, both
    // untouched by this correction).
    //
    // Unique Entry Record identity (confirmed, final): RdCode + ONE individual Entry Number -
    // nothing else. Explicitly NOT FolderPath, NOT MigrationRecord.Id, NOT MigrationBatchId, NOT
    // RequestNumber, NOT OcrExtractionRecordId, NOT Title Sequence count, NOT supporting-document
    // count, NOT reprocessing-attempt count - the same raw Entry Number text under the same RD
    // Code is counted exactly once, however many independent submissions/folders/documents ever
    // touch it; the same raw Entry Number text under a DIFFERENT RD Code is always independent.
    // This fully supersedes the previous provisional FolderPath-based Fetched identity and the
    // previous MigrationRecord.Id-based Migrated/Failed Migration/Activated identity - dropping
    // FolderPath also RETIRES the old "two blank-FolderPath rows never collapse" limitation for
    // Entry Record specifically (that limitation only ever existed because FolderPath was part of
    // the identity; Images retains it, since Images' own identity is unaffected by this change).
    //
    // Fetched: the DISTINCT union, per RdCode, of (a) every individual Entry Number produced by
    // splitting each OcrExtractionRecords row's EFFECTIVE (Manual-Validation-corrected-where-
    // present) EntryNumberRange (ComputeEffectiveEntryNumberRangeRows, reused completely unchanged
    // - the corrected range continues to supersede, never union with, the original) and (b) every
    // non-blank MigrationRecord.RangeEntryNumber value. A plain set union, grouped only by RdCode +
    // the Entry Number text itself, needs no exclude-and-replace "promotion" dance at all (the OLD
    // design's entire reason for one) - the SAME Entry Number contributed by any number of sources
    // (OCR, Manual Validation correction, one or many MigrationRecords) collapses to one distinct
    // entry by construction. A MigrationRecord with a null/blank RangeEntryNumber (pre-dating the
    // 2026-12-05 per-split-Entry-Number redesign, or otherwise malformed) cannot be placed into any
    // RdCode+EntryNumber identity at all - per explicit instruction NOT to fabricate one, it
    // contributes to no Entry Record statistic and is instead reported via
    // UnresolvedLegacyMigrationRecords (a diagnostic, not a silent drop).
    //
    // Migrated / Failed Migration / Activated - Rules A-D (confirmed precedence, client section 7):
    //   Rule A (Failed Migration) - if ANY applicable MigrationRecord sharing this identity
    //     resolves "Failed Migration" (ConsolidatedMigrationStatus, same status mapping Migration
    //     Monitoring itself uses, reused verbatim): Migrated=0, FailedMigration=1, Activated=0 -
    //     unconditionally, even alongside an otherwise-successful sibling ("a successful sibling
    //     submission must not hide an outstanding failure").
    //   Rule B (Unresolved) - else, if ANY sharing MigrationRecord resolves "Ready for Migration"/
    //     "Migrating", OR a reliably identifiable OCR/Manual-Validation source association for this
    //     EXACT (RdCode, EntryNumber) has not yet been consumed into ANY MigrationRecord at all
    //     (reusing representedOcrEntryPairs - GetStatsAsync's own real
    //     MigrationRecordTitle.OcrExtractionRecordId/RangeEntryNumber FK-based set, UNCHANGED,
    //     repurposed here rather than modified): Migrated=0, FailedMigration=0, Activated=0. This
    //     is what prevents an Entry Record from being called fully migrated merely because every
    //     MigrationRecord CREATED SO FAR succeeded, when a separate, identifiable, still-pending
    //     independent submission for the exact same Entry Number remains outstanding (client
    //     example: one migrated submission + one still-awaiting-Manual-Validation submission for
    //     the same Entry Number - the Entry Record must show unresolved, not Migrated).
    //   Rule C (Successful) - else, if every sharing MigrationRecord resolves to a successful
    //     status (Migrated, N/A, or All Duplicate) and neither A nor B applied: Migrated=1,
    //     FailedMigration=0; Activated=1 additionally, but ONLY when EVERY one of those successful
    //     MigrationRecords has TargetSystemActivationStatus == "Activated" (never assumed from the
    //     successful status alone - a stale/null/"Not Activated" value on even one sibling keeps
    //     Activated at 0, never fabricated either way).
    //   Rule D (No migration yet) - an Entry Number that is Fetched (from source data) with NO
    //     MigrationRecord sharing its identity at all: Migrated=0, FailedMigration=0, Activated=0 -
    //     an empty set of submissions is never counted successful. (Numerically identical to Rule
    //     B's "unresolved" outcome - kept as its own named rule per the business specification,
    //     since conceptually "nothing has migrated yet" and "something specific remains pending" are
    //     different situations worth distinguishing in review, even though both currently resolve to
    //     the same zero counts.)
    //
    // Historical/diagnostic note: the OLD per-MigrationRecord.Id identity's "conflicting identity -
    // exclude and report" branch is RETIRED for Entry Record - mixed outcomes across independent
    // submissions sharing one unique Entry Number are now an EXPECTED, resolved-by-precedence
    // business state (Rules A-D above), never an ambiguous conflict requiring exclusion. The
    // per-record activation DISCREPANCY diagnostic (a record's own ConsolidatedMigrationStatus
    // disagreeing with its own persisted TargetSystemActivationStatus) remains independently useful
    // for QA and is preserved - see Discrepancies below and GetStatsAsync's own
    // _loggedActivationDiscrepancies logging.
    public static (Dictionary<string, int> Fetched, Dictionary<string, int> Migrated, Dictionary<string, int> FailedMigration, Dictionary<string, int> Activated, List<(string RdCode, int MigrationRecordId)> UnresolvedLegacyMigrationRecords, List<(string RdCode, int MigrationRecordId, string ConsolidatedStatus, string? PersistedActivation)> Discrepancies)
        ComputeUniqueEntryRecordCounts(
            IEnumerable<(int OcrExtractionRecordId, string RdCode, string? EntryNumberRange)> ocrEffectiveRows,
            IReadOnlySet<(int OcrExtractionRecordId, string EntryNumber)> representedOcrEntryPairs,
            IEnumerable<(int Id, string RdCode, string? RangeEntryNumber, MigrationProcessingStatus? ProcessingStatus, SupportingDocumentStatus? SdStatus, string? TargetSystemValidation, string? TargetSystemActivationStatus)> migrationRows,
            ILookup<int, MigrationStatus?> legacyStatusesByParent)
    {
        var sourceEntries = ocrEffectiveRows
            .SelectMany(r => EntryNumberCsvParser.Split(r.EntryNumberRange)
                .Where(v => v is not null && v.Trim().Length > 0 && !v.Contains(','))
                .Select(v => (r.OcrExtractionRecordId, r.RdCode, EntryNumber: v!)))
            .ToList();

        var pendingIdentities = sourceEntries
            .Where(s => !representedOcrEntryPairs.Contains((s.OcrExtractionRecordId, s.EntryNumber)))
            .Select(s => (s.RdCode, s.EntryNumber))
            .ToHashSet();

        var unresolvedLegacy = new List<(string RdCode, int MigrationRecordId)>();
        var discrepancies = new List<(string RdCode, int MigrationRecordId, string ConsolidatedStatus, string? PersistedActivation)>();
        var migrationRowsWithEntry = new List<(string RdCode, string EntryNumber, string Status, string? ActivationStatus)>();

        foreach (var m in migrationRows)
        {
            if (string.IsNullOrWhiteSpace(m.RangeEntryNumber))
            {
                // No usable Entry Number - per explicit instruction, never fabricate one; report it
                // instead of silently dropping or silently including it under a guessed identity.
                unresolvedLegacy.Add((m.RdCode, m.Id));
                continue;
            }

            string status;
            if (m.ProcessingStatus.HasValue)
            {
                status = MigrationService.ConsolidatedMigrationStatus(m.ProcessingStatus, m.SdStatus, m.TargetSystemValidation, null);

                // Per-record activation discrepancy diagnostic - independent of the identity
                // grouping below, retained from the superseded ComputeActivatedEntryRecordCounts
                // exactly as before (modern rows only - a legacy row with no ProcessingStatus has
                // no comparable expectation and is never evaluated here, same as before).
                var actualActivated = m.TargetSystemActivationStatus == "Activated";
                var expectsActivated = status is "Migrated" or "N/A" or "All Duplicate";
                var expectsNotActivated = status == "Failed Migration";
                if ((expectsActivated && !actualActivated) || (expectsNotActivated && actualActivated))
                {
                    discrepancies.Add((m.RdCode, m.Id, status, m.TargetSystemActivationStatus));
                }
            }
            else
            {
                status = MigrationService.ConsolidatedMigrationStatus(null, m.SdStatus, m.TargetSystemValidation, legacyStatusesByParent[m.Id].FirstOrDefault());
            }

            migrationRowsWithEntry.Add((m.RdCode, m.RangeEntryNumber, status, m.TargetSystemActivationStatus));
        }

        var migrationGroups = migrationRowsWithEntry
            .GroupBy(x => (x.RdCode, x.EntryNumber))
            .ToDictionary(g => g.Key, g => (
                AnyFailed: g.Any(x => x.Status == "Failed Migration"),
                AnyUnresolved: g.Any(x => x.Status is "Ready for Migration" or "Migrating"),
                AllSuccessful: g.All(x => x.Status is "Migrated" or "N/A" or "All Duplicate"),
                AllActivated: g.All(x => x.ActivationStatus == "Activated")));

        var fetchedKeys = sourceEntries.Select(s => (s.RdCode, s.EntryNumber))
            .Concat(migrationRowsWithEntry.Select(x => (x.RdCode, x.EntryNumber)))
            .ToHashSet();

        var fetched = fetchedKeys
            .GroupBy(k => k.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(k => k.EntryNumber).Distinct(StringComparer.Ordinal).Count());

        var migrated = new Dictionary<string, int>();
        var failedMigration = new Dictionary<string, int>();
        var activated = new Dictionary<string, int>();

        foreach (var key in fetchedKeys)
        {
            var hasGroup = migrationGroups.TryGetValue(key, out var group);
            var isPending = pendingIdentities.Contains(key);

            if (hasGroup && group.AnyFailed)
            {
                // Rule A.
                failedMigration[key.RdCode] = failedMigration.GetValueOrDefault(key.RdCode) + 1;
            }
            else if (!hasGroup || isPending || group.AnyUnresolved)
            {
                // Rule B/D - unresolved, or no MigrationRecord at all yet - neither bucket.
            }
            else if (group.AllSuccessful)
            {
                // Rule C.
                migrated[key.RdCode] = migrated.GetValueOrDefault(key.RdCode) + 1;
                if (group.AllActivated)
                {
                    activated[key.RdCode] = activated.GetValueOrDefault(key.RdCode) + 1;
                }
            }
        }

        return (fetched, migrated, failedMigration, activated, unresolvedLegacy, discrepancies);
    }

    // Revised Dashboard - Images Migration Statistics (STEP 10, 2026-12-16, client-approved).
    // PROVISIONAL, isolated, NOT wired into GetStatsAsync/DashboardRowDto - the LIVE Migrated/
    // Failed Migration Images columns (docStatusCounts/imageStatusParentRows/imageWipCounts/
    // imageFailedMigrationCounts below, STEP 6/7 2026-12-09) were reviewed against this step's
    // confirmed requirements and found to ALREADY be correct for every mandatory/reference/
    // investigate scenario EXCEPT ONE: they count every qualifying MigrationDocuments row directly
    // (RdCode + Status [+ parent ProcessingStatus for Pending/Failed]), with NO identity-based
    // dedup/conflict check across rows at all. For the overwhelming majority of data this is
    // EQUIVALENT to a per-(RD+SubmissionIdentity+EntryNumber+OriginalImage) identity count, because
    // one MigrationDocuments row already represents exactly one applicable image association
    // against exactly one split Entry Record, by construction (ManualValidationService.
    // BuildMigrationRecordForRangeValue's own addedDocumentIdentityKeys dedup is scoped to ONE
    // rangeValue/parent build - confirmed via code review - so the SAME physical image genuinely
    // associated with 3 different Entry Records correctly produces 3 separate MigrationDocuments
    // rows, one per parent, matching this step's own confirmed requirement #5 exactly; this is NOT
    // a bug). The one case where raw per-row counting and a true identity-based count CAN diverge
    // is the SAME unresolved scenario Step 9 already deferred: an independent resubmission against
    // the same RdCode+RangeEntryNumber (a second, distinct MigrationRecord row,
    // MigrationBatchId's own comment) whose own document happens to carry the SAME original image
    // identity (SourceImagePath) as the first submission's document - raw counting treats these as
    // 2 separate images; an identity-based model would treat them as 1 (if their outcomes agree)
    // or as an unresolved conflict requiring exclusion+reporting (if their outcomes disagree -
    // exactly mirroring ComputeEntryRecordMigrationCounts's own conflict rule above). Per explicit
    // client instruction ("keep the independent repeated submission counting decision provisional
    // until client confirmation" / "report the specific blocker before introducing an arbitrary
    // business rule"), this is NOT silently resolved by changing the LIVE columns' existing
    // behavior - the live columns are left exactly as they are, and this method exists purely to
    // make the identity-based alternative available (and the discrepancy demonstrable/reportable)
    // once that business decision is confirmed, exactly as Step 9 already deferred its own,
    // structurally identical ambiguity.
    //
    // Image status mapping (reviewed, reused verbatim from the LIVE Step 6/7 columns, never
    // reimplemented): Migrated/Overwritten -> Migrated=1 (Overwritten is the historical/dead status
    // predating Duplicate Resolution, kept only so a surviving legacy row isn't invisible, same as
    // the live migratedImages formula already does). Failed -> Failed=1 UNLESS its parent
    // MigrationRecord is currently Processing (mid-reprocess; counted as WIP there instead, live
    // imageWipCounts - unaffected by this step). Pending -> Failed=1 ONLY when its parent is
    // Failed/RetryPending/Completed (an attempted-but-unresolved outcome); never when the parent is
    // null or Pending(enum) (genuinely not yet started). DuplicateSd/ConfirmedDuplicate/
    // InsertedAsNew/NotApplicable -> neither bucket (Duplicate SD/Confirmed Duplicate/Inserted
    // deferred to Step 11, Others deferred to Step 12 - never miscounted into Migrated/Failed here,
    // confirmed by the live formula's own narrow DocCount/Where selections).
    //
    // Deliberately evaluated PER DOCUMENT, independent of its parent MigrationRecord's own
    // consolidated outcome (Migrated/N/A/All Duplicate/Failed Migration) - confirmed requirement:
    // an Entry Record resolving Migrated/N/A/All Duplicate must never cause ALL its documents to be
    // counted Migrated (a genuinely Failed/Pending-stuck sibling document under that same,
    // otherwise-successful parent is never swept into Migrated just because the parent succeeded
    // overall - matches ProcessMigrationGroupAsync's own "anyGroupSucceeded on ANY recognized
    // document" design, which already allows a Completed parent to carry individually Failed
    // documents, MigrationService.cs:950-961).
    // STEP 11 EXTENSION (2026-12-17, client-approved) - same method, same identity, same
    // provisional/not-wired status as Step 10 left it - extended (not duplicated) to also cover
    // Duplicate SD/Confirmed Duplicate/Inserted, per explicit client instruction ("extend or reuse
    // the isolated Step 10 identity-based calculation only as necessary"). The conflict rule
    // generalizes from Step 10's binary Migrated-vs-Failed check to 5 mutually exclusive outcome
    // categories (Migrated, Failed Migration, Duplicate SD, Confirmed Duplicate, Inserted) - an
    // identity is only ever counted once it resolves to EXACTLY ONE of these 5 categories; an
    // identity whose documents resolve to MORE THAN ONE category is excluded from ALL of them and
    // reported, same "report, never invent precedence" rule as before.
    //
    // STEP 12A EXTENSION (2026-12-17, client-approved) - adds Others as a 6th category, scoped
    // strictly to MigrationDocuments (the Step 12 lifecycle-boundary investigation confirmed
    // counting pre-migration Others images from OcrExtractionRecords/ManualValidationRequests would
    // need new cross-referencing logic against live MigrationRecords to avoid double-counting across
    // that boundary - deliberately NOT attempted here, reported as a separate, deferred enhancement
    // instead, per explicit client instruction not to expand the live Others count across those
    // sources while that boundary remains ambiguous).
    //
    // STEP 12 BUSINESS CLARIFICATION (2026-12-17, client-confirmed) - RETAINED AS-IS, role
    // reclassified rather than changed: the confirmed normal workflow now requires every Others
    // document to be reclassified in Manual Validation BEFORE Ready for Migration is permitted, so a
    // genuine (CodeLookupId == null) MigrationDocument should never exist in normal operation - this
    // method's own Others bucket is therefore kept purely as a DEFENSIVE/diagnostic signal for
    // unexpected or historical records (data predating this gating rule, or any code path that
    // bypasses it - see ComputeFetchedOthersImageCounts's own comment on the confirmed source-code
    // vs. extraction-team-contract discrepancy), NOT the primary/expected source of the Dashboard's
    // live Others count going forward. ComputeFetchedOthersImageCounts (pre-migration,
    // OCR/Manual-Validation-sourced) is the primary source once wired in at Step 14; this method's
    // own alreadyMigratedIdentityKeys-style exclusion is applied on THAT method's side (it is the one
    // newly introduced), so nothing here needed to change to avoid a lifecycle overlap between the
    // two - this is a documentation-only clarification, no logic in this method changed.
    //
    // Classification predicate: CodeLookupId == null is the authoritative "currently classified
    // Others" signal (confirmed reliable for this purpose - CodeLookupId has meant exactly this,
    // unchanged, since the entity's very first revision; nothing in the codebase ever deletes or
    // deactivates a referenced CodeLookup row out from under an existing MigrationDocument; "Others"
    // is never itself a seeded CodeLookup row, only a transient sentinel string, so a real DocumentType
    // lookup can never collide with it). Status == NotApplicable is deliberately NOT used as the
    // predicate - the Step 12 investigation confirmed UpsertNotApplicableDocument
    // (MigrationService.cs:2402) sets Status = NotApplicable for ANY submitted document the external
    // API reports "N/A" for, never gated on CodeLookupId, so a validly classified document can also
    // end up NotApplicable. One residual, inherited (not Dashboard-introduced) data-quality caveat:
    // CodeLookupId can also end up null at creation time purely from an upstream lookup miss on a
    // malformed/stale DocumentTypeCode in the source OCR/Manual Validation JSON (ManualValidationService.cs:1549-1551),
    // not from a genuine Others selection - there is no further field on MigrationDocument able to
    // distinguish the two cases, so such a row is unavoidably counted as Others here; this is a
    // pre-existing upstream data-quality limitation, not something a Dashboard calculation can
    // resolve.
    //
    // Priority rule (client-confirmed, Step 12A): genuine Others classification takes priority over
    // the document's own migration outcome whenever CodeLookupId is null - confirmed reachable for
    // ANY MigrationDocumentStatus value, not just NotApplicable/Pending/Failed (Manual Validation
    // submits Others documents to the external API same as any other, so one can legitimately come
    // back Migrated/DuplicateSd too - see Step 12 investigation). This makes Others a strict,
    // unconditional override computed BEFORE the 5 existing outcome checks (which are now gated
    // `!isOthers`) rather than a 6th competing membership test over the same Status field - so the
    // existing "exactly one category, else conflict" invariant extends cleanly to 6 categories
    // without introducing any new overlap of its own. A valid (CodeLookupId != null) document whose
    // Status is NotApplicable contributes to none of the 6 categories (matches the client's own
    // "no applicable image outcome column" row) - this already falls out of the existing predicates
    // unchanged, no new code needed for that case. A valid document whose Status is Pending
    // continues to be governed entirely by the existing, unchanged Failed-Migration-under-parent-
    // status rule below.
    public static (Dictionary<string, int> Migrated, Dictionary<string, int> FailedMigration, Dictionary<string, int> DuplicateSd, Dictionary<string, int> ConfirmedDuplicate, Dictionary<string, int> Inserted, Dictionary<string, int> Others, List<(string RdCode, string Key)> ConflictingIdentities)
        ComputeImageMigrationCounts(
            IEnumerable<(int MigrationRecordId, string RdCode, string? FolderPath, string? RangeEntryNumber, int DocumentId, MigrationDocumentStatus Status, MigrationProcessingStatus? ParentProcessingStatus, string? SourceImagePath, int? CodeLookupId)> rows)
    {
        var outcomes = rows.Select(d =>
        {
            // Others is a strict override - computed first, and every other flag is forced false
            // whenever it's true, so CategoryCount can never exceed 1 purely from this document's
            // own contribution (a genuine cross-row conflict, e.g. CL-07-style independent
            // resubmission, can still make CategoryCount > 1 at the GROUPED identity level below).
            var isOthers = d.CodeLookupId is null;
            var isMigrated = !isOthers && d.Status is MigrationDocumentStatus.Migrated or MigrationDocumentStatus.Overwritten;
            var isFailedMigration = !isOthers && (d.Status == MigrationDocumentStatus.Failed
                ? d.ParentProcessingStatus != MigrationProcessingStatus.Processing
                : d.Status == MigrationDocumentStatus.Pending
                    && d.ParentProcessingStatus is MigrationProcessingStatus.Failed or MigrationProcessingStatus.RetryPending or MigrationProcessingStatus.Completed);
            var isDuplicateSd = !isOthers && d.Status == MigrationDocumentStatus.DuplicateSd;
            var isConfirmedDuplicate = !isOthers && d.Status == MigrationDocumentStatus.ConfirmedDuplicate;
            var isInserted = !isOthers && d.Status == MigrationDocumentStatus.InsertedAsNew;

            var folderKey = FetchedFolderKey("entry-migration-image", d.MigrationRecordId, d.FolderPath);
            var imageKey = DocumentImageIdentityKey("entry-migration-image", d.MigrationRecordId, d.DocumentId, d.SourceImagePath);
            var key = $"{folderKey}|entry:{d.RangeEntryNumber ?? string.Empty}|image:{imageKey}";
            return (d.RdCode, Key: key, IsMigrated: isMigrated, IsFailedMigration: isFailedMigration,
                IsDuplicateSd: isDuplicateSd, IsConfirmedDuplicate: isConfirmedDuplicate, IsInserted: isInserted,
                IsOthers: isOthers);
        }).ToList();

        var grouped = outcomes
            .GroupBy(o => (o.RdCode, o.Key))
            .Select(g => new ImageIdentityOutcome(
                g.Key.RdCode,
                g.Key.Key,
                g.Any(o => o.IsMigrated),
                g.Any(o => o.IsFailedMigration),
                g.Any(o => o.IsDuplicateSd),
                g.Any(o => o.IsConfirmedDuplicate),
                g.Any(o => o.IsInserted),
                g.Any(o => o.IsOthers)))
            .ToList();

        var conflicting = grouped
            .Where(g => g.CategoryCount > 1)
            .Select(g => (g.RdCode, g.Key))
            .ToList();

        Dictionary<string, int> CountWhere(Func<ImageIdentityOutcome, bool> predicate)
        {
            return grouped
                .Where(g => g.CategoryCount == 1 && predicate(g))
                .GroupBy(g => g.RdCode)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count());
        }

        var migrated = CountWhere(g => g.AnyMigrated);
        var failedMigration = CountWhere(g => g.AnyFailedMigration);
        var duplicateSd = CountWhere(g => g.AnyDuplicateSd);
        var confirmedDuplicate = CountWhere(g => g.AnyConfirmedDuplicate);
        var inserted = CountWhere(g => g.AnyInserted);
        var others = CountWhere(g => g.AnyOthers);

        return (migrated, failedMigration, duplicateSd, confirmedDuplicate, inserted, others, conflicting);
    }

    // One Entry-Record+Image identity's resolved outcome set, used only by ComputeImageMigrationCounts.
    private sealed record ImageIdentityOutcome(string RdCode, string Key, bool AnyMigrated, bool AnyFailedMigration, bool AnyDuplicateSd, bool AnyConfirmedDuplicate, bool AnyInserted, bool AnyOthers)
    {
        public int CategoryCount => (AnyMigrated ? 1 : 0) + (AnyFailedMigration ? 1 : 0) + (AnyDuplicateSd ? 1 : 0) + (AnyConfirmedDuplicate ? 1 : 0) + (AnyInserted ? 1 : 0) + (AnyOthers ? 1 : 0);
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

    // Step 14 (2026-12-17 final table integration): ParseFetchedImageKeys (the old per-physical-
    // folder Fetched Images key builder) is REMOVED - its only caller (the old fetchedImageCounts
    // local variable in GetStatsAsync) was replaced by the Step 5 REVISION per-split-Entry-Record
    // calculation, ComputeFetchedImageCounts (below) - confirmed via grep no other caller existed.
    // Its own documented DocumentCount-vs-DocumentsJson shortfall-placeholder convention lives on
    // unchanged inside ComputeFetchedImageCounts/ComputeFetchedOthersImageCounts, which already
    // reimplement the same idea via ParseDocumentImageIdentities' own shortfall handling.

    // Step 5 REVISION (2026-12-16, client-corrected) - per-individual-image identity key for the
    // REVISED, per-split-Entry-Record Fetched Images calculation below. Reuses the SAME path-segment
    // scheme ManualValidationService.DocumentIdentityKey already establishes for the real migration
    // workflow's own document deduplication (last 4 path segments - RD Code/Entry Folder/Document
    // Type Folder/File Name - stable across a re-fetch into a new root source path), reviewed and
    // reused here rather than reinvented, per client instruction ("reuse the actual established
    // association rules wherever possible"). Reimplemented locally (not calling
    // ManualValidationService's own private method) to keep this Dashboard calculation independent
    // of that service - same isolation rationale FetchedImageJsonItem's own comment above already
    // documents.
    //
    // Deliberately DIVERGES from DocumentIdentityKey in one respect: DocumentIdentityKey falls back
    // to RenamedFileName when ImagePath is blank, which is safe in ITS OWN narrow use (finding
    // sibling copies of one ALREADY-KNOWN document within one already-scoped processing instance)
    // but unsafe here, where this key must dedupe safely across any number of UNRELATED documents
    // application-wide - two genuinely different blank-ImagePath documents could coincidentally
    // share one RenamedFileName (or both be blank) and would be wrongly merged. Reuses the EXISTING
    // Dashboard convention instead (ParseFetchedImageKeys above): a document with no usable ImagePath
    // gets a unique, NEVER-deduplicated key instead - still counted, never silently dropped, never
    // unsafely merged. The usable-ImagePath case also runs the last-4-segments result through
    // NormalizePathIdentity, for the SAME case-insensitive/slash-normalized convention every other
    // path-based Dashboard identity already uses (Windows paths/shares are case-insensitive) -
    // DocumentIdentityKey's own raw, case-sensitive comparison was deliberately not carried over
    // verbatim, to stay consistent with this app's own established path-identity convention.
    private static string DocumentImageIdentityKey(string source, int sourceId, int itemIndex, string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return $"missing:{source}:{sourceId}:{itemIndex}";
        }

        var segments = imagePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        var scoped = segments.Length >= 4 ? string.Join('/', segments[^4..]) : imagePath.Trim();
        var normalized = NormalizePathIdentity(scoped);
        return normalized.Length > 0 ? $"img:{normalized}" : $"missing:{source}:{sourceId}:{itemIndex}";
    }

    // Parses one DocumentsJson blob (either an OcrExtractionRecords original or a
    // ManualValidationRequest's own corrected copy - both share the identical external shape) into
    // its distinct DocumentImageIdentityKey values. Malformed/null/blank JSON returns an empty list
    // (never throws) - same "no usable JSON" handling as ParseFetchedImageKeys above.
    private static List<string> ParseDocumentImageIdentities(string source, int sourceId, string? documentsJson)
    {
        if (string.IsNullOrWhiteSpace(documentsJson))
        {
            return [];
        }

        List<FetchedImageJsonItem>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<FetchedImageJsonItem>>(documentsJson, FetchedImageJsonOptions);
        }
        catch (JsonException)
        {
            return [];
        }

        if (items is null)
        {
            return [];
        }

        return items
            .Select((item, i) => DocumentImageIdentityKey(source, sourceId, i, item.ImagePath))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    // Step 5 REVISION (2026-12-16, client-corrected) - Fetched Images, redefined to represent
    // supporting document images PER APPLICABLE SPLIT ENTRY RECORD (client correction, supersedes
    // the previous per-physical-folder definition - fetchedImageCounts/ParseFetchedImageKeys above,
    // which stays untouched and still feeds the live Dashboard "Images" row until the revised
    // row-integration step). Implemented in isolation only, per client instruction - NOT called
    // from GetStatsAsync, NOT wired into DashboardRowDto.
    //
    // Per-SOURCE cross-product (client requirement #4: "if different titles or processing groups
    // contribute different document sets, ensure only the applicable documents are associated with
    // each Entry Record" - confirmed against the real migration workflow's own association rule,
    // ManualValidationService.BuildMigrationRecordForRangeValue/GetOrCreateMigrationRecordWithTitle:
    // EVERY title sharing one Entry Number group contributes its OWN full DocumentsJson to EVERY
    // split rangeValue of that SAME group - a genuine cross-join, already confirmed intended
    // business behavior for Manual Validation/Migration - never a partitioned subset of documents
    // per individual Entry Number WITHIN one source). "Source" here uses exactly the same per-row
    // granularity Step 4's effective-range selection already established per OcrExtractionRecords
    // row: either that row's own original (range, documents) pair, or - when linked
    // ManualValidationRequest row(s) exist - EACH linked row's own EFFECTIVE (range, documents)
    // pair, one source per linked row (never collapsed to a single representative value the way
    // Step 4's own distinct-text dedup does, because two sibling corrections sharing identical
    // range TEXT can still carry DIFFERENT DocumentsJson - collapsing them here would silently lose
    // one source's own images). Each source's own split Entry Numbers are cross-joined ONLY against
    // that SAME source's own image identities - never against another source's unrelated documents
    // - exactly matching mandatory scenario "three Entry Records with document sets of 2,2,3 images
    // -> 7" (three independent single-Entry-Number sources, each with its own disjoint 2/2/3 images,
    // zero overlap). The final Distinct() per folder/RD is what then correctly collapses duplicate
    // (entry, image) pairs across sources that genuinely share both the same Entry Number text AND
    // the same physical image (mandatory scenario "three Entry Records, two Titles referencing the
    // same two images -> 6, not 12").
    //
    // A source's EFFECTIVE documents: that linked ManualValidationRequest row's own DocumentsJson
    // when it parses to at least one usable image identity, otherwise the OCR row's own original
    // documents (including that OCR row's own DocumentCount-shortfall placeholders, see below) -
    // the same no-blind-union, fallback-only-when-blank selection rule Step 4 already established
    // for EntryNumberRange, applied symmetrically here to DocumentsJson (client requirement #5:
    // "review whether Manual Validation modifies the applicable supporting document sets as well as
    // EntryNumberRange... use the authoritative document association data").
    //
    // DocumentCount-shortfall placeholders (see ParseFetchedImageKeys above) are computed ONCE per
    // OCR row, from that row's OWN original DocumentsJson/DocumentCount, and reused as the FALLBACK
    // document set for every source of that row (whether the row itself, or a linked
    // ManualValidationRequest with no usable documents of its own) - never recomputed against an
    // MV row's own corrected documents, since ManualValidationRequest carries no DocumentCount field
    // of its own to compare against. This is a KNOWN, DOCUMENTED LIMITATION: an undercount in an
    // EFFECTIVE (Manual-Validation-corrected) document set cannot be detected the same way an OCR
    // original's can; see this method's caller/report for the full limitation.
    //
    // Never reads MigrationRecords/MigrationDocuments at all (client requirement: "must be available
    // before migration records are created") - purely OcrExtractionRecords + ManualValidationRequests
    // - so repeated extraction/migration attempts and every migration outcome (success, failure,
    // duplicate resolution, Others reclassification, migration-side staging renames) structurally
    // cannot change this count, by construction, not by a special-cased filter.
    // Step 15A.2 (2026-12-18, CL-07 Fetched Images lifecycle reconciliation - supersedes Step
    // 15A.1's own representedOcrEntryPairs-only exclude/replace design): Step 15A.1 excluded a
    // verified source association's ENTIRE image set and relied on the caller to replace it with
    // that MigrationRecord's own MigrationDocuments - confirmed defect (V07): when a source image
    // never gets its own MigrationDocument row (duplicate-flagged at creation, incomplete staging,
    // or any other migration-side exclusion reason), it vanished from Fetched Images entirely,
    // even though it was genuinely fetched. Per the confirmed business rule ("a fetched image must
    // not disappear from Fetched Images merely because it is excluded from migration
    // preparation... Fetched Images must not be derived exclusively from MigrationDocuments after
    // migration preparation"), this method now RECONCILES at the individual image level instead:
    // for each (OcrExtractionRecordId, EntryNumber) pair actually consumed by 1+ MigrationRecords
    // (migrationRecordIdsByOcrEntryPair), the applicable image set for each such MigrationRecord is
    // the UNION of its own persisted MigrationDocument image identities with any of this source
    // association's own effective images that have no matching MigrationDocument anywhere among
    // the records sharing this one source (so a genuinely migrated image is never double-listed
    // under its own submission, but an unmatched one is never silently dropped either). When
    // exactly one MigrationRecord consumed this source association (the common case), every
    // unmatched source image is safely attributed to it. When MORE THAN ONE MigrationRecord shares
    // one source association (a genuine independent resubmission, CL-07), an unmatched source
    // image's true owner is ambiguous - per explicit instruction ("verify which source images
    // belong to each migration submission... do not duplicate the entire source document set into
    // each parent"), it is never duplicated into every parent; it is instead counted once under
    // the same provisional per-entry key a not-yet-migrated association would use - a reported,
    // honest limitation (see this method's caller/report), never a guessed attribution. A source
    // association with NO MigrationRecord at all is entirely unaffected - unchanged from Step
    // 15A.1/the original Step 5 design.
    public static Dictionary<string, int> ComputeFetchedImageCounts(
        IEnumerable<(int Id, string RdCode, string? FolderPath, string? EntryNumberRange, string? DocumentsJson, int DocumentCount)> ocrRows,
        ILookup<int, (string? EntryNumberRange, string? DocumentsJson)> manualValidationCorrectionsByOcrId,
        ILookup<(int OcrExtractionRecordId, string EntryNumber), int>? migrationRecordIdsByOcrEntryPair = null,
        ILookup<int, string>? migrationDocumentImageKeysByMigrationRecordId = null)
    {
        var pairs = new List<(string RdCode, string Key)>();

        foreach (var r in ocrRows)
        {
            var folderKey = FetchedFolderKey("image-entry", r.Id, r.FolderPath);

            var ocrImageKeys = ParseDocumentImageIdentities("entry-image", r.Id, r.DocumentsJson);
            var ocrShortfall = r.DocumentCount - ocrImageKeys.Count;
            var ocrImageKeysWithShortfall = ocrShortfall > 0
                ? ocrImageKeys.Concat(Enumerable.Range(0, ocrShortfall).Select(i => $"shortfall:{r.Id}:{i}")).ToList()
                : ocrImageKeys;

            var mvSources = manualValidationCorrectionsByOcrId[r.Id].ToList();

            var sources = mvSources.Count == 0
                ? new List<(string? Range, List<string> Images)> { (r.EntryNumberRange, ocrImageKeysWithShortfall) }
                : mvSources.Select(m =>
                {
                    var mvImageKeys = ParseDocumentImageIdentities("entry-image", r.Id, m.DocumentsJson);
                    return (
                        Range: string.IsNullOrWhiteSpace(m.EntryNumberRange) ? r.EntryNumberRange : m.EntryNumberRange,
                        Images: mvImageKeys.Count > 0 ? mvImageKeys : ocrImageKeysWithShortfall);
                }).ToList();

            foreach (var source in sources)
            {
                var entries = EntryNumberCsvParser.Split(source.Range)
                    .Where(v => v is not null && v.Trim().Length > 0 && !v.Contains(','))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (entries.Count == 0 || source.Images.Count == 0)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    var migrationRecordIds = migrationRecordIdsByOcrEntryPair is null
                        ? new List<int>()
                        : migrationRecordIdsByOcrEntryPair[(r.Id, entry!)].Distinct().ToList();

                    if (migrationRecordIds.Count == 0)
                    {
                        // Not yet represented by any MigrationRecord - unchanged provisional
                        // per-entry behavior (Step 5/15A.1), entirely unaffected.
                        foreach (var image in source.Images)
                        {
                            pairs.Add((r.RdCode, Key: $"{folderKey}|entry:{entry}|image:{image}"));
                        }

                        continue;
                    }

                    if (migrationRecordIds.Count == 1)
                    {
                        // Common case - exactly one verified submission consumed this source
                        // association. Every one of its own migrated images, UNIONED with any of
                        // this source's own images that never got a MigrationDocument (safely
                        // attributable here - there is only one possible owner), is this
                        // submission's own applicable Fetched Images contribution.
                        var migrationRecordId = migrationRecordIds[0];
                        var ownImages = migrationDocumentImageKeysByMigrationRecordId is null
                            ? Enumerable.Empty<string>()
                            : migrationDocumentImageKeysByMigrationRecordId[migrationRecordId];
                        var union = ownImages.Concat(source.Images).Distinct(StringComparer.Ordinal);
                        foreach (var imageKey in union)
                        {
                            pairs.Add((r.RdCode, Key: $"migration-record:{migrationRecordId}|image:{imageKey}"));
                        }

                        continue;
                    }

                    // More than one MigrationRecord shares this one source association - a genuine
                    // independent resubmission (CL-07). Each submission's own reliably-owned
                    // (migrated) images are counted under its own identity; a source image with no
                    // matching MigrationDocument among ANY of them has ambiguous ownership and is
                    // never duplicated into every parent (see this method's own comment).
                    var allOwnedImages = migrationRecordIds
                        .SelectMany(id => migrationDocumentImageKeysByMigrationRecordId is null ? Enumerable.Empty<string>() : migrationDocumentImageKeysByMigrationRecordId[id])
                        .ToHashSet(StringComparer.Ordinal);

                    foreach (var migrationRecordId in migrationRecordIds)
                    {
                        var ownImages = migrationDocumentImageKeysByMigrationRecordId is null
                            ? Enumerable.Empty<string>()
                            : migrationDocumentImageKeysByMigrationRecordId[migrationRecordId];
                        foreach (var imageKey in ownImages.Distinct(StringComparer.Ordinal))
                        {
                            pairs.Add((r.RdCode, Key: $"migration-record:{migrationRecordId}|image:{imageKey}"));
                        }
                    }

                    foreach (var imageKey in source.Images.Where(img => !allOwnedImages.Contains(img)).Distinct(StringComparer.Ordinal))
                    {
                        pairs.Add((r.RdCode, Key: $"{folderKey}|entry:{entry}|image:{imageKey}"));
                    }
                }
            }
        }

        return pairs
            .GroupBy(p => p.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count());
    }

    // STEP 12 REVISION (2026-12-17, superseding the earlier Step 12A MigrationDocuments-only
    // extension, per client's confirmed Others business workflow): genuine Others documents are
    // identified and reclassified entirely within Manual Validation, BEFORE Ready for Migration is
    // permitted - so in the confirmed normal workflow, Others must be counted PRE-migration, from
    // OcrExtractionRecords/ManualValidationRequests, not from MigrationDocuments. Deliberately
    // isolated - NOT called from GetStatsAsync, NOT wired into DashboardRowDto (per client
    // instruction, new-row integration stays deferred to Step 14).
    //
    // Reuses Step 4/5's own (range, documents)-per-source resolution structure and fallback rules
    // VERBATIM (never reimplemented) - mirrors ComputeFetchedImageCounts's exact per-OcrExtractionRecords-
    // row loop, per-linked-ManualValidationRequest source selection (a source's EFFECTIVE documents:
    // that linked row's own DocumentsJson when it parses to at least one usable image identity,
    // otherwise the OCR row's own original documents+shortfall placeholders - the same
    // no-blind-union, fallback-only-when-blank rule Step 4/5 already established), per-source
    // Entry Number splitting (EntryNumberCsvParser.Split, same post-filter), and the final
    // Distinct()-per-RD collapse. This single reuse point is also what satisfies "when an applicable
    // Manual Validation document correction exists, its effective classification must supersede the
    // original OCR classification" automatically - the classification fields live on the exact same
    // JSON item Step 5's own selection rule already picks, so no separate "effective classification"
    // resolution step was needed.
    //
    // Classification predicate: mirrors ManualValidationService's OWN MigrationDocument-creation-time
    // resolution EXACTLY (ManualValidationService.cs:1549-1551) - documentName = item.DocumentId ??
    // item.DocumentTypeCode ?? "", Others = documentName does NOT resolve against the live
    // DocumentType CodeLookup Code set (`validDocumentTypeCodes`, expected built unfiltered by
    // IsActive, matching that same method's own dictionary build at ManualValidationService.cs:1217-1219)
    // - NOT a bare `documentName == "OTHERS"` string check, so a malformed/stale/unseeded
    // DocumentTypeCode from upstream OCR/Manual Validation data is classified identically here and at
    // real MigrationDocument creation (same lookup-miss rule, never a second, possibly-drifting
    // definition - this is the "precise sentinel... and lookup resolution logic" verification this
    // step required). Critically, `item.DocumentTypeCode` is a PERMANENT "was once Others, stays
    // editable" marker (ApplyDocumentTypeChange/IsOthersEligible, ManualValidationService.cs:783-805) -
    // it is NEVER left blank after a correction, only `DocumentId` is overwritten with the real code -
    // so this predicate reads EFFECTIVE classification off `DocumentId` first, exactly mirroring the
    // MigrationDocument-creation fallback chain, and an originally-Others-but-now-corrected document
    // correctly stops contributing to Others the moment its DocumentId changes, even though
    // DocumentTypeCode stays "OTHERS" forever (the direct Manual-Validation-JSON-level analogue of
    // MigrationDocument.WasOriginallyOthers vs CodeLookupId - same pattern, same reasoning).
    //
    // Lifecycle dedup - Step 17A (2026-12-19, REG-18 correction, supersedes the Step 15A.2
    // `alreadyMigratedIdentityKeys` design below this comment block's own history): the ORIGINAL
    // exclusion keyed solely on normalized FolderPath+EntryNumber+OriginalImageIdentity, with NO
    // submission-level disambiguator at all once both the folder path and image path resolve
    // (FetchedFolderKey/DocumentImageIdentityKey are deliberately insensitive to their own
    // `source`/`id` tag in that case - see those helpers' own comments). Confirmed defect (REG-18):
    // an image migrated under Submission A could suppress a genuinely independent Submission B's
    // still-pending Others classification merely because both shared the same physical
    // folder+Entry Number+image path - violating CL-07's own independent-submission rule and
    // AC55-07.
    //
    // Corrected design: the exclusion is now SOURCE-ASSOCIATION-AWARE, reusing the EXACT SAME
    // `migrationRecordIdsByOcrEntryPair`/`migrationDocumentImageKeysByMigrationRecordId` lookups
    // `ComputeFetchedImageCounts` already consumes (no new query - GetStatsAsync already builds
    // both; Step 17A safeguard #15, "no additional database round trips"). An Others candidate
    // for THIS source row's (OcrExtractionRecordId, EntryNumber) pair is excluded ONLY when its
    // image key is among the ACTUAL persisted MigrationDocument image keys of the MigrationRecord(s)
    // that this EXACT pair's own MigrationRecordTitle(s) reference - never merely because some
    // OTHER, unrelated OcrExtractionRecordId/submission happens to have migrated an identical
    // physical image path. This mirrors `ComputeFetchedImageCounts`'s own per-source-pair
    // reconciliation (Step 15A.2) exactly, so both Images and Others now resolve lifecycle overlap
    // the SAME way, from the SAME relationships.
    //
    // Consequences (Step 17A safeguards): an unrelated independent submission (different
    // OcrExtractionRecordId) can never suppress this source's own Others image (safeguard #7) -
    // `migrationRecordIdsByOcrEntryPair` is keyed by THIS row's own (r.Id, entry), so a different
    // OCR row's migrated images are never consulted. A MigrationRecord with NO traceable
    // OcrExtractionRecordId (legacy/orphan) never appears in `migrationRecordIdsByOcrEntryPair` at
    // all (built only from Titles with a non-null OcrExtractionRecordId), so it can never exclude
    // ANY Others image anywhere (safeguard #10 - no broad exclusion from a missing relationship).
    // When more than one MigrationRecord shares one source association (CL-07 independent
    // resubmission), EVERY one of their own persisted image keys is unioned into the exclusion set
    // for that pair (safeguard #9 - each record's OWN MigrationDocuments are inspected; nothing is
    // assumed to belong to every parent). A missing-FolderPath/ImagePath identity still falls into
    // its own "missing:{source}:{id}" fallback tier, which differs by construction between the OCR
    // and MigrationRecord call sites, so it still can never be matched/deduped across that boundary
    // (safeguard #11, same documented limitation as before, unchanged).
    //
    // A DocumentCount-shortfall placeholder (see ParseFetchedImageKeys) carries NO DocumentId/
    // DocumentTypeCode evidence at all - conservatively NEVER counted as Others here (no evidence is
    // invented either way; it is still counted elsewhere, under Fetched Images, exactly as before) -
    // an explicit, reported limitation, not a silent assumption.
    private class OthersAwareDocumentJsonItem
    {
        public string? ImagePath { get; set; }
        public string? DocumentId { get; set; }
        public string? DocumentTypeCode { get; set; }
    }

    private static List<(string Key, bool IsOthers)> ParseDocumentImageIdentitiesWithClassification(
        string source, int sourceId, string? documentsJson, IReadOnlySet<string> validDocumentTypeCodes)
    {
        if (string.IsNullOrWhiteSpace(documentsJson))
        {
            return [];
        }

        List<OthersAwareDocumentJsonItem>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<OthersAwareDocumentJsonItem>>(documentsJson, FetchedImageJsonOptions);
        }
        catch (JsonException)
        {
            return [];
        }

        if (items is null)
        {
            return [];
        }

        return items.Select((item, i) =>
        {
            var key = DocumentImageIdentityKey(source, sourceId, i, item.ImagePath);
            var documentName = item.DocumentId ?? item.DocumentTypeCode ?? string.Empty;
            var isOthers = !validDocumentTypeCodes.Contains(documentName);
            return (key, isOthers);
        }).ToList();
    }

    // Step 15A.2 (2026-12-18, CL-07 Fetched Images lifecycle reconciliation - supersedes Step
    // 15A.1's own representedOcrEntryPairs parameter here, which this REMOVES): an entry/combo-
    // level exclusion is no longer applied to Others at all. A classification-only correction (or
    // the mere existence of a MigrationRecord for a SIBLING image in the same submission) must
    // never change whether THIS specific image shows as Others (client instruction, Step 15A.2
    // section 1: "A classification-only correction must not change Fetched Images" - the same
    // principle applies to Others, its sibling calculation). Step 17A (2026-12-19, REG-18
    // correction) replaced the PER-IMAGE, cross-submission `alreadyMigratedIdentityKeys` exclusion
    // with the source-association-aware `migrationRecordIdsByOcrEntryPair`/
    // `migrationDocumentImageKeysByMigrationRecordId` pair below (see this method's own leading
    // comment) - a specific image that already has its own persisted MigrationDocument (a
    // persisted migration ASSOCIATION, under whatever Status it actually holds - Migrated,
    // Pending, Failed, DuplicateSd, etc. - never a claim of a SUCCESSFUL migration outcome) under
    // THIS EXACT source association must never ALSO surface as Others, but an identical physical
    // image migrated under an unrelated, independent submission no longer suppresses it. Step 18
    // final-closure review (2026-12-19, SAFEGUARD-REVIEW-1/targeted-verification) confirmed this
    // is the intended, consistent design: once persisted, the image is tracked under its own
    // actual Images outcome column (or none, if NotApplicable/still-Pending-under-an-unresolved-
    // parent) instead, never double-listed as both Others and something else.
    public static Dictionary<string, int> ComputeFetchedOthersImageCounts(
        IEnumerable<(int Id, string RdCode, string? FolderPath, string? EntryNumberRange, string? DocumentsJson, int DocumentCount)> ocrRows,
        ILookup<int, (string? EntryNumberRange, string? DocumentsJson)> manualValidationCorrectionsByOcrId,
        IReadOnlySet<string> validDocumentTypeCodes,
        ILookup<(int OcrExtractionRecordId, string EntryNumber), int>? migrationRecordIdsByOcrEntryPair = null,
        ILookup<int, string>? migrationDocumentImageKeysByMigrationRecordId = null)
    {
        var pairs = new List<(string RdCode, string Key)>();

        foreach (var r in ocrRows)
        {
            var folderKey = FetchedFolderKey("image-entry", r.Id, r.FolderPath);

            // Shortfall placeholders deliberately NOT appended here (unlike ComputeFetchedImageCounts) -
            // see this method's own leading comment on why a shortfall placeholder can never be
            // classified Others.
            var ocrItems = ParseDocumentImageIdentitiesWithClassification("entry-image", r.Id, r.DocumentsJson, validDocumentTypeCodes);

            var mvSources = manualValidationCorrectionsByOcrId[r.Id].ToList();

            var sources = mvSources.Count == 0
                ? new List<(string? Range, List<(string Key, bool IsOthers)> Items)> { (r.EntryNumberRange, ocrItems) }
                : mvSources.Select(m =>
                {
                    var mvItems = ParseDocumentImageIdentitiesWithClassification("entry-image", r.Id, m.DocumentsJson, validDocumentTypeCodes);
                    return (
                        Range: string.IsNullOrWhiteSpace(m.EntryNumberRange) ? r.EntryNumberRange : m.EntryNumberRange,
                        Items: mvItems.Count > 0 ? mvItems : ocrItems);
                }).ToList();

            foreach (var source in sources)
            {
                var entries = EntryNumberCsvParser.Split(source.Range)
                    .Where(v => v is not null && v.Trim().Length > 0 && !v.Contains(','))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (entries.Count == 0 || source.Items.Count == 0)
                {
                    continue;
                }

                // Resolved per distinct image identity WITHIN this one source - "any copy of this
                // exact identity is still Others" (defensive/tolerant of an unexpected duplicate
                // item sharing one key, rather than throwing or picking an arbitrary one).
                var othersByKey = source.Items
                    .GroupBy(i => i.Key)
                    .Where(g => g.Any(i => i.IsOthers))
                    .Select(g => g.Key)
                    .ToList();

                if (othersByKey.Count == 0)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    // Step 17A (REG-18 correction) - computed ONCE per entry (not per entry x
                    // imageKey): the set of image keys ACTUALLY migrated under THIS EXACT source
                    // association's (r.Id, entry) pair, via whichever MigrationRecord(s) this
                    // pair's own MigrationRecordTitle(s) reference. An unrelated OcrExtractionRecord
                    // (a different, independent submission) is never consulted - its migrated
                    // images live under a DIFFERENT (OcrExtractionRecordId, EntryNumber) key and are
                    // therefore structurally unreachable here.
                    var migratedImageKeysForThisPair = migrationRecordIdsByOcrEntryPair is null
                        ? null
                        : migrationRecordIdsByOcrEntryPair[(r.Id, entry!)]
                            .SelectMany(id => migrationDocumentImageKeysByMigrationRecordId is null ? Enumerable.Empty<string>() : migrationDocumentImageKeysByMigrationRecordId[id])
                            .ToHashSet(StringComparer.Ordinal);

                    foreach (var imageKey in othersByKey)
                    {
                        if (migratedImageKeysForThisPair is not null && migratedImageKeysForThisPair.Contains(imageKey))
                        {
                            continue;
                        }

                        pairs.Add((r.RdCode, Key: $"{folderKey}|entry:{entry}|image:{imageKey}"));
                    }
                }
            }
        }

        return pairs
            .GroupBy(p => p.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count());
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
        // EntryNumberRange added (Dashboard Step 4, 2026-12-16, client-corrected): same single
        // query, no extra round trip - ready for ComputeFetchedEntryRecordCounts (see that
        // method's own comment) whenever a future step wires the Entry Record Record Type in.
        // Not consumed anywhere yet - this step implements the calculation in isolation only, per
        // client instruction.
        // FolderPath is explicitly re-annotated (string?) here (Step 15 build cleanup) - the
        // OcrExtractionRecord entity itself declares this column non-nullable (defaults to
        // string.Empty), but every downstream consumer (FetchedFolderKey/ComputeFetchedImageCounts/
        // ComputeEffectiveEntryNumberRangeRows/ComputeFetchedOthersImageCounts) already treats a
        // blank FolderPath defensively as "no usable path", so this is a type-level alignment with
        // how the value is actually used, not a behavior change - the cast is compile-time only
        // (no CLR effect for a reference type), removing the 3 CS8620 nullability-mismatch warnings
        // that existed at every one of this row set's 3 call sites without touching business logic.
        var ocrFolderAndDocRows = await _context.OcrExtractionRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .Select(r => new { r.Id, RdCode = r.RdCode!, FolderPath = (string?)r.FolderPath, r.DocumentCount, r.DocumentsJson, r.EntryNumberRange })
            .ToListAsync(cancellationToken);

        // Step 4 REVISION (2026-12-16, client-corrected): one combined query for every
        // ManualValidationRequest linked to an OcrExtractionRecord - EntryNumberRange (Step 4) and
        // DocumentsJson (Step 5 REVISION, added same day, same query, no extra round trip - both
        // corrections come from the SAME row anyway, so pulling DocumentsJson here instead of a
        // second query lets ComputeFetchedImageCounts below pair each source row's own corrected
        // range with that SAME row's own corrected documents, never an unrelated sibling's).
        // Deliberately NOT filtered by MigratedAt or Status for either field - the client
        // requirement is explicit that a correction must stay effective even after the record has
        // since migrated, so a migrated/ReadyForMigration sibling's values are read exactly like
        // any other. Not consumed by Dashboard row construction yet, same as
        // ocrFolderAndDocRows.EntryNumberRange above.
        var manualValidationCorrectionSourceRows = (await _context.ManualValidationRequests.AsNoTracking()
            .Where(r => r.OcrExtractionRecordId != null)
            .Select(r => new { OcrExtractionRecordId = r.OcrExtractionRecordId!.Value, r.EntryNumberRange, r.DocumentsJson })
            .ToListAsync(cancellationToken));
        var correctedEntryRangesByOcrId = manualValidationCorrectionSourceRows
            .ToLookup(r => r.OcrExtractionRecordId, r => r.EntryNumberRange);
        var manualValidationCorrectionsByOcrId = manualValidationCorrectionSourceRows
            .ToLookup(r => r.OcrExtractionRecordId, r => (r.EntryNumberRange, r.DocumentsJson));

        // Step 8 CORRECTION (2026-12-16, client-approved): one query only - FolderPath/Id, reused
        // below for BOTH the Empty Folders Dashboard column and the Fetched Folder identity (the
        // old emptyFolderCounts was a second, separate SQL-side GroupBy/Count row-count query
        // against this SAME table, removed below).
        var emptyFolderPathRows = await _context.EmptyFolderRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .Select(r => new { r.Id, RdCode = r.RdCode!, r.FolderPath })
            .ToListAsync(cancellationToken);

        // Step 8 CORRECTION (2026-12-16, client-approved): replaces the old raw row-count
        // (GroupBy(RdCode).Count()), which relied only on EmptyFolderRecordConfiguration's DB-level
        // unique index on the EXACT FolderPath string - that index does not catch two different
        // strings representing the SAME physical folder (case, trailing separator, slash direction,
        // surrounding whitespace), so a format variation could inflate the count. Same pattern
        // already established for Failed Extraction (Step 2, failedExtractionFolderCounts below) -
        // FetchedFolderKey/NormalizePathIdentity, grouped by RdCode, Distinct().Count() per RD.
        // GetValueOrDefault below already returns 0 (never null) for an RD with no empty folders.
        var emptyFolderCounts = emptyFolderPathRows
            .Select(r => (r.RdCode, Key: FetchedFolderKey("empty", r.Id, r.FolderPath)))
            .GroupBy(r => r.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count());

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

        // Fetched Images - Step 14 (2026-12-17 final table integration) established the Step 5
        // REVISION per-split-Entry-Record calculation basis (ComputeFetchedImageCounts), superseding
        // the old per-physical-folder definition this used to compute inline via
        // ParseFetchedImageKeys (that method/local variable is obsolete and removed - confirmed via
        // grep no other caller exists). Step 15A/15A.1 (2026-12-18, CL-07 finalization) moved the
        // actual ComputeFetchedImageCounts call further down this method (see
        // fetchedImageCountsBySplitEntryRecord below, near entryFetchedCounts) because it now needs
        // representedOcrEntryPairs, which in turn depends on migrationTitleFolderRows - not yet
        // built at this point in the method.

        // Failed Extraction (revised Dashboard STEP 2, 2026-12-15) - distinct PHYSICAL FOLDER count
        // per RD from FailedExtractionRecords, reusing failedExtractionPathRows above (no extra
        // query) and the same normalized-FolderPath identity (FetchedFolderKey) Fetched Folder
        // already uses - a physical folder with more than one FailedExtractionRecords row (repeated
        // failed fetch attempts) or more than one Title Sequence against it counts once, never
        // multiplied. Folder Record Type only; a missing/blank FolderPath falls back to a per-row
        // "missing:failed-extraction:{id}" key via that same helper, so unrelated blank-path rows
        // are never wrongly collapsed together.
        //
        // Deliberately counts whatever is CURRENTLY present in FailedExtractionRecords - nothing
        // added, nothing excluded. No timestamp-based filtering against OcrExtractionRecords is
        // applied here (client-confirmed, 2026-12-15: do not exclude a failed folder merely because
        // an older successful OCR record exists) - an RD can have a brand-new failure sitting right
        // next to an old, unrelated success and both are fully visible on their own terms.
        //
        // Whether a resolved/reprocessed failure actually stops counting here depends entirely on
        // the external fetch/extraction pipeline removing or updating its own FailedExtractionRecords
        // row once resolved - confirmed earlier (Dashboard Step 2 analysis) that DCT_SD itself never
        // inserts/updates/deletes this table. That external cleanup behaviour is UNVERIFIED - see
        // this step's own outstanding-dependency note; this calculation can only ever reflect
        // whatever the external pipeline currently leaves in the table, not guarantee the decrement
        // itself.
        var failedExtractionFolderCounts = failedExtractionPathRows
            .Select(r => (r.RdCode, Key: FetchedFolderKey("failed-extraction", r.Id, r.FolderPath)))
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

        // STEP 6 (current Dashboard review, client-approved 2026-12-16) - Manual Validation is now a
        // status-agnostic, physical-folder count: a folder counts here while ANY of its active
        // ManualValidationRequest rows (any Status - TargetRdNotIdentified, IncompleteExtraction OR
        // ReadyForMigration alike, mvRowsWithKey already applies no Status filter) still has at
        // least one expected split EntryNumberRange value that either (a) has no MigrationRecordTitle
        // yet, or (b) has one whose parent MigrationRecord.ApiResponseAt is still null. Status-
        // agnostic is deliberate: a prior "exclude IncompleteExtraction" design was withdrawn because
        // assigning an RD Code (TargetRdNotIdentified -> IncompleteExtraction, ManualValidationService.
        // SaveAsync) must NOT itself cause a premature decrement here. ApiResponseAt is stamped
        // unconditionally by MigrationService.ProcessMigrationGroupAsync right after
        // CreateSdConversionAsync returns - for success, business failure, connection failure AND
        // timeout alike (SdAutoConversionClient catches HttpRequestException/TaskCanceledException
        // internally and returns a normal result rather than throwing), so it reliably distinguishes
        // "API invoked at least once" from "never invoked" for every case except a hard process
        // crash/cancellation strictly mid-flight - an acknowledged, unclosed edge case (Step 6
        // analysis), not something this calculation can close without a workflow/schema change.
        //
        // Reuses the same EntryNumberCsvParser.Split/(RequestNumber, RangeValue) matching convention
        // already established by Ready for Migration's own outstandingFolderCounts above (Source A) -
        // same null/blank fallback, same default/ordinal string equality, same deliberate omission of
        // TitleSequence (RequestNumber alone already pins one specific Title). One extra query here
        // (apiResponseByCombo), scoped by RequestNumber IN (...) like existingCombosForRfm already is
        // - no N+1, no per-row query.
        var mvRequestNumbers = mvRowsWithKey.Select(r => r.RequestNumber).Distinct().ToList();
        var apiResponseByCombo = (await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => mvRequestNumbers.Contains(t.RequestNumber))
            .Select(t => new { t.RequestNumber, t.RangeEntryNumber, t.MigrationRecord.ApiResponseAt })
            .ToListAsync(cancellationToken))
            .ToLookup(e => (e.RequestNumber, RangeValue: e.RangeEntryNumber ?? string.Empty), e => e.ApiResponseAt);

        // Multiple Titles/split Entry Numbers/supporting documents never multiply the folder count -
        // grouped and Distinct()'d by the same per-folder Key used everywhere else in this method; a
        // folder with several outstanding rows/splits still only ever contributes once per RD.
        // GetValueOrDefault below already returns 0 (never null) for an RD with nothing outstanding.
        var manualValidationCounts = mvRowsWithKey
            .Where(r => EntryNumberCsvParser.Split(r.EntryNumberRange)
                .Select(v => v ?? string.Empty)
                .Any(v =>
                {
                    var responses = apiResponseByCombo[(r.RequestNumber, v)];
                    return !responses.Any() || responses.Any(a => a is null);
                }))
            .GroupBy(r => r.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Key).Distinct().Count());

        // Step 14 (2026-12-17 final table integration): the Incomplete Extraction and Ready for
        // Migration Dashboard columns are REMOVED (client instruction - obsolete columns). Their
        // backing calculations (lonePartialExtractionRows/incompleteExtractionCounts,
        // rfmRows/rfmRequestNumbers/existingCombosForRfm/outstandingFolderCounts) are removed too -
        // confirmed via repo-wide grep immediately before removal that nothing else reads any of
        // these identifiers. mvRowsWithKey itself is still needed below (Manual Validation column).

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
        // one extra projected column, no new DB round trip. RangeEntryNumber added (Step 14,
        // 2026-12-17 final table integration) - needed by ComputeEntryRecordMigrationCounts/
        // ComputeActivatedEntryRecordCounts's own provisional Entry Record identity, same query,
        // no new round trip.
        var migrationParentRows = await _context.MigrationRecords.AsNoTracking()
            .Where(m => m.RdCode != null)
            .Select(m => new { m.Id, RdCode = m.RdCode!, m.ProcessingStatus, m.SdStatus, m.TargetSystemValidation, m.TargetSystemActivationStatus, m.RangeEntryNumber })
            .ToListAsync(cancellationToken);

        // Legacy per-title status (MigrationRecordTitle.MigrationStatus) is only ever consulted
        // below when ProcessingStatus was never stamped at all (pre-redesign rows) - ConsolidatedMigrationStatus
        // itself already encodes that precedence. A parent with zero title rows, or none matching,
        // simply yields an empty list via GetValueOrDefault below - never a guess, never a crash.
        var legacyStatusRows = await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.MigrationRecord.RdCode != null && t.MigrationRecord.ProcessingStatus == null)
            .Select(t => new { t.MigrationRecordId, t.MigrationStatus })
            .ToListAsync(cancellationToken);

        var legacyStatusesByParent = legacyStatusRows
            .GroupBy(t => t.MigrationRecordId)
            .ToDictionary(g => g.Key, g => g.Select(t => t.MigrationStatus).Distinct().ToList());

        // Step 14 (2026-12-17 final table integration) - same underlying rows, as an ILookup
        // (never-throwing-on-missing-key indexer) for ComputeEntryRecordMigrationCounts's own
        // signature, which expects exactly that shape (Step 9's own established contract) - no new
        // query, just a second in-memory view over legacyStatusRows.
        var legacyStatusesByParentLookup = legacyStatusRows.ToLookup(t => t.MigrationRecordId, t => t.MigrationStatus);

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

        // Step 14 (2026-12-17 final table integration): readyForMigrationParentCounts (the old
        // Ready for Migration column), folderWipCounts/autoMigrationPreCreationCounts (the old WIP
        // column), and the entire Folder-level Migrated/Failed Migration/Activated calculation that
        // used to live here (completedNullSdStatusIds/completedNullSdStatusIdsWithDocuments/
        // folderMigrationOutcomes/migratedFolderCountsNew/failedMigrationFolderCountsNew/
        // activatedFolderCountsNew) are all REMOVED - obsolete columns, confirmed via grep that
        // nothing else reads any of these identifiers. Per the client's confirmed Step 14 business
        // requirement, Migrated/Failed Migration/Activated now apply ONLY to the Entry Record
        // Record Type (Folder displays N/A for all three) - see ComputeUniqueEntryRecordCounts
        // below, which replaces this block's role using the unique RdCode+Entry Number identity-
        // based calculation instead of this Dashboard-specific Folder-level deviation. Explicitly
        // reported (Step 14 discrepancy #1,
        // carried over from Step 13): this Folder-level calculation was, until this step, the ONLY
        // thing wired to the live "Activated" column - removing it here is the direct resolution of
        // that previously-flagged contradiction.

        // OcrExtractionRecordId/RangeEntryNumber added (Step 15A.1, 2026-12-18, CL-07 promotion
        // safety correction) - same query, no new round trip. Feeds representedOcrEntryPairs
        // below: the real, FK-grounded (OcrExtractionRecordId, RangeEntryNumber) pairs that a
        // MigrationRecordTitle actually represents, so Fetched Images/Others can exclude exactly
        // the source association a MigrationRecord consumes - never an entire shared
        // folder+Entry Number combo, which would wrongly suppress an unrelated, still-pending
        // sibling association (see that set's own comment for the confirmed regression this
        // replaces).
        //
        // Final business rule correction (2026-12-19, Unique Entry Record Counting) - the
        // FolderPath resolved here (via OcrExtractionRecord.FolderPath) is now used ONLY by
        // Images (ComputeFetchedImageCounts/ComputeFetchedOthersImageCounts, both still
        // FolderPath/source-association based per this correction's explicit instruction to
        // preserve Images' own CL-07 counting unchanged). Entry Record's own identity no longer
        // uses FolderPath at all (RdCode+individual Entry Number only - see
        // ComputeUniqueEntryRecordCounts below), so the old per-MigrationRecord FolderPath
        // resolution/ambiguity-logging block (folderPathByMigrationRecordId,
        // _loggedAmbiguousEntryRecordFolderPaths) that used to feed entryRecordIdentityRows is
        // removed entirely - confirmed via grep that nothing else reads either identifier.
        var migrationTitleFolderRows = await _context.MigrationRecordTitles.AsNoTracking()
            .Where(t => t.MigrationRecord.RdCode != null)
            .Select(t => new { t.MigrationRecordId, t.OcrExtractionRecordId, t.RangeEntryNumber, FolderPath = t.OcrExtractionRecord != null ? t.OcrExtractionRecord.FolderPath : null })
            .ToListAsync(cancellationToken);

        // Step 15A.1 (2026-12-18, CL-07 promotion safety correction) - the exact source
        // associations consumed by ANY MigrationRecord, regardless of which specific
        // MigrationRecord/combo it belongs to: a MigrationRecordTitle with no OcrExtractionRecordId
        // (no identifiable source row) contributes nothing here, by construction never excluding
        // an association that can't actually be traced.
        var representedOcrEntryPairs = migrationTitleFolderRows
            .Where(t => t.OcrExtractionRecordId.HasValue)
            .Select(t => (t.OcrExtractionRecordId!.Value, EntryNumber: t.RangeEntryNumber ?? string.Empty))
            .ToHashSet();

        // Step 15A.2 (2026-12-18, CL-07 Fetched Images lifecycle reconciliation) - which specific
        // MigrationRecord(s) actually consumed a given (OcrExtractionRecordId, RangeEntryNumber)
        // source association - usually exactly one, but can legitimately be more than one (a
        // genuinely independent resubmission against the same source, confirmed reachable - see
        // the Section 8 mandatory reference scenario). ComputeFetchedImageCounts uses this to
        // reconcile at the INDIVIDUAL IMAGE level rather than excluding/replacing the whole
        // association (Step 15A.1's own representedOcrEntryPairs-only design undercounted a source
        // image that never got its own MigrationDocument row - confirmed defect, see this step's
        // own report).
        var migrationRecordIdsByOcrEntryPair = migrationTitleFolderRows
            .Where(t => t.OcrExtractionRecordId.HasValue)
            .ToLookup(t => (t.OcrExtractionRecordId!.Value, EntryNumber: t.RangeEntryNumber ?? string.Empty), t => t.MigrationRecordId);

        // Step 15A.2 - MigrationRecord Ids with NO traceable OcrExtractionRecordId link on ANY of
        // their Titles (legacy/untraceable rows) - these can never be reached via
        // migrationRecordIdsByOcrEntryPair at all (there is no source pair key leading to them), so
        // their own MigrationDocuments need a separate, unconditional fallback below
        // (orphanImageFetchedByRd) to avoid silently dropping their images to zero.
        var migrationRecordIdsWithTraceableSource = migrationTitleFolderRows
            .Where(t => t.OcrExtractionRecordId.HasValue)
            .Select(t => t.MigrationRecordId)
            .ToHashSet();

        // Final business rule correction (2026-12-19, Unique Entry Record Counting) - unique Entry
        // Record identity is now RdCode+individual Entry Number ONLY (never FolderPath,
        // MigrationRecord.Id, MigrationBatchId, RequestNumber, OcrExtractionRecordId, FetchRunId,
        // Title Sequence, supporting-document count, or reprocessing-attempt count). Fetched,
        // Migrated, Failed Migration and Activated are all computed together, from the same source
        // rows, by ComputeUniqueEntryRecordCounts below - see that method's own leading comment for
        // the full Rule A-D precedence and the retirement of the old per-identity
        // conflict-diagnostic concept (mixed outcomes across independent submissions under the same
        // unique Entry Number are now an expected business state, not an ambiguous identity
        // conflict). ocrEffectiveRows reuses the SAME effective, Manual-Validation-corrected
        // EntryNumberRange rows established above, via the unchanged ComputeEffectiveEntryNumberRangeRows
        // helper, projected down to the 3 fields the new method needs (FolderPath dropped - no
        // longer part of the Entry Record identity).
        var (entryFetchedCounts, entryMigratedByRd, entryFailedMigrationByRd, entryActivatedByRd, unresolvedLegacyEntryRecords, activationDiscrepancies) =
            ComputeUniqueEntryRecordCounts(
                ComputeEffectiveEntryNumberRangeRows(
                        ocrFolderAndDocRows.Select(r => (r.Id, r.RdCode, r.FolderPath, r.EntryNumberRange)),
                        correctedEntryRangesByOcrId)
                    .Select(r => (OcrExtractionRecordId: r.Id, r.RdCode, r.EntryNumberRange)),
                representedOcrEntryPairs,
                migrationParentRows.Select(m => (m.Id, m.RdCode, m.RangeEntryNumber, m.ProcessingStatus, m.SdStatus, m.TargetSystemValidation, m.TargetSystemActivationStatus)),
                legacyStatusesByParentLookup);

        // Final business rule correction diagnostics - same established dedup pattern as
        // _loggedConflictingLegacyParents above, so every genuine discrepancy/unresolved-legacy
        // identity remains visible for QA without being silently dropped. The old
        // entryConflictingIdentities/activationConflictingIdentities diagnostics are retired
        // entirely (not merely left unreachable) - per this correction's explicit instruction,
        // mixed migration outcomes across independent submissions sharing a unique Entry Number are
        // now expected business states handled through status precedence, never ambiguous identity
        // conflicts requiring their own diagnostic.
        foreach (var d in activationDiscrepancies)
        {
            bool shouldLog;
            lock (_loggedActivationDiscrepanciesLock) { shouldLog = _loggedActivationDiscrepancies.Add(d.MigrationRecordId); }
            if (shouldLog)
            {
                _logger.LogWarning("Dashboard Activated Entry Record: RD {RdCode} MigrationRecord {MigrationRecordId} has ConsolidatedMigrationStatus {ConsolidatedStatus} but persisted TargetSystemActivationStatus {PersistedActivation} - business mapping and actual persisted state disagree; excluded from the Activated count, reported here only (never fabricated either way).", d.RdCode, d.MigrationRecordId, d.ConsolidatedStatus, d.PersistedActivation ?? "(null)");
            }
        }

        // Unresolved legacy identity (brief section 4: "report unresolved legacy identities rather
        // than inventing one") - a historical MigrationRecord with no usable RangeEntryNumber can
        // never be reconciled into the new RdCode+Entry Number identity at all; logged once per
        // MigrationRecordId ever, visibility only, never guessed into any count.
        foreach (var (unresolvedRdCode, migrationRecordId) in unresolvedLegacyEntryRecords)
        {
            bool shouldLog;
            lock (_loggedUnresolvedLegacyEntryRecordsLock) { shouldLog = _loggedUnresolvedLegacyEntryRecords.Add(migrationRecordId); }
            if (shouldLog)
            {
                _logger.LogWarning("Dashboard Entry Record: legacy MigrationRecord {MigrationRecordId} (RD {RdCode}) has no usable RangeEntryNumber - cannot be reconciled into the unique Entry Number identity; excluded from Entry Record counts, reported here only.", migrationRecordId, unresolvedRdCode);
            }
        }

        // Step 15A.2 (2026-12-18, CL-07 Fetched Images lifecycle reconciliation) - relocated here
        // (from its earlier position in this method) because ComputeFetchedImageCounts now needs
        // migrationDocumentImageKeysByMigrationRecordId below. No new query vs. Step 15A.1 - this
        // is the same allMigrationDocumentRows query, just moved earlier.
        var allMigrationDocumentRows = await _context.MigrationDocuments.AsNoTracking()
            .Where(d => d.MigrationRecord.RdCode != null)
            .Select(d => new { d.Id, d.MigrationRecordId, d.SourceImagePath })
            .ToListAsync(cancellationToken);

        // Step 17A (2026-12-19, REG-18 correction): the old `alreadyMigratedIdentityKeys` (a
        // broad, cross-submission FolderPath+EntryNumber+OriginalImageIdentity key with no
        // submission-level disambiguator) is REMOVED - confirmed to wrongly suppress an unrelated,
        // independent submission's genuine Others classification. ComputeFetchedOthersImageCounts
        // now takes migrationRecordIdsByOcrEntryPair/migrationDocumentImageKeysByMigrationRecordId
        // directly (built above, already consumed by ComputeFetchedImageCounts below - no new
        // query) for its own source-association-aware exclusion instead - see that method's own
        // comment for the full corrected design.
        var rdCodeByMigrationRecordId = migrationParentRows.ToDictionary(m => m.Id, m => m.RdCode);

        // Step 15A.2 - per-MigrationRecord own image identity set (SourceImagePath-based, stable
        // across migration-side filename changes/reprocessing), fed into ComputeFetchedImageCounts
        // below for the actual per-image reconciliation (source images unioned with, not replaced
        // by, each verified submission's own migrated images).
        var migrationDocumentImageKeysByMigrationRecordId = allMigrationDocumentRows
            .ToLookup(d => d.MigrationRecordId, d => DocumentImageIdentityKey("entry-migration-image", d.MigrationRecordId, d.Id, d.SourceImagePath));

        // Step 15A.2 - orphan fallback: a MigrationRecord with NO traceable OcrExtractionRecordId
        // link on any of its Titles (legacy data) can never be reached by
        // migrationRecordIdsByOcrEntryPair's own per-source-pair reconciliation inside
        // ComputeFetchedImageCounts below (there is no source pair key leading to it) - its own
        // MigrationDocuments need this separate, unconditional contribution instead, or they would
        // silently vanish from Fetched Images entirely. A document whose MigrationRecordId does
        // not resolve to an RdCode (should not occur in practice - both queries scope by RdCode !=
        // null) is defensively excluded rather than guessed.
        var orphanImageFetchedByRd = allMigrationDocumentRows
            .Where(d => !migrationRecordIdsWithTraceableSource.Contains(d.MigrationRecordId))
            .Select(d => (
                RdCode: rdCodeByMigrationRecordId.GetValueOrDefault(d.MigrationRecordId, string.Empty),
                Key: $"migration-record:{d.MigrationRecordId}|image:{DocumentImageIdentityKey("entry-migration-image", d.MigrationRecordId, d.Id, d.SourceImagePath)}"))
            .Where(x => x.RdCode.Length > 0)
            .GroupBy(x => x.RdCode)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count());

        // Fetched Images - Step 15A.2 (2026-12-18, CL-07 Fetched Images lifecycle reconciliation):
        // ComputeFetchedImageCounts now reconciles at the INDIVIDUAL IMAGE level for every verified
        // (represented) source association, rather than excluding the whole association and
        // separately replacing it (Step 15A.1's own design, which undercounted a source image that
        // never got its own MigrationDocument row - confirmed V07 defect, see this step's report).
        // orphanImageFetchedByRd is merged in for the legacy/untraceable records
        // ComputeFetchedImageCounts structurally cannot reach.
        var fetchedImageCountsBySplitEntryRecord = MergeCounts(
            ComputeFetchedImageCounts(
                ocrFolderAndDocRows.Select(r => (r.Id, r.RdCode, r.FolderPath, r.EntryNumberRange, r.DocumentsJson, r.DocumentCount)),
                manualValidationCorrectionsByOcrId,
                migrationRecordIdsByOcrEntryPair,
                migrationDocumentImageKeysByMigrationRecordId),
            orphanImageFetchedByRd);

        // Document Type lookup codes (unfiltered by IsActive - matches ManualValidationService's
        // own documentTypeLookup build exactly, ManualValidationService.cs:1217-1219/1549-1551, so
        // the Others classification predicate here never drifts from the real MigrationDocument-
        // creation-time resolution).
        var validDocumentTypeCodes = (await _context.CodeLookups.AsNoTracking()
            .Where(c => c.LookupType == CodeLookupTypes.DocumentType)
            .Select(c => c.Code)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var othersByRd = ComputeFetchedOthersImageCounts(
            ocrFolderAndDocRows.Select(r => (r.Id, r.RdCode, r.FolderPath, r.EntryNumberRange, r.DocumentsJson, r.DocumentCount)),
            manualValidationCorrectionsByOcrId,
            validDocumentTypeCodes,
            migrationRecordIdsByOcrEntryPair,
            migrationDocumentImageKeysByMigrationRecordId);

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

        // Step 14 (2026-12-17 final table integration): imageWipCounts (the Images WIP column's
        // source) is removed - obsolete column, confirmed via grep that nothing else reads it.
        // imageStatusParentRows itself is still needed below by imageFailedMigrationCounts.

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

        // Step 14 (2026-12-17 final table integration) - final 3-row-per-RD layout (Folder, Entry
        // Record, Images), per the client's confirmed applicability matrix:
        //
        //   Column               Folder   Entry Record   Images
        //   Fetched              COUNT    COUNT          COUNT
        //   Manual Validation    COUNT    N/A            N/A
        //   Empty Folders        COUNT    N/A            N/A
        //   Failed Extraction    COUNT    N/A            N/A
        //   Migrated             N/A      COUNT          COUNT
        //   Failed Migration     N/A      COUNT          COUNT
        //   Duplicate SD         N/A      N/A            COUNT
        //   Confirmed Duplicate  N/A      N/A            COUNT
        //   Inserted             N/A      N/A            COUNT
        //   Others               N/A      N/A            COUNT
        //   Activated            N/A      COUNT          N/A
        //
        // Applicable-but-empty is always a real 0 (GetValueOrDefault's int default); N/A is always
        // a null literal - never conflated, per the client's explicit requirement.
        var allRows = new List<DashboardRowDto>();
        foreach (var rd in registryOffices)
        {
            allRows.Add(new DashboardRowDto
            {
                RdCode = rd.Code,
                RdName = rd.Name,
                RecordType = "Folder",
                Fetched = fetchedFolderCounts.GetValueOrDefault(rd.Code),
                ManualValidation = manualValidationCounts.GetValueOrDefault(rd.Code),
                EmptyFolders = emptyFolderCounts.GetValueOrDefault(rd.Code),
                FailedExtraction = failedExtractionFolderCounts.GetValueOrDefault(rd.Code),
                Migrated = null,
                FailedMigration = null,
                DuplicateSd = null,
                ConfirmedDuplicate = null,
                Inserted = null,
                Others = null,
                Activated = null,
            });

            allRows.Add(new DashboardRowDto
            {
                RdCode = rd.Code,
                RdName = rd.Name,
                RecordType = "Entry Record",
                Fetched = entryFetchedCounts.GetValueOrDefault(rd.Code),
                ManualValidation = null,
                EmptyFolders = null,
                FailedExtraction = null,
                Migrated = entryMigratedByRd.GetValueOrDefault(rd.Code),
                FailedMigration = entryFailedMigrationByRd.GetValueOrDefault(rd.Code),
                DuplicateSd = null,
                ConfirmedDuplicate = null,
                Inserted = null,
                Others = null,
                Activated = entryActivatedByRd.GetValueOrDefault(rd.Code),
            });

            var docsForRd = docStatusCounts.Where(x => x.RdCode == rd.Code).ToList();
            int DocCount(MigrationDocumentStatus status) => docsForRd.FirstOrDefault(x => x.Status == status)?.Count ?? 0;

            // STEP 7 (client-approved): includes the historical/dead Overwritten status alongside
            // Migrated, so any surviving legacy row isn't invisible - InsertedAsNew deliberately
            // excluded, it has its own column. STEP 6 safeguard #3 (client-approved): Failed
            // Migration excludes a Failed document whose parent is currently Processing.
            // Live per-document raw counting is preserved exactly as-is (client requirement,
            // section 6: CL-07/identity-based image counting remains provisional and isolated in
            // ComputeImageMigrationCounts until a final client decision - not wired in here).
            allRows.Add(new DashboardRowDto
            {
                RdCode = rd.Code,
                RdName = rd.Name,
                RecordType = "Images",
                Fetched = fetchedImageCountsBySplitEntryRecord.GetValueOrDefault(rd.Code),
                ManualValidation = null,
                EmptyFolders = null,
                FailedExtraction = null,
                Migrated = DocCount(MigrationDocumentStatus.Migrated) + DocCount(MigrationDocumentStatus.Overwritten),
                FailedMigration = imageFailedMigrationCounts.GetValueOrDefault(rd.Code),
                DuplicateSd = DocCount(MigrationDocumentStatus.DuplicateSd),
                ConfirmedDuplicate = DocCount(MigrationDocumentStatus.ConfirmedDuplicate),
                Inserted = DocCount(MigrationDocumentStatus.InsertedAsNew),
                // Others (Step 14 integration, section 7) - now the source-aware,
                // lifecycle-deduplicated ComputeFetchedOthersImageCounts result (pre-migration
                // OCR/Manual Validation classification, excluding every identity already persisted
                // as a MigrationDocuments row) - replaces the old MigrationDocuments.Status ==
                // NotApplicable DocCount, which only ever reflected post-migration "the API
                // returned N/A for this submitted document" and is now superseded per the client's
                // confirmed Others business workflow (Step 12/13).
                Others = othersByRd.GetValueOrDefault(rd.Code),
                Activated = null,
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
            // Final approved UI layout (2026-12-17) - pure passthrough of this call's own rdCode
            // parameter, trimmed; never affects any statistic above.
            CommittedRdCode = string.IsNullOrWhiteSpace(rdCode) ? null : rdCode.Trim(),
        };
    }
}
