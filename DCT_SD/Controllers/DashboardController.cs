using DCT_SD.Models;
using DCT_SD.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DCT_SD.Controllers;

[Authorize(Policy = $"Menu:{MenuKeys.Dashboard}")]
public class DashboardController : Controller
{
    private readonly IDashboardService _dashboardService;
    private readonly IRegistryOfficeService _registryOfficeService;

    public DashboardController(IDashboardService dashboardService, IRegistryOfficeService registryOfficeService)
    {
        _dashboardService = dashboardService;
        _registryOfficeService = registryOfficeService;
    }

    [HttpGet]
    public async Task<IActionResult> Index(string? rdCode, int pageNumber = 1, int pageSize = 25, CancellationToken cancellationToken = default)
    {
        ViewData["Title"] = "Dashboard";
        ViewData["ActiveMenu"] = MenuKeys.Dashboard;
        ViewData["RegistryOffices"] = await _registryOfficeService.GetAllActiveAsync(cancellationToken);

        var stats = await _dashboardService.GetStatsAsync(rdCode, pageNumber, pageSize, cancellationToken);
        return View(stats);
    }

    // AJAX partial-view swap target for the statistics table ONLY - used exclusively by
    // list-page.js (pagination links, page-size change, RD Code filter Search/Clear). This
    // contract is deliberately left unchanged (Step 12, 2026-12-09 Dashboard review): list-page.js
    // swaps this response's bare HTML directly into the narrow #dashboard-results container, so
    // returning anything wider here (e.g. summary cards/charts) would insert a duplicate copy of
    // them inside that container on every filter/pagination/page-size action.
    [HttpGet]
    public async Task<IActionResult> Results(string? rdCode, int pageNumber = 1, int pageSize = 25, CancellationToken cancellationToken = default)
    {
        var stats = await _dashboardService.GetStatsAsync(rdCode, pageNumber, pageSize, cancellationToken);
        return PartialView("_Results", stats.Table);
    }

    // STEP 12 (2026-12-09 Dashboard review) - Dashboard-specific automatic-refresh endpoint,
    // called ONLY by dashboard.js's own periodic poll (never by list-page.js/the shared pagination
    // helper - see Results' own comment above for why that endpoint's contract must stay separate).
    // One GetStatsAsync call, same as Results, but renders BOTH the summary cards/charts and the
    // results table from the SAME call via _LiveRefresh, so a single automatic refresh tick keeps
    // every Dashboard statistic in sync without any extra DashboardService invocation.
    [HttpGet]
    public async Task<IActionResult> LiveRefresh(string? rdCode, int pageNumber = 1, int pageSize = 25, CancellationToken cancellationToken = default)
    {
        var stats = await _dashboardService.GetStatsAsync(rdCode, pageNumber, pageSize, cancellationToken);
        return PartialView("_LiveRefresh", stats);
    }
}
