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
        if (config.DerivedFrom is null && field.Config.DerivedFrom is { } derivedFrom) config = config with { DerivedFrom = derivedFrom };
        if (!designer) return (config, null);
        if (!SameJson(config.LinePick, field.Config.LinePick) || !SameJson(config.Derive, field.Config.Derive)
            || !SameJson(config.DerivedFrom, field.Config.DerivedFrom))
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
        if (!ModuleRelations.IsDetail(module)) return Invalid(key, MessageRef.Of(MessageText.TraceTotalNotDetail));
        if (type != FieldType.Decimal) return Invalid(key, MessageRef.Of(MessageText.TraceTotalNotDecimal));
        if (!config.ReadOnly) return Invalid(key, MessageRef.Of(MessageText.TraceTotalNotReadOnly));
        if (tt.Manual is not (TraceTotalConfig.Baseline or TraceTotalConfig.None)) return Invalid(key, MessageRef.Of(MessageText.TraceTotalManualInvalid));
        if (tt.Accepts is not { Count: > 0 }) return Invalid(key, MessageRef.Of(MessageText.TraceTotalAcceptsEmpty, "{ app, integration }"));
        foreach (var (bound, id) in new[] { ("max", tt.MaxFieldId), ("min", tt.MinFieldId) })
            if (id is { } boundId && (boundId == fieldId || module.Blocks.SelectMany(b => b.Fields)
                    .FirstOrDefault(f => f.Id == boundId && f.Status == FieldStatus.Active) is not { } target
                    || !TraceService.TraceTotalCalculator.IsNumeric(target)))
                return Invalid(key, MessageRef.Of(MessageText.TraceTotalBoundInvalid, bound));
        if (await ledgers.IsLedgerModuleAsync(module.Id, ct)) return Invalid(key, MessageRef.Of(MessageText.TraceTotalInLedger));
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
    /// 型別相同、參照目標相同、to 不是追溯欄位自己。沒有 linePick 也沒有 derive 時回 null。
    /// </summary>
    public static async Task<ServiceResult?> CheckLinePickAsync(
        Module module, long fieldId, FieldConfig config, IModuleRepository modules, CancellationToken ct)
    {
        var pick = config.LinePick;
        // 沒有 linePick 但有 derive（唯讀追溯只鎖不推得，s2g1 C-19）一樣驗 derive 的型別與參照目標
        if (pick is null && config.Derive is not { Count: > 0 }) return null;
        if (config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target
            || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } line
            || ModuleRelations.ParentKeyOf(line) is not { } headerKey
            || await modules.GetByKeyAsync(headerKey, includeChildren: true, ct) is not { } header)
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickNeedsDetailTarget));
        static Field? Active(Module m, long id) =>
            m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);

        if (pick?.HeaderGuard is { } guard)
        {
            var status = Active(header, guard.FieldId);
            if (status is not { Type: FieldType.Enum }) return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickGuardFieldInvalid));
            if (guard.OptionIds is not { Count: > 0 } || guard.OptionIds.Any(id => status.Options.All(o => o.Id != id)))
                return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickGuardOptionsInvalid));
        }
        if (pick?.Where is { } where)
        {
            var holder = line;
            if (where.ViaFieldId is { } viaId)
            {
                if (Active(line, viaId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } viaTarget }
                    || await modules.GetByKeyAsync(viaTarget.Key, includeChildren: true, ct) is not { } viaModule)
                    return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickViaInvalid));
                holder = viaModule;
            }
            var cond = Active(holder, where.FieldId);
            if (cond is not { Type: FieldType.Enum } || where.OptionIds is not { Count: > 0 }
                || where.OptionIds.Any(id => cond.Options.All(o => o.Id != id)))
                return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickWhereInvalid));
        }
        if ((pick?.PickerFieldIds ?? []).Any(id => Active(line, id) is null))
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickPickerInvalid));

        foreach (var map in config.Derive ?? [])
        {
            var from = Active(line, map.From);
            var to = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == map.To);
            if (from is null) return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveFromInvalid));
            if (to is null || to.Id == fieldId) return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveToInvalid));
            if (from.Type != to.Type) return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveTypeMismatch));
            if (from.Type == FieldType.Reference && from.Config.RefTarget?.Key != to.Config.RefTarget?.Key)
                return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveRefMismatch));
        }
        return null;
    }
}
