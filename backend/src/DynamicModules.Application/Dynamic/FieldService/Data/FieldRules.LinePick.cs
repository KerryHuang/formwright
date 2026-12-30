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
    /// 小數、唯讀、不是分錄模組、manual 是 baseline 或 none、max／min 是同模組啟用中的其他數字欄位。沒有 traceTotal 回 null。
    /// s3c K-04 起可以在表頭模組，accepts 可以空白（來源只由同積木包的頂層 traceTotals 宣告；「至少有一個來源」由套件驗證器把關）。
    /// </summary>
    public static async Task<ServiceResult?> CheckTraceTotalAsync(
        Module module, long fieldId, FieldType type, FieldConfig config, ILedgerRepository ledgers, CancellationToken ct)
    {
        if (config.TraceTotal is not { } tt) return null;
        const string key = "Config.TraceTotal";
        if (type != FieldType.Decimal) return Invalid(key, MessageRef.Of(MessageText.TraceTotalNotDecimal));
        if (!config.ReadOnly) return Invalid(key, MessageRef.Of(MessageText.TraceTotalNotReadOnly));
        if (tt.Manual is not (TraceTotalConfig.Baseline or TraceTotalConfig.None)) return Invalid(key, MessageRef.Of(MessageText.TraceTotalManualInvalid));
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
            || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } line)
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickNeedsDetailTarget));
        // 表頭追溯（s3c5 K-07 擴充）：目標不是明細模組，候選是目標記錄本身，headerGuard、match 都看目標自己的欄位
        Module header;
        if (ModuleRelations.ParentKeyOf(line) is null && config.Relation == ReferenceRelation.HeaderTrace) header = line;
        else if (ModuleRelations.ParentKeyOf(line) is not { } headerKey
                 || await modules.GetByKeyAsync(headerKey, includeChildren: true, ct) is not { } detailHeader)
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickNeedsDetailTarget));
        else header = detailHeader;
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
            bool Numeric(Field? f) => f is not null && TraceService.TraceTotalCalculator.IsNumeric(f);
            // 數字條件（ac2r R-01）：數字欄位、認得的運算子、常數或同一記錄的數字欄位恰好一個、不帶選項
            var valid = where.HasComparisonKeys
                ? where.Op is { } op && ConversionLineWhere.Ops.Contains(op) && Numeric(cond) && where.OptionIds is not { Count: > 0 }
                  && (where.CompareFieldId is { } compare ? where.Value is null && Numeric(Active(holder, compare)) : where.Value is not null)
                : cond is { Type: FieldType.Enum } && where.OptionIds is { Count: > 0 } && where.OptionIds.All(id => cond.Options.Any(o => o.Id == id));
            if (!valid) return Invalid(LinePickKey, MessageRef.Of(where.HasComparisonKeys ? MessageText.LinePickWhereNumberInvalid : MessageText.LinePickWhereInvalid));
        }
        // #531：已無可轉量只對明細追溯有意義（要有以它當追溯欄位的轉換，沒有時清單照舊不過濾）
        if (pick is { RemainingOnly: true } && (ReferenceEquals(header, line) || config.Relation != ReferenceRelation.LineTrace))
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickNeedsDetailTarget));
        if ((pick?.PickerFieldIds ?? []).Any(id => Active(line, id) is null))
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickPickerInvalid));

        // s3c K-07：多選只在明細模組（每挑一列建一筆明細）；match 兩邊同型別（參照同目標）；defaults 同 derive 的型別規則、不寫推得目標與追溯欄位自己
        var ownHeader = ModuleRelations.ParentKeyOf(module) is { } ownHeaderKey ? await modules.GetByKeyAsync(ownHeaderKey, includeChildren: true, ct) : null;
        if (pick is { Multiple: true } && ownHeader is null)
            return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickMultipleNotDetail));
        static bool SameType(Field a, Field b) => a.Type == b.Type
            && (a.Type != FieldType.Reference || a.Config.RefTarget?.Kind == b.Config.RefTarget?.Kind && a.Config.RefTarget?.Key == b.Config.RefTarget?.Key);
        // 預設值與推得可以從數字公式帶到數字欄位（s3c5）
        static bool NumberInto(Field from, Field to) => TraceService.TraceTotalCalculator.IsNumeric(from)
            && to.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency;
        foreach (var m in pick?.Match ?? [])
        {
            var candidate = Active(line, m.FieldId) ?? Active(header, m.FieldId);
            var mine = (m.EqFieldId == fieldId ? null : Active(module, m.EqFieldId)) ?? (ownHeader is null ? null : Active(ownHeader, m.EqFieldId));
            if (candidate is null || mine is null || !SameType(candidate, mine))
                return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickMatchInvalid));
        }
        var deriveTargets = (config.Derive ?? []).Select(d => d.To).ToHashSet();
        foreach (var map in pick?.Defaults ?? [])
        {
            var from = Active(line, map.From);
            var to = Active(module, map.To);
            if (from is null || to is null || to.Id == fieldId || deriveTargets.Contains(to.Id) || map.Convert is not null || !(SameType(from, to) || NumberInto(from, to)))
                return Invalid(LinePickKey, MessageRef.Of(MessageText.LinePickDefaultsInvalid));
        }

        foreach (var map in config.Derive ?? [])
        {
            var from = Active(line, map.From);
            var to = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == map.To);
            if (from is null) return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveFromInvalid));
            if (to is null || to.Id == fieldId) return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveToInvalid));
            // 數字公式可以推得到數字欄位（s3c5：記下挑選當時目標的剩餘量）
            if (from.Type != to.Type && !(from.Type == FieldType.Formula && NumberInto(from, to))) return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveTypeMismatch));
            if (from.Type == FieldType.Reference && from.Config.RefTarget?.Key != to.Config.RefTarget?.Key)
                return Invalid(DeriveKey, MessageRef.Of(MessageText.DeriveRefMismatch));
        }
        return null;
    }
}
