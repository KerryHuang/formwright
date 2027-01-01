using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.WorkCalendarService;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ImportService;

/// <summary>匯入者對這個模組的修改權與能做的轉移，整份檔案只取一次；沒有修改權、或看不到狀態時 <see cref="Perms"/> 是 null。</summary>
public sealed record ImportStatusAccess(EffectivePermissions? Perms, IReadOnlyCollection<WorkflowTransition> Permitted);

/// <summary>兩步的規劃：<paramref name="First"/> 是建立時送的欄位，<paramref name="Later"/> 是建立時存不進去、留到轉移時一起送的欄位，<paramref name="Values"/> 是兩步合併後的值。</summary>
public sealed record ImportStatusSteps(
    Dictionary<string, JsonElement?> First, Dictionary<string, JsonElement?> Later, Dictionary<string, JsonElement?> Values, Dictionary<string, string[]> Errors, ServiceResult? Denied);

/// <summary>
/// 狀態欄填了初始以外的狀態時的規劃（匯入設計 §5.4）：先以初始狀態建立，再轉移一次。這裡只驗證、不寫入，
/// 用的是存檔那一套驗證；錯誤只提使用者看得到、寫得進去的欄位。
/// </summary>
public sealed class ImportStatusPlanner(
    IDynamicAccessGuard guard, WorkflowEnforcer workflow, RecordCreator creator, UpdateInputFill inputFill, ReferenceValidator refs, LookupCandidateCheck candidates,
    ScaleFromResolver scales, ScaleFromCheck scaleCheck, IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time, FormulaEnvSource envs, RequestLocale locale, IMessageCatalog messages)
{
    public async Task<ImportStatusAccess> AccessAsync(Module module, CancellationToken ct) =>
        // 轉移的結果會說出記錄停在哪個狀態，所以要看得到狀態；逐筆的讀取範圍要記錄存在才算得出來，留到確認時驗
        (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions is { } read && StatusField(module) is { } status && read.CanSee(status)
        && (await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions is { } perms
            ? new ImportStatusAccess(perms, await workflow.PermittedTransitionsAsync(module, perms, ct) ?? [])
            : new ImportStatusAccess(null, []);

    /// <summary>從初始狀態直接轉到 <paramref name="to"/> 行不行；行回 null。</summary>
    public static MessageRef? Reject(Module module, ImportStatusAccess access, long to)
    {
        var wf = module.Workflow!;
        if (access.Perms is null) return MessageRef.Of(MessageText.WorkflowNotPermitted);
        if (wf.AutoPairOf(wf.InitialOptionId, to) is not null || wf.Find(wf.InitialOptionId, to) is not { } transition)
            return MessageRef.Of(MessageText.ImportTransitionNotDirect, StateName(module, wf.InitialOptionId));
        if (!access.Permitted.Any(t => t.From == transition.From && t.To == to)) return MessageRef.Of(MessageText.WorkflowNotPermitted);
        if (transition.Approval is { Required: true }) return MessageRef.Of(MessageText.ImportTransitionNeedsApproval, StateName(module, to));
        // 變更原因是存檔時另外問的，檔案裡沒有地方填
        return wf.AmendingOf(to) is { ReasonRequired: true } ? MessageRef.Of(MessageText.ImportTransitionNeedsReason, StateName(module, to)) : null;
    }

    public static object StateName(Module module, long option) =>
        (object?)StatusField(module)?.Options.FirstOrDefault(o => o.Id == option)?.LabelI18n ?? $"#{option}";

    public static Field? StatusField(Module module) =>
        module.Workflow is { } wf ? module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) : null;

    /// <param name="input">檔案有填的格子（不含狀態）。</param>
    public async Task<ImportStatusSteps> PlanAsync(
        Module module, EffectivePermissions perms, ImportStatusAccess access, Dictionary<string, JsonElement?> input, long to, CancellationToken ct)
    {
        var edit = access.Perms!;
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Key);
        string[] NotStored() => [messages.Get(locale.Current, MessageText.ImportCellNotWritable)];

        var (values, errors, denied) = await creator.ValidateAsync(module, perms, input, null, ct);
        if (denied is not null) return new ImportStatusSteps(input, [], values, errors, denied);
        // 建立時存不進去的格子留到轉移時再送：驗證不過，或輸入被丟掉
        var later = input.Where(kv => errors.ContainsKey(kv.Key) || values.GetValueOrDefault(kv.Key) is null).ToDictionary(kv => kv.Key, kv => kv.Value);
        var first = input.Where(kv => !later.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var original = errors;
        if (later.Count > 0)
        {
            (values, errors, denied) = await creator.ValidateAsync(module, perms, first, null, ct);
            if (denied is not null) return new ImportStatusSteps(first, later, values, errors, denied);
            // 扣下那一格就建立不了（例：初始狀態就必填）：報那一格原本的錯誤，不報「必填」
            foreach (var key in later.Keys.Where(errors.ContainsKey).ToList()) errors[key] = original.GetValueOrDefault(key) ?? NotStored();
        }
        // 有填的格子必定存進去，否則報錯：值還在但被系統換掉的，轉移那一步也改不回來
        foreach (var key in first.Keys)
            if (!errors.ContainsKey(key) && !Stored(fields[key], first[key], values.GetValueOrDefault(key))) errors[key] = NotStored();

        var second = await SecondAsync(module, edit, values, later, first.Keys.ToHashSet(), to, ct);
        if (second.Denied is not null) return new ImportStatusSteps(first, later, values, errors, second.Denied);
        foreach (var (key, error) in second.Errors)
            errors[key] = errors.TryGetValue(key, out var known) ? [.. known.Union(error)] : error;
        foreach (var key in later.Keys.Where(k => !errors.ContainsKey(k)))
            if (!second.Writable(fields[key])) errors[key] = original.GetValueOrDefault(key) ?? NotStored();
            else if (!Stored(fields[key], later[key], second.Values.GetValueOrDefault(key))) errors[key] = NotStored();
        // 建立時存好的格子，轉移那一步也不能被帶值換掉
        foreach (var key in first.Keys.Where(k => !errors.ContainsKey(k) && !Stored(fields[k], first[k], second.Values.GetValueOrDefault(k))).ToList()) errors[key] = NotStored();
        return new ImportStatusSteps(first, later, second.Values, errors, null);
    }

    /// <summary>檔案填的值存進去了沒有：送出的值照欄位型別正規化後（例：小數位數）要和存的相同。</summary>
    public bool Stored(Field field, JsonElement? sent, JsonElement? stored)
    {
        if (sent is not { } value) return true;
        var options = field.Options.Select(o => o.Id).ToHashSet();
        var key = ReferenceHandler.KeyOf(value);
        var result = registry.Get(field.Type).Normalize(value, field, new FieldTypeContext(options, options, field.Options.ToDictionary(o => o.Id, o => o.Sequence), null,
            value.ValueKind == JsonValueKind.String ? new HashSet<string> { value.GetString()! } : new HashSet<string>(),
            key is null ? null : new HashSet<string> { key }));
        return EventFactLock.Same(result.IsValid ? result.Value : value, stored);
    }

    /// <summary>轉移那一步：以建立後的值加上狀態與留下的欄位，跑和存檔同一套帶值與驗證。<paramref name="kept"/> 是建立時已經存下的檔案欄位，帶值不蓋掉它們。</summary>
    private async Task<(Dictionary<string, JsonElement?> Values, Dictionary<string, string[]> Errors, Func<Field, bool> Writable, ServiceResult? Denied)> SecondAsync(
        Module module, EffectivePermissions perms, Dictionary<string, JsonElement?> previous, Dictionary<string, JsonElement?> later, IReadOnlySet<string> kept, long to, CancellationToken ct)
    {
        var wf = module.Workflow!;
        var input = new Dictionary<string, JsonElement?>(later) { [wf.StatusFieldKey] = JsonSerializer.SerializeToElement($"opt_{to}") };
        var userIds = await modules.ListUserIdsAsync(ct);
        IReadOnlySet<string>? along = null;
        if (wf.IsLocked(previous))
        {
            // 初始狀態就是唯讀：只有隨這次轉移才必填、而且使用者自己寫得進去的欄位能一起送（同修改記錄的判斷）
            var required = EventFactLock.RequiredByStatusChange(module, previous, input, registry, userIds, time.Today);
            var own = RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today, required);
            along = module.Blocks.SelectMany(b => b.Fields).Where(f => required.Contains(f.Key) && !perms.Frozen.ContainsKey(f.Id) && own(f)).Select(f => f.Key).ToHashSet();
        }
        var writable = RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today, along);
        if (StatusField(module) is not { } status || !writable(status))
            return (previous, new Dictionary<string, string[]> { [wf.StatusFieldKey] = [messages.Get(locale.Current, MessageText.WorkflowNotPermitted)] }, writable, null);
        // 匯入者自己看錯誤，和他直接存檔時相同
        var reader = ErrorReader.Fixed(perms);
        var filled = await inputFill.ApplyAsync(module, null, input, previous, perms, userIds, along, reader, ct, manualKeys: later.Keys.ToHashSet(), keptKeys: kept);
        if (filled.Failure is { } failure)
            return (previous, failure.ErrorsIn(messages, locale.Current).ToDictionary(e => e.Key, e => e.Value), writable, failure.IsInvalid ? null : failure);
        var merged = new Dictionary<string, JsonElement?>(previous);
        foreach (var (key, value) in filled.Input) merged[key] = value;
        var (values, errors) = RecordValueProcessor.Process(module, filled.Input, previous, userIds, registry, perms,
            new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, await envs.ForAsync(module, ct)), filled.ValidRefKeys,
            systemKeys: filled.SystemKeys, scaleOverrides: await scales.FormulaOverridesAsync(module, merged, null, ct), requiredAnyway: filled.Picked.SkippedKeys, alongStatus: along);
        await refs.AddParentErrorsAsync(module, values, previous, reader, null, errors, ct);
        await candidates.AddErrorsAsync(module, values, previous, reader, null, null, null, null, errors, ct);
        await scaleCheck.AddErrorsAsync(module, values, previous, reader, null, null, errors, ct);
        return (values, errors, writable, null);
    }
}
