using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

/// <summary>查表（Config.Lookup 與帶值鏈的查表項）的定義規則（s2g1 C-01）。</summary>
public static partial class FieldRules
{
    public const string LookupKey = "Config.Lookup";

    /// <summary>
    /// 查表模組存在且沒有停用（樣板實例化時可能還是草稿）；條件兩邊同型別、參照指向同一模組；取值欄位和本欄同型別。
    /// <paramref name="module"/> 是本模組，$parent 的來源在它的表頭模組找。
    /// </summary>
    public static async Task<ServiceResult?> CheckLookupAsync(
        Module module, Field field, FieldConfig config, LookupConfig lookup, IModuleRepository modules, LocaleContext lc, CancellationToken ct)
    {
        if (lookup.OnlyActive())
            return field.Type == FieldType.Reference && await ActiveFieldValidAsync(config, lookup.ActiveFieldId!.Value, modules, ct)
                ? null
                : Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupMatchInvalid, Number(lookup.ActiveFieldId!.Value)));
        if (await modules.GetByIdAsync(lookup.ModuleId, includeChildren: true, ct) is not { Status: not ModuleStatus.Inactive } source)
            return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupModuleInvalid, Number(lookup.ModuleId)));
        if (lookup.ValueFieldId is null && lookup.CandidateFieldId is null) return InvalidRef(LookupKey, MessageText.FieldLookupNeedsTarget);
        if (lookup.Except && (lookup.CandidateFieldId is null || lookup.Baseline is not null || lookup.ValueFieldId is not null))
            return InvalidRef(LookupKey, MessageText.FieldLookupExceptInvalid);

        Module? parent = null;
        var needsParent = lookup.Match.Any(m => m.EqParent) || lookup.Date is { Parent: true };
        if (needsParent && (parent = await ParentOfAsync(module, modules, ct)) is null)
            return InvalidRef(LookupKey, MessageText.FieldDefaultChainParentNotDetail);

        foreach (var match in lookup.Match)
        {
            var left = Active(source, match.FieldId);
            var right = match.EqFieldId is { } eq ? Active(match.EqParent ? parent! : module, eq) : null;
            var ok = left is not null && match switch
            {
                { EqSpecial: LookupMatchItem.Self } => left is { Type: FieldType.Reference } && left.Config.RefTarget?.Key == module.Key,
                { EqFieldId: not null } => right is not null && SameShape(left, right.Type, right.Config),
                // 下拉欄位的常數要是它的選項（opt_<Id>，s4p2：套件的選項代號在開啟時換成 Id）；否則永遠比不到，不能默默接受
                _ => match.Const is not null && (left.Type != FieldType.Enum || IsOptionOf(left, match.Const.Value))
            };
            if (!ok) return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupMatchInvalid, left?.LabelI18n.Resolve(lc) ?? Number(match.FieldId)));
        }
        if (lookup.Date is { } date
            && (Active(source, date.FieldId) is not { Type: FieldType.Date }
                || Active(date.Parent ? parent! : module, date.OnOrBeforeFieldId) is not { Type: FieldType.Date }))
            return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupMatchInvalid, Number(date.FieldId)));
        if (lookup.ActiveFieldId is { } active && !await ActiveFieldValidAsync(config, active, modules, ct))
            return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupMatchInvalid, Number(active)));
        if (lookup.CandidateFieldId is { } candidateFieldId
            && (field.Type != FieldType.Reference || Active(source, candidateFieldId) is not { } candidateField
                || !SameShape(candidateField, FieldType.Reference, config)))
            return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupCandidatesInvalid,
                Active(source, candidateFieldId)?.LabelI18n.Resolve(lc) ?? Number(candidateFieldId)));
        // 取記錄本身（s4p2 C-01 擴充）：本欄位要是指向查表模組的參照
        if (lookup.ValueIsSelf)
        {
            if (field.Type != FieldType.Reference || config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } self || self.Key != source.Key)
                return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupValueTypeMismatch, LookupConfig.SelfValue));
        }
        else if (lookup.ValueFieldId is { } valueId)
        {
            if (Active(source, valueId) is not { } value || !SameShape(value, field.Type, config))
                return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupValueTypeMismatch,
                    Active(source, valueId)?.LabelI18n.Resolve(lc) ?? Number(valueId)));
        }
        if (lookup.Baseline is { } baseline && !await BaselineValidAsync(module, field, config, source, lookup, baseline, modules, ct))
            return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupBaselineInvalid, Number(baseline.FieldId)));
        return null;
    }

    /// <summary>
    /// 取值查表的相依不能繞成循環（#502，執行時要依相依排序求值）。只擋這次存的欄位形成的循環，不因別的欄位的舊循環存不了。
    /// 欄位引用自己不算（讀的是保存值）。<paramref name="field"/> 是新欄位時 Id 是 0。
    /// </summary>
    public static ServiceResult? CheckLookupCycle(Module module, Field field, string label, LookupConfig lookup)
    {
        if (lookup.ValueFieldId is null) return null;
        var nodes = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active && f.Id != field.Id && f.Config.Lookup?.ValueFieldId is not null)
            .Select(f => (f.Id, f.Config.Lookup!)).Append((field.Id, lookup)).ToList();
        return LookupOrder.InCycle(nodes, field.Id) ? Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupCycle, label)) : null;
    }

    /// <summary>模組裡取值查表相依環內的有向邊（欄位 Id：From 依賴 To；自我引用不算）。</summary>
    public static HashSet<(long From, long To)> LookupCycleEdges(Module module) =>
        LookupOrder.CycleEdges([.. module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active && f.Config.Lookup?.ValueFieldId is not null)
            .Select(f => (f.Id, f.Config.Lookup!))]);

    /// <summary>
    /// 升級逐欄套用完之後驗最終設定（套用時不跑單欄守衛，避免新舊版交錯的暫時循環誤擋）：
    /// 環內出現套用前不存在的邊就拒絕（新增、擴大、重接的循環）；套用前就有、完全沒變的舊循環，與純粹移除相依都放行。
    /// </summary>
    public static ServiceResult? CheckLookupCycleGrowth(Module module, IReadOnlySet<(long From, long To)> before, LocaleContext lc)
    {
        var added = LookupCycleEdges(module).Where(e => !before.Contains(e)).ToList();
        if (added.Count == 0) return null;
        var field = module.Blocks.SelectMany(b => b.Fields).First(f => f.Id == added[0].From);
        return Invalid(LookupKey, MessageRef.Of(MessageText.FieldLookupCycle, field.LabelI18n.Resolve(lc)));
    }

    /// <summary>啟用欄位是本欄位參照目標模組上、仍啟用中的布林欄位。</summary>
    private static async Task<bool> ActiveFieldValidAsync(FieldConfig config, long fieldId, IModuleRepository modules, CancellationToken ct) =>
        config.RefTarget is { } target && await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is { } module
        && Active(module, fieldId) is { Type: FieldType.Boolean };

    private static async Task<bool> BaselineValidAsync(
        Module module, Field field, FieldConfig config, Module source, LookupConfig lookup, LookupBaseline baseline,
        IModuleRepository modules, CancellationToken ct)
    {
        var holder = module;
        if (baseline.RefFieldId is { } refId)
        {
            if (Active(module, refId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target }
                || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } referenced) return false;
            holder = referenced;
        }
        if (Active(holder, baseline.FieldId) is not { } baseField) return false;
        if (baseline.OnFieldId is { } on && Active(module, on) is null) return false;
        // 候選模式：基準要能當候選，型別和候選欄位相同
        return lookup.CandidateFieldId is not { } candidateId
            || Active(source, candidateId) is { } candidate && SameShape(candidate, baseField.Type, baseField.Config);
    }

    private static bool IsOptionOf(Field field, JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.StartsWith("opt_", StringComparison.Ordinal)
        && long.TryParse(text.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && field.Options.Any(o => o.Id == id);

    private static Field? Active(Module module, long fieldId) =>
        module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId && f.Status == FieldStatus.Active);

    private static bool SameShape(Field source, FieldType type, FieldConfig config) =>
        source.Type == type && (type != FieldType.Reference || source.Config.RefTarget?.Key == config.RefTarget?.Key);

    private static string Number(long id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>定義值比較（record 內含清單與 JsonElement，不能用 Equals）。</summary>
    public static bool SameLookup(LookupConfig? a, LookupConfig? b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    public static bool SameScaleFrom(ScaleFromConfig? a, ScaleFromConfig? b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    public static bool SameDefaultChain(List<DefaultChainLink>? a, List<DefaultChainLink>? b) =>
        JsonSerializer.Serialize(a ?? []) == JsonSerializer.Serialize(b ?? []);
}
