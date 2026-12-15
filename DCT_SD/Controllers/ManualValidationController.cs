using DCT_SD.Helpers;
using DCT_SD.Helpers.Exceptions;
using DCT_SD.Models;
using DCT_SD.Models.Dtos.ManualValidation;
using DCT_SD.Models.ViewModels;
using DCT_SD.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;

namespace DCT_SD.Controllers;

[Authorize(Policy = $"Menu:{MenuKeys.ManualValidation}")]
public class ManualValidationController : Controller
{
    private readonly IManualValidationService _manualValidationService;
    private readonly IRegistryOfficeService _registryOfficeService;
    private readonly IDocumentTypeService _documentTypeService;
    private readonly IBackgroundTaskQueue _backgroundTaskQueue;
    private readonly IImageDecryptionClient _imageDecryptionClient;
    private readonly ILogger<ManualValidationController> _logger;

    public ManualValidationController(IManualValidationService manualValidationService, IRegistryOfficeService registryOfficeService, IDocumentTypeService documentTypeService, IBackgroundTaskQueue backgroundTaskQueue, IImageDecryptionClient imageDecryptionClient, ILogger<ManualValidationController> logger)
    {
        _manualValidationService = manualValidationService;
        _registryOfficeService = registryOfficeService;
        _documentTypeService = documentTypeService;
        _backgroundTaskQueue = backgroundTaskQueue;
        _imageDecryptionClient = imageDecryptionClient;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] ManualValidationSearchRequestDto request, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Manual Validation";
        ViewData["ActiveMenu"] = MenuKeys.ManualValidation;
        ViewData["RegistryOffices"] = await _registryOfficeService.GetAllActiveAsync(cancellationToken);

        if (!TryValidateDateRange(request, out _))
        {
            return View(new ManualValidationResultsViewModel { Result = new PagedResult<ManualValidationListItemDto> { PageNumber = 1, PageSize = 25 }, HasAppliedFilters = HasAppliedFilters(request) });
        }

