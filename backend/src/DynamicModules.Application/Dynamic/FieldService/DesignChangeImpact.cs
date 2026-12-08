using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService;

/// <summary>設計修改「會影響既有資料」的種類（mcp3 設計 §7.3 (3)；資料完整性，寫死）。值是 MCP 錯誤欄位 <c>kind</c> 的機器碼。</summary>
public static class DesignImpactKinds
{
    public const string RequiredMissing = "requiredMissing", RecalculatesValues = "recalculatesValues", TitleChanged = "titleChanged";
}

/// <summary>一項影響：種類與受影響的記錄數（一定大於 0；沒有記錄就沒有影響）。</summary>
public sealed record DesignImpact(string Kind, int Count);

/// <summary>
/// 設計器修改「會不會影響既有資料」的分類（套件更新設計 §6.4、T27；mcp3 設計 §7.3 (3)）：只寫這一份，套件升級與 mcp3（AI 改已有資料的模組）共用。
/// <list type="bullet">
/// <item><c>requiredMissing</c>：既有欄位改成必填，模組裡有記錄沒填。pkg1 只用這一種（<see cref="MissingValueCountAsync"/>），行為不變。</item>
/// <item><c>recalculatesValues</c>：改公式或彙總的計算設定、改數字欄位的小數位，而受影響模組（被改的模組，加上以它為來源的彙總所在的父模組，
/// 同 <c>ClosedDataGuard.RejectFormulaRecalcAsync</c> 的範圍）有未刪除記錄。</item>
/// <item><c>titleChanged</c>：換記錄標題欄位或改標題樣板，而模組有未刪除記錄。</item>
/// </list>
/// 沒有記錄（草稿、空模組）時沒有影響。pkg1 要不要比照後兩種收緊，留給 pkg1 自己決定（mcp3 設計 §16 第 3 項）。
/// </summary>
public sealed class DesignChangeImpact(IRecordRepository records, IModuleRepository modules)
{
    /// <summary>模組裡這個欄位沒有值的記錄數（缺鍵、null、空字串、空陣列都算沒有值）。</summary>
    public Task<int> MissingValueCountAsync(long moduleId, string fieldKey, CancellationToken ct) =>
        records.CountLiveMissingValueAsync(moduleId, fieldKey, ct);

    /// <summary>既有欄位改成 <paramref name="next"/> 的影響（依序：必填、重算）。</summary>
    public async Task<IReadOnlyList<DesignImpact>> OfFieldAsync(Module module, Field field, FieldConfig next, CancellationToken ct)
    {
        var impacts = new List<DesignImpact>();
        if (!field.Config.Required && next.Required && await MissingValueCountAsync(module.Id, field.Key, ct) is > 0 and var missing)
            impacts.Add(new DesignImpact(DesignImpactKinds.RequiredMissing, missing));
        if (Recalculates(field, next) && await AffectedRecordsAsync(module, ct) is > 0 and var affected)
            impacts.Add(new DesignImpact(DesignImpactKinds.RecalculatesValues, affected));
        return impacts;
    }

    /// <summary>
    /// 新增必填欄位、或重新啟用必填欄位（mcp3b 從嚴，見 mcp3 設計 §7.3 (3) 的「改必填而有記錄沒填」）：既有記錄都沒有這個值；
    /// 新欄位用模組記錄數，既有欄位用沒填的筆數。
    /// </summary>
    public async Task<DesignImpact?> OfRequiredFieldAsync(Module module, Field? existing, FieldConfig config, CancellationToken ct)
    {
        if (!config.Required) return null;
        var count = existing is null ? await records.CountByModuleAsync(module.Id, ct) : await MissingValueCountAsync(module.Id, existing.Key, ct);
        return count > 0 ? new DesignImpact(DesignImpactKinds.RequiredMissing, count) : null;
    }

    /// <summary>
    /// 重新啟用公式或彙總欄位：會整批重算並寫回記錄值（同 <c>SetFieldStatusHandler</c> 的判斷），受影響模組有記錄就算 <c>recalculatesValues</c>
    /// （mcp3b 從嚴）。
    /// </summary>
    public async Task<DesignImpact?> OfReactivatedAsync(Module module, Field field, CancellationToken ct)
    {
        if (field.Type is not (FieldType.Formula or FieldType.Rollup)) return null;
        var affected = await AffectedRecordsAsync(module, ct);
        return affected > 0 ? new DesignImpact(DesignImpactKinds.RecalculatesValues, affected) : null;
    }

