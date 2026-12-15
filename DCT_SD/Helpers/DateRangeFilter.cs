using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace DCT_SD.Helpers;

// Shared helper for every "Date From / Date To" search filter in the app (Fetch History, Root
// Source Path Update History, Manual Validation, Empty Folders, Failed Extraction, Migration
// Monitoring, User Management - and Reports, which reuses each of those modules' own search
// logic rather than re-implementing filtering). DateFrom/DateTo are bound from an
// <input type="date"> as a Kind-less "calendar day" value with no timezone attached, while every
// column filtered here is stored as UTC (see each entity's SYSUTCDATETIME()/DateTime.UtcNow).
// Rows are displayed via DisplayTime.ToLocalDisplay(), which converts stored UTC to whichever
// timezone the host OS is configured with - so "today" as shown on screen is a host-local day,
// not a UTC day. Comparing the raw, Kind-less picked date directly against UTC storage silently
// treats the picked date as if it were already UTC midnight, which only happens to match the
// host-local day boundary shown on screen when the host's local timezone IS UTC. On a host set to
// a different timezone (e.g. an IIS box several hours ahead of UTC, vs. a UTC-configured dev VM),
// the two boundaries diverge: a row whose local display already reads as the next day can still
// be UTC-side within the previous day's filter range, so it wrongly passes a "Date To" filter set
// to that previous day. StartOfDayUtc/EndOfDayExclusive convert the picked local calendar day to
// the equivalent UTC instant (the same local-timezone basis ToLocalDisplay already uses, via
// DateTime.ToLocalTime()/TimeZoneInfo.Local) before comparing, so filtering and display agree on
// what day a row falls on regardless of which timezone the host happens to be set to.
public static class DateRangeFilter
{
    public static DateTime StartOfDayUtc(DateTime dateFrom) =>
        DateTime.SpecifyKind(dateFrom.Date, DateTimeKind.Local).ToUniversalTime();

    public static DateTime EndOfDayExclusive(DateTime dateTo) =>
        DateTime.SpecifyKind(dateTo.Date.AddDays(1), DateTimeKind.Local).ToUniversalTime();

    // Shared server-side "From/To" validation for every date-range filter in the app - both
    // fields stay optional (a null either side is never invalid on its own, matching every
    // screen's existing "filter is optional" behaviour), neither can be a future calendar day,
    // and From can never be later than To. "Today" is DateTime.Now.Date - the host's own
    // configured local day, the same basis StartOfDayUtc/EndOfDayExclusive above already use
    // (and ToLocalDisplay elsewhere), not UTC and not any hardcoded timezone - so this agrees
    // with whatever "today" already means everywhere else in this app. `label` lets each caller
    // use its own screen's actual field wording (e.g. "Migration Date", "Created") so the
    // message reads naturally wherever it's shown.
    public static bool TryValidate(DateTime? dateFrom, DateTime? dateTo, out string? errorMessage, string label = "Date")
    {
        var today = DateTime.Now.Date;

        if (dateFrom.HasValue && dateFrom.Value.Date > today)
        {
            errorMessage = $"{label} From cannot be a future date.";
            return false;
        }

        if (dateTo.HasValue && dateTo.Value.Date > today)
        {
            errorMessage = $"{label} To cannot be a future date.";
            return false;
        }

        if (dateFrom.HasValue && dateTo.HasValue && dateFrom.Value.Date > dateTo.Value.Date)
        {
            errorMessage = $"{label} From must be on or before {label} To.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    // Catches a malformed "DateFrom"/"DateTo" query value (e.g. "not-a-date", or an impossible
    // calendar date like "2026-02-30") BEFORE TryValidate above ever runs - the default MVC model
    // binder silently leaves a DateTime? property null when its raw value fails to parse, while
    // still recording the failure on ModelState under that same field key, so without this check
    // a malformed value is indistinguishable from the field having been left blank on purpose and
    // would otherwise just pass through as "no filter applied." Deliberately scoped to only the
    // "DateFrom"/"DateTo" keys - never a blanket ModelState.IsValid - so it can never reject a
    // request over some other, unrelated optional filter field's own binding state.
    public static bool TryValidateModelState(ModelStateDictionary modelState, out string? errorMessage, string label = "Date")
    {
        if (modelState.TryGetValue("DateFrom", out var fromState) && fromState.Errors.Count > 0)
        {
            errorMessage = $"{label} From is not a valid date.";
            return false;
        }

        if (modelState.TryGetValue("DateTo", out var toState) && toState.Errors.Count > 0)
        {
            errorMessage = $"{label} To is not a valid date.";
            return false;
        }

        errorMessage = null;
        return true;
    }
}
