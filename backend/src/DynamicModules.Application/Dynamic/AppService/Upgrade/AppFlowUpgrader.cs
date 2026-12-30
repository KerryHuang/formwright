using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.PrintService;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using static DynamicModules.Application.Dynamic.AppService.Upgrade.UpgradeClassifier;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 套用升級的第 8 步（套件更新設計 §9.6.1、§9.6.2）：狀態機、分錄、事件、檢查、簽核流程、轉換、列印範本、任務規則。
/// 順序照 T31：狀態機第一趟 → 分錄 → 事件 → 檢查 → 簽核流程 → 狀態機第二趟 → 轉換 → 列印範本（→ 報表 → 任務規則，由呼叫端排），
/// 每個階段先新增、再修改，讓修改引用得到同階段的新物件。新物件走 <see cref="AppFlowInstaller"/> 的逐階段入口（嚴格模式，T45）；
/// 修改以比對模式匯出的現況為底，換上要寫的屬性（客戶改的保留），代號換成 id 後以 Key 送 Update*（T29）。
/// 狀態機以資料庫現有的 Workflow 為底，只把勾選的狀態、轉移換成 id 合進去，一個模組每一趟只存一次（T29、T44）。
/// 第一趟保留現況每條轉移的需簽核原樣；這次才加上需簽核、而目標上還沒有流程的，等流程建好再於第二趟補上（T31、複核 R1）。
/// </summary>
public sealed class AppFlowUpgrader(
    ISender sender, IModuleRepository modules, IApprovalFlowRepository flows, IConversionRepository conversions, AppFlowInstaller installer,
    RequestLocale requestLocale, IMessageCatalog messages)
{
    private string Warning(MessageRef message) => message.Resolve(messages, requestLocale.Current);

    public async Task<ServiceResult?> ApplyAsync(
        List<UpgradeItemResponse> chosen, AppUpgradePreviewer.CompareContext ctx, TemplateIdMap ids, IReadOnlyDictionary<string, long> groupIds,
        IReadOnlySet<string> newModules, LocaleContext lc, List<string> warnings, CancellationToken ct)
    {
        var n = ctx.New;
        var picked = chosen.Where(i => i.Section is "workflows" or "approvalFlows" or "ledgers" or "events" or "checks" or "conversions" or "printTemplates").ToList();
        var newModuleWorkflows = n.Workflows.Where(w => newModules.Contains(w.Module)).ToList();
        // 新模組的分錄設定隨模組一起裝、不另列（§9.6.2 分錄）
        var newModuleLedgers = n.Ledgers.Where(l => newModules.Contains(l.Module)).ToList();
        // 既有狀態機的新轉移、群組全部對到略過：同開啟的 fail closed 不建（預覽不列），套用時在 warnings 說明（A65、#98 S4）。
        // 這次才有狀態機的模組由下面存檔那一趟警告
        foreach (var w in n.Workflows.Where(w => !newModules.Contains(w.Module) && ctx.C.ContainsKey($"workflow:{w.Module}")))
            warnings.AddRange(w.Transitions
                .Where(t => AppFlowInstaller.TransitionSkipped(t, groupIds.ContainsKey) && !ctx.C.ContainsKey($"transition:{w.Module}:{t.From}>{t.To}"))
                .Select(t => Warning(AppMessages.TransitionSkippedAll(w.Module, t.From, t.To))));
        if (picked.Count == 0 && newModuleWorkflows.Count == 0 && newModuleLedgers.Count == 0) return null;
        bool IsNew(UpgradeItemResponse i) => !ctx.C.ContainsKey(i.Id);
        HashSet<string> NewCodes(string section) =>
            picked.Where(i => i.Section == section && IsNew(i)).Select(i => i.Id[(i.Id.IndexOf(':') + 1)..]).ToHashSet(StringComparer.Ordinal);
        List<UpgradeItemResponse> Modified(string section) => picked.Where(i => i.Section == section && !IsNew(i)).ToList();
        var lookups = AppReportCodec.LookupsOf(n, ids, groupIds);

        // 1. 狀態機第一趟：新模組（照開啟）、既有模組（以現況為底）
        var (failure, passes) = await installer.SaveWorkflowsAsync(n with { Workflows = newModuleWorkflows }, ids, groupIds, warnings, strict: true, ct);
        if (failure is not null) return failure;
        var deferred = new Dictionary<string, List<(long From, long To, TransitionApproval Approval)>>(StringComparer.Ordinal);
        foreach (var group in picked.Where(i => i.Section == "workflows" && !newModules.Contains(i.Module!)).GroupBy(i => i.Module!))
        {
            if ((failure = await SaveExistingAsync(group.Key, group.ToList(), n, ids, groupIds, deferred, warnings, ct)) is not null) return failure;
        }

        // 2. 分錄：佔用（s2g4 C-06）要等被佔用的餘額先存好——修改的非佔用分錄 → 新分錄（自己排佔用在後）→ 修改的佔用分錄
        var newLedgers = NewCodes("ledgers");
        var modifiedLedgers = Modified("ledgers")
            .Select(item => (item, merged: Merge(item, ctx.Current.Ledgers.First(l => l.Module == item.Module), n.Ledgers.First(l => l.Module == item.Module))))
            .ToList();
        async Task<ServiceResult?> SaveModifiedAsync(bool allocation)
        {
            foreach (var (item, merged) in modifiedLedgers.Where(x => x.merged.Allocation is not null == allocation))
            {
                var (input, errors) = AppEffectsCodec.ToInput(merged, lookups);
                if (input is null) return Missing(item.Id, errors);
                if (Fail(await sender.Send(new SaveLedgerRequest(ids.ModuleKeys[merged.Module], input, FromPackage: true), ct), item.Id) is { } failed) return failed;
            }
            return null;
        }
        if ((failure = await SaveModifiedAsync(allocation: false)) is not null) return failure;
        (failure, _) = await installer.InstallLedgersAsync(n with { Ledgers = [.. newModuleLedgers, .. n.Ledgers.Where(l => newLedgers.Contains(l.Module))] },
            ids, warnings, strict: true, ct);
        if (failure is not null) return failure;
        if ((failure = await SaveModifiedAsync(allocation: true)) is not null) return failure;

        // 3. 事件（沖銷別人的排在被沖銷的之後；新增後修改，修改才能改成沖銷這次新增的事件）
        var newEvents = NewCodes("events");
        if ((failure = await installer.InstallEventsAsync(n with { Events = n.Events.Where(e => newEvents.Contains(e.Code)).ToList() },
                ids, new HashSet<string>(), warnings, strict: true, ct, groupIds)) is not null) return failure;
        // 沖銷效果引用同一批修改的事件（例：新版取消事件沖銷過帳事件新加的效果）時，先改被沖銷的那個（s2g5）
        var modifiedEvents = Modified("events");
        var modifiedCodes = modifiedEvents.Select(i => i.Id["event:".Length..]).ToHashSet(StringComparer.Ordinal);
        bool ReversesModified(UpgradeItemResponse i) => n.Events.First(e => e.Code == i.Id["event:".Length..]).Effects
            .Any(fx => fx.Kind == "reverse" && fx.OfEvent is { } of && of != i.Id["event:".Length..] && modifiedCodes.Contains(of));
        foreach (var item in modifiedEvents.OrderBy(i => ReversesModified(i) ? 1 : 0))
        {
            var code = item.Id["event:".Length..];
            var merged = Merge(item, ctx.Current.Events.First(e => e.Code == code), n.Events.First(e => e.Code == code));
            // 通知對象沒有要更新時是現況的，群組用客戶群組自己的代號：照積木包的對應查不到就會被略過，變成不通知任何人（#585）
            var ours = item.Properties.Any(p => p.Key == "amend" && p.Result != CustomerOnly);
            var (input, errors) = AppEffectsCodec.ToInput(merged, ours ? lookups
                : lookups with { GroupId = c => ctx.CurrentGroups.TryGetValue(c, out var id) ? id : null });
            if (input is null) return Missing(item.Id, errors);
            if ((failure = Fail(await sender.Send(new UpdateEventRequest(code, input, FromPackage: true), ct), item.Id)) is not null) return failure;
        }

        // 4. 檢查：設計器指令自動開可篩選、回填索引，notice 併進 warnings
        var newChecks = NewCodes("checks");
        foreach (var c in n.Checks.Where(c => newChecks.Contains(c.Code)))
            if ((failure = await SaveCheckAsync($"check:{c.Code}", c, lookups, isNew: true, warnings, ct)) is not null) return failure;
        foreach (var item in Modified("checks"))
        {
            var code = item.Id["check:".Length..];
            var merged = Merge(item, ctx.Current.Checks.First(c => c.Code == code), n.Checks.First(c => c.Code == code));
            if ((failure = await SaveCheckAsync(item.Id, merged, lookups, isNew: false, warnings, ct)) is not null) return failure;
        }

        // 5. 簽核流程：先新增（依模組、目標、優先序，同開啟），再修改（以現況為底、群組在 id 層合併，T44）
        var newFlows = NewCodes("approvalFlows");
        if (newFlows.Count > 0)
        {
            var substitutions = new List<AppApprovalFlowCodec.Substitution>();
            if ((failure = await installer.InstallApprovalFlowsAsync(n with { ApprovalFlows = n.ApprovalFlows.Where(f => newFlows.Contains(f.Code)).ToList() },
                    ids, groupIds, lc, substitutions, ct)) is not null) return failure;
            warnings.AddRange(substitutions.Select(s => s.Kind == AppApprovalFlowCodec.KindNotify
                ? AppMessages.FlowNotifyGroupSkipped(s.FlowName.Resolve(lc), s.GroupName.Resolve(lc))
                : AppMessages.FlowGroupSubstituted(s.FlowName.Resolve(lc), s.GroupName.Resolve(lc))));
        }
        foreach (var item in Modified("approvalFlows"))
            if ((failure = await UpdateFlowAsync(item, ctx, ids, groupIds, ct)) is not null) return failure;

        // 6. 狀態機第二趟：帶上需簽核
        if ((failure = await installer.SaveWorkflowApprovalsAsync(passes, ct)) is not null) return failure;
        foreach (var (code, list) in deferred)
        {
            var module = (await modules.GetByKeyAsync(ids.ModuleKeys[code], includeChildren: true, ct))!;
            var wf = module.Workflow!;
            var transitions = wf.Transitions.Select(t => list.FirstOrDefault(d => d.From == t.From && d.To == t.To) is { Approval: not null } d
                ? t with { Approval = d.Approval } : t).ToList();
            var saved = await sender.Send(new SaveWorkflowRequest(module.Key, new WorkflowInput(wf.StatusFieldId, wf.InitialOptionId, [.. wf.States], transitions), FromPackage: true), ct);
            if (PassFailure(saved, picked.Where(i => i.Section == "workflows" && i.Module == code)) is { } f) return f;
        }

        // 7. 轉換：只影響之後的轉換（已轉量即時算，追溯與數量欄位有已轉出的單時預覽已擋下，T48）
        var newConversions = NewCodes("conversions");
        if ((failure = await installer.InstallConversionsAsync(n with { Conversions = n.Conversions.Where(c => newConversions.Contains(c.Code)).ToList() },
                ids, warnings, strict: true, ct)) is not null) return failure;
        foreach (var item in Modified("conversions"))
        {
            var code = item.Id["conversion:".Length..];
            var merged = Merge(item, ctx.Current.Conversions.First(c => c.Code == code), n.Conversions.First(c => c.Code == code));
            if (AppFlowInstaller.ConversionInputOf(merged, ids, out var missing) is not { } input)
                return Missing(item.Id, [AppMessages.UpgradeStrictMissing(string.Join("、", missing.DefaultIfEmpty(code)))]);
            // 允許超轉比例屬於客戶：套用修改時保留資料庫現值（超轉容許設計 D-08、TD-02）
            var existing = await conversions.GetByKeyAsync(code, ct);
            input = input with { Definition = input.Definition.WithTolerance(existing?.Definition.Lines?.TolerancePercent) };
            if ((failure = Fail(await sender.Send(new UpdateConversionRequest(code, input), ct), item.Id)) is not null) return failure;
        }

        // 8. 列印範本：本文是一個屬性，勾了就覆寫；名稱裡客戶改的語系、啟用狀態保留（Q22）
        var newTemplates = NewCodes("printTemplates");
        if ((failure = await installer.InstallPrintTemplatesAsync(n with { PrintTemplates = n.PrintTemplates.Where(t => newTemplates.Contains(t.Code)).ToList() },
                ids, warnings, strict: true, ct)) is not null) return failure;
        foreach (var item in Modified("printTemplates"))
        {
            var code = item.Id["printTemplate:".Length..];
            // 代號只在模組內唯一：現況、新版都同時比模組（同代號跨模組的預覽已標 codeAmbiguous，審查 M2）
            var merged = Merge(item, ctx.Current.PrintTemplates.First(t => t.Code == code && t.Module == item.Module),
                n.PrintTemplates.First(t => t.Code == code && t.Module == item.Module));
            var converted = AppPrintCodec.ToDatabase(merged.Body, merged.Module,
                m => ids.ModuleKeys.GetValueOrDefault(m), name => ids.FieldIds.TryGetValue(name, out var id) ? id : null);
            if (converted.Body is null || converted.Dropped.Count > 0 || !ids.ModuleKeys.TryGetValue(merged.Module, out var moduleKey))
                return Missing(item.Id, [AppMessages.UpgradeStrictMissing(string.Join("、", converted.Dropped.DefaultIfEmpty(merged.Module)))]);
            if ((failure = Fail(await sender.Send(new UpdatePrintTemplateRequest(moduleKey, code,
                    new PrintTemplateInput(code, merged.Name, converted.Body, merged.Active)), ct), item.Id)) is not null) return failure;
        }
        return null;
    }

    /// <summary>
    /// 任務規則（T31 最後一階段，在報表之後）：新的走 <see cref="AppFlowInstaller.InstallTaskRulesAsync"/>（記在本應用程式名下、
    /// 模組沒啟用任務時自動啟用並警告），修改走 UpdateTaskRule（AppId 不動）。規則可以掛在主檔模組上（T54），模組與欄位用主檔符號。
    /// </summary>
    public async Task<ServiceResult?> ApplyTaskRulesAsync(
        List<UpgradeItemResponse> chosen, AppUpgradePreviewer.CompareContext ctx, TemplateIdMap ids, long appId, List<string> warnings, CancellationToken ct)
    {
        var picked = chosen.Where(i => i.Section == "taskRules").ToList();
        if (picked.Count == 0) return null;
        var n = ctx.New;
        var fresh = picked.Where(i => !ctx.C.ContainsKey(i.Id)).Select(i => i.Id["taskRule:".Length..]).ToHashSet(StringComparer.Ordinal);
        if (await installer.InstallTaskRulesAsync(n with { TaskRules = n.TaskRules.Where(r => fresh.Contains(r.Code)).ToList() },
                ids, appId, warnings, ct, strict: true) is { } failure) return failure;
        var lookups = AppReportCodec.LookupsOf(n, ids);
        foreach (var item in picked.Where(i => ctx.C.ContainsKey(i.Id)))
        {
            var code = item.Id["taskRule:".Length..];
            var merged = Merge(item, ctx.Current.TaskRules.First(r => r.Code == code), n.TaskRules.First(r => r.Code == code));
            var (input, errors) = AppTaskRuleCodec.ToInput(merged, lookups);
            if (input is null || lookups.ModuleKey(merged.Module) is not { } moduleKey) return Missing(item.Id, errors.DefaultIfEmpty(AppMessages.UpgradeStrictMissing(merged.Module)));
            if (Fail(await sender.Send(new UpdateTaskRuleRequest(moduleKey, code, input), ct), item.Id) is { } f) return f;
        }
        return null;
    }

    private async Task<ServiceResult?> SaveCheckAsync(string itemId, AppCheck c, AppReportCodec.Lookups lookups, bool isNew, List<string> warnings, CancellationToken ct)
    {
        var (input, errors) = AppEffectsCodec.ToInput(c, lookups);
        if (input is null) return Missing(itemId, errors);
        var saved = isNew ? await sender.Send(new CreateCheckRequest(input), ct) : await sender.Send(new UpdateCheckRequest(c.Code, input), ct);
        if (Fail(saved, itemId) is { } failure) return failure;
        if (saved.Data is CheckResponse response) warnings.AddRange(response.Notices);
        return null;
    }

    /// <summary>以現況為底，換上這一項要寫的屬性（客戶改的保留，§6.3、T29）。</summary>
    private static T Merge<T>(UpgradeItemResponse item, T current, T incoming) =>
        AppUpgrader.Merge(current, incoming, item.Properties.Where(p => p.Result != CustomerOnly).Select(p => p.Key).ToHashSet(StringComparer.Ordinal));

    /// <summary>嚴格模式：引用找不到回 400，鍵是項目識別（T45）。</summary>
    private static ServiceResult Missing(string itemId, IEnumerable<string> errors) =>
        ServiceResult.Invalid(new Dictionary<string, string[]> { [itemId] = [string.Join("；", errors.DefaultIfEmpty(AppMessages.UpgradeItemNotApplicable))] });

    /// <summary>修改的錯誤鍵前面加項目識別（同 pkg1c 的 Fail）。</summary>
    private static ServiceResult? Fail(ServiceResult r, string itemId)
    {
        if (r.IsSuccess) return null;
        if (r.IsForbidden) return r;
        if (r.IsConflict) return ServiceResult.Conflict($"{itemId}：{r.Message}");
        if (r.IsNotFound) return ServiceResult.NotFound($"{itemId}：{r.Message}");
        return ServiceResult.Invalid(r.Errors.Count == 0
            ? new Dictionary<string, string[]> { [itemId] = [r.Message ?? AppMessages.UpgradeItemNotApplicable] }
            : r.Errors.ToDictionary(e => $"{itemId}.{e.Key}", e => e.Value));
    }

    /// <summary>既有模組的狀態機：資料庫的 Workflow 為底，換上勾選的初始狀態、狀態、轉移，存一次。</summary>
    private async Task<ServiceResult?> SaveExistingAsync(
        string code, List<UpgradeItemResponse> items, AppPackageData n, TemplateIdMap ids, IReadOnlyDictionary<string, long> groupIds,
        Dictionary<string, List<(long, long, TransitionApproval)>> deferred, List<string> warnings, CancellationToken ct)
    {
        var nw = n.Workflows.First(w => w.Module == code);
        var module = (await modules.GetByKeyAsync(ids.ModuleKeys[code], includeChildren: true, ct))!;
        long? Option(string option) => ids.OptionIds.TryGetValue($"{code}.{option}", out var id) ? id : null;
        ServiceResult Missing(string itemId, string what) =>
            ServiceResult.Invalid(new Dictionary<string, string[]> { [itemId] = [AppMessages.UpgradeStrictMissing(what)] });
        List<long> Groups(IEnumerable<string> g) => g.Where(groupIds.ContainsKey).Select(x => groupIds[x]).Distinct().ToList();
        var targets = (await flows.ListByModuleAsync(module.Id, ct)).Select(f => f.Flow.ToOptionId).ToHashSet();
        var later = new List<(long, long, TransitionApproval)>();

        long statusField;
        long initial;
        List<WorkflowState> states;
        List<WorkflowTransition> transitions;
        if (module.Workflow is { } db)
        {
            (statusField, initial, states, transitions) = (db.StatusFieldId, db.InitialOptionId, [.. db.States], [.. db.Transitions]);
        }
        else
        {
            // 既有模組這次才有狀態機：整份照新版（狀態、轉移隨它一起，不另列）
            if (!ids.FieldIds.TryGetValue($"{code}.{nw.StatusField}", out statusField)) return Missing($"workflow:{code}", nw.StatusField);
            (initial, states, transitions) = (0, [], []);
            items = [Synthetic($"workflow:{code}"), .. nw.States.Select(s => Synthetic($"state:{code}.{s.Option}")),
                .. nw.Transitions.Select(t => Synthetic($"transition:{code}:{t.From}>{t.To}"))];
        }

        foreach (var item in items)
        {
            bool Applied(string prop) => item.Properties.Count == 0 || item.Properties.Any(p => p.Name == prop && p.Result != CustomerOnly);
            if (item.Id == $"workflow:{code}")
            {
                if (Applied("initial")) initial = Option(nw.Initial) ?? 0;
                if (initial == 0) return Missing(item.Id, nw.Initial);
                continue;
            }
            if (item.Id.StartsWith("state:", StringComparison.Ordinal))
            {
                var ns = nw.States.First(s => $"state:{code}.{s.Option}" == item.Id);
                if (Option(ns.Option) is not { } oid) return Missing(item.Id, ns.Option);
                var at = states.FindIndex(s => s.OptionId == oid);
                if (at < 0) states.Add(new WorkflowState(oid, ns.ReadOnly, ns.Editable ?? false, ns.Cancelled ?? false, ns.LocksDownstream ?? false, ns.AmendingFlagOf().Flag,
                    ns.EditGroupIdsOf(g => groupIds.TryGetValue(g, out var gid) ? gid : null)));
                else states[at] = states[at] with
                {
                    ReadOnly = Applied("readOnly") ? ns.ReadOnly : states[at].ReadOnly,
                    Editable = Applied("editable") ? ns.Editable ?? false : states[at].Editable,
                    Cancelled = Applied("cancelled") ? ns.Cancelled ?? false : states[at].Cancelled,
                    LocksDownstream = Applied("locksDownstream") ? ns.LocksDownstream ?? false : states[at].LocksDownstream,
                    Amending = Applied("amending") ? ns.AmendingFlagOf().Flag : states[at].Amending
                };
                continue;
            }
            if (item.Category == RemovedInNew)
            {
                // 被新版 auto 取代的舊手動轉移（審查 4；預覽只在沒有客製時讓它可套用）：移除
                var (rf, rt) = UpgradeFlowGuards.RemovedTransition(item.Id, code, o => Option(o[(code.Length + 1)..]) ?? 0);
                transitions.RemoveAll(t => t.From == rf && t.To == rt);
                continue;
            }
            var nt = nw.Transitions.First(t => $"transition:{code}:{t.From}>{t.To}" == item.Id);
            if (Option(nt.From) is not { } from || Option(nt.To) is not { } to) return Missing(item.Id, $"{nt.From} → {nt.To}");
            var (auto, unresolved) = await installer.AutoRuleAsync(nt.Auto, ids, ct);
            if (unresolved is not null) return Missing(item.Id, unresolved);
            var index = transitions.FindIndex(t => t.From == from && t.To == to);
            var approval = nt.Approval is { Required: true } a ? new TransitionApproval(true, a.NoMatch ?? ApprovalNoMatch.Block) : null;
            var hadApproval = index >= 0 && transitions[index].Approval is { Required: true };
            var writeApproval = index < 0 || Applied("approval");
            // 這次才加上需簽核、套用當下目標上沒有流程：第一趟先不帶，第二趟補上（T31）
            if (writeApproval && approval is not null && !hadApproval && !targets.Contains(to))
            {
                later.Add((from, to, approval));
                approval = null;
            }
            if (index < 0)
            {
                // 群組全部對到略過的整條不建（同開啟的 fail closed）；預覽本來就不列這種轉移，這裡是防禦
                if (AppFlowInstaller.TransitionSkipped(nt, groupIds.ContainsKey))
                {
                    warnings.Add(Warning(AppMessages.TransitionSkippedAll(code, nt.From, nt.To)));
                    continue;
                }
                var mapped = Groups(nt.Groups);
                if (mapped.Count < nt.Groups.Distinct().Count()) warnings.Add(Warning(AppMessages.TransitionGroupsPartial(code, nt.From, nt.To)));
                transitions.Add(new WorkflowTransition(from, to, mapped, approval, auto));
            }
            else transitions[index] = transitions[index] with
            {
                GroupIds = Applied("groups") ? Groups(nt.Groups) : transitions[index].GroupIds,
                Approval = writeApproval ? approval : transitions[index].Approval,
                // 自動轉移照新版（s2e §4.9；設計器不能改，所以沒有客戶自訂值要保留）
                Auto = Applied("auto") ? auto : transitions[index].Auto
            };
        }
        var saved = await sender.Send(new SaveWorkflowRequest(module.Key, new WorkflowInput(statusField, initial, states, transitions), FromPackage: true), ct);
        if (PassFailure(saved, items.Where(i => i.Properties.Count > 0 || i.Id.StartsWith("workflow:", StringComparison.Ordinal))) is { } failure) return failure;
        if (later.Count > 0) deferred[code] = later;
        return null;
    }

    private static UpgradeItemResponse Synthetic(string id) => new(id, "workflows", null, null, Added, true, true, null, [], [], []);

    /// <summary>
    /// 狀態機一個模組一趟只存一次（T29）：失敗時訊息前綴是這一趟包含的項目清單（T46 第 1 點、A57），驗證錯誤的鍵掛在第一個項目上。
    /// </summary>
    private static ServiceResult? PassFailure(ServiceResult r, IEnumerable<UpgradeItemResponse> items)
    {
        if (r.IsSuccess) return null;
        var list = items.Select(i => i.Id).Distinct().ToList();
        var ids = string.Join("、", list);
        if (r.IsForbidden) return r;
        if (r.IsConflict) return ServiceResult.Conflict($"{AppMessages.UpgradeModulePass(ids)}：{r.Message}");
        if (r.IsNotFound) return ServiceResult.NotFound($"{AppMessages.UpgradeModulePass(ids)}：{r.Message}");
        // 鍵掛在第一個項目（前端依 <id>、<id>.… 對應到項目），整趟的項目清單放進訊息前綴（同 409）
        var first = list.FirstOrDefault() ?? "";
        return ServiceResult.Invalid(r.Errors.Count == 0
            ? new Dictionary<string, string[]> { [first] = [$"{AppMessages.UpgradeModulePass(ids)}：{r.Message ?? AppMessages.UpgradeItemNotApplicable}"] }
            : r.Errors.ToDictionary(e => $"{first}.{e.Key}", e => e.Value.Select(m => $"{AppMessages.UpgradeModulePass(ids)}：{m}").ToArray()));
    }

    /// <summary>
    /// 既有流程的定義合併（套用與預覽守衛共用）：兩邊先轉成流程圖（§7.8），以現況 <paramref name="cd"/> 為底，<paramref name="applied"/> 為 true 的屬性取新版 <paramref name="nd"/>；
    /// 簽核人一律保留現況，依簽核節點代號配上（Q27）；通知節點上的 users 收件人也保留（主控代做 105）。nodes、edges 是兩個屬性：只套一邊而兩邊對不起來時，存檔的結構驗證會擋下（不猜怎麼接）。
    /// </summary>
    internal static ApprovalDefinition MergeDefinition(ApprovalDefinition cd, ApprovalDefinition nd, Func<string, bool> applied)
    {
        var (c, n) = (ApprovalGraphConversion.FromSequence(cd), ApprovalGraphConversion.FromSequence(nd));
        var approvers = (c.Nodes ?? []).Where(x => x?.Approvers is not null).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Approvers!);
        // 通知節點上客戶指定的具體使用者：套件不收、比對時略過，新版節點仍在時合併回去（主控代做 105）
        var users = (c.Nodes ?? []).Where(x => x?.Recipients is not null).GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First().Recipients!.Where(r => r.Kind == ApprovalNotifyRecipientKinds.Users).ToList());
        static bool Unmatched(ApproverSource a) => a.UnmatchedGroups is { Count: > 0 } || a.CandidatesUnmatched;
        ApprovalNodeDef KeepUsers(ApprovalNodeDef x) =>
            x.Recipients is not null && users.TryGetValue(x.Id, out var u) && u.Count > 0 ? x with { Recipients = [.. x.Recipients, .. u] } : x;
        return c with
        {
            When = applied("when") ? n.When : c.When,
            RejectTo = applied("rejectTo") ? n.RejectTo : c.RejectTo,
            // 略過群組不能變成少簽（簽核設計 §14.4）：保留的簽核人有頂替時，新版的「找不到人就略過」改成交給備援
            Nodes = applied("nodes")
                ? (n.Nodes ?? []).Select(x => x.Approvers is not null && approvers.TryGetValue(x.Id, out var a)
                    ? x with { Approvers = a, OnEmpty = Unmatched(a) && x.OnEmpty == ApprovalOnEmpty.Skip ? ApprovalOnEmpty.Fallback : x.OnEmpty } : KeepUsers(x)).ToList()
                : c.Nodes,
            Edges = applied("edges") ? n.Edges : c.Edges
        };
    }

    /// <summary>
    /// 既有流程的修改（T29、T44）：現況（客戶群組 Key 換 id）與新版（套件群組經群組對應換 id）各自轉成輸入，在 id 層合併：
    /// 寫入的屬性取新版；簽核人一律保留現況，依簽核節點代號配上（Q27，簽核節點代號集合不同時預覽已擋下）。
    /// </summary>
    private async Task<ServiceResult?> UpdateFlowAsync(
        UpgradeItemResponse item, AppUpgradePreviewer.CompareContext ctx, TemplateIdMap ids, IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        var key = item.Id["approvalFlow:".Length..];
        var lookups = new AppReportCodec.Lookups(
            code => ids.ModuleKeys.GetValueOrDefault(code),
            name => ids.FieldIds.TryGetValue(name, out var id) ? id : null,
            name => ids.OptionIds.TryGetValue(name, out var id) ? id : null,
            AppReportCodec.TypesOf(ctx.New.Modules));
        var (current, cErrors) = AppApprovalFlowCodec.ToInput(ctx.Current.ApprovalFlows.First(f => f.Code == key), lookups, ctx.CurrentGroups, c => c);
        var (incoming, nErrors) = AppApprovalFlowCodec.ToInput(ctx.New.ApprovalFlows.First(f => f.Code == key), lookups, groupIds, c => c);
        if (current is null || incoming is null)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { [item.Id] = [.. cErrors.Concat(nErrors)] });
        var props = item.Properties.Where(p => p.Result != CustomerOnly).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var name = new Dictionary<string, string>(current.Name.Values.Select(v => KeyValuePair.Create(v.Key, v.Value)));
        foreach (var p in item.Properties.Where(p => p.Name == "name" && p.Result != CustomerOnly && p.Locale is not null))
        {
            var text = incoming.Name.Values.FirstOrDefault(v => v.Key == p.Locale).Value;
            if (string.IsNullOrEmpty(text)) name.Remove(p.Locale!);
            else name[p.Locale!] = text;
        }
        // 現況以資料庫的定義為底：比對模式匯出只寫出對應到的群組，被略過、由備援頂替的來源（UnmatchedGroups）要從資料庫保留（T42）
        var cd = await flows.GetByKeyAsync(key, ct) is { CurrentVersionId: { } versionId } && await flows.GetVersionAsync(versionId, ct) is { } version
            ? version.Definition : current.Definition;
        var definition = MergeDefinition(cd, incoming.Definition, props.Contains);
        var input = current with
        {
            Name = new I18nText(name.Select(x => KeyValuePair.Create(x.Key, x.Value))),
            Active = props.Contains("active") ? incoming.Active : current.Active,
            ToOptionId = props.Contains("to") ? incoming.ToOptionId : current.ToOptionId,
            Priority = props.Contains("priority") ? incoming.Priority : current.Priority,
            Definition = definition
        };
        return Fail(await sender.Send(new UpdateApprovalFlowRequest(key, input), ct), item.Id);
    }
}
