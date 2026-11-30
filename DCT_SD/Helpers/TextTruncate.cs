namespace DCT_SD.Helpers;

// Shortens a long, unbroken value - e.g. a comma-separated EntryNumberRange that can run to
// hundreds of entries - to a fixed character length for display in a list/table cell, so a
// single value can never wrap onto enough lines to blow a row out to fill the page. The full
// value is never lost: callers pair this with a `title` attribute carrying the untruncated text,
// so it's still available on hover, and the Details page always shows the value in full.
public static class TextTruncate
{
    public static string ForDisplay(string value, int maxLength = 80) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    // Shortens a comma-separated list of Entry Numbers to its first N entries (client
    // requirement, 2026-11-30, Manual Validation's Entry Number column only - a character-length
    // cutoff like ForDisplay above could show far more or fewer than N entries, or cut one off
    // mid-value, depending on how long each individual entry happens to be). The full value is
    // never lost: callers pair this with a hover tooltip carrying the untruncated text.
    public static string ForEntryNumberList(string value, int maxEntries = 4)
    {
        var entries = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return entries.Length <= maxEntries ? value : string.Join(", ", entries.Take(maxEntries)) + "…";
    }

    // True only when ForEntryNumberList above would actually truncate this value (client
    // requirement, 2026-11-30: the hover tooltip is only for when the remainder was truncated -
    // a single Entry Number, or 4 or fewer, has nothing hidden to show on hover).
    public static bool HasMoreEntryNumbers(string value, int maxEntries = 4) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > maxEntries;
}
