using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 12 的引用層：config.parentFilter（上層過濾）的欄位代號、參照目標與循環。規則和設計器（FieldRules.CheckParentFilterAsync）相同。
public static partial class AppPackageValidator
{
    private const int ParentFilterFormatVersion = 12;

    /// <summary>
    /// 形狀與型別：null 等於沒設定；其他一律要是物件，三個鍵有給就要是字串（或 null）。型別錯的設定不能放行，否則開啟時過濾會默默消失。
    /// 缺必要欄位與代號、scope 的值由 <see cref="ParentFilterReferences"/> 檢查。
    /// </summary>
    private static void CheckParentFilterShape(JsonElement value, string at, List<string> errors)
    {
        if (value.ValueKind == JsonValueKind.Null) return;
        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{at}: config.parentFilter 必須是物件");
            return;
        }
        foreach (var inner in value.EnumerateObject())
            if (!ParentFilterKeys.Contains(inner.Name)) errors.Add($"{at}: config.parentFilter 不認得 \"{inner.Name}\"");
            else if (inner.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                errors.Add($"{at}: config.parentFilter.{inner.Name} 必須是字串");
    }

    private static void ParentFilterReferences(AppPackageData p, MasterScope scope, List<string> errors)
    {
        var modules = p.Modules.ToDictionary(m => m.Code, m => m);
        // 下層欄位 → 上層欄位（本套件寫「模組.欄位」，主檔貢獻寫「主檔/模組.欄位」），找循環用
        var parents = new Dictionary<string, string>();

        TemplateField? Local(string? name, string module) =>
            SplitQualified(name) is { } q && q.Module == module && modules.TryGetValue(module, out var m)
                ? FieldsOf(m).FirstOrDefault(f => f.Code == q.Field) : null;

        // 參照目標的身分。app 沒寫代表欄位所在套件自己：主檔基本欄位是那個主檔，其餘是本套件
        (string? App, string Key)? TargetOf(TemplateField f, string? ownerApp) =>
            f.Type == FieldType.Reference && ConfigObject(f.Config, "refTarget") is { } rt && ConfigString(rt, "kind") == ReferenceTarget.ModuleKind
                && ConfigString(rt, "key") is { } key ? (ConfigString(rt, "app") ?? ownerApp, key) : null;

        // 主檔模組上的欄位：Def 是 null 而 Ok 代表主檔定義未知，只檢查得了前綴
        (bool Ok, TemplateField? Def, (string? App, string Key)? Target) Master(string? name, string app, string module)
        {
            if (MasterScope.Parse(name) is not { Tail: { } code } s || s.App != app || s.Module != module) return (false, null, null);
            var (def, error) = scope.Field(name!);
            if (error is not null) return (false, null, null);
            if (def is null) return (true, null, null);
            var own = scope.Contribution(app, module)?.Fields.Any(f => f?.Code == code) == true;
            return (true, def, TargetOf(def, own ? null : app));
        }

        bool Usable(TemplateField f) => f.Type == FieldType.Reference && f.Active != false && RelationOf(f.Config) != ReferenceRelation.Detail;

        // owner：本套件模組代號或「主檔/模組」
        void Check(string owner, TemplateModule? module, TemplateField f)
        {
            if (ConfigObject(f.Config, "parentFilter") is not { } filter) return;
            var name = $"{owner}.{f.Code}";
            var at = $"{name}.parentFilter";
            if (TargetOf(f, null) is not { } candidate || RelationOf(f.Config) == ReferenceRelation.Detail)
            {
                errors.Add($"{at}: 上層過濾只能用在指向動態模組、不是明細關聯的參照欄位");
                return;
            }
            var scopeName = ConfigString(filter, "scope");
            if (scopeName is not (null or ParentFilterConfig.HeaderScope))
            {
                errors.Add($"{at}.scope: 只能是 {ParentFilterConfig.HeaderScope} 或不填");
                return;
            }

            var source = ConfigString(filter, "sourceField");
            (string? App, string Key)? sourceTarget = null;
            bool sourceOk;
            if (module is null)
            {
                var split = owner.Split('/', 2);
                var hit = Master(source, split[0], split[1]);
                sourceOk = scopeName is null && source != name && hit.Ok && (hit.Def is null || Usable(hit.Def));
                sourceTarget = hit.Target;
            }
            else
            {
                var header = FieldsOf(module).Where(x => RelationOf(x.Config) == ReferenceRelation.Detail)
                    .Select(x => TargetOf(x, null)).FirstOrDefault(x => x is { App: null })?.Key;
                var from = scopeName is null ? module.Code : header;
                var hit = from is null ? null : Local(source, from);
                sourceOk = hit is not null && source != name && Usable(hit);
                if (sourceOk) sourceTarget = TargetOf(hit!, null);
                sourceOk &= sourceTarget is not null;
            }
            if (!sourceOk)
            {
                errors.Add($"{at}.sourceField: 上層欄位必須是本模組（scope 為 header 時是表頭模組）另一個啟用中的參照欄位（{source}）");
                return;
            }

            var target = ConfigString(filter, "targetField");
            (string? App, string Key)? matchTarget = null;
            bool targetOk;
            if (candidate.App is { } masterApp)
            {
                var hit = Master(target, masterApp, candidate.Key);
                targetOk = scope.Declares(masterApp) && hit.Ok && (hit.Def is null || (hit.Def.Type == FieldType.Reference && hit.Def.Active != false));
                matchTarget = hit.Target;
            }
            else
            {
                var hit = Local(target, candidate.Key);
                targetOk = hit is not null && hit.Active != false && (matchTarget = TargetOf(hit, null)) is not null;
            }
            if (!targetOk)
            {
                errors.Add($"{at}.targetField: 比對欄位必須是 {candidate.Key} 啟用中的參照欄位（{target}）");
                return;
            }
            // 主檔定義未知（或從資料庫讀回、不帶欄位設定）時比不了，開啟時設計器指令會再檢查
            if (sourceTarget is not null && matchTarget is not null && sourceTarget != matchTarget)
            {
                errors.Add($"{at}: 上層欄位和比對欄位參照的對象不同");
                return;
            }
            parents[name] = source!;
        }

        foreach (var m in p.Modules)
            foreach (var f in FieldsOf(m)) Check(m.Code, m, f);
        foreach (var c in p.Contributions.Where(c => c?.Master is not null && c.Module is not null))
            foreach (var f in c.Fields.Where(f => f is not null)) Check($"{c.Master}/{c.Module}", null, f);

        foreach (var start in parents.Keys)
        {
            var seen = new HashSet<string>();
            for (var next = parents[start]; next is not null && seen.Add(next); next = parents.GetValueOrDefault(next))
                if (next == start) { errors.Add($"{start}.parentFilter: 上層過濾不能互相依賴成循環"); break; }
        }
    }
}
