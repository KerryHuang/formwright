using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

/// <summary>外部資料來源的執行狀態（tx1a §9.3）：主鍵是來源鍵。</summary>
public class DataFeedRunConfiguration : IEntityTypeConfiguration<DataFeedRun>
{
    public void Configure(EntityTypeBuilder<DataFeedRun> b)
    {
        b.ToTable("Dynamic_DataFeedRun");
        b.HasKey(x => x.FeedKey);
        b.Property(x => x.FeedKey).HasMaxLength(100);
        b.Property(x => x.Result).HasMaxLength(20);
        b.Property(x => x.Error).HasMaxLength(ScheduledJob.LastErrorMax);
        b.Property(x => x.LastStartedUtc).HasConversion(ScheduledJobConfiguration.UtcNullable);
        b.Property(x => x.LastFinishedUtc).HasConversion(ScheduledJobConfiguration.UtcNullable);
    }
}
