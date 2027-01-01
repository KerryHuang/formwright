using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Application.Dynamic.TaskRuleService;

/// <summary>
/// 手動套用的規則：啟用中、觸發方式是 manual、沒有應用程式或應用程式開啟中、沒有被系統自動暫停（維運設計 §17.2.7）。不保留跨呼叫的狀態。
/// </summary>
public sealed class ManualTaskRules(ITaskRuleRepository rules, ITaskRepository tasks, IAppRepository apps, IModuleRepository modules,
    FieldTypeRegistry registry, IBusinessTime time, TaskRuleHealthGate gate)
{
    public async Task<List<TaskRule>> ListUsableAsync(long moduleId, CancellationToken ct)
    {
        var list = (await rules.ListActiveByModuleAsync(moduleId, ct)).Where(r => r.Trigger.On == "manual").ToList();
        if (list.Count == 0) return list;
        var health = await gate.LoadAsync(list.Select(r => r.Id).ToList(), ct);
        list = list.Where(r => !TaskRuleHealthGate.IsPaused(health, r.Id)).ToList();
        if (!list.Any(r => r.AppId is not null)) return list;
        var open = (await apps.ListAsync(ct)).Where(a => a.Status == AppStatus.Open).Select(a => a.Id).ToHashSet();
        return list.Where(r => r.AppId is not { } appId || open.Contains(appId)).ToList();
    }

    public bool Applicable(TaskRule rule, Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlySet<string> userIds) =>
        TaskConditions.Holds(rule.WhenJson, module, values, registry, time.Today, userIds);

    /// <summary>
    /// Applied：once 已套用過；PreviousOpen：everyTime 還有未完成的任務；Applicable：規則條件成立。
    /// 規則或任何一個任務範本的條件用到讀者看不到的欄位時一律當不成立（vg1 設計 §5.4）：可不可按、產生了哪幾項任務都會透露看不到的值。
    /// </summary>
    public async Task<IReadOnlyList<ManualRuleResponse>> ListAsync(Module module, VisibleRecord record, CancellationToken ct)
    {
        if (!module.TasksEnabled) return [];
        var usable = await ListUsableAsync(module.Id, ct);
        if (usable.Count == 0) return [];
        var values = record.VisibleValues;
        var userIds = await modules.ListUserIdsAsync(ct);
        var result = new List<ManualRuleResponse>(usable.Count);
        foreach (var rule in usable)
        {
            var latest = await rules.GetLatestOccurrenceAsync(rule.Id, record.Id, ct);
            var previousOpen = rule.Repeat == TaskRuleRepeat.EveryTime && await tasks.AnyOpenByRuleAndRecordAsync(rule.Id, record.Id, ct);
            result.Add(new ManualRuleResponse(rule.Key, rule.NameI18n, rule.Repeat,
                rule.Repeat == TaskRuleRepeat.Once && latest is not null, ConditionVisible(rule, module, record) && Applicable(rule, module, values, userIds), previousOpen));
        }
        return result;
    }

    /// <summary>規則與每個任務範本的條件用到的欄位讀者都看得到；條件讀不出來當看不到。</summary>
    internal static bool ConditionVisible(TaskRule rule, Module module, VisibleRecord record) =>
        rule.Tasks.Select(t => t.WhenJson).Append(rule.WhenJson).All(when => ConditionVisible(when, module, record));

    private static bool ConditionVisible(string? whenJson, Module module, VisibleRecord record)
    {
        if (string.IsNullOrWhiteSpace(whenJson)) return true;
        try
        {
            using var when = JsonDocument.Parse(whenJson);
            var used = Domain.Rules.RuleReferences.ConditionFieldIdsOf(when.RootElement);
            return module.Blocks.SelectMany(b => b.Fields).Where(f => used.Contains(f.Id)).All(record.CanSee);
        }
        catch (JsonException) { return false; }
    }
}

