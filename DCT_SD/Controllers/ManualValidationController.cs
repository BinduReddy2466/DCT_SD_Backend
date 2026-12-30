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

    // STEP 11D (2026-12-23, Manual Validation Controller and DTO Integration) - the controller
    // entry point for the Step 11C/11C.1 unified Save (General Information + one or more logical
    // Title Record edits + Supporting Document Type/rename corrections, as ONE atomic Save with ONE
    // combined Action History entry). STEP 11E wired this in as the Details page's only Save path;
    // STEP 11G.1 removed the old single-physical-record Save action this comment used to describe,
    // once a repository-wide reference search confirmed the live view/JS no longer called it.
    // FormData/indexed model binding (ManualValidationUnifiedSaveRequestDto.LogicalTitleRecords
    // binds via ASP.NET Core's own indexed-complex-object convention) - no JSON request body, so
    // existing antiforgery/authorization/model-binding behavior is completely unchanged; see this
    // method's own Step 11D note on why that was the smallest maintainable choice.
    //
    // `id` (route) is validated against `model.AnchorRecordId` (both must refer to the same record)
    // before the service is ever called - a defensive check against a route/body mismatch, since
    // the service itself only ever reads AnchorRecordId off the model.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveUnified(int id, ManualValidationUnifiedSaveRequestDto model, CancellationToken cancellationToken)
    {
        if (id != model.AnchorRecordId)
        {
            return Json(new { success = false, message = "The submitted record does not match the record being edited. Please refresh and try again." });
        }

        try
        {
            var result = await _manualValidationService.SaveManualValidationUnifiedAsync(model, cancellationToken);
            return Json(new
            {
                success = true,
                message = "Saved Successfully.",
                rdName = result.Detail.RdName ?? "",
                missingFields = result.Detail.MissingFields,
                titleRecords = result.Detail.TitleRecords,
                logicalTitleRecords = result.LogicalTitleRecords,
                documents = result.Detail.Documents,
                editingSnapshotToken = result.NewEditingSnapshot.Token,
                editingSnapshotExpiresAtUtc = result.NewEditingSnapshot.ExpiresAtUtc,
            });
        }
        catch (Exception ex) when (ex is NotFoundException or ForbiddenAppException or BusinessValidationException or ConflictException)
        {
            return Json(new { success = false, message = ex.Message });
        }
        // Same rationale as the existing Save action above - a Document Type correction renames a
        // physical file on disk, and a filesystem failure here isn't a BusinessValidationException.
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Manual Validation unified Save failed for record {RecordId} due to a file system error.", id);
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
    // STEP 11F (2026-12-23) - editingSnapshotToken is the protected snapshot doSave() just
    // refreshed and stored client-side (manual-validation-details.js's Ready for Migration handler
    // always calls doSave(true) first, then reads the field it updated on success) - see
    // MarkReadyForMigrationAsync's own comment for why a fresh DB query alone isn't sufficient.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReadyForMigration(int id, string editingSnapshotToken, CancellationToken cancellationToken)
    {
        try
        {
            var batch = await _manualValidationService.MarkReadyForMigrationAsync(id, editingSnapshotToken, cancellationToken);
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
            // Covers two distinct cases with the same existing UI treatment: (a) the original
            // near-simultaneous duplicate-click race (client requirement, 2026-11-28: not in the
            // acceptance criteria, so no toast for this specific case either) - the DB uniqueness
            // check already prevented any duplicate row/submission; and (b) STEP 11F's own
            // confirmed-group-protection rejections (stale snapshot, group membership changed since
            // Save, relevant Title/Sequence state drifted) - EnsureEditingSnapshotValid's own
            // ConflictException. Both are "what you clicked no longer matches the current state";
            // a silent reload re-fetches the page's live group/snapshot, which already satisfies
            // Section 3's "reject the operation and request refresh" without inventing a second,
            // differently-worded failure path for what is functionally the same situation.
            return Json(new { success = true, redirect = false });
        }
        catch (Exception ex) when (ex is NotFoundException or BusinessValidationException or ForbiddenAppException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    // STEP 11D (2026-12-23) - the logical (consolidated) Title Record counterpart of the old
    // single-physical-record Retrieve Title Sequence action (removed in STEP 11G.1 once a
    // repository-wide reference search confirmed the live view/JS no longer called it). Never
    // persists (Section 6) - unlike that old action, the non-ambiguous success branch still returns
    // a RetrievalToken, since the eventual Save needs it as proof this value actually came from a
    // genuine Retrieve action.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RetrieveLogicalTitleSequence(ManualValidationLogicalTitleRecordRetrieveSequenceRequestDto model, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _manualValidationService.RetrieveTitleSequenceForLogicalTitleRecordAsync(model, cancellationToken);
            if (result.IsAmbiguous)
            {
                return Json(new { success = false, ambiguous = true, candidates = result.Candidates, retrievalToken = result.RetrievalToken });
            }

            return Json(new { success = true, sequence = result.Sequence, retrievalToken = result.RetrievalToken });
        }
        catch (Exception ex) when (ex is NotFoundException or BusinessValidationException or ConflictException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }

    // STEP 11D (2026-12-23) - the logical (consolidated) Title Record counterpart of the old
    // single-physical-record Select Title Sequence action (removed in STEP 11G.1 - see
    // RetrieveLogicalTitleSequence's own comment above) - the "Repeating Title Number" picker's
    // confirmation step. Never persists (Section 7) - returns a CONFIRMED retrieval token, same as
    // the Retrieve action above.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SelectLogicalTitleSequence(int anchorRecordId, List<int> memberRecordIds, string editingSnapshotToken, string pendingToken, string selectedSequence, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _manualValidationService.SelectTitleSequenceForLogicalTitleRecordAsync(anchorRecordId, memberRecordIds, editingSnapshotToken, pendingToken, selectedSequence, cancellationToken);
            return Json(new { success = true, sequence = result.Sequence, retrievalToken = result.RetrievalToken });
        }
        catch (Exception ex) when (ex is NotFoundException or BusinessValidationException or ForbiddenAppException or ConflictException)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }
}
