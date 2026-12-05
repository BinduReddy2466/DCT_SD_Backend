namespace DCT_SD.Models.Dtos.Migrations;

public class MigrationDocumentDto
{
    public int Id { get; set; }

    // The MigrationRecords row that actually owns this document (2026-12-04, Supporting Documents
    // now aggregates every sibling sharing the same RdCode + RangeEntryNumber, same grouping as
    // Associated Title Records - this document may belong to a different sibling than the one
    // whose Details page is open). Every per-document action (view image, duplicate target image,
    // Insert as New Image, Confirm Duplicate) must be sent against THIS id, not the page's own
    // record id, so the update always lands on the document's real row.
    public int MigrationRecordId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ExistingFileName { get; set; }
    public string? PerformedBy { get; set; }
    public DateTime? ActionDate { get; set; }
    public string? DestinationPath { get; set; }
    public long? SizeBytes { get; set; }

    // Supporting Document Image columns AC.
    public string? DocumentType { get; set; }
    public string? SourceImagePath { get; set; }
    public string? TargetSystemValidation { get; set; }
    public string? ReasonForFailing { get; set; }

    // True when this document's Document Type is still "Others" - drives whether the Document
    // Type cell shows a searchable dropdown or read-only text (spec section 2.2).
    public bool CanChangeDocumentType { get; set; }

    // True only when CodeLookupId is genuinely still null (never classified at all) - unlike
    // CanChangeDocumentType, this does NOT stay true just because a correction hasn't been
    // resubmitted yet. Used specifically to gate the System "Ready for Migration" button: that
    // button should stay disabled while a document has never been given a real type, but must be
    // able to re-enable once it's been corrected and is merely waiting to be resubmitted (see
    // migration-details.js's hasPendingDocumentType check, 2026-12-02).
    public bool IsUnclassified { get; set; }
}
