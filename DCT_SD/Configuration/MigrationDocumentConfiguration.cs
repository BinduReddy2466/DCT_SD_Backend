using DCT_SD.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class MigrationDocumentConfiguration : IEntityTypeConfiguration<MigrationDocument>
{
    public void Configure(EntityTypeBuilder<MigrationDocument> builder)
    {
        builder.ToTable("MigrationDocuments", tb => tb.UseSqlOutputClause(false)); // trg_MigrationDocuments_AuditLog blocks the default OUTPUT clause

        builder.HasKey(d => d.Id);

        builder.Property(d => d.EntryNumbersCsv).HasMaxLength(200);
        builder.Property(d => d.DocumentName).HasMaxLength(200).IsRequired();
        builder.Property(d => d.FileName).HasMaxLength(260).IsRequired();
        builder.Property(d => d.Status).HasConversion<int>().IsRequired();
        builder.Property(d => d.ExistingFileName).HasMaxLength(260);
        builder.Property(d => d.PerformedByUsername).HasMaxLength(256);
        // No max length (NVARCHAR(MAX)) - for an "Inserted" result this is a real, short
        // PHILARIS-RD path, but for a "Duplicate SD" result the SD Auto Conversion API's
        // DestinationPath field instead carries the Base64-encoded bytes of the existing target
        // image (see migration-details.js's duplicateTargetImageUrl, which decodes it for the
        // comparison viewer) - a real image can be hundreds of KB of Base64 text, which a bounded
        // length would silently truncate (SQL error 2628) and fail the whole migration save.
        builder.Property(d => d.DestinationPath);
        builder.Property(d => d.SourceImagePath).HasMaxLength(500);
        builder.Property(d => d.StagedImagePath).HasMaxLength(500);
        builder.Property(d => d.ReasonForFailing).HasMaxLength(500);
        builder.Property(d => d.TargetSystemValidation).HasMaxLength(100);

        builder.HasIndex(d => d.MigrationRecordId);
        // Redesigned 2026-12-06 (MigrationRecordInstances removal): scoped per
        // (MigrationRecordId, EntryNumbersCsv) - still allows the same filename to legitimately
        // recur across two different EntryNumbersCsv subgroups under one Entry Number
        // (StageSupportingDocumentImages' own collision-disambiguation only needs to avoid a
        // collision WITHIN one subgroup's own folder).
        builder.HasIndex(d => new { d.MigrationRecordId, d.EntryNumbersCsv, d.FileName }).IsUnique();
        builder.HasIndex(d => d.CodeLookupId);

        builder.HasOne(d => d.CodeLookup)
            .WithMany()
            .HasForeignKey(d => d.CodeLookupId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
