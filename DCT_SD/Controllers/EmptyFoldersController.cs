using DCT_SD.Helpers;
using DCT_SD.Models;
using DCT_SD.Models.Dtos.EmptyFolders;
using DCT_SD.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DCT_SD.Controllers;

[Authorize(Policy = $"Menu:{MenuKeys.EmptyFolders}")]
public class EmptyFoldersController : Controller
{
    private readonly IEmptyFolderService _emptyFolderService;
    private readonly IRegistryOfficeService _registryOfficeService;

    public EmptyFoldersController(IEmptyFolderService emptyFolderService, IRegistryOfficeService registryOfficeService)
    {
        _emptyFolderService = emptyFolderService;
        _registryOfficeService = registryOfficeService;
    }

    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] EmptyFolderSearchRequestDto request, CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Empty Folders";
        ViewData["ActiveMenu"] = MenuKeys.EmptyFolders;
        ViewData["RegistryOffices"] = await _registryOfficeService.GetAllActiveAsync(cancellationToken);

        if (!TryValidateDateRange(request, out _))
        {
            return View(new PagedResult<EmptyFolderListItemDto> { PageNumber = 1, PageSize = 25 });
        }

        var result = await _emptyFolderService.SearchAsync(request, cancellationToken);
        return View(result);
    }

    [HttpGet]
    public async Task<IActionResult> Results([FromQuery] EmptyFolderSearchRequestDto request, CancellationToken cancellationToken)
    {
        if (!TryValidateDateRange(request, out var errorMessage))
        {
            return BadRequest(errorMessage);
        }

        var result = await _emptyFolderService.SearchAsync(request, cancellationToken);
        return PartialView("_Results", result);
    }

    // TryValidateModelState catches a malformed/impossible raw value the model binder silently
    // turned into null; TryValidate then checks From<=To plus the future-date cap.
    private bool TryValidateDateRange(EmptyFolderSearchRequestDto request, out string? errorMessage) =>
        DateRangeFilter.TryValidateModelState(ModelState, out errorMessage)
        && DateRangeFilter.TryValidate(request.DateFrom, request.DateTo, out errorMessage);
}
