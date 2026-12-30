using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 執行紀錄裡依讀者遮住的欄位（供給、合計、產出單號）不能被別的定義引用（s4p 設計 D-97）：值被加總、帶走、拿來判斷或寫進訊息之後就脫離遮罩，
/// 看不到來源的人會看到。彙總、公式、帶值、檢查、自動動作、任務規則、表單規則、轉換的分組都經這裡；報表、檢視、列印用讀者自己的權限，不在此限。
/// 套件自己的引用由 AppPackageValidator 擋，既存的彙總由 RollupSourceMasks 隱藏。安全守衛，寫死。
/// </summary>
public class PlanMaskGuard(PlanCatalog catalog, IModuleRepository modules)
{
    public async Task<ServiceResult?> RejectAsync(string errorKey, IEnumerable<long> refs, CancellationToken ct)
    {
        var ids = refs.ToHashSet();
        if (ids.Count == 0) return null;
        ids.IntersectWith(await catalog.MaskedFieldIdsAsync(ct));
        if (ids.Count == 0) return null;
        var id = ids.Min();
        var label = (await modules.GetByFieldIdAsync(id, ct))!.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == id).LabelI18n;
        return ServiceResult.Invalid(errorKey, MessageRef.Of(MessageText.PlanMaskedField, label), MessageText.PlanMaskedField);
    }

    /// <summary>欄位設定讀進來的欄位：公式、彙總、各種帶值，以及限制能選哪些記錄的條件。</summary>
    public static HashSet<long> RefsOf(FieldType type, FieldConfig config)
    {
        var field = new Field { Type = type, Config = config };
        var ids = AnnotationEligibility.ValueInputs(field);
        ids.UnionWith(AnnotationEligibility.FormulaInputs(field));
        foreach (var guard in config.RefGuard ?? []) ids.Add(guard.FieldId);
        if (config.ParentFilter is { } filter) ids.UnionWith([filter.SourceFieldId, filter.TargetFieldId]);
        if (config.DerivedFrom is { } derived) ids.UnionWith([derived.TraceFieldId, derived.FieldId]);
        if (config.LinePick is { } pick)
        {
            if (pick.HeaderGuard is { } header) ids.Add(header.FieldId);
            if (pick.Where is { } where) ids.UnionWith(where.CompareFieldId is { } compare ? [where.FieldId, compare] : [where.FieldId]);
            ids.UnionWith(pick.PickerFieldIds ?? []);
            ids.UnionWith((pick.Match ?? []).Select(m => m.FieldId));
            ids.UnionWith((pick.Defaults ?? []).Select(m => m.From));
        }
        return ids;
    }

    public static HashSet<long> RefsOf(EventDefinition definition)
    {
        var ids = EffectReferences.Of(new ModuleEvent { Definition = definition }, "").FieldIds;
        foreach (var from in (definition.Amend?.ReleaseSet ?? []).Where(s => s is not null).SelectMany(EffectReferences.SourcesOf).Select(s => s.From).OfType<EventFrom>()) ids.Add(from.FieldId);
        return ids;
    }

    /// <summary>檢查的分組、加總、條件、上限，加上訊息裡會換成欄位值的佔位。</summary>
    public static HashSet<long> RefsOf(CheckDefinition definition)
    {
        var ids = EffectReferences.Of(new ModuleCheck { Definition = definition });
        if (definition.Message is { } message)
            foreach (var token in CheckMessageFields.Tokens(message)) if (long.TryParse(token, out var id)) ids.Add(id);
        return ids;
    }
}
