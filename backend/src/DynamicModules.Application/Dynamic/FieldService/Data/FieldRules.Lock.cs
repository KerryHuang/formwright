using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

/// <summary>只能由積木包宣告的欄位設定（s2g1）：設計器不提供編輯。</summary>
public static partial class FieldRules
{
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
        return (config, null);
    }
}
