using System.Text.Json;
using System.Text.Json.Nodes;

namespace DCT_SD.Helpers;

// MigrationRecord.DocumentJson holds the union of every submission group's own verbatim source
// JSON, keyed by group (EntryNumbersCsv value, "" for null/no value) - shaped as a flat JSON
// object: { "<groupKey>": <group's own documentJson blob>, ... }. Each group's own blob is exactly
// the same shape MigrationService's SyncDocumentJsonFromDocuments/MergeDocumentJsonWithApiResponse
// already produce/consume (a plain array, or the { documents, apiResponse } wrapper) - these two
// helpers let both MigrationService (processing) and ManualValidationService (creation) address
// one group's blob without needing to know about the others. Added 2026-12-06 when
// MigrationRecordInstances (which used to hold one group's own DocumentJson column directly) was
// removed.
public static class MigrationRecordDocumentJsonHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string? GetGroupDocumentJson(string? recordDocumentJson, string groupKey)
    {
        if (string.IsNullOrWhiteSpace(recordDocumentJson))
        {
            return null;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(recordDocumentJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (parsed is not JsonObject obj || !obj.TryGetPropertyValue(groupKey, out var group))
        {
            return null;
        }

        return group?.ToJsonString(JsonOptions);
    }

    public static string SetGroupDocumentJson(string? recordDocumentJson, string groupKey, string? newGroupJson)
    {
        JsonObject root;
        if (!string.IsNullOrWhiteSpace(recordDocumentJson))
        {
            try
            {
                root = JsonNode.Parse(recordDocumentJson) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject();
        }

        root[groupKey] = string.IsNullOrWhiteSpace(newGroupJson) ? null : JsonNode.Parse(newGroupJson);
        return root.ToJsonString(JsonOptions);
    }
}
