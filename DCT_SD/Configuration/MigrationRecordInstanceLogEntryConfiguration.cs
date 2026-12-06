using DCT_SD.Models.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class MigrationRecordInstanceLogEntryConfiguration : IEntityTypeConfiguration<MigrationRecordInstanceLogEntry>
{
    public void Configure(EntityTypeBuilder<MigrationRecordInstanceLogEntry> builder)
    {
        builder.ToTable("MigrationRecordInstances_Log");

        builder.HasKey(e => e.Log_ID);
        builder.Property(e => e.Log_ID).ValueGeneratedNever();

        builder.Property(e => e.Log_UserID).HasMaxLength(50);
        builder.Property(e => e.Log_Activity).HasMaxLength(1);
        builder.Property(e => e.ProcessingStatus).HasMaxLength(20);
        builder.Property(e => e.LastFailureReason).HasMaxLength(500);

        builder.HasIndex(e => e.MigrationRecordId);
    }
}
