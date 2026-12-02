using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Rules;

namespace DynamicModules.Application.Dynamic.WorkflowService;

/// <summary>
/// 鎖定下游旗標 locksDownstream 的結構規則（s2e 設計 §4.7 規則 1、2）。設計器存檔、套件驗證、匯入、升級共用同一份。
/// 純函式：狀態與轉移以 Id 表示（套件驗證時用代號換成的暫時 Id）。
/// </summary>
public static class StateLockRules
{
    /// <summary>狀態（Id、唯讀、取消類、鎖定下游）。</summary>
    public readonly record struct StateShape(long Id, bool ReadOnly, bool Cancelled, bool LocksDownstream);

    /// <summary>
    /// 有效重開轉移：從 <paramref name="stateId"/> 出發、目的非取消類、非唯讀、沒有旗標。<paramref name="deadlock"/>（規則 2）成立時一條都不算。
    /// </summary>
    public static bool HasValidReopen(long stateId, IReadOnlyList<StateShape> states, IEnumerable<(long From, long To)> transitions, bool deadlock)
    {
        if (deadlock) return false;
        var byId = states.ToDictionary(s => s.Id);
        return transitions.Any(t => t.From == stateId && byId.TryGetValue(t.To, out var to) && !to.Cancelled && !to.ReadOnly && !to.LocksDownstream);
    }

    /// <summary>規則 1：旗標只能標在唯讀、非取消類、至少有一條有效重開轉移的狀態。回傳違反的狀態 Id。</summary>
    public static IReadOnlyList<long> Invalid(IReadOnlyList<StateShape> states, IReadOnlyList<(long From, long To)> transitions, bool deadlock) =>
        states.Where(s => s.LocksDownstream && (!s.ReadOnly || s.Cancelled || !HasValidReopen(s.Id, states, transitions, deadlock)))
            .Select(s => s.Id).ToList();

    public static IReadOnlyList<StateShape> Shapes(IEnumerable<WorkflowState> states) =>
        states.Select(s => new StateShape(s.OptionId, s.ReadOnly, s.Cancelled, s.LocksDownstream)).ToList();

    public static IReadOnlyList<(long From, long To)> Pairs(IEnumerable<WorkflowTransition> transitions) =>
        transitions.Select(t => (t.From, t.To)).ToList();

    /// <summary>
    /// 由下游推得的欄位（規則 2）：彙總欄位、履約欄位（traceTotal），以及直接或間接引用它們的公式。
    /// </summary>
    public static HashSet<long> DerivedFieldIds(Module module)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).ToList();
        var derived = fields.Where(f => f.Type == FieldType.Rollup || f.Config.TraceTotal is not null).Select(f => f.Id).ToHashSet();
        var formulas = fields.Where(f => f.Type == FieldType.Formula).ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var f in formulas)
                if (!derived.Contains(f.Id) && FormulaGraph.RefsOf(f).Overlaps(derived)) changed = derived.Add(f.Id);
        } while (changed);
        return derived;
    }

    /// <summary>
    /// 規則 2 的結構性死鎖：模組有任何啟用的規則或檢查，同時引用狀態欄位與由下游推得的欄位（保守的靜態判定）。
    /// </summary>
    public static bool HasDeadlock(Module module, long statusFieldId, IEnumerable<Rule> rules, IEnumerable<ModuleCheck> checks)
    {
        var derived = DerivedFieldIds(module);
        if (derived.Count == 0) return false;
        foreach (var r in rules.Where(r => r.Active))
        {
            var ids = RuleReferences.FieldIdsOf(r);
            if (ids.Contains(statusFieldId) && ids.Overlaps(derived)) return true;
        }
        foreach (var c in checks.Where(c => c.Active && c.ModuleId == module.Id))
        {
            var ids = CheckIndexer.IndexedFieldIds(c.Definition);
            if (c.Definition.Assert.Limit.Field is { } limit) ids.Add(limit);
            if (ids.Contains(statusFieldId) && ids.Overlaps(derived)) return true;
        }
        return false;
    }

    /// <summary>規則 1 違反時的訊息。</summary>
    public static MessageRef InvalidMessage => MessageRef.Of(MessageText.StateLockInvalid);
}
