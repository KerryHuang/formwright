using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

/// <summary>刪除批次（階段 5 設計 §8.1）：不設外鍵，記錄與模組清除後批次列仍要留到到期。</summary>
public class RecordDeleteBatchConfiguration : IEntityTypeConfiguration<RecordDeleteBatch>
{
    public void Configure(EntityTypeBuilder<RecordDeleteBatch> b)
    {
        b.ToTable("Dynamic_RecordDeleteBatch");
        b.HasKey(x => x.Id);
        b.Property(x => x.DeletedUserId).HasMaxLength(50).IsRequired();
        b.Property(x => x.RestoredUserId).HasMaxLength(50);
        b.Property(x => x.Channel).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.Origin).HasMaxLength(10).IsRequired();
        b.Property(x => x.RowVersion).HasMaxLength(36).IsRequired().IsConcurrencyToken();
        b.Property(x => x.DeletedUtc).AsUtc();
        b.Property(x => x.ReversedUtc).AsUtc();
        b.Property(x => x.PurgeDueUtc).AsUtc();
        b.Property(x => x.RestoredUtc).AsUtc();
        b.Property(x => x.ClearedRefs).HasColumnName("ClearedRefsJson").HasJsonConversion();
        b.HasIndex(x => new { x.ModuleId, x.DeletedUtc });
        b.HasIndex(x => x.DeletedUtc);
    }
}
