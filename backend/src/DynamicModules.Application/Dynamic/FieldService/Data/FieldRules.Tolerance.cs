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
    /// 以系統身分讀來源（asSystem）是資料揭露設定，只有積木包能宣告（s2g5 fix2 N1）：設計器新增帶 asSystem 400；
    /// 修改時原鏈有 asSystem，送來的鏈和原鏈只差在沒帶 asSystem（設計器不認得這個旗標）就保留原鏈，來源不同或刪掉鏈 400；
    /// 原鏈沒有 asSystem 而送來的有，同樣 400。非設計器（套件、範本）照送來的值。
    /// </summary>
    public static (FieldConfig Config, ServiceResult? Error) KeepAsSystem(Field field, FieldConfig requested, bool designer)
    {
        if (!designer) return (requested, null);
        var existing = field.Config.DefaultChain ?? [];
        var wanted = requested.DefaultChain ?? [];
        var locked = () => (requested, (ServiceResult?)InvalidRef(DefaultChainKey, MessageText.FieldPackageSettingLocked));
        if (!existing.Any(l => l.AsSystem)) return wanted.Any(l => l.AsSystem) ? locked() : (requested, null);
        static List<DefaultChainLink> Plain(List<DefaultChainLink> c) => c.Select(l => l with { AsSystem = false }).ToList();
        if (!SameDefaultChain(Plain(wanted), Plain(existing)) || wanted.Zip(existing).Any(p => p.First.AsSystem && !p.Second.AsSystem)) return locked();
        return (requested with { DefaultChain = existing }, null);
    }

    /// <summary>asSystem 只能用在唯讀欄位（D-120）：每次保存都驗最終設定，含伺服器保留原鏈的情況（fix2 N7）。</summary>
    public static ServiceResult? CheckAsSystemReadOnly(FieldConfig config) =>
        (config.DefaultChain ?? []).Any(l => l.AsSystem) && !config.ReadOnly
            ? InvalidRef(DefaultChainKey, MessageText.FieldDefaultChainAsSystemNotReadOnly)
            : null;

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
            // 條件（s3c K-08）：本模組（parent 時表頭）啟用中的布林欄位配 eq，或下拉欄位配至少一個它的選項
            if (link.When is { } when)
            {
                Module? whenHolder = module;
                if (when.Parent) whenHolder = parent ??= await ParentOfAsync(module, modules, ct);
                var cond = whenHolder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == when.FieldId && f.Status == FieldStatus.Active && f.Id != field.Id);
                var ok = cond switch
                {
                    { Type: FieldType.Boolean } => when.Eq is not null && when.OptionIds is not { Count: > 0 },
                    { Type: FieldType.Enum } => when.Eq is null && when.OptionIds is { Count: > 0 } ids && ids.All(id => cond.Options.Any(o => o.Id == id)),
                    _ => false,
                };
                if (!ok) return InvalidRef(DefaultChainKey, MessageText.FieldDefaultChainWhenInvalid);
            }
            if (link.Lookup is { } table)
            {
                if (table.ValueFieldId is null) return InvalidRef(LookupKey, MessageText.FieldLookupNeedsTarget);
                if (await CheckLookupAsync(module, field, config, table, modules, lc, ct) is { } badLookup) return badLookup;
                continue;
            }
            // 目標模組的布林欄位（tx1a §8.3）：本欄位要參照動態模組，flagged 欄位是那個模組啟用中的布林欄位
            if (link.FlaggedFieldId is { } flaggedId)
            {
                if (field.Type != FieldType.Reference || config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } flagTarget
                    || await modules.GetByKeyAsync(flagTarget.Key, includeChildren: true, ct) is not { } flagModule)
                    return InvalidRef(DefaultChainKey, MessageText.FieldDefaultChainFlaggedNeedsReference);
                if (!flagModule.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == flaggedId && f.Status == FieldStatus.Active && f.Type == FieldType.Boolean))
                    return Invalid(DefaultChainKey, MessageRef.Of(MessageText.FieldDefaultChainFieldInvalid, flaggedId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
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
            if (!DefaultChain.Compatible(source.Type, field.Type, source.Config.ResultType) || source.Type == FieldType.Reference && source.Config.RefTarget != config.RefTarget)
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
            .Concat((f.Config.DefaultChain ?? []).SelectMany(l => l.FieldIds()))
            .Concat(f.Config.Lookup?.FieldIds() ?? [])
            .Concat(f.Config.ScaleFrom?.FieldIds() ?? [])
            .Concat(f.Config.PerUnitOfFieldId is { } u ? new[] { u } : [])
            .Concat(f.Config.FromUser is { } fromUser ? new[] { fromUser.FieldId } : [])
        select (id, m);
}
