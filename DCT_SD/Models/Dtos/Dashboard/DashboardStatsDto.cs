using DCT_SD.Models;

namespace DCT_SD.Models.Dtos.Dashboard;

// AllRows is every RD's Folder+Entry Record+Images rows, unfiltered and unpaged - the KPI cards
// and charts on the Dashboard page always summarize across this, regardless of the table's own RD
// Code filter or current page, so the top-of-page summary never changes just because the user
// paged/filtered the table below it. Table is the same underlying rows, filtered to one RD Code
// (if provided) and paged by RD count (PageSize RDs per page = PageSize*3 rows per page, one
// Folder + one Entry Record + one Images row per RD, Step 14 2026-12-17) for the statistics table
// itself.
public class DashboardStatsDto
{
    public IReadOnlyList<DashboardRowDto> AllRows { get; set; } = Array.Empty<DashboardRowDto>();
    public PagedResult<DashboardRowDto> Table { get; set; } = new();

    // Final approved UI layout (2026-12-17, Conditional RD-specific Charts) - the RD Code the
    // caller actually committed (GetStatsAsync's own `rdCode` parameter, trimmed; null when none
    // was supplied), echoed back so _Results.cshtml can decide whether to show the RD scope
    // description/Record Type Overview chart at all - distinct from Table.Items.Count, which alone
    // cannot tell "no RD committed, showing a page of many RDs" apart from "a committed RD
    // happened to be the last one on its page" (a coincidental 3-row page would otherwise look
    // identical to a genuine single-RD search). Never influences any statistic - presentation-only.
    public string? CommittedRdCode { get; set; }
}
