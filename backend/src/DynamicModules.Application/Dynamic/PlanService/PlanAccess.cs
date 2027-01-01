using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AllocationService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>計畫讀某個模組要用到的欄位；Header 不是 null 時 Module 是明細，動作與資料範圍看表頭。</summary>
public sealed record PlanRead(Module Module, Module? Header, IReadOnlyCollection<Field> Fields);

/// <summary>由宣告推出計畫的依賴（s4p 設計 §8.2 第 2 點）：讀不到就是 403，不能當成「沒有資料」。</summary>
public class PlanDependencies(IModuleRepository modules, AvailabilityCalculator calculator, ILedgerRepository ledgers)
{
    /// <summary>某個來源要讀的東西（表頭、明細、餘額帳、佔用帳）；執行權限與紀錄的遮罩共用同一份。</summary>
    /// <exception cref="AllocationIndexIncompleteException">佔用帳或餘額帳的定義已失效。</exception>
    public async Task<List<PlanRead>> OfSourceAsync(PlanSource source, CancellationToken ct)
    {
        var result = new List<PlanRead>();
        if (source.Module is not { } module) return result;
        if (source.IsBalance)
        {
            var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
            if ((await ledgers.GetByModuleAsync(module.Id, ct))?.Definition.Balance is not { } def || !fields.ContainsKey(def.QtyFieldId) || def.Dims.Any(d => !fields.ContainsKey(d)))
                throw AllocationIndexIncompleteException.Broken();
            result.Add(new PlanRead(module, null, [fields[def.QtyFieldId], .. def.Dims.Select(d => fields[d])]));
            if (source.Decl.Measure == PlanMeasures.Available)
                foreach (var a in await calculator.SetupsOfBalanceAsync(module.Id, ct))
                    result.Add(new PlanRead(a.Allocation, null, [a.AllocQty, .. a.AllocDims]));
            return result;
        }
        var own = new HashSet<Field> { source.Subject!, source.Qty! };
        var headerIds = new HashSet<long> { source.State!.Id };
        foreach (var f in source.Dates.Concat(source.Origins))
            if (f is { Field: { } listed, OnHeader: true }) headerIds.Add(listed.Id);
            else if (f.Field is { } mine) own.Add(mine);
        Transitive(module, source.Qty!, own, headerIds);
        if (source.Parent is { } parent)
        {
            own.Add(parent);
            result.Add(new PlanRead(source.Header!, null, On(source.Header!, headerIds)));
            result.Add(new PlanRead(module, source.Header, own));
        }
        else result.Add(new PlanRead(module, null, [.. own, source.State]));
        return result;
    }

    /// <summary>數量是公式時直接與間接引用的欄位；引用表頭的記到 <paramref name="headerIds"/>。</summary>
    public static void Transitive(Module module, Field field, HashSet<Field> into, HashSet<long> headerIds)
    {
        var byId = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var stack = new Stack<Field>([field]);
        var seen = new HashSet<long>();
        while (stack.TryPop(out var f))
        {
            if (!seen.Add(f.Id) || f.Type != FieldType.Formula) continue;
            headerIds.UnionWith(FormulaGraph.ParentRefsOf(f));
            foreach (var id in FormulaGraph.RefsOf(f))
                if (byId.TryGetValue(id, out var r)) { into.Add(r); stack.Push(r); }
        }
    }

    /// <summary>對象、單位、換算明細，以及帶值經過的參照（守衛要看對方的欄位）。</summary>
    public async Task<List<PlanRead>> OfPlanAsync(ResolvedPlan plan, CancellationToken ct)
    {
        var subject = plan.Log.Copy.Select(c => c.From.Id).ToHashSet();
        if (plan.Threshold is { } threshold) subject.Add(threshold.Id);
        if (plan.Lot is { } lot) subject.Add(lot.Id);
        foreach (var c in plan.Outputs.Select(o => o.When).Concat(plan.Otherwise.Select(o => o.When)).Append(plan.Where).Append(plan.Explode?.When)) subject.UnionWith(ConditionFields(c));
        foreach (var f in plan.Outputs.SelectMany(o => o.Set.Concat(o.LineSet).Select(s => s.Source).Append(o.OrderBy).Append(o.Unit?.Field).Append(o.Unit?.Fallback)).OfType<Field>())
            subject.Add(f.Id);
        var result = new List<PlanRead> { new(plan.Subject, null, On(plan.Subject, subject)) };
        if (plan.Explode?.Structure is { } st)
        {
            result.Add(new PlanRead(st.Header, null, [st.Output, st.Base, st.Date, st.Status]));
            result.Add(new PlanRead(st.Lines, st.Header, new[] { st.LinesParent, st.Component, st.Qty, st.Scrap }.OfType<Field>().ToList()));
        }
        foreach (var u in plan.Outputs.Select(o => o.Unit).OfType<PlanUnit>())
        {
            result.Add(new PlanRead(u.Ratios, await HeaderOfAsync(u.Ratios, ct), [u.RatioSubject, u.RatioUnit, u.Ratio, u.RatioActive]));
            result.Add(new PlanRead(u.Units, null, [u.Decimals, u.Active]));
        }
        foreach (var to in plan.Outputs.SelectMany(o => o.Set.Concat(o.LineSet)).Select(s => s.To))
            if (to is { Type: FieldType.Reference, Config: { RefGuard: { Count: > 0 } guards, RefTarget: { Kind: ReferenceTarget.ModuleKind } target } }
                && await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is { } referred)
                result.Add(new PlanRead(referred, await HeaderOfAsync(referred, ct), On(referred, guards.Select(g => g.FieldId).ToHashSet())));
        return result;
    }

