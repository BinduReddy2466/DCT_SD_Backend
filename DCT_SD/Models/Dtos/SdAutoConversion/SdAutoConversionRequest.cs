namespace DCT_SD.Models.Dtos.SdAutoConversion;

// Everything needed to build one POST /api/SDConversion/CreateSDConversion multipart request -
// see Services/SdAutoConversionClient.cs. RdCode comes straight off one MigrationRecords row.
// EntryNumber is that same row's own EntryNumbersCsv value - as of 2026-11-12 ("Migration
// Tracking should be per entry number", client-confirmed), that column holds exactly ONE entry
// number per row (MigrationRecord creation splits a source's comma-separated entry number list
// into one row per entry number - see Helpers/EntryNumberCsvParser.cs), so this is one request per
// entry number, not one combined request for the whole list as it was before that change.
//
// TitleSeq (2026-12-04, client-confirmed request shape): one CreateSDConversion call can now carry
// MULTIPLE Title Sequences for the same Entry Number in a single request - the array always has
// exactly one element for today's existing single-title callers (ProcessMigrationAsync,
// InsertAsNewDocumentAsync), which keeps their own behavior unchanged; a future multi-title-per-
// entry-number caller would populate more than one element here. SupportingDocuments stays one
// flat list shared across every TitleSeq in the request (client-confirmed - the API does not
// accept a per-title document grouping), not a list reused per MigrationRecords row's own siblings
// as the old single-title comment described.
public class SdAutoConversionRequest
{
    public required string RdCode { get; set; }
    public required IReadOnlyList<decimal> TitleSeq { get; set; }
    public required string EntryNumber { get; set; }
    public required IReadOnlyList<SdAutoConversionDocumentRequest> SupportingDocuments { get; set; }
}

public class SdAutoConversionDocumentRequest
{
    public required string DocumentId { get; set; }

    // Absolute path on disk - read directly via System.IO.File, same as
    // ManualValidationController.DocumentImage does for the sibling ManualValidationRequest
    // table's DocumentsJson.
    public required string ImagePath { get; set; }
}
