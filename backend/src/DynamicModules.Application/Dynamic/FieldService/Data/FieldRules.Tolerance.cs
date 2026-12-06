using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

/// <summary>逐列容許比例（Config.ToleranceFieldId）與帶值鏈（Config.DefaultChain）的定義規則（s2f 設計 §8）。</summary>
public static partial class FieldRules
{
    public const string ToleranceFieldKey = "Config.ToleranceFieldId";
    public const string DefaultChainKey = "Config.DefaultChain";

    /// <summary>請求沒帶時保留原值（設計器存檔不帶也不會靜默拿掉）；帶 0 或空陣列表示移除。</summary>
    public static FieldConfig KeepToleranceSettings(Field field, FieldConfig requested)
    {
        var config = requested;
        config = config.ToleranceFieldId switch
        {
            null => config with { ToleranceFieldId = field.Config.ToleranceFieldId },
            0 => config with { ToleranceFieldId = null },
            _ => config,
        };
        config = config.DefaultChain switch
        {
            null => config with { DefaultChain = field.Config.DefaultChain },
            { Count: 0 } => config with { DefaultChain = null },
            _ => config,
        };
        return config;
    }

    /// <summary>容許比例欄位：同一個模組啟用中的百分比欄位，不是本欄自己。fieldId 為 0 表示新欄位。</summary>
    public static ServiceResult? CheckToleranceField(Module module, long fieldId, FieldConfig config)
    {
        if (config.ToleranceFieldId is not { } id) return null;
        var target = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
        return target is not { Type: FieldType.Percent } || target.Id == fieldId
            ? InvalidRef(ToleranceFieldKey, MessageText.FieldToleranceFieldInvalid)
            : null;
    }

    /// <summary>
    /// 帶值鏈：每一節的參照欄位是本模組（parent 時是表頭模組）啟用中的參照動態模組欄位；帶值欄位屬於參照的目標模組、
    /// 啟用中，型別和本欄相同（參照時目標也相同）。
    /// </summary>
    public static async Task<ServiceResult?> CheckDefaultChainAsync(
        Module module, Field field, FieldConfig config, IModuleRepository modules, LocaleContext lc, CancellationToken ct)
    {
        if (config.DefaultChain is not { Count: > 0 } chain) return null;
        Module? parent = null;
        foreach (var link in chain)
        {
            if (link.Lookup is { } table)
            {
                if (table.ValueFieldId is null) return InvalidRef(LookupKey, MessageText.FieldLookupNeedsTarget);
                if (await CheckLookupAsync(module, field, config, table, modules, lc, ct) is { } badLookup) return badLookup;
                continue;
            }
            // 以系統身分讀來源只給系統快照：欄位要唯讀，否則等於讓操作者看到讀不到的值再手改
            if (link.AsSystem && !config.ReadOnly) return InvalidRef(DefaultChainKey, MessageText.FieldDefaultChainAsSystemNotReadOnly);
            var holder = module;
            if (link.Parent)
            {
                parent ??= await ParentOfAsync(module, modules, ct);
                if (parent is null) return InvalidRef(DefaultChainKey, MessageText.FieldDefaultChainParentNotDetail);
                holder = parent;
            }
            var refField = holder.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == link.RefFieldId);
            if (refField is not { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target }
                || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } targetModule)
                return Invalid(DefaultChainKey, MessageRef.Of(MessageText.FieldDefaultChainRefInvalid,
                    refField?.LabelI18n.Resolve(lc) ?? link.RefFieldId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var source = targetModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == link.FieldId && f.Status == FieldStatus.Active);
            if (source is null)
                return Invalid(DefaultChainKey, MessageRef.Of(MessageText.FieldDefaultChainFieldInvalid,
                    link.FieldId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (!DefaultChain.Compatible(source.Type, field.Type) || source.Type == FieldType.Reference && source.Config.RefTarget != config.RefTarget)
                return Invalid(DefaultChainKey, MessageRef.Of(MessageText.FieldDefaultChainTypeMismatch, source.LabelI18n.Resolve(lc)));
        }
        return null;
    }

    /// <summary>所有欄位的容許比例與帶值鏈引用到的欄位 Id，對應引用它的模組（停用、刪除守衛用）。</summary>
    public static IEnumerable<(long FieldId, Module Owner)> ToleranceReferences(IEnumerable<Module> all) =>
        from m in all
        from f in m.Blocks.SelectMany(b => b.Fields)
        where f.Status == FieldStatus.Active
        from id in (f.Config.ToleranceFieldId is { } t ? new[] { t } : [])
            .Concat((f.Config.DefaultChain ?? []).SelectMany(l => l.Lookup?.FieldIds() ?? [l.RefFieldId, l.FieldId]))
            .Concat(f.Config.Lookup?.FieldIds() ?? [])
            .Concat(f.Config.ScaleFrom?.FieldIds() ?? [])
            .Concat(f.Config.PerUnitOfFieldId is { } u ? new[] { u } : [])
        select (id, m);
}
