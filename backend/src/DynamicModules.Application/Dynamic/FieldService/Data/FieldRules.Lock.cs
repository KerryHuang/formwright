using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

/// <summary>只能由積木包宣告的欄位設定（s2g1）：設計器不提供編輯。</summary>
public static partial class FieldRules
{
    public const string PerUnitOfKey = "Config.PerUnitOfFieldId";

    /// <summary>每單位價格（s2g1 C-03）：本欄是金額或小數；依據是同模組啟用中、以查表取值且設定基準欄位的數字欄位。fieldId 為 0 表示新欄位。</summary>
    public static ServiceResult? CheckPerUnitOf(Module module, long fieldId, FieldType type, FieldConfig config, LocaleContext lc)
    {
        if (config.PerUnitOfFieldId is not { } id) return null;
        var ratio = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
        var ok = type is FieldType.Currency or FieldType.Decimal && ratio is { Type: FieldType.Decimal or FieldType.Currency or FieldType.Percent or FieldType.Integer,
            Config.Lookup: { ValueFieldId: not null, Baseline.OnFieldId: not null } } && ratio.Id != fieldId;
        return ok ? null : Invalid(PerUnitOfKey, MessageRef.Of(MessageText.FieldPerUnitOfInvalid,
            ratio?.LabelI18n.Resolve(lc) ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    public const string FromUserKey = "Config.FromUser";

    /// <summary>
    /// 帶入使用者的部門（HRM 設計 §7.2）：本欄是表頭模組指向核心部門的參照；依據是同模組啟用中的使用者欄位；模式 follow 或 snapshot。
    /// 明細模組不支援（hr1a 實作時決定：組織異動的同步與寫入管線只做表頭）。經員工參照的分支屬 hr1b 之後。
    /// </summary>
    public static ServiceResult? CheckFromUser(Module module, FieldType type, FieldConfig config, LocaleContext lc)
    {
        if (config.FromUser is not { } from) return null;
        var basis = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == from.FieldId && f.Status == FieldStatus.Active);
        var ok = type == FieldType.Reference
            && config.RefTarget is { Kind: ReferenceTarget.EntityKind, Key: Dynamic.References.DepartmentReferenceProvider.Key }
            && config.Relation is null or ReferenceRelation.Lookup
            && basis is { Type: FieldType.User } && FromUserConfig.Modes.Contains(from.Mode)
            && !Domain.Modules.ModuleRelations.IsDetail(module);
        return ok ? null : Invalid(FromUserKey, MessageRef.Of(MessageText.FieldFromUserInvalid,
            basis?.LabelI18n.Resolve(lc) ?? from.FieldId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <summary>請求沒帶就保留原值；設計器帶了不同的值（新增欄位時＝帶了任何值）回 400。回傳要保存的設定，或錯誤。</summary>
    public static (FieldConfig Config, ServiceResult? Error) KeepLockSettings(Field field, FieldConfig requested, bool designer)
    {
        var config = requested;
        if (config.LockWhenReferenced is null && field.Config.LockWhenReferenced is { } kept) config = config with { LockWhenReferenced = kept };
        if (designer && !Equals(config.LockWhenReferenced, field.Config.LockWhenReferenced))
            return (config, InvalidRef("Config.LockWhenReferenced", MessageText.FieldPackageSettingLocked));
        if (config.Lookup is null && field.Config.Lookup is { } lookup) config = config with { Lookup = lookup };
        if (designer && !SameLookup(config.Lookup, field.Config.Lookup))
            return (config, InvalidRef(LookupKey, MessageText.FieldPackageSettingLocked));
        if (config.ScaleFrom is null && field.Config.ScaleFrom is { } scale) config = config with { ScaleFrom = scale };
        if (designer && !SameScaleFrom(config.ScaleFrom, field.Config.ScaleFrom))
            return (config, InvalidRef(ScaleFromKey, MessageText.FieldPackageSettingLocked));
        if (config.PerUnitOfFieldId is null && field.Config.PerUnitOfFieldId is { } unit) config = config with { PerUnitOfFieldId = unit };
        if (designer && config.PerUnitOfFieldId != field.Config.PerUnitOfFieldId)
            return (config, InvalidRef(PerUnitOfKey, MessageText.FieldPackageSettingLocked));
        if (config.FromUser is null && field.Config.FromUser is { } from) config = config with { FromUser = from };
        if (designer && !Equals(config.FromUser, field.Config.FromUser))
            return (config, InvalidRef(FromUserKey, MessageText.FieldPackageSettingLocked));
        return (config, null);
    }
}
