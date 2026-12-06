using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

/// <summary>位數來源 Config.ScaleFrom 的定義規則（s2g1 C-02）。</summary>
public static partial class FieldRules
{
    public const string ScaleFromKey = "Config.ScaleFrom";

    /// <summary>
    /// 位數欄位是整數；經參照最多兩層，而且讀到的欄位要宣告被引用後鎖定（或是帶值鎖定的快照），否則改主檔會讓已存的值變成不合法。
    /// </summary>
    public static async Task<ServiceResult?> CheckScaleFromAsync(
        Module module, FieldType type, FieldConfig config, IModuleRepository modules, LocaleContext lc, CancellationToken ct)
    {
        if (config.ScaleFrom is not { } from) return null;
        ServiceResult Bad(string? name = null) => Invalid(ScaleFromKey,
            MessageRef.Of(MessageText.FieldScaleFromInvalid, name ?? from.FieldId.ToString(CultureInfo.InvariantCulture)));
        var typeOk = type is FieldType.Decimal or FieldType.Currency or FieldType.Percent or FieldType.Formula or FieldType.Rollup;
        if (!typeOk || from.Reject && type != FieldType.Formula || type == FieldType.Rollup && (from.Parent || from.Via is not null)
            || from.Via is { Count: 0 or > 2 }) return Bad();

        var holder = module;
        if (from.Parent)
        {
            // 經參照時第一層是表頭的參照欄位（s2g5 審查 R9：分配列依明細品項的庫存單位取位數）
            if (await ParentOfAsync(module, modules, ct) is not { } parent) return Bad();
            holder = parent;
        }
        foreach (var refId in from.Via ?? [])
        {
            if (Active(holder, refId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target }
                || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } next) return Bad();
            holder = next;
        }
        if (Active(holder, from.FieldId) is not { Type: FieldType.Integer } source) return Bad(Active(holder, from.FieldId)?.LabelI18n.Resolve(lc));
        if (from.Via is not null && source.Config.LockWhenReferenced is null && !IsLockedSnapshot(holder, source.Id))
            return Invalid(ScaleFromKey, MessageRef.Of(MessageText.FieldScaleFromNotLocked, source.LabelI18n.Resolve(lc)));
        return null;
    }

    private static bool IsLockedSnapshot(Module module, long fieldId) =>
        module.Blocks.SelectMany(b => b.Fields).Any(f => f.Status == FieldStatus.Active
            && f.Config.Fill is { Mode: "lock" } fill && fill.Map.Any(m => m.To == fieldId));
}
