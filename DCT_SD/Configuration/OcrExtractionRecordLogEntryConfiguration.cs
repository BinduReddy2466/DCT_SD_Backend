using DCT_SD.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class OcrExtractionRecordLogEntryConfiguration : IEntityTypeConfiguration<OcrExtractionRecordLogEntry>
{
    public void Configure(EntityTypeBuilder<OcrExtractionRecordLogEntry> builder)
    {
        builder.ToTable("OcrExtractionRecords_Log");

        builder.HasKey(e => e.Log_ID);
        builder.Property(e => e.Log_ID).ValueGeneratedNever();

        builder.Property(e => e.Log_UserID).HasMaxLength(50);
        builder.Property(e => e.Log_Activity).HasMaxLength(1);
        builder.Property(e => e.RequestNumber).HasMaxLength(30);
        builder.Property(e => e.AutoMigrationStatus).HasMaxLength(20);
        builder.Property(e => e.AutoMigrationLastFailureReason).HasMaxLength(500);

        builder.HasIndex(e => e.Id);
    }
}