    /// <summary>
    /// 新增公式或彙總欄位：<c>AddFieldHandler</c> 會整批重算模組的公式（或彙總）並寫回既有記錄（codex 審查 R3：例如用 TODAY() 的公式會變值），
    /// 受影響模組有記錄就算 <c>recalculatesValues</c>（mcp3b 從嚴，同 <see cref="OfReactivatedAsync"/>）。
    /// </summary>
    public async Task<DesignImpact?> OfNewFieldAsync(Module module, FieldType type, CancellationToken ct)
    {
        if (type is not (FieldType.Formula or FieldType.Rollup)) return null;
        var affected = await AffectedRecordsAsync(module, ct);
        return affected > 0 ? new DesignImpact(DesignImpactKinds.RecalculatesValues, affected) : null;
    }

    /// <summary>
    /// 選項改名會不會重寫既有記錄標題（<c>UpdateOptionHandler</c> 用同一份判斷）：標題樣板用到這個下拉欄位，而且系統預設語系的名稱變了
    /// （與 <c>TitleTemplate.Render</c> 同一個語系）。
    /// </summary>
    public static bool OptionRenameRetitles(Module module, Field field, FieldOption option, I18nText next, LocaleContext systemLocale) =>
        module.TitleTemplate is not null && module.TitleFieldIds().Contains(field.Id)
        && option.LabelI18n.Resolve(systemLocale) != next.Resolve(systemLocale);

    /// <summary>選項改名會重寫既有記錄標題（codex 審查 R2）：模組有記錄就算 <c>titleChanged</c>。</summary>
    public async Task<DesignImpact?> OfOptionRenameAsync(Module module, Field field, FieldOption option, I18nText next, LocaleContext systemLocale,
        CancellationToken ct)
    {
        if (!OptionRenameRetitles(module, field, option, next, systemLocale)) return null;
        var count = await records.CountByModuleAsync(module.Id, ct);
        return count > 0 ? new DesignImpact(DesignImpactKinds.TitleChanged, count) : null;
    }

    /// <summary>換標題欄位或改標題樣板（有送而且和現值不同才算）。</summary>
    public async Task<DesignImpact?> OfTitleAsync(Module module, (bool Has, long? Value) titleFieldId, (bool Has, string? Value) titleTemplate,
        CancellationToken ct)
    {
        var changed = (titleFieldId.Has && titleFieldId.Value != module.TitleFieldId)
            || (titleTemplate.Has && !string.Equals(titleTemplate.Value ?? "", module.TitleTemplate ?? "", StringComparison.Ordinal));
        if (!changed) return null;
        var count = await records.CountByModuleAsync(module.Id, ct);
        return count > 0 ? new DesignImpact(DesignImpactKinds.TitleChanged, count) : null;
    }

    /// <summary>會改寫既有值的設定變更：公式的公式、結果型別、小數位；彙總的設定；數字欄位的小數位。</summary>
    public static bool Recalculates(Field field, FieldConfig next)
    {
        var old = field.Config;
        if (field.Type == FieldType.Formula && (old.Formula != next.Formula || old.ResultType != next.ResultType || old.Scale != next.Scale))
            return true;
        if (field.Type == FieldType.Rollup && RollupChanged(old.Rollup, next.Rollup)) return true;
        return ScaledNumber.Applies(field) && ScaledNumber.ScaleOf(field.Type, old) != ScaledNumber.ScaleOf(field.Type, next);
    }

    /// <summary>受影響模組（本模組與以它為來源的彙總父模組，去重）的未刪除記錄總數。</summary>
    private async Task<int> AffectedRecordsAsync(Module module, CancellationToken ct)
    {
        var ids = new HashSet<long> { module.Id };
        foreach (var (parent, _, _) in await modules.ListRollupsBySourceModuleAsync(module.Id, ct)) ids.Add(parent.Id);
        var total = 0;
        foreach (var id in ids.Order()) total += await records.CountByModuleAsync(id, ct);
        return total;
    }

    /// <summary>JsonElement 的相等比的是文件參照，條件改比原始文字（同 <c>UpdateFieldHandler</c>）。</summary>
    private static bool RollupChanged(RollupConfig? a, RollupConfig? b) =>
        a is null || b is null
            ? a != b
            : a with { Condition = null } != b with { Condition = null } || a.Condition?.GetRawText() != b.Condition?.GetRawText();
}
