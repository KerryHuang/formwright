using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 履約計算的依賴（s2e 設計 §4.4「依賴保護」、§4.5 D-F5）：被任何來源列引用的欄位（追溯、加總、目標欄位與目標的上下限欄位）與轉換 fulfills 指向的欄位，
/// 不論整合狀態都不能停用、刪除、改位數或計算設定；來源的狀態判斷模組不能做會改變計入集合的狀態流程變更。
/// </summary>
public sealed class TraceTotalDependencies(ITraceTotalRepository repo, IModuleRepository modules, IConversionRepository conversions)
{
    /// <summary>
    /// 被履約來源引用的欄位 Id。exceptSources、exceptConversions：一起移除的來源列與轉換（卸除整合時），不算引用。
    /// exceptSums：不算「被加總」這種引用，用來判斷欄位是不是只當加總來源（升級改公式的例外，ac2r 設計 §18）。
    /// </summary>
    public async Task<HashSet<long>> FieldIdsAsync(CancellationToken ct, IReadOnlySet<long>? exceptSources = null, IReadOnlySet<long>? exceptConversions = null,
        bool exceptSums = false)
    {
        var ids = new HashSet<long>();
        var sources = (await repo.ListSourcesAsync(ct)).Where(s => exceptSources?.Contains(s.Id) != true).ToList();
        foreach (var s in sources)
        {
            ids.UnionWith([s.TraceFieldId, s.TargetFieldId]);
            if (!exceptSums) ids.Add(s.SumFieldId);
            // 適用條件（s2e §4.12）：via 與條件欄位
            if (s.Where is { } w)
            {
                if (w.ViaFieldId is { } via) ids.Add(via);
                ids.Add(w.FieldId);
            }
        }
        // 轉換明細 fulfills 指向的欄位（§4.5 D-F5，含停用的轉換）
        foreach (var c in (await conversions.ListAsync(ct)).Where(c => exceptConversions?.Contains(c.Id) != true))
            if (c.Definition.Lines?.FulfillsFieldId is { } fulfills) ids.Add(fulfills);
        foreach (var moduleId in sources.Select(s => s.TargetModuleId).Distinct().Order())
        {
            if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } m) continue;
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => sources.Any(s => s.TargetFieldId == f.Id)))
            {
                if (f.Config.TraceTotal?.MaxFieldId is { } max) ids.Add(max);
                if (f.Config.TraceTotal?.MinFieldId is { } min) ids.Add(min);
            }
        }
        return ids;
    }

    /// <summary>以 <paramref name="moduleId"/> 為來源模組的來源列（刪模組時的依賴保護）。</summary>
    public async Task<List<TraceTotalSource>> SourcesOfModuleAsync(long moduleId, CancellationToken ct) =>
        (await repo.ListSourcesAsync(ct)).Where(s => s.SourceModuleId == moduleId).ToList();

    /// <summary>以 <paramref name="moduleId"/> 為狀態判斷模組的來源列。</summary>
    public async Task<List<TraceTotalSource>> StateSourcesAsync(long moduleId, CancellationToken ct) =>
        (await repo.ListSourcesAsync(ct)).Where(s => s.StateModuleId == moduleId).ToList();

    /// <summary>
    /// 狀態流程變更會不會改變計入集合（§4.4「狀態定義」）：刪狀態機、換狀態欄位、刪狀態；nonCancelled 改任何取消旗標，
    /// explicit 改列出狀態的取消旗標；原本沒有狀態機時新增。新增狀態放行。<paramref name="after"/> 為 null 表示刪除狀態機。
    /// </summary>
    public static bool ChangesCounting(IReadOnlyList<TraceTotalSource> sources, Workflow? before, Workflow? after)
    {
        if (sources.Count == 0) return false;
        if (before is null) return after is not null;
        if (after is null || after.StatusFieldId != before.StatusFieldId) return true;
        var next = after.States.ToDictionary(s => s.OptionId);
        foreach (var old in before.States)
        {
            if (!next.TryGetValue(old.OptionId, out var now)) return true;
            if (now.Cancelled == old.Cancelled) continue;
            if (sources.Any(s => s.StatesMode == TraceTotalSource.NonCancelled || s.States.Contains(old.OptionId))) return true;
        }
        return false;
    }
}
