using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Design;

/// <summary>
/// 「AI 看不到」的欄位（mcp3 設計 §7.3 (2)、§7.8、T-14）：標了「不提供給 AI」的欄位，加上依賴它的公式與彙總。
/// 結構性判斷，不看使用者的資料權限、群組隱藏與金額權限（設計者對新模組本來就沒有資料權限，權限軸-5；§12 第 8 點）。
/// 依賴關係與 <see cref="PermissionResolver"/> 的 AI 連帶遮罩同一套：公式引用（含停用的公式，反覆掃到沒有新增）、
/// 彙總的加總對象或條件引用來源模組裡 AI 看不到的欄位。彙總條件解析失敗時，只要來源模組有 AI 看不到的欄位就當成引用；來源欄位查不到時彙總直接當成看不到（都是 fail closed）。
/// </summary>
public sealed class McpDesignAiMask(IModuleRepository modules, FieldTypeRegistry registry)
{
    public async Task<IReadOnlySet<long>> ComputeAsync(Module module, CancellationToken ct)
    {
        var hidden = Excluded(module);
        HashSet<string>? userIds = null;
        foreach (var f in Fields(module))
        {
            if (f is not { Type: FieldType.Rollup, Config.Rollup: { } rollup }) continue;
            var source = await modules.GetByFieldIdAsync(rollup.SourceFieldId, ct);
            if (source is null)
            {
                hidden.Add(f.Id);  // 來源查不到就無法判斷，從嚴當成看不到；引用它的公式在最後一起連帶
                continue;
            }
            var sourceHidden = Excluded(source);
            AddFormulaDependents(source, sourceHidden);
            if (sourceHidden.Count == 0) continue;
            if (rollup.AggregateFieldId is { } agg && sourceHidden.Contains(agg))
            {
                hidden.Add(f.Id);
                continue;
            }
            if (rollup.Condition is not { } condition) continue;
            userIds ??= await modules.ListUserIdsAsync(ct);
            var parsed = ConditionParser.Parse(condition, source, registry, ConditionUsage.Rule, userIds);
            if (parsed.Error is not null || RollupSourceMasks.FieldIdsOf(parsed.Node).Overlaps(sourceHidden)) hidden.Add(f.Id);
        }
        AddFormulaDependents(module, hidden);
        return hidden;
    }

    private static IEnumerable<Field> Fields(Module module) => module.Blocks.SelectMany(b => b.Fields);

    private static HashSet<long> Excluded(Module module) => Fields(module).Where(f => f.ExcludeFromAi).Select(f => f.Id).ToHashSet();

    /// <summary>公式引用任一看不到的欄位就一併看不到；引用鏈可能經過停用的公式，反覆掃到沒有新增為止。</summary>
    private static void AddFormulaDependents(Module module, HashSet<long> hidden)
    {
        var formulas = Fields(module).Where(f => f.Type == FieldType.Formula).ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var f in formulas)
                if (!hidden.Contains(f.Id) && FormulaGraph.RefsOf(f).Overlaps(hidden)) changed = hidden.Add(f.Id);
        } while (changed);
    }
}

/// <summary>一個模組裡 AI 看不到的欄位 id（設計器讀取；給 <c>describe_module_design</c> 標 <c>aiMasked</c>）。只在 MCP 工具使用。</summary>
public sealed record GetModuleAiMaskRequest(string ModuleKey) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Read;
}

public sealed record ModuleAiMaskResponse(IReadOnlyList<long> FieldIds);

public sealed class GetModuleAiMaskHandler(IModuleRepository modules, McpDesignAiMask mask) : IRequestHandler<GetModuleAiMaskRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetModuleAiMaskRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        return ServiceResult.Success(new ModuleAiMaskResponse([.. (await mask.ComputeAsync(module, ct)).Order()]));
    }
}
