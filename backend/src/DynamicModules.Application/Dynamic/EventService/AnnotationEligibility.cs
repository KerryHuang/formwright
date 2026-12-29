using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>一筆資格不符：哪個欄位、原因；<see cref="Intrinsic"/> 為 true 表示原因在欄位本身（型別、所在模組、被誰寫入），不是被別的設定引用。</summary>
public sealed record AnnotationViolation(Module Module, Field Field, MessageRef Reason, bool Intrinsic);

/// <summary>
/// 入帳後仍可補的資格守衛（fl1 §4.3，資料完整性守衛）：標了 <see cref="Domain.ValueObjects.FieldConfig.EditableAfterBooking"/> 的欄位
/// 不能是計算或系統欄位、不能由帶值鎖定、轉換追溯或沖銷寫入，也不能是任何連動（事件、檢查、分錄）、公式、彙總、查表或帶值的輸入。
/// 「註記不進帳」：改它永遠不會讓帳和單對不上，所以不必重寫已產生的連動記錄。
/// 正反兩個方向（先標再引用、先引用再標）與所有存檔路徑（設計器、套件安裝與升版、MCP 設計工具）都用 <see cref="FirstViolationAsync"/> 這一份判定，
/// 由 <see cref="Common.Behaviors.AnnotationGuardBehavior{TReq,TRes}"/> 在設計請求存檔後統一執行；設計器的「可否勾選」查詢用 <see cref="ReasonForAsync"/>。
/// </summary>
public sealed class AnnotationEligibility(
    IModuleRepository modules, IEventRepository events, ICheckRepository checks, ILedgerRepository ledgers,
    ApprovalService.ApprovalEditableFields nonEditable, TraceService.TraceTotalDependencies traces)
{
    /// <summary>引用者：事件、檢查、分錄設定的輸入欄位；公式；彙總、查表、帶值設定。</summary>
    private sealed record World(
        IReadOnlyList<Module> All, IReadOnlyList<(I18nText Name, HashSet<long> Inputs)> Effects, HashSet<long> TraceInputs);

    /// <summary>全系統第一筆資格不符；沒有標記的欄位時只查一次模組清單。</summary>
    public async Task<AnnotationViolation?> FirstViolationAsync(CancellationToken ct)
    {
        var all = await modules.ListWithFieldsAsync(ct);
        var flagged = all.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)
                .Where(f => f.Status == FieldStatus.Active && f.Config.EditableAfterBooking).Select(f => (Module: m, Field: f)))
            .OrderBy(x => x.Field.Id).ToList();
        if (flagged.Count == 0) return null;
        var world = await WorldAsync(all, ct);
        foreach (var (m, f) in flagged)
            if (await ReasonAsync(world, m.Id, f, ct) is { } violation) return violation;
        return null;
    }

    /// <summary>
    /// 設計器詢問（D-11）：這個欄位（新增中的欄位 <paramref name="fieldId"/> 為 null，只看型別與所在模組）能不能勾「入帳後仍可補」；可以回 null。
    /// </summary>
    public async Task<MessageRef?> ReasonForAsync(Module module, long? fieldId, FieldType type, CancellationToken ct)
    {
        var field = fieldId is { } id ? module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) : null;
        field ??= new Field { Id = 0, Type = type };
        if (Intrinsic(module, field) is { } shape) return shape;
        if (fieldId is null) return null;
        var world = await WorldAsync(await modules.ListWithFieldsAsync(ct), ct);
        return (await ReasonAsync(world, module.Id, field, ct))?.Reason;
    }

    private async Task<World> WorldAsync(IReadOnlyList<Module> all, CancellationToken ct)
    {
        var effects = new List<(I18nText, HashSet<long>)>();
        foreach (var e in await events.ListAsync(ct))
            effects.Add((e.NameI18n, EffectReferences.InputsOf(e)));
        foreach (var c in await checks.ListAsync(ct)) effects.Add((c.NameI18n, EffectReferences.Of(c)));
        foreach (var l in await ledgers.ListAsync(ct))
            if (all.FirstOrDefault(m => m.Id == l.ModuleId) is { } owner) effects.Add((owner.NameI18n, EffectReferences.Of(l)));
        // 履約計算的來源（追溯、加總、條件、目標上下限，審查 P1-03）：改它會重算履約並寫回別的記錄
        return new World(all, effects, await traces.FieldIdsAsync(ct));
    }

    private async Task<AnnotationViolation?> ReasonAsync(World world, long moduleId, Field field, CancellationToken ct)
    {
        // 狀態欄位、狀態機要讀完整模組（清單版不含狀態機）
        var module = await modules.GetByIdAsync(moduleId, includeChildren: true, ct);
        if (module is null) return null;
        if (Intrinsic(module, field) is { } shape) return new AnnotationViolation(module, field, shape, true);
        if ((await nonEditable.NonEditableAsync(module, module.Workflow, ct)).Contains(field.Id))
            return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationNonEditable, field.LabelI18n), true);
        // 帶值的參照欄位本身（審查 P1-04）：換了參照會帶出另一筆的值，已記帳時目的欄位又不跟著改，留下新參照配舊快照
        if (field.Config.Fill is { Map.Count: > 0 })
            return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationDrivesFill, field.LabelI18n), false);
        if (world.TraceInputs.Contains(field.Id))
            return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationUsedByTrace, field.LabelI18n), false);
        // 表頭自動轉移的條件與比較欄位（審查 P1-03）：改它會推進或退回狀態
        if (WorkflowService.Auto.AutoTransitionRules.HeaderFieldIds(module).Contains(field.Id))
            return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationUsedByAutoTransition, field.LabelI18n), false);
        foreach (var (name, inputs) in world.Effects)
            if (inputs.Contains(field.Id))
                return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationUsedByEffect, field.LabelI18n, name), false);
        foreach (var other in world.All.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)).Where(f => f.Status == FieldStatus.Active && f.Id != field.Id))
        {
            if (other.Type == FieldType.Formula && FormulaInputs(other).Contains(field.Id))
                return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationUsedByFormula, field.LabelI18n, other.LabelI18n), false);
            if (ValueInputs(other).Contains(field.Id))
                return new AnnotationViolation(module, field, MessageRef.Of(MessageText.AnnotationUsedByValue, field.LabelI18n, other.LabelI18n), false);
        }
        return null;
    }

    /// <summary>欄位本身的資格（第 1 條與「只收表頭」）：明細模組、計算或系統欄位（公式、彙總、自動編號、狀態、履約、附件）。</summary>
    private static MessageRef? Intrinsic(Module module, Field field)
    {
        if (ModuleRelations.IsDetail(module)) return MessageRef.Of(MessageText.AnnotationHeaderOnly);
        if (field.Type is FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment
            || field.Id != 0 && field.Id == module.Workflow?.StatusFieldId || field.Config.TraceTotal is not null)
            return MessageRef.Of(MessageText.AnnotationComputed, field.LabelI18n);
        return null;
    }

    /// <summary>公式引用的欄位（含明細公式以 $parent 引用的表頭欄位）。</summary>
    internal static HashSet<long> FormulaInputs(Field f) =>
        [.. FormulaReferences.FieldIds(f.Config.Formula), .. FormulaReferences.ParentFieldIds(f.Config.Formula)];

    /// <summary>彙總、帶值、查表、帶值鏈、位數來源、每單位價格、帶入使用者部門、容許比例、追溯推得、表頭預設：拿來算出或帶出別的值的來源欄位。</summary>
    internal static HashSet<long> ValueInputs(Field f)
    {
        var ids = new HashSet<long>();
        var c = f.Config;
        if (f.Type == FieldType.Rollup) ids.UnionWith(ModuleRelations.RollupRefsOf(f));
        if (c.ParentDefaultFieldId is { } parent) ids.Add(parent);
        foreach (var m in c.Fill?.Map ?? [])
        {
            ids.Add(m.From);
            if (m.Convert?.Multiply is { } mul) ids.Add(mul.FieldId);
            if (m.Convert?.Divide is { } div) ids.Add(div.FieldId);
        }
        foreach (var link in c.DefaultChain ?? []) ids.UnionWith(link.FieldIds());
        if (c.Lookup is { } lookup) ids.UnionWith(lookup.FieldIds());
        if (c.ScaleFrom is { } scale) ids.UnionWith(scale.FieldIds());
        if (c.PerUnitOfFieldId is { } unit) ids.Add(unit);
        if (c.FromUser is { } from) ids.Add(from.FieldId);
        if (c.ToleranceFieldId is { } tolerance) ids.Add(tolerance);
        foreach (var d in c.Derive ?? []) ids.Add(d.From);
        return ids;
    }
}
