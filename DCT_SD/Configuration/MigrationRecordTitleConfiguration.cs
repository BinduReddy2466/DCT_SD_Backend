using DCT_SD.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class MigrationRecordTitleConfiguration : IEntityTypeConfiguration<MigrationRecordTitle>
{
    public void Configure(EntityTypeBuilder<MigrationRecordTitle> builder)
    {
        builder.ToTable("MigrationRecordTitles", tb => tb.UseSqlOutputClause(false)); // trg_MigrationRecordTitles_AuditLog blocks the default OUTPUT clause

        builder.HasKey(t => t.Id);

        builder.Property(t => t.EntryNumbersCsv).HasMaxLength(200);
        builder.Property(t => t.RequestNumber).HasMaxLength(30).IsRequired();
        builder.Property(t => t.RangeEntryNumber).HasMaxLength(200).IsRequired();
        builder.Property(t => t.Title).HasMaxLength(50);
        builder.Property(t => t.TitleType).HasConversion<int?>();
        builder.Property(t => t.Plan).HasMaxLength(255);
        builder.Property(t => t.Block).HasMaxLength(255);
        builder.Property(t => t.Lot).HasMaxLength(255);
        builder.Property(t => t.TitleSequence).HasMaxLength(50);
        builder.Property(t => t.TitleTargetSystemValidation).HasMaxLength(100);
        // MigrationStatus stored as its human-readable display string, same convention
        // MigrationRecord used before this redesign.
        builder.Property(t => t.MigrationStatus)
            .HasConversion(
                v => v == null ? null : Helpers.StatusDisplay.MigrationStatusToDisplay(v.Value.ToString()),
                v => v == null ? null : Enum.Parse<Models.Enums.MigrationStatus>(Helpers.StatusDisplay.MigrationStatusToApi(v) ?? v))
            .HasMaxLength(50);

        // Directly mirrors the old UK_MigrationRecords_01 - the same uniqueness that used to be
        // enforced on MigrationRecords itself before TitleSequence moved off that table.
        builder.HasIndex(t => new { t.RequestNumber, t.RangeEntryNumber, t.TitleSequence })
            .IsUnique()
            .HasDatabaseName("UK_MigrationRecordTitles_01");
        builder.HasIndex(t => t.MigrationStatus);
        builder.HasIndex(t => t.OcrExtractionRecordId);
        builder.HasIndex(t => t.MigrationRecordId);

        builder.HasOne(t => t.OcrExtractionRecord)
            .WithMany(o => o.MigrationRecordTitles)
            .HasForeignKey(t => t.OcrExtractionRecordId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
