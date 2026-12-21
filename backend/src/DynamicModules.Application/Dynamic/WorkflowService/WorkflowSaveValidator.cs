using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkflowService;

/// <summary>
/// 存狀態機會回 400 的驗證（SaveWorkflow）：結構（狀態、轉移、群組、數量上限）與簽核（入口約束、事件交叉檢查）。
/// 唯讀，設計器指令與升級預覽呼叫同一份（套件更新設計 T47），不複製條件。
/// </summary>
public sealed class WorkflowSaveValidator(
    IPermissionRepository permissions, IApprovalFlowRepository flows, IEventRepository events, IPolicyReader policies, RequestLocale requestLocale,
    IRecordRepository records)
{
    /// <summary>
    /// 取消類狀態的結構規則（pb1 設計 D-04）：取消類必須同時唯讀、不能是起始狀態。設計器存檔與套件驗證（<c>AppPackageValidator.V13</c>）共用這一份，
    /// 回傳違反的（錯誤位置, 訊息鍵）：位置是設計器的欄位名（states、initialOptionId）。
    /// </summary>
    public static IReadOnlyList<(string At, string Key)> CancelledRuleErrors(IEnumerable<(bool ReadOnly, bool Cancelled, bool Initial)> states)
    {
        var list = states.ToList();
        var errors = new List<(string, string)>();
        if (list.Any(s => s.Cancelled && !s.ReadOnly)) errors.Add(("states", MessageText.WorkflowCancelledNotReadOnly));
        if (list.Any(s => s.Cancelled && s.Initial)) errors.Add(("initialOptionId", MessageText.WorkflowInitialCancelled));
        return errors;
    }

    /// <summary>
    /// 變更狀態的結構規則（s2f 設計 §4.1）：必須可編輯；不能是起始、唯讀、取消類、鎖定下游；不能用在自動轉移；
    /// 至少一條從一般狀態（非唯讀、非取消類、非變更狀態）進入、至少一條回到一般狀態。一個狀態機可以有多個變更狀態，各自判斷。
    /// 設計器存檔與套件驗證（<c>AppPackageValidator.V18</c>）共用這一份，回傳違反的（訊息鍵, 狀態選項 Id）。
    /// </summary>
    public static List<(string MessageKey, long OptionId)> AmendingRuleErrors(
        IReadOnlyList<WorkflowState> states, IReadOnlyList<WorkflowTransition> transitions, long initialOptionId)
    {
        var errors = new List<(string, long)>();
        var byId = states.GroupBy(s => s.OptionId).ToDictionary(g => g.Key, g => g.First());
        bool Normal(long id) => byId.TryGetValue(id, out var s) && !s.ReadOnly && !s.Cancelled && s.Amending is null;
        foreach (var s in states.Where(s => s.Amending is not null))
        {
            var id = s.OptionId;
            if (!s.Editable) errors.Add((MessageText.WorkflowAmendingNotEditable, id));
            if (id == initialOptionId) errors.Add((MessageText.WorkflowAmendingInitial, id));
            if (s.ReadOnly || s.Cancelled || s.LocksDownstream) errors.Add((MessageText.WorkflowAmendingFlagConflict, id));
            if (transitions.Any(t => t.Auto is not null && (t.From == id || t.To == id))) errors.Add((MessageText.WorkflowAmendingAuto, id));
            if (!transitions.Any(t => t.Auto is null && t.To == id && Normal(t.From))) errors.Add((MessageText.WorkflowAmendingNoEntry, id));
            if (!transitions.Any(t => t.Auto is null && t.From == id && Normal(t.To))) errors.Add((MessageText.WorkflowAmendingNoExit, id));
        }
        return errors;
    }

    /// <summary>
    /// 可修改群組的結構規則（gr1 設計 §5.2）：唯讀狀態（含取消類、鎖定下游，它們必須唯讀）不能設；群組要存在、不重複；
    /// 空清單只在 <paramref name="allowEmpty"/>（積木包開啟、升級時群組都沒對應）時可以。回傳違反的（訊息鍵, 狀態選項 Id）。
    /// </summary>
    public static List<(string MessageKey, long OptionId)> EditGroupErrors(IEnumerable<WorkflowState> states, IReadOnlySet<long> groupIds, bool allowEmpty)
    {
        var errors = new List<(string, long)>();
        foreach (var s in states.Where(s => s.EditGroupIds is not null))
        {
            var groups = s.EditGroupIds!;
            if (s.ReadOnly || s.Cancelled || s.LocksDownstream) errors.Add((MessageText.WorkflowEditGroupsReadOnly, s.OptionId));
            else if (groups.Count == 0 && !allowEmpty) errors.Add((MessageText.WorkflowEditGroupsEmpty, s.OptionId));
            else if (groups.Distinct().Count() != groups.Count || groups.Any(g => !groupIds.Contains(g)))
                errors.Add((MessageText.WorkflowEditGroupsInvalid, s.OptionId));
        }
        return errors;
    }

    /// <summary>
    /// 開啟時變更旗標的有效值（s2f §4.1）：進出轉移因群組都沒對應而略過後，沒有入口或出口的變更狀態選項 Id。
    /// AppFlowInstaller 拿掉這些旗標、UpgradeItems 比對時照同一份算，平台自行拿掉的旗標不會被當成客戶修改。
    /// </summary>
    public static HashSet<long> AmendingWithoutPath(IReadOnlyList<WorkflowState> states, IReadOnlyList<WorkflowTransition> transitions, long initialOptionId)
    {
        var amending = states.Where(s => s.Amending is not null).Select(s => s.OptionId).ToHashSet();
        return AmendingRuleErrors(states, transitions, initialOptionId)
            .Where(e => e.MessageKey is MessageText.WorkflowAmendingNoEntry or MessageText.WorkflowAmendingNoExit && amending.Contains(e.OptionId))
            .Select(e => e.OptionId).ToHashSet();
    }

    /// <summary>
    /// 狀態已有記錄時不能改取消類旗標（pb1 設計 D-05）：未刪除記錄裡，「在現有狀態機是取消類」與「在候選狀態機是取消類」不同的筆數。
    /// 開、關取消類，移除取消類狀態、換狀態欄位、刪掉或新建狀態機都照這個比法；candidate 為 null 代表沒有狀態機。
    /// <paramref name="states"/> 是呼叫端已讀好的「記錄 → 現有狀態」（升級預覽按模組快取），狀態欄位沒換時才用得上；null 時自己讀。
    /// </summary>
    public async Task<int> CancelledFlipRecordsAsync(Module module, Workflow? candidate, IReadOnlyList<long?>? states, CancellationToken ct)
    {
        var old = module.Workflow;
        if (old?.States.Any(s => s.Cancelled) != true && candidate?.States.Any(s => s.Cancelled) != true) return 0;
        if (old is not null && candidate is not null && candidate.StatusFieldId == old.StatusFieldId && states is not null)
            return states.Count(s => old.IsCancelledState(s) != candidate.IsCancelledState(s));
        return (await records.ListLiveValuesAsync(module.Id, ct)).Select(r => RecordValueProcessor.Parse(r.ValuesJson))
            .Count(v => (old?.IsCancelled(v) == true) != (candidate?.IsCancelled(v) == true));
    }

    /// <param name="pendingOptions">預覽用：還沒建立的新狀態選項（臨時負數 id，T58），當成狀態欄位啟用中的選項。</param>
    /// <param name="fromPackage">
    /// 積木包開啟與升級：可修改群組的空清單是群組都沒對應的結果（gr1 設計 §5.4），照存；設計器送空清單是 400（§5.2）。只供內部使用。
    /// </param>
    public async Task<ServiceResult?> StructureErrorsAsync(Module module, WorkflowInput input, IReadOnlySet<long>? pendingOptions, CancellationToken ct,
        bool fromPackage = false)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        void Err(string key, string message) => errors.TryAdd(key, [MessageRef.Literal(message)]);

        if (module.Kind != ModuleKind.Standalone || ModuleRelations.IsDetail(module))
            Err("moduleKey", WorkflowMessages.ModuleKind);

        var status = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == input.StatusFieldId);
        if (status is not { Status: FieldStatus.Active, Type: FieldType.Enum })
            Err("statusFieldId", WorkflowMessages.StatusField);
        else if (status.Config.ReadOnly)
            Err("statusFieldId", WorkflowMessages.StatusFieldReadOnly);

        var optionIds = status?.Options.Where(o => o.Active).Select(o => o.Id).ToHashSet() ?? [];
        optionIds.UnionWith(pendingOptions ?? new HashSet<long>());
        var states = input.States ?? [];
        var transitions = input.Transitions ?? [];
        // 數量上限（A16）：調低後既有流程照常可改，只有這次比原本多才擋（政策設計 §3.5）
        var maxStates = await policies.IntAsync(PolicyCatalog.DesignMaxWorkflowStates, null, ct);
        var maxTransitions = await policies.IntAsync(PolicyCatalog.DesignMaxWorkflowTransitions, null, ct);
        var oldStates = module.Workflow?.States.Count ?? 0;
        var oldTransitions = module.Workflow?.Transitions.Count ?? 0;
        if (states.Count == 0 || (states.Count > maxStates && states.Count > oldStates)
            || states.Select(s => s.OptionId).Distinct().Count() != states.Count
            || states.Any(s => !optionIds.Contains(s.OptionId)))
            Err("states", WorkflowMessages.States(maxStates));
        var stateIds = states.Select(s => s.OptionId).ToHashSet();
        if (!stateIds.Contains(input.InitialOptionId)) Err("initialOptionId", WorkflowMessages.InitialNotListed);
        foreach (var (at, key) in CancelledRuleErrors(states.Select(s => (s.ReadOnly, s.Cancelled, s.OptionId == input.InitialOptionId))))
            errors.TryAdd(at, [MessageRef.Of(key)]);
        foreach (var (key, id) in AmendingRuleErrors(states, transitions, input.InitialOptionId))
            errors.TryAdd($"states[{id}]", [MessageRef.Of(key, (object?)status?.Options.FirstOrDefault(o => o.Id == id)?.LabelI18n ?? id.ToString())]);

        var groupIds = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
        foreach (var (key, id) in EditGroupErrors(states, groupIds, fromPackage))
            errors.TryAdd($"states[{id}]", [MessageRef.Of(key)]);
        if (transitions.Count > maxTransitions && transitions.Count > oldTransitions)
            errors.TryAdd("transitions", [WorkflowMessages.TooManyTransitions(maxTransitions)]);
        else if (transitions.Any(t => t.From == t.To || !stateIds.Contains(t.From) || !stateIds.Contains(t.To))
            || transitions.Select(t => (t.From, t.To)).Distinct().Count() != transitions.Count
            || transitions.Any(t => t.GroupIds is null || t.GroupIds.Any(g => !groupIds.Contains(g))))
            Err("transitions", WorkflowMessages.Transitions);
        return errors.Count > 0 ? ServiceResult.Invalid(errors) : null;
    }

    /// <summary>
    /// 簽核的入口約束與事件交叉檢查（簽核設計 §5.2、§5.3）；沒有需簽核轉移時不查資料庫、一律通過。
    /// <paramref name="flowsOverride"/> 是預覽用的流程清單（現況加上這次新增或改了目標的流程，T58），null 時讀資料庫目前的版本。
    /// </summary>
    public async Task<ServiceResult?> ApprovalErrorsAsync(
        Module module, Workflow candidate, IReadOnlyList<FlowState>? flowsOverride, CancellationToken ct)
    {
        if (!candidate.Transitions.Any(t => t.Approval is { Required: true })) return null;
        if (candidate.Transitions.Any(t => t.Approval is { NoMatch: not (ApprovalNoMatch.Block or ApprovalNoMatch.Direct) }))
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["transitions"] = [WorkflowMessages.NoMatchInvalid] });

        var errors = ApprovalConstraints.Validate(module, candidate, flowsOverride ?? await flows.ListCurrentByModuleAsync(module.Id, ct), requestLocale.Current);
        var labels = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == candidate.StatusFieldId)?.Options
            .ToDictionary(o => o.Id, o => o.LabelI18n.Resolve(requestLocale.Current)) ?? [];
        var active = (await events.ListAsync(ct)).Where(e => e.Active);
        foreach (var (key, to) in ApprovalEventCrossCheck.Find(module, candidate, active))
            errors.TryAdd($"events[{key}]", [ApprovalMessages.EventPushes(key, labels.GetValueOrDefault(to) ?? to.ToString())]);
        return errors.Count > 0 ? ServiceResult.Invalid(errors) : null;
    }
}
