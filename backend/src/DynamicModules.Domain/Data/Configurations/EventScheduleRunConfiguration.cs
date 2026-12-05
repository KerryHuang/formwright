using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

/// <summary>排程觸發的執行紀錄（s2g4 C-10）：主鍵是事件代碼。</summary>
public class EventScheduleRunConfiguration : IEntityTypeConfiguration<EventScheduleRun>
{
    public void Configure(EntityTypeBuilder<EventScheduleRun> b)
    {
        b.ToTable("Dynamic_EventScheduleRun");
        b.HasKey(x => x.EventKey);
        b.Property(x => x.EventKey).HasMaxLength(100);
        b.Property(x => x.Result).HasMaxLength(20);
        b.Property(x => x.LastError).HasMaxLength(ScheduledJob.LastErrorMax);
        b.Property(x => x.LastRunUtc).HasConversion(ScheduledJobConfiguration.Utc);
    }
}
