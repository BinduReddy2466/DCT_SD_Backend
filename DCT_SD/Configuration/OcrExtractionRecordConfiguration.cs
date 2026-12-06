using DCT_SD.Helpers;
using DCT_SD.Models.Entities;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class OcrExtractionRecordConfiguration : IEntityTypeConfiguration<OcrExtractionRecord>
{
    public void Configure(EntityTypeBuilder<OcrExtractionRecord> builder)
    {
        builder.ToTable("OcrExtractionRecords", tb => tb.UseSqlOutputClause(false)); // trg_OcrExtractionRecords_AuditLog blocks the default OUTPUT clause

        builder.HasKey(r => r.Id);

        builder.Property(r => r.RequestNumber).HasMaxLength(30).IsRequired();
        builder.Property(r => r.RdCode).HasMaxLength(20);
        builder.Property(r => r.RdName).HasMaxLength(150);
        builder.Property(r => r.FolderPath).HasMaxLength(1000).IsRequired();
        builder.Property(r => r.EntryNumbersCsv).HasMaxLength(200);
        builder.Property(r => r.TitleNumber).HasMaxLength(50);
        builder.Property(r => r.TitleType).HasConversion<int?>();
        builder.Property(r => r.Plan).HasMaxLength(255);
        builder.Property(r => r.Block).HasMaxLength(255);
        builder.Property(r => r.Lot).HasMaxLength(255);
        builder.Property(r => r.TitleSequence).HasMaxLength(50);
        builder.Property(r => r.ExtractionStatus).HasConversion<int>().IsRequired();

        // Stored as its display text (e.g. "Retry Pending" with a space), same convention as
        // MigrationRecord.ProcessingStatus, which uses this identical enum.
        builder.Property(r => r.AutoMigrationStatus)
            .HasConversion(
                v => v == null ? null : StatusDisplay.MigrationProcessingStatusToDisplay(v.Value.ToString()),
                v => v == null ? null : Enum.Parse<MigrationProcessingStatus>(StatusDisplay.MigrationProcessingStatusToApi(v) ?? v))
            .HasMaxLength(20);
        builder.Property(r => r.AutoMigrationLastFailureReason).HasMaxLength(500);

        builder.HasIndex(r => r.RequestNumber).IsUnique();
        builder.HasIndex(r => r.ExtractionDateTime);
        builder.HasIndex(r => r.ExtractionStatus);
        builder.HasIndex(r => r.FolderPath);
        builder.HasIndex(r => r.AutoMigrationStatus);

        builder.HasOne(r => r.FetchRun)
            .WithMany(f => f.OcrExtractionRecords)
            .HasForeignKey(r => r.FetchRunId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
