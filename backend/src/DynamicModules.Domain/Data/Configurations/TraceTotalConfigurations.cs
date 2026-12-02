using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DynamicModules.Domain.Data.Configurations;

/// <summary>履約來源（s2e §5.4）：不設外鍵，隨積木包、欄位、模組刪除時由應用層在同一交易刪除。</summary>
public class TraceTotalSourceConfiguration : IEntityTypeConfiguration<TraceTotalSource>
{
    public void Configure(EntityTypeBuilder<TraceTotalSource> b)
    {
        b.ToTable("Dynamic_TraceTotalSource");
        b.HasKey(x => x.Id);
        b.Property(x => x.IntegrationCode).HasMaxLength(40).IsRequired();
        b.Property(x => x.StatesMode).HasMaxLength(20).IsRequired();
        b.Property(x => x.States).HasColumnName("StatesJson").HasJsonConversion();
        b.Property(x => x.Where).HasColumnName("WhereJson").HasJsonNullableConversion();
        b.HasIndex(x => x.TargetFieldId);
        b.HasIndex(x => x.TargetModuleId);
        b.HasIndex(x => x.SourceModuleId);
        b.HasIndex(x => x.TraceFieldId);
        b.HasIndex(x => x.SumFieldId);
        b.HasIndex(x => x.StateModuleId);
        b.ConfigureAudit();
    }
}

/// <summary>履約基準量（s2e §5.4）：主鍵（RecordId, FieldId）。</summary>
public class TraceTotalBaselineConfiguration : IEntityTypeConfiguration<TraceTotalBaseline>
{
    public void Configure(EntityTypeBuilder<TraceTotalBaseline> b)
    {
        b.ToTable("Dynamic_TraceTotalBaseline");
        b.HasKey(x => new { x.RecordId, x.FieldId });
        b.Property(x => x.Qty).HasPrecision(28, 8);
        b.Property(x => x.UpdatedBy).HasMaxLength(50).IsRequired();
        b.HasIndex(x => x.FieldId);
    }
}
