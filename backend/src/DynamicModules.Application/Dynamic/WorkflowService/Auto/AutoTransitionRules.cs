using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkflowService.Auto;

/// <summary>
/// 自動轉移的結構規則與依賴保護（s2e 設計 §4.9「宣告」「依賴保護」，鐵則 2 可寫死的完整性守衛）：
/// 兩端是同一狀態機的不同狀態、都不是唯讀、取消類、鎖定下游，to 不是起始狀態；有自動轉移的狀態機不能刪、不能換狀態欄位；
/// 條件引用的欄位不能停用、刪除、改型別或位數。
/// </summary>
public static class AutoTransitionRules
{
    /// <summary>候選狀態機的自動轉移違反第 1 條（或依賴的狀態被刪、被改旗標）時回 true。</summary>
    public static bool BreaksStates(Workflow candidate)
    {
        var states = candidate.States.ToDictionary(s => s.OptionId);
        foreach (var t in candidate.AutoTransitions)
        {
            if (t.From == t.To || t.To == candidate.InitialOptionId) return true;
            foreach (var id in new[] { t.From, t.To })
                if (!states.TryGetValue(id, out var s) || s.ReadOnly || s.Cancelled || s.LocksDownstream) return true;
        }
        return false;
    }

    /// <summary>
    /// 第 2 條與 auto 列的形狀（s2e §4.9，審查 2）：一個狀態只出現在一個自動轉移；沒有其他進入 to 的轉移、沒有 to → from 的轉移；
    /// 自動轉移不收群組與簽核。回第一條違反的自動轉移，沒有回 null。設計器存檔、升級預覽與套用都對合併後的完整候選跑這一份。
    /// </summary>
    public static WorkflowTransition? BreaksPairs(Workflow candidate)
    {
        var used = new HashSet<long>();
        foreach (var t in candidate.AutoTransitions)
        {
            if (!used.Add(t.From) | !used.Add(t.To)
                || t.GroupIds.Count > 0 || t.Approval is not null
                || candidate.Transitions.Any(x => !ReferenceEquals(x, t) && x.To == t.To)
                || candidate.Transitions.Any(x => x.From == t.To && x.To == t.From))
                return t;
        }
        return null;
    }

