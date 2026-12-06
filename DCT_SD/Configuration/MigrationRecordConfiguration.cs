using DCT_SD.Helpers;
using DCT_SD.Models.Entities;
using DCT_SD.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DCT_SD.Configuration;

public class MigrationRecordConfiguration : IEntityTypeConfiguration<MigrationRecord>
{
    public void Configure(EntityTypeBuilder<MigrationRecord> builder)
    {
        builder.ToTable("MigrationRecords", tb => tb.UseSqlOutputClause(false)); // trg_MigrationRecords_AuditLog blocks the default OUTPUT clause

        builder.HasKey(r => r.Id);

        builder.Property(r => r.RdCode).HasMaxLength(20).IsRequired();
        builder.Property(r => r.RdName).HasMaxLength(150).IsRequired();
        builder.Property(r => r.MigrationType)
            .HasConversion(
                v => v == null ? null : StatusDisplay.MigrationTypeToDisplay(v.Value.ToString()),
                v => v == null ? null : Enum.Parse<MigrationType>(StatusDisplay.MigrationTypeToApi(v) ?? v))
            .HasMaxLength(30);
        builder.Property(r => r.ProcessedByUsername).HasMaxLength(256);
        builder.Property(r => r.TargetSystemValidation).HasMaxLength(100);
        builder.Property(r => r.SdStatus)
            .HasConversion(
                v => v == null ? null : StatusDisplay.SdStatusToDisplay(v.Value.ToString()),
                v => v == null ? null : Enum.Parse<SupportingDocumentStatus>(StatusDisplay.SdStatusToApi(v) ?? v))
            .HasMaxLength(50);
        // Bounded (not MAX) - same reasoning as before 2026-12-05's redesign.
        builder.Property(r => r.RangeEntryNumber).HasMaxLength(200);
        builder.Property(r => r.EntryNumberRangeCsv).HasMaxLength(200);

        // Redesigned 2026-12-05: UK_MigrationRecords_01 (RequestNumber, RangeEntryNumber,
        // TitleSequence) moved to MigrationRecordTitleConfiguration (those columns no longer live
        // here). Supports SearchAsync's own query - now a direct, un-grouped read of this table.
        builder.HasIndex(r => r.MigrationDate);
        builder.HasIndex(r => new { r.RdCode, r.RangeEntryNumber, r.MigrationBatchId });

        builder.HasMany(r => r.Instances)
            .WithOne(i => i.MigrationRecord)
            .HasForeignKey(i => i.MigrationRecordId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
