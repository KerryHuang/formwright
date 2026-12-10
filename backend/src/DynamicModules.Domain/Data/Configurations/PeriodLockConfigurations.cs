using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

// 期間鎖定（s3b 設計 §4.2）。子表對鎖定組、成員對模組與欄位的外鍵是 Restrict：刪除時由 repository 依序明確刪除，不靠 SQLite 外鍵設定。

public class PeriodLockGroupConfiguration : IEntityTypeConfiguration<PeriodLockGroup>
{
    public void Configure(EntityTypeBuilder<PeriodLockGroup> b)
    {
        b.ToTable("Dynamic_PeriodLockGroup");
        b.HasKey(x => x.Id);
        b.Property(x => x.Code).HasMaxLength(40).IsRequired();
        b.HasIndex(x => x.Code).IsUnique();
        b.Property(x => x.NameI18n).HasJsonConversion();
        b.Property(x => x.RowVersion).HasMaxLength(36).IsRequired().IsConcurrencyToken();
        b.HasIndex(x => x.AppId);
        b.HasOne<App>().WithMany().HasForeignKey(x => x.AppId).OnDelete(DeleteBehavior.Restrict);
        b.ConfigureAudit();
    }
}

public class PeriodLockMemberConfiguration : IEntityTypeConfiguration<PeriodLockMember>
{
    public void Configure(EntityTypeBuilder<PeriodLockMember> b)
    {
        b.ToTable("Dynamic_PeriodLockMember");
        b.HasKey(x => x.Id);
        b.HasIndex(x => new { x.GroupId, x.ModuleId }).IsUnique();
        b.HasIndex(x => x.ModuleId);
        b.HasIndex(x => x.DateFieldId);
        b.Property(x => x.OpenStateOptionIds).HasJsonConversion();
        b.HasOne<PeriodLockGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Module>().WithMany().HasForeignKey(x => x.ModuleId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Field>().WithMany().HasForeignKey(x => x.DateFieldId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class PeriodLockGrantConfiguration : IEntityTypeConfiguration<PeriodLockGrant>
{
    public void Configure(EntityTypeBuilder<PeriodLockGrant> b)
    {
        b.ToTable("Dynamic_PeriodLockGrant");
        b.HasKey(x => x.Id);
        b.HasIndex(x => new { x.GroupId, x.UserGroupId }).IsUnique();
        b.HasIndex(x => x.UserGroupId);
        b.HasOne<PeriodLockGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class PeriodLockHistoryConfiguration : IEntityTypeConfiguration<PeriodLockHistory>
{
    public void Configure(EntityTypeBuilder<PeriodLockHistory> b)
    {
        b.ToTable("Dynamic_PeriodLockHistory");
        b.HasKey(x => x.Id);
        b.Property(x => x.Action).HasMaxLength(10).IsRequired();
        b.Property(x => x.Reason).HasMaxLength(PeriodLockHistory.ReasonMaxLength);
        b.Property(x => x.UserId).HasMaxLength(50).IsRequired();
        b.Property(x => x.OperationId).HasMaxLength(64);
        b.HasIndex(x => new { x.GroupId, x.Id });
        b.HasOne<PeriodLockGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
    }
}
