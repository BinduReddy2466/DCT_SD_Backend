using DCT_SD.Models.Enums;

namespace DCT_SD.Models.Entities;

public class MigrationDocument
{
    public int Id { get; set; }

    public int MigrationRecordId { get; set; }

    // Attribution only, added 2026-12-06 (MigrationRecordInstances removal): which distinct
    // EntryNumbersCsv subgroup within the parent submission this document belongs to. Every Title
    // sharing the same (MigrationRecordId, EntryNumbersCsv) pair shares these SAME document rows
    // (no more one duplicated copy per Title) - scopes the creation-time dedup check and the
    // unique index (MigrationRecordId, EntryNumbersCsv, FileNameHash) that used to be scoped by the
    // MigrationRecordInstanceId FK alone.
    public string? EntryNumbersCsv { get; set; }

    public int? CodeLookupId { get; set; }
    public string DocumentName { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public MigrationDocumentStatus Status { get; set; }
    public string? ExistingFileName { get; set; }
    public int? PerformedByUserId { get; set; }
    public string? PerformedByUsername { get; set; }
    public DateTime? ActionDate { get; set; }

    // Populated directly from the SD Auto Conversion API's per-image response
    // (destinationPath/sizeBytes/sequence) - see Services/SystemMigrationService.cs.
    public string? DestinationPath { get; set; }
    public long? SizeBytes { get; set; }
    public int? Sequence { get; set; }

    // The original DCT-SD/Manual Validation source image path - retained purely for
    // traceability. No operational code reads this anymore (see StagedImagePath below); never
    // modified by any Migration Monitoring action (Insert as New Image, Document Type correction).
    public string? SourceImagePath { get; set; }

    // Added 2026-12-05: this document's own private copy under the local PHILARIS-RD staging
    // folder (MigrationStaging:RootPath\{RdCode}\{EntryNumber}\), populated by
    // MigrationService.StageSupportingDocumentImages. Every operational use (the SD Auto
    // Conversion API upload, the Image Viewer, Insert as New Image, Document Type correction)
    // reads StagedImagePath ?? SourceImagePath, so Migration Monitoring actions on one migration
    // attempt can never affect the original source file or another migration attempt's own copy.
    public string? StagedImagePath { get; set; }

    // Set only when Status = Failed (the API never recognized this document) - why it failed.
    public string? ReasonForFailing { get; set; }

    // Per-document Target System Validation ("Existing"/"Not Existing") - distinct from
    // MigrationRecord.TargetSystemValidation (the Entry Record-level value) and
    // MigrationRecordTitle.TitleTargetSystemValidation (the Associated Title-level value). Added
    // 2026-11-12 so a document-level value can be held independently of its parent record's
    // values. Populated from the SD Auto Conversion API's per-image status - see
    // MigrationService.UpsertMigrationDocument ("Duplicate SD" -> Existing, "Inserted" -> Not
    // Existing); left null when the image is missing/unrecognized or the document was never
    // submitted (still "Others").
    public string? TargetSystemValidation { get; set; }

    // Added 2026-12-01 - set once, at creation, to CodeLookupId is null (i.e. this document
    // started out classified "Others") and never reset afterward, even once a correction
    // resolves CodeLookupId to a real type - mirrors Manual Validation's own
    // DocumentsJson-level "DocumentTypeCode == OTHERS" permanent marker, but persisted here
    // since MigrationDocument has no equivalent JSON blob. Lets MigrationService.GetByIdAsync's
    // CanChangeDocumentType keep a corrected-from-Others document editable/reprocessable until
    // it actually migrates successfully, instead of losing that ability the instant CodeLookupId
    // is set (see MapToDetail's own CanChangeDocumentType comment for the exact rule).
    public bool WasOriginallyOthers { get; set; }

    public MigrationRecord MigrationRecord { get; set; } = null!;
    public CodeLookup? CodeLookup { get; set; }
}
