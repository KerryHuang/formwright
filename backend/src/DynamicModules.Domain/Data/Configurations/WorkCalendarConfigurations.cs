using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

// 核心工作日曆（HRM 設計 §6.1）。預設班別「最多一筆」由程式維持，不靠部分索引（布林過濾條件兩種資料庫寫法不同）。

public class WorkScheduleConfiguration : IEntityTypeConfiguration<WorkSchedule>
{
    public void Configure(EntityTypeBuilder<WorkSchedule> b)
    {
        b.ToTable("Dynamic_WorkSchedule");
        b.HasKey(x => x.Id);
        b.Property(x => x.Code).HasMaxLength(40).IsRequired();
        b.Property(x => x.NameI18n).HasJsonConversion();
        b.Property(x => x.Breaks).HasJsonConversion();
        b.Property(x => x.WeekPattern).HasJsonConversion();
        b.HasIndex(x => x.Code).IsUnique();
        b.ConfigureAudit();
    }
}

public class WorkCalendarDayConfiguration : IEntityTypeConfiguration<WorkCalendarDay>
{
    public void Configure(EntityTypeBuilder<WorkCalendarDay> b)
    {
        b.ToTable("Dynamic_WorkCalendarDay");
        b.HasKey(x => x.Date);
        b.Property(x => x.Date).ValueGeneratedNever();
        b.Property(x => x.Kind).HasMaxLength(20).IsRequired();
        b.Property(x => x.NameI18n).HasJsonConversion();
        b.ConfigureAudit();
    }
}
