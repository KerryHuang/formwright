using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

/// <summary>計畫的客戶設定（s4p4 K-07）：主鍵是計畫鍵，應用程式刪除時一起刪。</summary>
public class PlanSettingConfiguration : IEntityTypeConfiguration<PlanSetting>
{
    public void Configure(EntityTypeBuilder<PlanSetting> b)
    {
        b.ToTable("Dynamic_PlanSetting");
        b.HasKey(x => x.PlanKey);
        b.Property(x => x.PlanKey).HasMaxLength(Module.PlanKeyMaxLength);
        b.Property(x => x.Time).HasMaxLength(5);
        b.Property(x => x.RunAsUserId).HasMaxLength(100);
        b.Property(x => x.Fingerprint).HasMaxLength(64);
        b.Property(x => x.LastResult).HasMaxLength(20);
        b.Property(x => x.RowVersion).HasMaxLength(36).IsRequired().IsConcurrencyToken();
        b.HasOne<App>().WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>計畫產出的來源（s4p4 K-06）。</summary>
public class PlanOutputConfiguration : IEntityTypeConfiguration<PlanOutput>
{
    public void Configure(EntityTypeBuilder<PlanOutput> b)
    {
        b.ToTable("Dynamic_PlanOutput");
        b.HasKey(x => x.Id);
        b.Property(x => x.PlanKey).HasMaxLength(Module.PlanKeyMaxLength).IsRequired();
        b.Property(x => x.Title).IsRequired();
        b.Property(x => x.RunLineIdsJson).IsRequired();
        b.Property(x => x.DetailIdsJson).IsRequired();
        b.HasIndex(x => x.RunRecordId);
        // 一張單據只會來自一次執行
        b.HasIndex(x => x.OutputRecordId).IsUnique();
    }
}