    /// <summary>讀的欄位裡，彙總自哪些模組（明細看表頭）：讀不到那個模組的人，彙總欄位會被隱藏，缺的其實是它的讀取權。</summary>
    public async Task<List<Module>> RollupSourcesAsync(PlanRead read, CancellationToken ct)
    {
        var result = new List<Module>();
        foreach (var f in read.Fields)
            if (f is { Type: FieldType.Rollup, Config.Rollup: { } rollup } && await modules.GetByFieldIdAsync(rollup.SourceFieldId, ct) is { } source)
                result.Add(await HeaderOfAsync(source, ct) ?? source);
        return result;
    }

    private async Task<Module?> HeaderOfAsync(Module m, CancellationToken ct) =>
        ModuleRelations.ParentKeyOf(m) is { } key ? await modules.GetByKeyAsync(key, includeChildren: true, ct) : null;

    private static List<Field> On(Module m, IReadOnlySet<long> ids) => m.Blocks.SelectMany(b => b.Fields).Where(f => ids.Contains(f.Id)).ToList();

    /// <summary>條件用到的欄位（左邊的 field 與右邊的 fieldRef），條件已換成 Id。</summary>
    public static IEnumerable<long> ConditionFields(JsonElement? condition)
    {
        if (condition is not { } c) yield break;
        if (c.ValueKind == JsonValueKind.Array)
            foreach (var id in c.EnumerateArray().SelectMany(x => ConditionFields(x))) yield return id;
        if (c.ValueKind != JsonValueKind.Object) yield break;
        foreach (var p in c.EnumerateObject())
            if (p.Name is "field" or "fieldRef" && p.Value.TryGetInt64Safe() is { } id) yield return id;
            else foreach (var nested in ConditionFields(p.Value)) yield return nested;
    }
}

internal static class PlanJson
{
    public static long? TryGetInt64Safe(this JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var id) ? id : null;

    public static long? RefId(JsonElement? v) =>
        v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e && ReferenceHandler.KeyOf(e) is { } key
        && long.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;

    public static decimal? Number(JsonElement? v) => v is { ValueKind: JsonValueKind.Number } n ? n.GetDecimal() : null;
    public static bool IsTrue(JsonElement? v) => v is { ValueKind: JsonValueKind.True };
}

/// <summary>執行計畫要的權限（s4p 設計 §8.2 第 2 點，fail closed）：一次列出所有缺的，只列模組與動作。</summary>
public class PlanAccess(IDynamicAccessGuard guard, PlanDependencies dependencies)
{
    /// <param name="usable">不可用的模組不檢查權限（停用的模組誰都讀不到），交給之後的可用性檢查指名。</param>
    public async Task<List<PlanNeed>> MissingAsync(ResolvedPlan plan, Func<Module, Task<bool>> usable, CancellationToken ct)
    {
        var missing = new List<PlanNeed>();
        void Need(Module m, string action)
        {
            var need = new PlanNeed(m.NameI18n, action);
            if (!missing.Contains(need)) missing.Add(need);
        }
        if (await usable(plan.Log.Header) && (await guard.AuthorizeAsync(plan.Log.Header, PermissionAction.Add, ct)).Permissions is null)
            Need(plan.Log.Header, MessageText.PlanActionAdd);
        var reads = await dependencies.OfPlanAsync(plan, ct);
        foreach (var s in plan.Sources) reads.AddRange(await dependencies.OfSourceAsync(s, ct));
        foreach (var read in reads)
        {
            if (read.Header is { } h && !await usable(h) || !await usable(read.Module)) continue;
            if (await UnreadableAsync(guard, read, ct) is not { } denied) continue;
            Need(denied, MessageText.PlanActionRead);
            foreach (var source in await dependencies.RollupSourcesAsync(read, ct))
                if (await usable(source) && (await guard.AuthorizeAsync(source, PermissionAction.Read, ct)).Permissions is null) Need(source, MessageText.PlanActionRead);
        }
        foreach (var o in plan.Outputs)
        {
            if (!await usable(o.Target) || o.Lines is not null && !await usable(o.Lines)) continue;
            if ((await guard.AuthorizeAsync(o.Target, PermissionAction.Add, ct)).Permissions is not { } header) { Need(o.Target, MessageText.PlanActionAdd); continue; }
            if (o.Set.Any(s => !Writable(header, s.To))) Need(o.Target, MessageText.PlanActionWrite);
            if (o.Lines is null) continue;
            if ((await guard.AuthorizeDetailAsync(o.Target, o.Lines, PermissionAction.Add, ct)).Permissions is not { } lines) Need(o.Lines, MessageText.PlanActionAdd);
            else if (o.LineSet.Any(s => !Writable(lines, s.To))) Need(o.Lines, MessageText.PlanActionWrite);
        }
        return missing;
    }

    /// <summary>凍結是狀態不是權限：留給一般新增整筆擋下並說明是哪個應用程式。</summary>
    private static bool Writable(EffectivePermissions p, Field f) => p.CanWrite(f) || p.CanSee(f) && p.Frozen.ContainsKey(f.Id);

    /// <summary>讀不完整時回要指名的模組：沒有讀取權、資料範圍不是全部、或用到的欄位有隱藏的。表頭被拒就不再列明細。</summary>
    public static async Task<Module?> UnreadableAsync(IDynamicAccessGuard guard, PlanRead read, CancellationToken ct)
    {
        var root = read.Header ?? read.Module;
        if ((await guard.AuthorizeAsync(root, PermissionAction.Read, ct)).Permissions is not { Records.IsAll: true } header) return root;
        if (read.Header is null) return read.Fields.All(header.CanSee) ? null : root;
        return (await guard.AuthorizeDetailAsync(read.Header, read.Module, PermissionAction.Read, ct)).Permissions is { } detail && read.Fields.All(detail.CanSee) ? null : read.Module;
    }
}
