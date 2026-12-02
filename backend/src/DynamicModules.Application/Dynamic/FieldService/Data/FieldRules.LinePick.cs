using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

/// <summary>可手選的明細追溯（linePick）與推得（derive）的定義規則（s2e 設計 §4.3）。</summary>
public static partial class FieldRules
{
    public const string LinePickKey = "Config.LinePick";
    public const string DeriveKey = "Config.Derive";

    /// <summary>
    /// 設計器保存（T-23）：請求沒帶 linePick／derive 時保留原值；帶了且和保存值不同（含送空陣列移除 derive）回 400。
    /// 回傳要保存的設定，或錯誤。
    /// </summary>
    public static (FieldConfig Config, ServiceResult? Error) KeepLinePick(Field field, FieldConfig requested, bool designer)
    {
        var config = requested;
        if (config.LinePick is null && field.Config.LinePick is { } pick) config = config with { LinePick = pick };
        if (config.Derive is null && field.Config.Derive is { } derive) config = config with { Derive = derive };
        if (!designer) return (config, null);
        if (!SameJson(config.LinePick, field.Config.LinePick) || !SameJson(config.Derive, field.Config.Derive))
            return (config, InvalidRef(LinePickKey, MessageText.FieldLinePickDesignerLocked));
        return (config, null);
    }

    /// <summary>
    /// 設計器保存履約欄位（§4.4）：沒帶 traceTotal 保留原值；帶了且不同、或把履約欄位取消唯讀回 400 TraceTotalDesignerLocked。
    /// </summary>
    public static (FieldConfig Config, ServiceResult? Error) KeepTraceTotal(Field field, FieldConfig requested, bool designer)
    {
        var config = requested.TraceTotal is null && field.Config.TraceTotal is { } kept ? requested with { TraceTotal = kept } : requested;
        if (!designer) return (config, null);
        if (!SameJson(config.TraceTotal, field.Config.TraceTotal) || field.Config.TraceTotal is not null && !config.ReadOnly)
            return (config, InvalidRef("Config.TraceTotal", MessageText.TraceTotalDesignerLocked));
        return (config, null);
    }

    /// <summary>
    /// 履約欄位的欄位層規則（§4.4，審查 M3）：和套件驗證器同一組，給樣板與套件建欄、改欄時再驗一次（樣板解析不了的引用給 0，靠這裡擋）。
    /// 明細模組、小數、唯讀、不是分錄模組、manual 是 baseline 或 none、accepts 非空、max／min 是同模組啟用中的其他數字欄位。沒有 traceTotal 回 null。
    /// </summary>
    public static async Task<ServiceResult?> CheckTraceTotalAsync(
        Module module, long fieldId, FieldType type, FieldConfig config, ILedgerRepository ledgers, CancellationToken ct)
    {
        if (config.TraceTotal is not { } tt) return null;
        const string key = "Config.TraceTotal";
        if (!ModuleRelations.IsDetail(module)) return Invalid(key, "履約欄位只能在明細模組");
        if (type != FieldType.Decimal) return Invalid(key, "履約欄位必須是小數欄位");
        if (!config.ReadOnly) return Invalid(key, "履約欄位必須唯讀");
        if (tt.Manual is not (TraceTotalConfig.Baseline or TraceTotalConfig.None)) return Invalid(key, "config.traceTotal.manual 必須是 baseline 或 none");
        if (tt.Accepts is not { Count: > 0 }) return Invalid(key, "config.traceTotal.accepts 至少要有一個 { app, integration }");
        foreach (var (bound, id) in new[] { ("max", tt.MaxFieldId), ("min", tt.MinFieldId) })
            if (id is { } boundId && (boundId == fieldId || module.Blocks.SelectMany(b => b.Fields)
                    .FirstOrDefault(f => f.Id == boundId && f.Status == FieldStatus.Active) is not { } target
                    || !TraceService.TraceTotalCalculator.IsNumeric(target)))
                return Invalid(key, $"config.traceTotal.{bound} 必須是同模組啟用中的數字欄位");
        if (await ledgers.IsLedgerModuleAsync(module.Id, ct)) return Invalid(key, "分錄模組不能有履約欄位");
        return null;
    }