        var result = await _manualValidationService.SearchAsync(request, excludeReadyForMigration: true, cancellationToken: cancellationToken);
        var hasAppliedFilters = HasAppliedFilters(request);
        return View(new ManualValidationResultsViewModel { Result = result, HasAppliedFilters = hasAppliedFilters });
    }

    [HttpGet]
    public async Task<IActionResult> Results([FromQuery] ManualValidationSearchRequestDto request, CancellationToken cancellationToken)
    {
        if (!TryValidateDateRange(request, out var errorMessage))
        {
            return BadRequest(errorMessage);
        }

        var result = await _manualValidationService.SearchAsync(request, excludeReadyForMigration: true, cancellationToken: cancellationToken);
        var hasAppliedFilters = HasAppliedFilters(request);
        return PartialView("_Results", new ManualValidationResultsViewModel { Result = result, HasAppliedFilters = hasAppliedFilters });
    }

    // TryValidateModelState catches a malformed/impossible raw value the model binder silently
    // turned into null; TryValidate then checks From<=To plus the future-date cap.
    private bool TryValidateDateRange(ManualValidationSearchRequestDto request, out string? errorMessage) =>
        DateRangeFilter.TryValidateModelState(ModelState, out errorMessage, "Extraction Date")
        && DateRangeFilter.TryValidate(request.DateFrom, request.DateTo, out errorMessage, "Extraction Date");

    // Only the 4 filters the Manual Validation page itself actually exposes (Views/ManualValidation/
    // Index.cshtml: Registry of Deeds, Entry Number, Extraction Date From/To) - RequestNumber/Title/
    // Status exist on the DTO for other callers (e.g. Reports) but are never set from this page's
    // own form, so they're deliberately not checked here.
    private static bool HasAppliedFilters(ManualValidationSearchRequestDto request) =>
        !string.IsNullOrWhiteSpace(request.RdCode)
        || !string.IsNullOrWhiteSpace(request.EntryNumbersCsv)
        || request.DateFrom.HasValue
        || request.DateTo.HasValue;

    [HttpGet]
    public async Task<IActionResult> RemarksHistory(int id, string requestNumber, int pageNumber = 1, CancellationToken cancellationToken = default)
    {
        var remarks = await _manualValidationService.GetRemarksHistoryAsync(id, pageNumber, 5, cancellationToken);
        return PartialView("_RemarksHistory", new RemarksHistoryViewModel
        {
            RecordId = id,
            RequestNumber = requestNumber,
            Remarks = remarks,
        });
    }

    [HttpGet]
    public async Task<IActionResult> RemarksHistoryInline(int id, int pageNumber = 1, CancellationToken cancellationToken = default)
    {
        var remarks = await _manualValidationService.GetRemarksHistoryAsync(id, pageNumber, 5, cancellationToken);
        return PartialView("_RemarksHistoryTable", new RemarksHistoryViewModel { RecordId = id, Remarks = remarks });
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        try
        {
            var detail = await _manualValidationService.OpenForEditAsync(id, cancellationToken);
            var remarks = await _manualValidationService.GetRemarksHistoryAsync(id, 1, 5, cancellationToken);

            ViewData["Title"] = "Manual Validation Details";
            ViewData["ActiveMenu"] = MenuKeys.ManualValidation;
            ViewData["Remarks"] = remarks;
            ViewData["RegistryOffices"] = await _registryOfficeService.GetAllActiveAsync(cancellationToken);
            ViewData["DocumentTypes"] = await _documentTypeService.GetAllActiveAsync(cancellationToken);
            return View(detail);
        }
        catch (Exception ex) when (ex is NotFoundException or ForbiddenAppException)
        {
            TempData["ToastMessage"] = ex.Message;
            TempData["ToastVariant"] = "error";
            return RedirectToAction("Index");
        }
    }

    // Streams a supporting document's image via the Image Decryption API (client requirement,
    // 2026-11-28), using the imagePath stored in that record's DocumentsJson - never a
    // client-supplied path (documentId is only the synthesized 1-based position from
    // ManualValidationDocumentDto.Id; the actual file path is always looked up server-side). See
    // IImageDecryptionClient for the one common call every image viewer in this app goes through.
    [HttpGet]
    public async Task<IActionResult> DocumentImage(int id, int documentId, CancellationToken cancellationToken)
    {
        var imagePath = await _manualValidationService.GetDocumentImagePathAsync(id, documentId, cancellationToken);
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return NotFound();
        }

        var result = await _imageDecryptionClient.GetDecryptedImageAsync(imagePath, cancellationToken);
        if (!result.IsSuccess || result.Bytes is null)
        {
            _logger.LogError("DocumentImage: could not decrypt image for ManualValidationRequest {Id}, document {DocumentId}: {Error}", id, documentId, result.ErrorMessage);
            return NotFound();
        }

        if (!new FileExtensionContentTypeProvider().TryGetContentType(imagePath, out var contentType))
        {
            contentType = "application/octet-stream";
        }

        return File(result.Bytes, contentType);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int id, SaveManualValidationRequestDto model, CancellationToken cancellationToken)
    {
        try
        {
            var detail = await _manualValidationService.SaveAsync(id, model, cancellationToken);
            // Renaming a document's file changes its DocumentName, which the Supporting
            // Documents list/viewer are sorted by - so the full, freshly re-sorted list is
            // returned here too, not just on the initial page load. titleRecords is likewise
            // returned so a re-save immediately reflects each row's own freshly computed missing
            // fields, without a full page reload.
            return Json(new { success = true, message = "Saved Successfully.", rdName = detail.RdName ?? "", missingFields = detail.MissingFields, titleRecords = detail.TitleRecords, documents = detail.Documents });
        }
        catch (Exception ex) when (ex is NotFoundException or ForbiddenAppException or BusinessValidationException)
        {
            return Json(new { success = false, message = ex.Message });
        }
        // A Document Type correction renames a physical file on disk (see
        // ManualValidationService.ApplyDocumentTypeChange) - unlike the exceptions above, a file
        // system failure here (e.g. the destination file already exists, or the file is locked/
        // permission-denied) isn't a BusinessValidationException, so without this it would fall
        // through to the app's generic HTML error page instead of JSON, which the client's
        // fetch(...).then(r => r.json()) can't parse - the Save silently appears to do nothing at
        // all in the browser, with no toast and no indication of what happened. Caught here so the
        // user always gets an explicit error message instead of silence, while the full exception
        // is still logged for diagnosis.
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Manual Validation Save failed for record {RecordId} due to a file system error.", id);
            return Json(new { success = false, message = "Unable to save changes because a supporting document file could not be renamed on disk. Please try again, and contact support if this keeps happening." });
        }
    }

    // Immediate auto-save (client requirement, 2026-11-30) - unlike Document Type corrections (and
    // unlike an Image File Name edit, which is deferred to the Save button below - see
    // ManualValidationService.ApplyDocumentRenames), each checkbox toggle persists right away.
    // Returns the freshly recomputed Documents list so the client can re-render without a full
    // page reload.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleDocumentDuplicate(int id, int documentId, bool isDuplicate, CancellationToken cancellationToken)
    {
        try
        {
            var documents = await _manualValidationService.SetDocumentDuplicateFlagAsync(id, documentId, isDuplicate, cancellationToken);
            return Json(new { success = true, documents });
        }
        catch (Exception ex) when (ex is NotFoundException or ForbiddenAppException or BusinessValidationException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Close(int id, [FromForm] string remarks, CancellationToken cancellationToken)
    {
        try
        {
            await _manualValidationService.CloseAsync(id, remarks, cancellationToken);
            return Json(new { success = true, message = "Record closed with remarks." });
        }
        catch (Exception ex) when (ex is NotFoundException or BusinessValidationException or ForbiddenAppException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    // Replaces the old "Migrate" action - flags every sibling's Status as Ready for Migration,
    // records it in Action History, and ensures every Entry-Number-Range x Title-Sequence
    // combination's MigrationRecords row exists so it shows on Migration Monitoring. One button,
    // one click: every not-yet-attempted combination in the group is queued and migrated in the
    // background, one after another (changed 2026-12-01 from "each click advances exactly one
    // combination" - see ManualValidationService.MarkReadyForMigrationAsync and
    // MigrationService.ProcessEntryNumbersSequentiallyAsync, which already processed a list
    // sequentially one id at a time; only the caller here used to ever pass it a single id).
    // Combinations are still never displayed individually on this page - see them on Migration
    // Monitoring instead. The background work item resolves IMigrationService from its own DI
    // scope (never injected into this controller directly), same convention as UsersController's
    // email-enqueue methods.
    //
    // No "all done" message (client requirement, 2026-11-28: "I did not request these
    // notifications") - redirect is the only signal; see the JS, which navigates to the Manual
    // Validation list whenever redirect is true instead of reloading this page. Likewise, no
    // "queued for migration" message either (client requirement, 2026-11-28: not in the acceptance
    // criteria) - the page just redirects silently once every combination in the group has been
    // queued, which is now always the outcome of a single click (no more "next" click to wait for).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReadyForMigration(int id, CancellationToken cancellationToken)
    {
        try
        {
            var batch = await _manualValidationService.MarkReadyForMigrationAsync(id, cancellationToken);
            if (batch is null)
            {
                // Nothing left at all (every combination already attempted) - redirect silently,
                // same destination as the "just queued everything" case below.
                return Json(new { success = true, redirect = true });
            }

            _backgroundTaskQueue.Enqueue(async (services, ct) =>
            {
                var manualValidationService = services.GetRequiredService<IManualValidationService>();
                var logger = services.GetRequiredService<ILogger<ManualValidationController>>();
                try
                {
                    await manualValidationService.ProcessReadyForMigrationBatchAsync(batch, ct);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Background Ready for Migration processing failed for record {Id}.", id);
                }
            });

            return Json(new { success = true, redirect = true });
        }
        catch (ConflictException)
        {
            // A genuine near-simultaneous duplicate-click race (client requirement, 2026-11-28: not
            // in the acceptance criteria, so no toast for this specific case either) - the DB
            // uniqueness check already prevented any duplicate row/submission; this is purely a
            // UI-level "someone else's click already landed a moment ago" collision, so the page
            // just reloads silently (same shape as an ordinary successful click) to show the
            // current, already-correct state.
            return Json(new { success = true, redirect = false });
        }
        catch (Exception ex) when (ex is NotFoundException or BusinessValidationException or ForbiddenAppException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RetrieveTitleSequence(RetrieveTitleSequenceRequestDto model, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _manualValidationService.RetrieveTitleSequenceAsync(model, cancellationToken);
            if (result.IsAmbiguous)
            {
                return Json(new { success = false, ambiguous = true, candidates = result.Candidates });
            }

            return Json(new { success = true, sequence = result.Sequence });
        }
        catch (NotFoundException ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SelectTitleSequence(int recordId, string sequence, CancellationToken cancellationToken)
    {
        try
        {
            await _manualValidationService.SelectTitleSequenceAsync(recordId, sequence, cancellationToken);
            return Json(new { success = true });
        }
        catch (Exception ex) when (ex is NotFoundException or BusinessValidationException or ForbiddenAppException or ConflictException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }
}