    /// <summary>
    /// 存或刪狀態機（candidate 為 null）時的依賴保護：400 WorkflowUsedByAutoTransition；第 2 條與形狀違反 400 WorkflowAutoTransitionShape。
    /// <paramref name="label"/> 給訊息用的選項標籤（null 時用 id）。
    /// </summary>
    public static ServiceResult? CheckWorkflow(Workflow? old, Workflow? candidate, Func<long, object>? label = null)
    {
        var broken = old?.AutoTransitions.Any() == true && (candidate is null || candidate.StatusFieldId != old.StatusFieldId);
        if (!broken && candidate is not null) broken = BreaksStates(candidate);
        if (broken) return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["states"] = [MessageRef.Of(MessageText.WorkflowUsedByAutoTransition)] });
        if (candidate is not null && BreaksPairs(candidate) is { } bad)
        {
            label ??= id => id;
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]>
                { ["transitions"] = [MessageRef.Of(MessageText.WorkflowAutoTransitionShape, label(bad.From), label(bad.To))] });
        }
        return null;
    }

    /// <summary>狀態欄位選項的多語標籤（找不到用 id）。</summary>
    public static Func<long, object> OptionLabels(Module module, long statusFieldId)
    {
        var status = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == statusFieldId);
        return id => (object?)status?.Options.FirstOrDefault(o => o.Id == id)?.LabelI18n ?? id;
    }

    /// <summary>
    /// 設計器保存（s2e §4.9、§4.3 的保存語意）：沒帶 auto 保留原值；帶了且不同（含移除整條自動轉移）400 WorkflowAutoDesignerLocked。
    /// 回（合併後的轉移, 錯誤）。
    /// </summary>
    public static (List<WorkflowTransition> Transitions, ServiceResult? Error) MergeDesigner(Workflow? old, List<WorkflowTransition> input)
    {
        var merged = input.Select(t => t.Auto is null && old?.Find(t.From, t.To)?.Auto is { } keep ? t with { Auto = keep } : t).ToList();
        var locked = ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["transitions"] = [MessageRef.Of(MessageText.WorkflowAutoDesignerLocked)] });
        foreach (var t in old?.AutoTransitions ?? [])
            if (merged.FirstOrDefault(x => x.From == t.From && x.To == t.To)?.Auto != t.Auto) return (merged, locked);
        foreach (var t in merged.Where(t => t.Auto is not null))
            if (old?.Find(t.From, t.To)?.Auto != t.Auto) return (merged, locked);
        return (merged, null);
    }

    /// <summary>表頭條件（s3c K-05）引用的本模組欄位 Id（條件欄位、比較欄位）：不能停用、刪除、改位數與計算設定。</summary>
    public static HashSet<long> HeaderFieldIds(Module module)
    {
        var ids = new HashSet<long>();
        foreach (var rule in module.Workflow?.AutoTransitions.Select(t => t.Auto!).Where(r => r.OnHeader) ?? [])
        {
            ids.Add(rule.FieldId);
            if (rule.CompareFieldId is { } c) ids.Add(c);
        }
        return ids;
    }

    /// <summary>明細模組（<paramref name="lineModule"/>）上被它表頭的自動轉移引用的欄位 Id（條件欄位、比較欄位、表頭參照）。</summary>
    public static async Task<HashSet<long>> FieldIdsOnLinesAsync(Module lineModule, IModuleRepository modules, CancellationToken ct) =>
        ModuleRelations.DetailFieldOf(lineModule) is { Config.RefTarget.Key: { } headerKey }
            ? FieldIdsOnLines(lineModule, await modules.GetByKeyAsync(headerKey, includeChildren: true, ct))
            : [];

    /// <summary>同上，表頭由呼叫端提供（已載入全部模組時）。</summary>
    public static HashSet<long> FieldIdsOnLines(Module lineModule, IEnumerable<Module> all) =>
        ModuleRelations.DetailFieldOf(lineModule) is { Config.RefTarget.Key: { } headerKey }
            ? FieldIdsOnLines(lineModule, all.FirstOrDefault(m => m.Key == headerKey))
            : [];

    private static HashSet<long> FieldIdsOnLines(Module lineModule, Module? header)
    {
        var ids = new HashSet<long>();
        if (ModuleRelations.DetailFieldOf(lineModule) is not { } parent || header is not { Workflow: { } wf }) return ids;
        foreach (var rule in wf.AutoTransitions.Select(t => t.Auto!).Where(r => r.LinesModuleId == lineModule.Id))
        {
            ids.Add(rule.FieldId);
            ids.Add(parent.Id);
            if (rule.CompareFieldId is { } c) ids.Add(c);
        }
        return ids;
    }

    /// <summary>
    /// 驗證第 4 條（s2e §4.9）：一個 transition 觸發（trigger.from／to）會不會被自動轉移 from ⇄ to 的任一方向觸發。
    /// 自動轉移排在事件之後，那種事件永遠不會執行，所以宣告與設計器都擋。
    /// </summary>
    public static bool TriggeredBy(long from, long to, IReadOnlyCollection<long>? triggerFrom, long? triggerTo) =>
        triggerTo is { } t && Hits(from, to, triggerFrom, t);

    /// <summary>同上，套件檔的選項代號。</summary>
    public static bool TriggeredBy(string from, string to, IReadOnlyCollection<string>? triggerFrom, string? triggerTo) =>
        triggerTo is { } t && Hits(from, to, triggerFrom, t);

    private static bool Hits<T>(T from, T to, IReadOnlyCollection<T>? triggerFrom, T triggerTo) where T : notnull =>
        triggerTo.Equals(to) && (triggerFrom is null || triggerFrom.Count == 0 || triggerFrom.Contains(from))
        || triggerTo.Equals(from) && (triggerFrom is null || triggerFrom.Count == 0 || triggerFrom.Contains(to));
}
