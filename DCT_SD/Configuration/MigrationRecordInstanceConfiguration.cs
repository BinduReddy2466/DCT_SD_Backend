using DCT_SD.Helpers;
using DCT_SD.Models.Entities;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class MigrationRecordInstanceConfiguration : IEntityTypeConfiguration<MigrationRecordInstance>
{
    public void Configure(EntityTypeBuilder<MigrationRecordInstance> builder)
    {
        builder.ToTable("MigrationRecordInstances", tb => tb.UseSqlOutputClause(false)); // trg_MigrationRecordInstances_AuditLog blocks the default OUTPUT clause

        builder.HasKey(i => i.Id);

        builder.Property(i => i.EntryNumbersCsv).HasMaxLength(200);
        builder.Property(i => i.ProcessingStatus)
            .HasConversion(
                v => v == null ? null : StatusDisplay.MigrationProcessingStatusToDisplay(v.Value.ToString()),
                v => v == null ? null : Enum.Parse<MigrationProcessingStatus>(StatusDisplay.MigrationProcessingStatusToApi(v) ?? v))
            .HasMaxLength(20);
        builder.Property(i => i.LastFailureReason).HasMaxLength(500);
        builder.Property(i => i.TargetSystemActivationStatus).HasMaxLength(20);
        builder.Property(i => i.MigratedToRdName).HasMaxLength(150);
        builder.Property(i => i.DocumentJson).HasColumnName("Document_Json");

        builder.HasIndex(i => new { i.MigrationRecordId, i.EntryNumbersCsv }).IsUnique().HasDatabaseName("UK_MigrationRecordInstances_01");
        builder.HasIndex(i => i.ProcessingStatus);

        builder.HasMany(i => i.Titles)
            .WithOne(t => t.MigrationRecordInstance)
            .HasForeignKey(t => t.MigrationRecordInstanceId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(i => i.Documents)
            .WithOne(d => d.MigrationRecordInstance)
            .HasForeignKey(d => d.MigrationRecordInstanceId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
