using System.Text.RegularExpressions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 儲存欄位權限時的守衛（設計 §4.2「事後隱藏」）：要設為隱藏的欄位若被某個事件的 from／formula 引用，
/// 而該對應沒有 allowHiddenSource，拒絕儲存（fail-closed）。
/// </summary>
public partial class EventHiddenGuard(IEventRepository events, IModuleRepository modules, Common.RequestLocale requestLocale)
{

    /// <summary>回傳第一個違規的說明；沒有回 null。</summary>
    public async Task<string?> FindViolationAsync(Module module, IReadOnlySet<long> hiding, CancellationToken ct)
    {
        if (hiding.Count == 0) return null;
        hiding = WithDependentFormulas(module, hiding);
        var viaRollup = new Dictionary<long, HashSet<long>>();
        var all = await events.ListAsync(ct);
        foreach (var e in all)
        {
            Module? source = null;
            foreach (var fx in e.Definition.Effects)
            {
                source ??= await modules.GetByIdAsync(e.SourceModuleId, includeChildren: true, ct);
                if (source is null) break;
                // 佔用的數量公式與換算率（審查 R2）：沒有允許旗標，引用到要隱藏的欄位一律擋
                foreach (var set in AllocationSources(fx))
                    foreach (var (usedModule, fieldId) in await UsedAsync(set, fx.Each, source, ct))
                        if (await HidesAsync(usedModule, fieldId))
                        {
                            var name = NameOf(usedModule, fieldId);
                            return $"自動動作「{e.Key}」的效果「{fx.Code}」用欄位「{name}」算佔用量或換算率，結果寫進看得到的佔用帳；請先移除這個引用";
                        }
                // 效果本身的 set 讀 each 列；明細樣板（s3c K-01）的 set 讀樣板自己的 each 列
                foreach (var (s, each) in (fx.Set ?? []).Select(s => (s, fx.Each))
                             .Concat((fx.Lines ?? []).SelectMany(l => (l.Set ?? []).Select(s => (s, l.Each)))))
                {
                    if (s.AllowHiddenSource) continue;
                    var used = new List<(Module Module, long FieldId)>();
                    foreach (var src in EffectReferences.SourcesOf(s))
                        used.AddRange(await UsedAsync(new EventSet(s.To, src.From, src.Formula, null, false) { Lookup = src.Lookup }, each, source, ct));
                    foreach (var (usedModule, fieldId) in used)
                        if (await HidesAsync(usedModule, fieldId))
                        {
                            var name = NameOf(usedModule, fieldId);
                            return $"自動動作「{e.Key}」的效果「{fx.Code}」複製了欄位「{name}」；請先到該自動動作的對應項明確允許複製被隱藏的值（allowHiddenSource），或移除這個引用";
                        }
                }
            }
        }
        return null;

        // 要隱藏的欄位本身，或別的模組以它為加總對象、條件（含公式閉包）的彙總與引用彙總的公式（s3c4 審查必修 1：明細彙總可當事件來源）
        async Task<bool> HidesAsync(Module usedModule, long fieldId)
        {
            if (usedModule.Id == module.Id) return hiding.Contains(fieldId);
            if (!viaRollup.TryGetValue(usedModule.Id, out var set))
                viaRollup[usedModule.Id] = set = await RollupsOverAsync(usedModule, module, hiding, ct);
            return set.Contains(fieldId);
        }
        string NameOf(Module m, long fieldId) =>
            m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId)?.LabelI18n.Resolve(requestLocale.Current) ?? fieldId.ToString();
    }

    /// <summary>
    /// <paramref name="holder"/> 上以 <paramref name="source"/> 為來源、加總對象或條件引用 <paramref name="hiding"/> 的彙總，加上引用它們的公式閉包。
    /// 彙總來源解析不到時當成引用（fail closed）。
    /// </summary>
    private async Task<HashSet<long>> RollupsOverAsync(Module holder, Module source, IReadOnlySet<long> hiding, CancellationToken ct)
    {
        var hit = new HashSet<long>();
        var sourceFields = source.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToHashSet();
        foreach (var f in holder.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Rollup))
        {
            if (f.Config.Rollup is not { } cfg) { hit.Add(f.Id); continue; }
            if (!sourceFields.Contains(cfg.SourceFieldId))
            {
                if (await modules.GetByFieldIdAsync(cfg.SourceFieldId, ct) is null) hit.Add(f.Id);
                continue;
            }
            if (Domain.Modules.ModuleRelations.RollupDependenciesOf(source, f).Overlaps(hiding)) hit.Add(f.Id);
        }
        return hit.Count == 0 ? hit : WithDependentFormulas(holder, hit);
    }

    /// <summary>
    /// 權限隱藏一個欄位時，直接或間接引用它的公式也會跟著隱藏（PermissionResolver）：守衛用同一個閉包判斷。
    /// 含停用的公式（存過的值仍會回傳，引用鏈也可能經過它）。
    /// </summary>
    private static HashSet<long> WithDependentFormulas(Module module, IReadOnlySet<long> hiding)
    {
        var result = new HashSet<long>(hiding);
        var formulas = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula).ToList();
        bool grew;
        do
        {
            grew = false;
            foreach (var f in formulas)
                if (!result.Contains(f.Id) && FormulaGraph.RefsOf(f).Overlaps(result)) grew = result.Add(f.Id);
        } while (grew);
        return result;
    }

    /// <summary>佔用的 amount、altRatio 當成兩個不允許隱藏來源的對應，沿用 UsedAsync 的解析（含 each 的 line 邊）。</summary>
    private static IEnumerable<EventSet> AllocationSources(EventEffect fx)
    {
        if (!fx.IsAllocationKind) yield break;
        if (fx.Amount is { } amount) yield return new EventSet(0, null, amount, null, false);
        if (fx.AltRatio is { } ratio) yield return new EventSet(0, ratio, null, null, false);
    }

    /// <summary>一個 set 對應引用的 (模組, 欄位 Id)；與 EventValidator 同一套解析（公式用 FormulaParser）。</summary>
    public async Task<List<(Module Module, long FieldId)>> UsedAsync(EventSet s, string? each, Module source, CancellationToken ct)
    {
        var result = new List<(Module, long)>();
        if (s.Lookup is { } lookup)
        {
            // 事件查表（s3c K-02）：取值欄位的值會寫進目標；比對條件的來源欄位也會影響結果，fail-closed 一併算引用
            if (await modules.GetByKeyAsync(lookup.ModuleKey, includeChildren: true, ct) is { } lookupModule) result.Add((lookupModule, lookup.ValueFieldId));
            foreach (var m in lookup.Match.Where(m => m.From is not null))
                result.AddRange(await UsedAsync(new EventSet(s.To, m.From, null, null, false), each, source, ct));
            return result;
        }
        var side = s.From?.Side ?? s.Formula?.Side;
        if (side is null) return result;
        var module = side == "line" && !string.IsNullOrEmpty(each) ? await modules.GetByKeyAsync(each, includeChildren: true, ct) : source;
        if (module is null) return result;
        if (s.From is { ViaFieldId: { } viaId } viaFrom)
        {
            // from.via（s2e §4.11）：實際來源是 via 參照所指模組上的欄位；via 解析不到時 fail-closed，當成引用來源模組上的 via 欄位
            var via = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaId);
            if (via?.Config.RefTarget?.Key is { } targetKey && await modules.GetByKeyAsync(targetKey, includeChildren: true, ct) is { } viaModule)
                result.Add((viaModule, viaFrom.FieldId));
            else result.Add((module, viaId));
        }
        else if (s.From is { Row: true }) { }
        else if (s.From is { } from) result.Add((module, from.FieldId));
        else if (s.Formula is { } formula)
        {
            // 公式因欄位被停用等原因解析失敗時 FieldRefs 是空的；守衛 fail-closed，一律另從原文抓 {欄位 Id}，
            // 否則「先停用、再隱藏、再啟用」可以繞過（重新啟用後隱藏值就流進目標）。
            var ids = FormulaParser.Parse(formula.Expr, module).FieldRefs.Concat(
                Domain.Formulas.FormulaReferences.FieldIds(formula.Expr)).Distinct();
            foreach (var id in ids) result.Add((module, id));
        }
        return result;
    }
}
