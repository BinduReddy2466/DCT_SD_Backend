namespace DCT_SD.Models.Dtos.SdAutoConversion;

// Mirrors the API guide's CreateSDConversion success-response shape exactly (SD_Conversion_API_
// Guide_v1.docx (1).pdf, section 5.1): { "response": { rdCode, totalImagesCopied, processingDate,
// Images: [...] } }. Deserialized case-insensitively (JsonSerializerDefaults.Web), so the PDF's
// own inconsistent "Images" (capitalized, unlike every other camelCase field) still binds fine.
public class SdAutoConversionResponseEnvelope
{
    public SdAutoConversionResponseDto? Response { get; set; }
}

public class SdAutoConversionResponseDto
{
    public string? RdCode { get; set; }
    public int TotalImagesCopied { get; set; }
    public DateTimeOffset? ProcessingDate { get; set; }

    // Undocumented as of SD_Conversion_API_Guide_v1 (section 5.1's success response shows only
    // rdCode/totalImagesCopied/processingDate/Images) - confirmed present in a real response
    // sample shared 2026-11-20: { ..., "entryStatus": "Existing entry", ... }. See
    // MigrationService.MapEntryTargetSystemValidation for how this is interpreted (deliberately
    // conservative where the shape is unconfirmed).
    public string? EntryStatus { get; set; }

    // Changed 2026-12-04 (client-confirmed, multi-title request/response shape): now a list, one
    // entry per TitleSeq submitted in the request, e.g. [{ "titleSeq": 12345, "status": "Associated" },
    // { "titleSeq": 99999, "status": "Already Associated" }] - superseding the old singular
    // titleStatus string, which (per the prior 2026-11-28 client-confirmed rule) never reliably
    // distinguished first-time association from already-associated. Read directly per-title now -
    // see MigrationService.ProcessMigrationAsync's own TitleTargetSystemValidation assignment.
    public List<SdAutoConversionTitleStatusDto> TitleStatus { get; set; } = [];
    public List<SdAutoConversionImageDto> Images { get; set; } = [];
}

public class SdAutoConversionTitleStatusDto
{
    public decimal TitleSeq { get; set; }
    public string? Status { get; set; }
}

public class SdAutoConversionImageDto
{
    public int Sequence { get; set; }
    public string? DocumentId { get; set; }
    public string? DestinationPath { get; set; }
    public string? FileName { get; set; }
    public long SizeBytes { get; set; }

    // Documented values: "Inserted", "Duplicate SD". No documented "Failed" value at the
    // per-image level - see Services/SystemMigrationService.cs for how an image missing from
    // this list entirely (rather than present with an unexpected status) is handled.
    public string? Status { get; set; }
}
