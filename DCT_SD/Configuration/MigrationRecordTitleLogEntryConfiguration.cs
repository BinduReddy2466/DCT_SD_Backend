using DCT_SD.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class MigrationRecordTitleLogEntryConfiguration : IEntityTypeConfiguration<MigrationRecordTitleLogEntry>
{
    public void Configure(EntityTypeBuilder<MigrationRecordTitleLogEntry> builder)
    {
        builder.ToTable("MigrationRecordTitles_Log");

        builder.HasKey(e => e.Log_ID);
        builder.Property(e => e.Log_ID).ValueGeneratedNever();

        builder.Property(e => e.Log_UserID).HasMaxLength(50);
        builder.Property(e => e.Log_Activity).HasMaxLength(1);
        builder.Property(e => e.MigrationStatus).HasMaxLength(50);

        builder.HasIndex(e => e.MigrationRecordInstanceId);
    }
}
