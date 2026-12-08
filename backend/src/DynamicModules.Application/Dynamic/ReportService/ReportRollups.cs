using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>報表可用的彙總欄位（txh）：來源是本模組明細的彙總（<c>relation: detail</c> 的參照欄位指回本模組）。</summary>
public static class ReportRollups
{
    public static async Task<IReadOnlySet<long>> DetailRollupsAsync(IModuleRepository modules, Module module, CancellationToken ct)
    {
        var result = new HashSet<long>();
        foreach (var rollup in module.Blocks.SelectMany(b => b.Fields)
                     .Where(f => f is { Type: FieldType.Rollup, Status: FieldStatus.Active, Config.Rollup: not null }))
        {
            var sourceModule = await modules.GetByFieldIdAsync(rollup.Config.Rollup!.SourceFieldId, ct);
            var source = sourceModule?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == rollup.Config.Rollup.SourceFieldId);
            if (source is { Config: { Relation: ReferenceRelation.Detail, RefTarget.Key: var key } } && key == module.Key) result.Add(rollup.Id);
        }
        return result;
    }
}