/// <summary>
/// 看不到記錄 404；模組不可寫 409；模組未啟用任務 409；規則不存在、停用、不是 manual、應用程式已關閉 404；條件不符 409；
/// once 已套用、everyTime 上一輪未完成 409；其餘產生下一批（第一次是 1）。同時送出時由唯一索引擋下第二次。
/// </summary>
public class ApplyTaskRuleHandler(
    TaskAccess access, ManualTaskRules manual, ITaskRuleRepository rules, ITaskRepository tasks, IModuleRepository modules,
    IPermissionRepository permissions, TaskRuleApplier applier, TaskWriter writer, TaskSupport support, IDatabaseErrors errors, TaskRuleHealthGate gate,
    IRecordRepository records, Common.Security.IDynamicAccessGuard guard)
    : IRequestHandler<ApplyTaskRuleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ApplyTaskRuleRequest request, CancellationToken ct)
    {
        var target = await access.ForRecordAsync(request.RecordId, ct);
        if (target is null) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        if (!target.CanAdd) return ServiceResult.Conflict(Common.Security.ModuleGate.ClosedMessage);
        if (!target.Module.TasksEnabled) return ServiceResult.Conflict(MessageRef.Of(MessageText.TasksDisabled));
        var rule = (await manual.ListUsableAsync(target.Module.Id, ct)).FirstOrDefault(r => r.Key == request.RuleKey);
        if (rule is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.TaskRuleNotFound));

        // 規則或任務範本的條件看不到就一律拒絕，和清單的「不能套用」一致：照真實值放行的話，成敗差異就能反推條件（vg1 設計 T-12）
        if (!ManualTaskRules.ConditionVisible(rule, target.Module, target.Record)) return ServiceResult.Conflict(MessageRef.Of(MessageText.TaskRuleNotApplicable));
        // 套用與否、任務內容照真實值（執行端）；和守門同樣只採帶範圍那次查詢讀到的（#539）
        if (await RecordReadGate.ReadAsync(request.RecordId, records, modules, guard, ct) is not { } source) return ServiceResult.NotFound(RecordMapper.RecordNotFound);
        var values = RecordValueProcessor.Parse(source.Record.ValuesJson);
        var userIds = await modules.ListUserIdsAsync(ct);
        if (!manual.Applicable(rule, target.Module, values, userIds)) return ServiceResult.Conflict(MessageRef.Of(MessageText.TaskRuleNotApplicable));
        var latest = await rules.GetLatestOccurrenceAsync(rule.Id, target.Record.Id, ct);
        if (rule.Repeat == TaskRuleRepeat.Once && latest is not null) return ServiceResult.Conflict(MessageRef.Of(MessageText.TaskRuleApplied));
        if (rule.Repeat == TaskRuleRepeat.EveryTime && await tasks.AnyOpenByRuleAndRecordAsync(rule.Id, target.Record.Id, ct))
            return ServiceResult.Conflict(MessageRef.Of(MessageText.TaskRulePreviousOpen));

        var activeUsers = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        // 手動套用的失敗同樣計入自動暫停（維運設計 §17.2.7）：評估時間、例外標記、在途登記與成功的 reset 都照 TaskRuleStage
        var health = await gate.LoadAsync([rule.Id], ct);
        if (await gate.BeginAsync(health, rule.Id, ct) is not { } evaluated) return ServiceResult.NotFound(MessageRef.Of(MessageText.TaskRuleNotFound));
        try
        {
            gate.Inject(rule);
            await applier.GenerateAsync(rule, target.Module, target.Record.Id, (latest ?? 0) + 1, source.Record.Title, values, activeUsers, userIds, ct);
        }
        catch (Exception e) when (gate.OnFailure(e, rule.Id, evaluated)) { throw; }
        await gate.OnSuccessAsync(health, rule.Id, evaluated, ct);
        try
        {
            await writer.FlushAsync(ct);
        }
        catch (DbUpdateException e) when (errors.IsUniqueViolation(e))
        {
            return ServiceResult.Conflict(MessageRef.Of(MessageText.TaskRuleAlreadyRun));
        }
        return ServiceResult.Success(await support.RecordTasksAsync(target, ct));
    }
}
