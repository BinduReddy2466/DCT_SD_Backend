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

        // Moved 2026-12-06 from MigrationRecordInstanceConfiguration (MigrationRecordInstances
        // removal - see MigrationRecord.cs's own comment for why these live here now).
        builder.Property(r => r.ProcessingStatus)
            .HasConversion(
                v => v == null ? null : StatusDisplay.MigrationProcessingStatusToDisplay(v.Value.ToString()),
                v => v == null ? null : Enum.Parse<MigrationProcessingStatus>(StatusDisplay.MigrationProcessingStatusToApi(v) ?? v))
            .HasMaxLength(20);
        builder.Property(r => r.LastFailureReason).HasMaxLength(500);
        builder.Property(r => r.TargetSystemActivationStatus).HasMaxLength(20);
        builder.Property(r => r.MigratedToRdName).HasMaxLength(150);
        builder.Property(r => r.DocumentJson).HasColumnName("Document_Json");

        // Redesigned 2026-12-05: UK_MigrationRecords_01 (RequestNumber, RangeEntryNumber,
        // TitleSequence) moved to MigrationRecordTitleConfiguration (those columns no longer live
        // here). Supports SearchAsync's own query - now a direct, un-grouped read of this table.
        builder.HasIndex(r => r.MigrationDate);
        builder.HasIndex(r => new { r.RdCode, r.RangeEntryNumber, r.MigrationBatchId });
        builder.HasIndex(r => r.ProcessingStatus);

        builder.HasMany(r => r.Titles)
            .WithOne(t => t.MigrationRecord)
            .HasForeignKey(t => t.MigrationRecordId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(r => r.Documents)
            .WithOne(d => d.MigrationRecord)
            .HasForeignKey(d => d.MigrationRecordId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
