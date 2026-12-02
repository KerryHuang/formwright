using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 15（s2e-a）：狀態的 locksDownstream（鎖定下游，§4.7）。14 以下帶了整份拒絕（fail closed）；
// 旗標的結構規則（規則 1）與設計器存檔共用 StateLockRules。規則 2（規則或檢查讓重開失效）依賴安裝後的欄位 Id，
// 由開啟時的狀態流程存檔（SaveWorkflowRequest → StateLockGuard）把關。之後同版的新鍵也加在這裡。
public static partial class AppPackageValidator
{
    private const int TraceFormatVersion = 15;

    private static readonly HashSet<string> LinePickKeys = new(StringComparer.Ordinal) { "headerGuard", "where", "pickerFields" };
    private static readonly HashSet<string> LinePickWhereKeys = new(StringComparer.Ordinal) { "via", "field", "in" };

    /// <summary>
    /// 整合欄位的 linePick／derive（s2e §4.3）：格式 15 起、只在 relation = lineTrace；derive 要有 linePick。
    /// headerGuard.field 與 derive.from 是夥伴符號（&lt;積木包 id&gt;/&lt;模組&gt;.&lt;欄位&gt;），where 同轉換明細條件，
    /// derive.to 是本欄位所在模組的欄位（&lt;模組&gt;.&lt;欄位&gt;）。欄位層級（存在、型別、參照目標）在安裝時由建欄規則再驗。
    /// </summary>
    private static void IntegrationLinePick(string at, AppIntegrationField f, Dictionary<string, HashSet<string>> partners, List<string> errors, int formatVersion)
    {
        var pick = ConfigObject(f.Config, "linePick");
        var derive = default(JsonElement);
        var hasDerive = f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derive", out derive);
        if (pick is null && !hasDerive) return;
        if (formatVersion < TraceFormatVersion) { errors.Add($"{at}.config: formatVersion {TraceFormatVersion} 才支援 linePick、derive"); return; }
        if (RelationOf(f.Config) != Domain.Entities.Dynamic.ReferenceRelation.LineTrace) { errors.Add($"{at}.config: linePick、derive 只能設在 lineTrace 欄位"); return; }
        if (pick is null) { errors.Add($"{at}.config.derive: 要有 linePick 才能設 derive"); return; }
        bool Partner(string? symbol) => SplitPartner(symbol) is { } s && partners.ContainsKey(s.App) && s.Remainder.Contains('.');
        foreach (var inner in pick.Value.EnumerateObject().Where(x => !LinePickKeys.Contains(x.Name)))
            errors.Add($"{at}.config.linePick: 不認得 \"{inner.Name}\"");
        if (ConfigObject(pick.Value, "headerGuard") is { } guard)
        {
            if (!Partner(ConfigString(guard, "field"))) errors.Add($"{at}.config.linePick.headerGuard.field: 要寫夥伴符號 <積木包 id>/<模組>.<欄位>");
            if (!guard.TryGetProperty("in", out var gin) || gin.ValueKind != JsonValueKind.Array || gin.GetArrayLength() == 0)
                errors.Add($"{at}.config.linePick.headerGuard.in: 至少列一個選項代號");
        }
        if (ConfigObject(pick.Value, "where") is { } where)
        {
            foreach (var inner in where.EnumerateObject().Where(x => !LinePickWhereKeys.Contains(x.Name)))
                errors.Add($"{at}.config.linePick.where: 不認得 \"{inner.Name}\"");
            if (ConfigString(where, "field") is null || !where.TryGetProperty("in", out var win) || win.ValueKind != JsonValueKind.Array || win.GetArrayLength() == 0)
                errors.Add($"{at}.config.linePick.where: 要有 field 與至少一個 in");
        }
        if (pick.Value.TryGetProperty("pickerFields", out var pf) && (pf.ValueKind != JsonValueKind.Array || pf.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
            errors.Add($"{at}.config.linePick.pickerFields: 要是追溯列模組的欄位代號陣列");
        if (!hasDerive) return;
        if (derive.ValueKind != JsonValueKind.Array) { errors.Add($"{at}.config.derive: 要是陣列"); return; }
        foreach (var map in derive.EnumerateArray())
        {
            if (map.ValueKind != JsonValueKind.Object || !Partner(ConfigString(map, "from")))
                errors.Add($"{at}.config.derive.from: 要寫夥伴符號 <積木包 id>/<模組>.<欄位>");
            else if (ConfigString(map, "to") is not { } to || !to.StartsWith(f.Module + ".", StringComparison.Ordinal))
                errors.Add($"{at}.config.derive.to: 要是 {f.Module} 的欄位（{f.Module}.<欄位>）");
        }
    }

    private static void Format15Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        foreach (var w in p.Workflows.Where(w => w is not null))
        {
            var wat = $"workflows[{w.Module}]";
            var states = w.States.Where(s => s is not null).ToList();
            if (p.FormatVersion < TraceFormatVersion)
            {
                foreach (var s in states.Where(s => s.LocksDownstream is not null))
                    errors.Add($"{wat}.states[{s.Option}].locksDownstream: formatVersion {TraceFormatVersion} 才支援 locksDownstream");
                continue;
            }
            if (!states.Any(s => s.LocksDownstream == true)) continue;
            var ids = states.Select((s, i) => (s.Option, Id: (long)i + 1)).GroupBy(x => x.Option).ToDictionary(g => g.Key, g => g.First().Id);
            var shapes = states.Select(s => new StateLockRules.StateShape(ids[s.Option], s.ReadOnly, s.Cancelled == true, s.LocksDownstream == true)).ToList();
            var pairs = w.Transitions.Where(t => t is not null && ids.ContainsKey(t.From) && ids.ContainsKey(t.To))
                .Select(t => (ids[t.From], ids[t.To])).ToList();
            if (StateLockRules.Invalid(shapes, pairs, deadlock: false).Count > 0) Keyed(errors, refs, MessageText.StateLockInvalid);
        }
    }
}
