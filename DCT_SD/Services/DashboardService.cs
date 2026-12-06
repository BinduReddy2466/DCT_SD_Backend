using DCT_SD.Configuration;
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

    public DashboardService(ApplicationDbContext context)
    {
        _context = context;
    }

    // Physical-folder identity (client-confirmed, 2026-12-05): the same OcrExtractionRecordId the
    // Folder row's own Fetched count already treats as "one folder" - a row with none (no linked
    // OCR extraction) falls back to being its own singleton folder via its own Id, the same
    // convention ManualValidationService.PartitionIntoProcessingInstances already uses for a
    // missing OcrExtractionRecordId.
    private static string FolderKey(int? ocrExtractionRecordId, int id) =>
        ocrExtractionRecordId.HasValue ? $"ocr:{ocrExtractionRecordId.Value}" : $"self:{id}";

    public async Task<DashboardStatsDto> GetStatsAsync(string? rdCode, int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        // Ascending by RD Code (not Name) - per the Dashboard spec's explicit sort requirement.
        var registryOffices = await _context.CodeLookups.AsNoTracking()
            .Where(c => c.LookupType == CodeLookupTypes.RegistryOffice && c.IsActive)
            .OrderBy(c => c.Code)
            .Select(c => new { c.Code, c.Name })
            .ToListAsync(cancellationToken);

        var ocrCounts = await _context.OcrExtractionRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .GroupBy(r => r.RdCode!)
            .Select(g => new { RdCode = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.RdCode, g => g.Count, cancellationToken);

        // Images "Fetched" (2026-12-04 Dashboard spec review): the spec defines Fetched as
        // "successfully fetched from the configured source path", the same raw-extraction meaning
        // the Folder row's own Fetched already uses (ocrCounts above) - independent of migration
        // status. DocumentCount is the external OCR/fetch pipeline's own per-folder image count,
        // populated at extraction time regardless of whether the folder has since reached Manual
        // Validation/Migration - summing MigrationDocuments instead (as this used to) undercounts
        // every image still sitting in OCR Extraction/Manual Validation that hasn't been marked
        // Ready for Migration yet.
        var ocrDocumentCounts = await _context.OcrExtractionRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .GroupBy(r => r.RdCode!)
            .Select(g => new { RdCode = g.Key, Count = g.Sum(r => r.DocumentCount) })
            .ToDictionaryAsync(g => g.RdCode, g => g.Count, cancellationToken);

        var emptyFolderCounts = await _context.EmptyFolderRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .GroupBy(r => r.RdCode!)
            .Select(g => new { RdCode = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.RdCode, g => g.Count, cancellationToken);

        var failedExtractionCounts = await _context.FailedExtractionRecords.AsNoTracking()
            .Where(r => r.RdCode != null)
            .GroupBy(r => r.RdCode!)
            .Select(g => new { RdCode = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.RdCode, g => g.Count, cancellationToken);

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
        // Counted per DISTINCT PHYSICAL FOLDER (FolderKey above), not per ManualValidationRequest
        // row (client-confirmed, 2026-12-05): a folder with multiple Titles must only count once
        // per status, never once per Title. One folder CAN contribute to more than one status
        // column if its Titles disagree - no priority order between statuses is applied
        // (client-confirmed: do not invent one).
        var mvRows = await _context.ManualValidationRequests.AsNoTracking()
            .Where(r => r.RdCode != null && r.MigratedAt == null)
            .Select(r => new { RdCode = r.RdCode!, r.Status, r.OcrExtractionRecordId, r.Id })
            .ToListAsync(cancellationToken);

        var mvStatusCounts = mvRows
            .GroupBy(r => new { r.RdCode, r.Status })
            .Select(g => new { g.Key.RdCode, g.Key.Status, Count = g.Select(r => FolderKey(r.OcrExtractionRecordId, r.Id)).Distinct().Count() })
            .ToList();

        // Folder-level WIP/Migrated/Failed Migration/Activated - all bucketed per MigrationRecords
        // row first (WIP: ProcessingStatus == Processing; Migrated/Failed Migration: via
        // MigrationService.ConsolidatedMigrationStatus itself, made internal for exactly this,
        // 2026-12-04 Dashboard spec review, not a second independent definition - it already
        // accounts for TargetSystemValidation == "Existing" -> N/A, PartiallyDuplicate/
        // MigratedWithNA/Mixed still counting as Migrated, and Completed-with-SdStatus-Failed
        // counting as Failed Migration; Activated: TargetSystemActivationStatus == "Activated",
        // set once an entry record's data+images have actually landed on PHILARIS-RD - see
        // ProcessMigrationGroupAsync), then counted per DISTINCT PHYSICAL FOLDER (FolderKey above),
        // not per row (client-confirmed, 2026-12-05 - same reasoning as mvStatusCounts above: a
        // folder with multiple Titles counts once per status it has at least one row in, never
        // once per Title, and can contribute to more than one status column with no priority
        // between them). ConsolidatedMigrationStatus isn't EF-translatable (it's a C# switch, not
        // a SQL-able expression), so this projects only the fields it (and the other 3 buckets)
        // read rather than pulling full MigrationRecord entities, then buckets in memory.
        // Redesigned 2026-12-05 (MigrationRecords now holds one row per Entry Number submission,
        // not per Title Sequence): projected from MigrationRecordTitles instead - OcrExtractionRecordId
        // and MigrationStatus live there now, while ProcessingStatus/TargetSystemActivationStatus come
        // from the owning MigrationRecordInstance and SdStatus/TargetSystemValidation from the owning
        // (shared) MigrationRecord - same bucketing granularity as before (one row per Title), just
        // sourced across the 3 new tables instead of one.
        var rawMigrationRows = await _context.MigrationRecordTitles.AsNoTracking()
            .Select(t => new
            {
                RdCode = t.MigrationRecordInstance.MigrationRecord.RdCode,
                ProcessingStatus = t.MigrationRecordInstance.ProcessingStatus,
                SdStatus = t.MigrationRecordInstance.MigrationRecord.SdStatus,
                TargetSystemValidation = t.MigrationRecordInstance.MigrationRecord.TargetSystemValidation,
                MigrationStatus = t.MigrationStatus,
                TargetSystemActivationStatus = t.MigrationRecordInstance.TargetSystemActivationStatus,
                t.OcrExtractionRecordId,
                t.Id,
            })
            .ToListAsync(cancellationToken);

        var migrationStatusBuckets = rawMigrationRows
            .Select(r => new { r.RdCode, r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, r.MigrationStatus, r.TargetSystemActivationStatus, FolderKey = FolderKey(r.OcrExtractionRecordId, r.Id) })
            .ToList();

        var folderProcessingCounts = migrationStatusBuckets
            .Where(r => r.ProcessingStatus == MigrationProcessingStatus.Processing)
            .GroupBy(r => r.RdCode)
            .Select(g => new { RdCode = g.Key, Count = g.Select(r => r.FolderKey).Distinct().Count() })
            .ToList();

        var migratedFolderCounts = migrationStatusBuckets
            .Where(r => MigrationService.ConsolidatedMigrationStatus(r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, r.MigrationStatus) == "Migrated")
            .GroupBy(r => r.RdCode)
            .Select(g => new { RdCode = g.Key, Count = g.Select(r => r.FolderKey).Distinct().Count() })
            .ToList();

        var failedMigrationFolderCounts = migrationStatusBuckets
            .Where(r => MigrationService.ConsolidatedMigrationStatus(r.ProcessingStatus, r.SdStatus, r.TargetSystemValidation, r.MigrationStatus) == "Failed Migration")
            .GroupBy(r => r.RdCode)
            .Select(g => new { RdCode = g.Key, Count = g.Select(r => r.FolderKey).Distinct().Count() })
            .ToList();

        var activatedFolderCounts = migrationStatusBuckets
            .Where(r => r.TargetSystemActivationStatus == "Activated")
            .GroupBy(r => r.RdCode)
            .Select(g => new { RdCode = g.Key, Count = g.Select(r => r.FolderKey).Distinct().Count() })
            .ToList();

        // MigrationDocument (the "Images" entity) has no RdCode of its own - only reachable via
        // its parent MigrationRecord.RdCode - so this groups across the join rather than pulling
        // every document into memory. Also the source for Images "N/A" below (Status ==
        // NotApplicable) - see that field's own comment.
        var docStatusCounts = await _context.MigrationDocuments.AsNoTracking()
            .GroupBy(d => new { d.MigrationRecordInstance.MigrationRecord.RdCode, d.Status })
            .Select(g => new { g.Key.RdCode, g.Key.Status, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var allRows = new List<DashboardRowDto>();
        foreach (var rd in registryOffices)
        {
            var mvForRd = mvStatusCounts.Where(x => x.RdCode == rd.Code).ToList();
            int MvCount(ManualValidationStatus status) => mvForRd.FirstOrDefault(x => x.Status == status)?.Count ?? 0;

            var folderFetched = ocrCounts.GetValueOrDefault(rd.Code)
                + emptyFolderCounts.GetValueOrDefault(rd.Code)
                + failedExtractionCounts.GetValueOrDefault(rd.Code);
            var readyForMigration = MvCount(ManualValidationStatus.ReadyForMigration);
            var manualValidation = MvCount(ManualValidationStatus.TargetRdNotIdentified);
            var incompleteExtraction = MvCount(ManualValidationStatus.IncompleteExtraction);
            var migratedFolders = migratedFolderCounts.FirstOrDefault(x => x.RdCode == rd.Code)?.Count ?? 0;
            var emptyFolders = emptyFolderCounts.GetValueOrDefault(rd.Code);
            var folderWip = folderProcessingCounts.FirstOrDefault(x => x.RdCode == rd.Code)?.Count ?? 0;
            var folderFailedMigration = failedMigrationFolderCounts.FirstOrDefault(x => x.RdCode == rd.Code)?.Count ?? 0;
            var activatedFolders = activatedFolderCounts.FirstOrDefault(x => x.RdCode == rd.Code)?.Count ?? 0;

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
                // spec item 6). Per-column distinct-folder counting (see FolderKey/mvStatusCounts/
                // migrationStatusBuckets above) means a folder whose Titles disagree (e.g. one
                // Migrated, another still WIP) is counted in BOTH of those columns - so this sum
                // can exceed the true number of distinct folders for an RD whenever that happens;
                // it is not a double-counting bug, it's the direct, client-confirmed consequence of
                // never forcing a single folder into just one status bucket.
                Total = folderWip + readyForMigration + manualValidation + incompleteExtraction + migratedFolders + folderFailedMigration + emptyFolders,
            });

            var docsForRd = docStatusCounts.Where(x => x.RdCode == rd.Code).ToList();
            int DocCount(MigrationDocumentStatus status) => docsForRd.FirstOrDefault(x => x.Status == status)?.Count ?? 0;

            var imagesFetched = ocrDocumentCounts.GetValueOrDefault(rd.Code);
            var migratedImages = DocCount(MigrationDocumentStatus.Migrated);
            var failedImages = DocCount(MigrationDocumentStatus.Failed);
            var duplicateSd = DocCount(MigrationDocumentStatus.DuplicateSd);
            var confirmedDuplicate = DocCount(MigrationDocumentStatus.ConfirmedDuplicate);
            var inserted = DocCount(MigrationDocumentStatus.InsertedAsNew);
            var imagesWip = DocCount(MigrationDocumentStatus.Pending);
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
        var safePageNumber = pageNumber < 1 ? 1 : pageNumber;
        var safePageSize = pageSize is 10 or 25 or 50 or 100 ? pageSize : 25;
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