    /// <summary>改欄（非設計器路徑）：traceTotal 或唯讀有變才驗，既有定義不因後來的規則突然存不了。</summary>
    public static Task<ServiceResult?> CheckTraceTotalChangeAsync(
        Module module, Field field, FieldConfig config, ILedgerRepository ledgers, CancellationToken ct) =>
        SameJson(config.TraceTotal, field.Config.TraceTotal) && config.ReadOnly == field.Config.ReadOnly
            ? Task.FromResult<ServiceResult?>(null)
            : CheckTraceTotalAsync(module, field.Id, field.Type, config, ledgers, ct);

    private static bool SameJson<T>(T? a, T? b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    /// <summary>
    /// linePick 與 derive 的引用（§4.3）：headerGuard 是追溯列表頭模組的下拉欄位與其選項；where 同轉換明細條件（via 是追溯列模組的參照欄位，
    /// 條件欄位在 via 目標或追溯列模組，是下拉欄位）；pickerFields 是追溯列模組的欄位；derive 的 from 在追溯列模組、to 在本模組，
    /// 型別相同、參照目標相同、to 不是追溯欄位自己。不是可手選追溯時回 null。
    /// </summary>
    public static async Task<ServiceResult?> CheckLinePickAsync(
        Module module, long fieldId, FieldConfig config, IModuleRepository modules, CancellationToken ct)
    {
        if (config.LinePick is not { } pick) return null;
        if (config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target
            || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } line
            || ModuleRelations.ParentKeyOf(line) is not { } headerKey
            || await modules.GetByKeyAsync(headerKey, includeChildren: true, ct) is not { } header)
            return Invalid(LinePickKey, "可手選的明細追溯要指向有表頭的明細模組");
        static Field? Active(Module m, long id) =>
            m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);

        if (pick.HeaderGuard is { } guard)
        {
            var status = Active(header, guard.FieldId);
            if (status is not { Type: FieldType.Enum }) return Invalid(LinePickKey, "headerGuard 的欄位必須是表頭模組啟用中的下拉欄位");
            if (guard.OptionIds is not { Count: > 0 } || guard.OptionIds.Any(id => status.Options.All(o => o.Id != id)))
                return Invalid(LinePickKey, "headerGuard 至少要列一個選項，且必須是該欄位的選項");
        }
        if (pick.Where is { } where)
        {
            var holder = line;
            if (where.ViaFieldId is { } viaId)
            {
                if (Active(line, viaId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } viaTarget }
                    || await modules.GetByKeyAsync(viaTarget.Key, includeChildren: true, ct) is not { } viaModule)
                    return Invalid(LinePickKey, "where.via 必須是追溯列模組啟用中、參照動態模組的欄位");
                holder = viaModule;
            }
            var cond = Active(holder, where.FieldId);
            if (cond is not { Type: FieldType.Enum } || where.OptionIds is not { Count: > 0 }
                || where.OptionIds.Any(id => cond.Options.All(o => o.Id != id)))
                return Invalid(LinePickKey, "where 的條件欄位必須是下拉欄位，且至少列一個它的選項");
        }
        if ((pick.PickerFieldIds ?? []).Any(id => Active(line, id) is null))
            return Invalid(LinePickKey, "pickerFields 必須是追溯列模組啟用中的欄位");

        foreach (var map in config.Derive ?? [])
        {
            var from = Active(line, map.From);
            var to = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == map.To);
            if (from is null) return Invalid(DeriveKey, "derive.from 必須是追溯列模組啟用中的欄位");
            if (to is null || to.Id == fieldId) return Invalid(DeriveKey, "derive.to 必須是本模組的其他欄位");
            if (from.Type != to.Type) return Invalid(DeriveKey, "derive 兩邊的欄位型別必須相同");
            if (from.Type == FieldType.Reference && from.Config.RefTarget?.Key != to.Config.RefTarget?.Key)
                return Invalid(DeriveKey, "derive 兩邊參照的目標模組必須相同");
        }
        return null;
    }
}
