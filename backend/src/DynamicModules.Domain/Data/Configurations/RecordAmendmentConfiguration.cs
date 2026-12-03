using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

public class RecordAmendmentConfiguration : IEntityTypeConfiguration<RecordAmendment>
{
    public void Configure(EntityTypeBuilder<RecordAmendment> b)
    {
        b.ToTable("Dynamic_RecordAmendment");
        b.HasKey(x => x.Id);
        b.Property(x => x.Reason).HasMaxLength(RecordAmendment.MaxReasonLength);
        b.Property(x => x.OpenedUserId).HasMaxLength(50).IsRequired();
        b.Property(x => x.ClosedUserId).HasMaxLength(50);
        b.Property(x => x.SnapshotJson).IsRequired();
        b.HasIndex(x => new { x.RecordId, x.Seq }).IsUnique();
        // 一筆記錄同時最多一筆未結束的變更（識別字加雙引號，SQLite 與 PostgreSQL 共用）
        b.HasIndex(x => x.RecordId).IsUnique().HasFilter("\"ClosedTime\" IS NULL").HasDatabaseName("IX_Dynamic_RecordAmendment_RecordId_Open");
        b.HasOne<Record>().WithMany().HasForeignKey(x => x.RecordId).OnDelete(DeleteBehavior.Restrict);
    }
}
