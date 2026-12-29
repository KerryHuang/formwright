using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.CheckService;

/// <summary>跨記錄驗證定義的結構驗證（設計 §5.1）；錯誤鍵用 definition.* 路徑。</summary>
public class CheckValidator(IModuleRepository modules, FieldTypeRegistry registry, RequiredTextGuard requiredText,
    PlanService.PlanMaskGuard planMasks)
{
    public const string BadKey = "檢查代碼只能用小寫英文、數字、連字號，2 到 40 字，英文開頭";

    /// <summary>組鍵只接受索引上可靠相等比較的型別；小數、金額、公式、彙總不行（索引是 double）。</summary>
    public static readonly FieldType[] GroupTypes = [FieldType.Reference, FieldType.Enum, FieldType.Text, FieldType.Integer, FieldType.Date, FieldType.AutoNumber];
    public static readonly FieldType[] NumericTypes = [FieldType.Integer, FieldType.Decimal, FieldType.Currency];
    /// <summary>可加總、可當上限：數字欄位，以及結果是數字的公式與彙總（s2g5 D-106，索引有精確的 ScaledValue）。</summary>
    public static bool IsNumber(Field f) =>
        NumericTypes.Contains(f.Type) || f.Type is FieldType.Formula or FieldType.Rollup && f.Config.ResultType != "date";

    private static readonly string[] Ops = ["gte", "gt", "lte", "lt", "eq"];

    /// <param name="stored">修改時資料庫裡的檢查（名稱與訊息沒改就不檢查新增的必填語系，§3.5）；新增為 null。</param>
    public async Task<ServiceResult?> ValidateAsync(CheckInput input, CancellationToken ct, (I18nText? Name, I18nText? Message)? stored = null)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);

        if (!Regex.IsMatch(input.Key ?? "", ModuleRules.ModuleKeyPattern)) Err("key", BadKey);
        if (requiredText.CheckRef(input.Name, stored?.Name, MessageRef.Of(MessageText.SubjectName)) is { } nameError) Err("name", nameError);
        if (input.Definition?.Assert?.Limit is null) return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition"] = ["缺少檢查定義"] });

        var module = await modules.GetByKeyAsync(input.ModuleKey ?? "", includeChildren: true, ct);
        if (module is null || !module.IsWritable() || module.Kind != ModuleKind.Standalone)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["moduleKey"] = ["模組必須是啟用中的模組（獨立或明細）"] });

        var def = input.Definition;
        if (await planMasks.RejectAsync("definition", PlanService.PlanMaskGuard.RefsOf(def), ct) is { } planMasked) return planMasked;
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        if (def.Severity is not (null or CheckDefinition.SeverityWarn or CheckDefinition.SeverityBlock))
            Err("definition.severity", MessageRef.Of(MessageText.CheckSeverityInvalid));

        foreach (var id in def.GroupBy ?? [])
            if (!fields.TryGetValue(id, out var g) || !GroupTypes.Contains(g.Type))
            {
                Err("definition.groupBy", "分組欄位必須是本模組的文字、整數、日期、下拉、參照或自動編號欄位（小數、金額、公式、彙總不能當組鍵）");
                break;
            }
        if ((def.GroupBy ?? []).Distinct().Count() != (def.GroupBy ?? []).Count) Err("definition.groupBy", "分組欄位不能重複");

        if (def.Function == "sum")
        {
            if (def.FieldId is not { } fid || !fields.TryGetValue(fid, out var sum) || !IsNumber(sum))
                Err("definition.fieldId", "加總欄位必須是本模組的整數、小數、金額欄位，或結果是數字的公式、彙總欄位");
        }
        else if (def.Function != "count") Err("definition.function", "函數必須是 sum 或 count");

        if (def.Where is { ValueKind: not JsonValueKind.Null } where)
        {
            if (where.ValueKind != JsonValueKind.Object) Err("definition.where", "條件格式錯誤");
            else if (ContainsFieldRef(where)) Err("definition.where", "檢查的條件不支援欄位比對（fieldRef），請改用固定值");
            else
            {
                var parsed = ConditionParser.Parse(where, module, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
                if (parsed.Error is not null) Err("definition.where", $"條件不正確：{parsed.Error}");
            }
        }

        if (def.Message is not null && CheckMessageFields.Tokens(def.Message).Any(t => !long.TryParse(t, out var id) || !fields.ContainsKey(id)))
            Err("definition.message", "訊息的欄位佔位 {f:…} 必須是本模組的欄位");
        if (def.OnEnter is { } onEnter && await OnEnterErrorAsync(module, onEnter, ct) is { } onEnterError) Err("definition.onEnter", onEnterError);

        if (!Ops.Contains(def.Assert.Op)) Err("definition.assert.op", "運算子必須是 gte、gt、lte、lt 或 eq");
        await CheckLimitAsync(def.Assert.Limit, fields, errors, ct);

        if (requiredText.CheckRef(def.Message, stored?.Message, MessageRef.Of(MessageText.SubjectMessage)) is { } messageError) Err("definition.message", messageError);
        return errors.Count > 0 ? ServiceResult.Invalid(errors) : null;
    }

    /// <summary>最上層表頭（明細的表頭、子表的表頭的表頭）；不是明細、或關係斷掉回 null。</summary>
    public static async Task<Module?> RootHeaderAsync(IModuleRepository modules, Module module, CancellationToken ct)
    {
        var current = module;
        for (var depth = 0; depth < 2 && ModuleRelations.ParentKeyOf(current) is { } parentKey; depth++)
        {
            if (await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) is not { } parent) return null;
            current = parent;
        }
        return current == module || ModuleRelations.IsDetail(current) ? null : current;
    }

    private async Task<string?> OnEnterErrorAsync(Module module, CheckOnEnter onEnter, CancellationToken ct)
    {
        if (await RootHeaderAsync(modules, module, ct) is not { Workflow: { } wf } root || wf.StatusFieldId != onEnter.StatusFieldId)
            return "進入狀態時檢查只能用在明細或子表，狀態欄位必須是最上層表頭的流程狀態欄位";
        if (onEnter.States is not { Count: > 0 } states || states.Distinct().Count() != states.Count
            || states.Any(s => wf.States.All(x => x.OptionId != s)))
            return "進入狀態時檢查要列出表頭流程裡不重複的狀態";
        if (onEnter.AsOfFieldId is { } asOf && root.Blocks.SelectMany(b => b.Fields)
                .FirstOrDefault(f => f.Id == asOf && f.Status == FieldStatus.Active) is not { Type: FieldType.Date })
            return "基準日期必須是最上層表頭的日期欄位";
        if (onEnter.When is { ValueKind: not JsonValueKind.Null } when)
        {
            if (when.ValueKind != JsonValueKind.Object || ContainsFieldRef(when)) return "表頭條件格式錯誤";
            var parsed = ConditionParser.Parse(when, root, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
            if (parsed.Error is not null) return $"表頭條件不正確：{parsed.Error}";
        }
        return null;
    }

    private async Task CheckLimitAsync(CheckLimit limit, Dictionary<long, Field> fields, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string message) => errors.TryAdd("definition.assert.limit", [message]);
        var forms = (limit.Const is not null ? 1 : 0) + (limit.Field is not null && limit.Via is null ? 1 : 0) + (limit.Via is not null ? 1 : 0);
        if (forms != 1 || limit.Via is not null && limit.Field is null || limit.Const is not null && (limit.Field is not null || limit.Via is not null))
        {
            Err("上限必須且只能是 const、field 或 via＋field 其中一種");
            return;
        }
        if (limit.Via is { } via)
        {
            if (!fields.TryGetValue(via, out var refField) || refField is not { Type: FieldType.Reference }
                || refField.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt)
            {
                Err("via 必須是本模組的模組參照欄位");
                return;
            }
            var target = await modules.GetByKeyAsync(rt.Key, includeChildren: true, ct);
            var tf = target?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == limit.Field && f.Status == FieldStatus.Active);
            if (tf is null || !IsNumber(tf)) Err("上限欄位必須是參照目標模組的整數、小數或金額欄位");
        }
        else if (limit.Field is { } own && (!fields.TryGetValue(own, out var f) || !IsNumber(f)))
            Err("上限欄位必須是本模組的整數、小數或金額欄位");
    }

    /// <summary>結構上有 fieldRef 屬性（頂層或 value 物件）；文字常數剛好寫成 "fieldRef" 不算。</summary>
    private static bool ContainsFieldRef(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().Any(p => p.NameEquals("fieldRef") || ContainsFieldRef(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Any(ContainsFieldRef),
        _ => false
    };
}
