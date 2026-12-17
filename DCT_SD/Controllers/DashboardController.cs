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

    // AJAX partial-view swap target for the statistics table (and, since the Final Approved UI
    // Layout revision of 2026-12-17, the conditional RD-specific scope text/chart that now live
    // INSIDE the same #dashboard-results container) - used exclusively by list-page.js
    // (pagination links, page-size change, RD Code filter Search/Clear). This endpoint's own
    // contract (Step 12, 2026-12-09 Dashboard review) is unchanged: list-page.js still just swaps
    // this response's bare HTML directly into #dashboard-results, with no awareness of what's
    // inside it - passing the full stats DTO (rather than just stats.Table) lets _Results.cshtml
    // itself decide whether to render the scope text/chart above the table, so Search/Clear
    // update the chart immediately without any change to list-page.js.
    [HttpGet]
    public async Task<IActionResult> Results(string? rdCode, int pageNumber = 1, int pageSize = 25, CancellationToken cancellationToken = default)
    {
        var stats = await _dashboardService.GetStatsAsync(rdCode, pageNumber, pageSize, cancellationToken);
        return PartialView("_Results", stats);
    }

    // STEP 12 (2026-12-09 Dashboard review) - Dashboard-specific automatic-refresh endpoint,
    // called ONLY by dashboard.js's own periodic poll (never by list-page.js/the shared pagination
    // helper - see Results' own comment above for why that endpoint's contract must stay separate).
    // One GetStatsAsync call, same as Results, rendering the single #dashboard-results fragment
    // (table, plus any conditional RD scope text/chart) from the SAME call via _LiveRefresh.
    [HttpGet]
    public async Task<IActionResult> LiveRefresh(string? rdCode, int pageNumber = 1, int pageSize = 25, CancellationToken cancellationToken = default)
    {
        var stats = await _dashboardService.GetStatsAsync(rdCode, pageNumber, pageSize, cancellationToken);
        return PartialView("_LiveRefresh", stats);
    }
}
