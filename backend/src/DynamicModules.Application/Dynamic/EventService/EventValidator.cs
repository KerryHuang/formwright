using System.Globalization;
using DynamicModules.Application.Common.Localization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>事件定義的結構驗證（設計 §4.3）；錯誤鍵用 definition.* 路徑。</summary>
public class EventValidator(
    IModuleRepository modules, IEventRepository events, ILedgerRepository ledgers, IPermissionRepository permissions,
    IEffectHandlerRegistry handlers, FieldTypeRegistry registry, IPolicyReader policies, RequiredTextGuard requiredText,
    RequestLocale requestLocale, ApprovalLockService locks, IMessageCatalog messages, WorkCalendarService.FormulaScheduleCheck scheduleCheck,
    PlanService.PlanMaskGuard planMasks)
{
    /// <summary>每個效果的 set 對應數：技術限制（保護套件解析），維持寫死，見政策設計 §10。</summary>
    public const int MaxSets = 50;
    /// <summary>取值鏈的來源數上限、查表條件數上限（技術限制，s3c K-02）。</summary>
    public const int MaxChain = 10, MaxLookupMatch = 5;
    /// <summary>一個效果的明細樣板數上限（技術限制，s3c K-01）；建立的列數另受明細列上限政策約束。</summary>
    public const int MaxLines = 20;
    private const string SourceOneOf = "每個對應必須且只能指定 from、formula、const、lookup、chain 其中之一";
    public const string BadKey = "自動動作代碼只能用小寫英文、數字、連字號，2 到 40 字，英文開頭";
    private static readonly Regex CodePattern = new(CodeFormats.ItemCode);

    public async Task<ServiceResult?> ValidateAsync(EventInput input, CancellationToken ct) =>
        (await ValidateCoreAsync(input, ct)).Result;

    /// <summary>驗證並回傳警告（不擋的提醒）。通過時 Result 為 null。</summary>
    /// <param name="storedName">修改時資料庫裡的名稱：沒改就不檢查新增的必填語系（§3.5）；新增為 null。</param>
    public async Task<(ServiceResult? Result, List<string> Warnings)> ValidateCoreAsync(EventInput input, CancellationToken ct, I18nText? storedName = null)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        var warnings = new List<string>();
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);

        if (!Regex.IsMatch(input.Key ?? "", ModuleRules.ModuleKeyPattern)) Err("key", BadKey);
        if (requiredText.CheckRef(input.Name, storedName, MessageRef.Of(MessageText.SubjectName)) is { } nameError) Err("name", nameError);
        if (input.Definition?.Trigger is null || input.Definition.Effects is null)
            return (ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition"] = ["缺少自動動作定義"] }), warnings);
        // 清單裡的 null 項目先做結構驗證（s2e-b2 修正輪 1 必修 7）：後面逐項解析時才不會撞例外變 500
        if (NullItemPath(input.Definition) is { } nullAt)
            return (ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { [nullAt] = ["缺少自動動作定義"] }), warnings);

        var source = await modules.GetByKeyAsync(input.SourceModuleKey ?? "", includeChildren: true, ct);
        if (source is null) Err("sourceModuleKey", "來源模組不存在");
        else if (!source.IsWritable() || source.Kind != ModuleKind.Standalone || ModuleRelations.IsDetail(source))
            Err("sourceModuleKey", "來源必須是啟用中的獨立模組，不能是明細或擴充模組");
        if (errors.Count > 0 || source is null) return (ServiceResult.Invalid(errors), warnings);
        // 計畫的執行紀錄只由計畫寫入（s4p4，s4p 設計 §8.3）
        if (PlanService.PlanRunGuard.Restricted(source, MessageText.PlanSettingEvent, "sourceModuleKey") is { } planRun) return (planRun, warnings);
        foreach (var (key, i) in input.Definition.Effects.Select((fx, i) => (fx.TargetModuleKey, i)))
            if (key is not null && PlanService.PlanRunGuard.Restricted(await modules.GetByKeyAsync(key, includeChildren: false, ct), MessageText.PlanSettingEvent, $"definition.effects[{i}].targetModuleKey") is { } planTarget)
                return (planTarget, warnings);

        var def = input.Definition;
        CheckTrigger(source, def.Trigger, errors);
        await CheckWhenAsync(source, def.When, errors, ct);
        CheckCatchUp(source, def, errors);
        await CheckAmendAsync(def, errors, ct);

        // 政策 A22：編輯既有事件只在效果數比原本多時檢查（§3.5）；新增事件時才檢查事件數
        var sameSource = await events.ListBySourceAsync(source.Id, ct);
        var existing = sameSource.FirstOrDefault(e => e.Key == input.Key);
        var maxEffects = await policies.IntAsync(PolicyCatalog.EventMaxEffects, null, ct);
        var existingEffects = existing?.Definition.Effects.Count ?? 0;
        if (def.Effects.Count == 0 || (def.Effects.Count > maxEffects && def.Effects.Count > existingEffects))
            Err("definition.effects", EventMessages.TooManyEffects(maxEffects));
        var codes = new HashSet<string>();
        _asTargets.Clear();
        // 截在 max(上限, 既有效果數)：每個效果都會查模組與欄位，超量請求不逐一跑（兩者都不超過技術上限）
        for (var i = 0; i < def.Effects.Count && i < Math.Max(maxEffects, existingEffects); i++)
        {
            var fx = def.Effects[i];
            var path = $"definition.effects[{i}]";
            if (!CodePattern.IsMatch(fx.Code ?? "")) Err($"{path}.code", "效果代碼只能用小寫英文、數字、連字號，英文開頭，至多 40 字");
            else if (!codes.Add(fx.Code!)) Err($"{path}.code", "效果代碼在自動動作內不能重複");
            await CheckEffectAsync(input, source, fx, path, errors, warnings, ct);
            // 命名結果（s2g5 C-08）：只給後面的效果引用
            if (fx.As is { } asName && !_asTargets.TryAdd(asName, (fx.TargetModuleKey ?? "", fx.Each)))
                Err($"{path}.as", MessageRef.Literal("結果名稱在自動動作內不能重複"));
        }

        // 公式寫到的班別代號都要存在（HRM 設計 §6.3，同公式欄位）：打錯字求值只會得到空值
        if (errors.Count == 0)
            foreach (var (fpath, expr) in FormulaPaths(def))
                if (await scheduleCheck.UnknownAsync(expr, ct) is { } unknownSchedule) Err(fpath, unknownSchedule);

        if (errors.Count == 0 && existing is null)
        {
            var maxEvents = await policies.IntAsync(PolicyCatalog.EventMaxEventsPerModule, null, ct);
            if (sameSource.Count >= maxEvents) Err("sourceModuleKey", EventMessages.TooManyEvents(maxEvents));
        }
        if (errors.Count == 0 && input.Active && await FindCycleAsync(input, source, ct) is { } cycle)
            Err("definition", $"自動動作形成循環：{string.Join(" → ", cycle)}");
        if (errors.Count == 0 && input.Active) await CheckApprovalPushAsync(input, errors, ct);
        // 遮罩檢查只看結構已經驗過的定義：清單裡的 null、解析不了的條件都先在上面回 400
        if (errors.Count == 0 && await planMasks.RejectAsync("definition", PlanService.PlanMaskGuard.RefsOf(def), ct) is { } planMasked) return (planMasked, warnings);
        if (errors.Count == 0) await WarnLockedChangesAsync(def, warnings, ct);
        return (errors.Count > 0 ? ServiceResult.Invalid(errors) : null, warnings);
    }

    /// <summary>事件裡每個公式的錯誤鍵與運算式（同 EffectReferences.FormulasOf 的範圍）。</summary>
    private static IEnumerable<(string Path, string Expr)> FormulaPaths(EventDefinition def)
    {
        foreach (var (fx, i) in def.Effects.Select((fx, i) => (fx, i)))
        {
            if (fx.Amount is { } amount) yield return ($"definition.effects[{i}].amount", amount.Expr);
            foreach (var (s, j) in (fx.Set ?? []).Select((s, j) => (s, j)))
            {
                if (s?.Formula is { } f) yield return ($"definition.effects[{i}].set[{j}].formula", f.Expr);
                foreach (var (src, k) in (s?.Chain ?? []).Select((src, k) => (src, k)))
                    if (src?.Formula is { } cf) yield return ($"definition.effects[{i}].set[{j}].chain[{k}].formula", cf.Expr);
            }
            foreach (var (line, l) in (fx.Lines ?? []).Select((line, l) => (line, l)))
                foreach (var (s, j) in (line?.Set ?? []).Select((s, j) => (s, j)))
                {
                    if (s?.Formula is { } f) yield return ($"definition.effects[{i}].lines[{l}].set[{j}].formula", f.Expr);
                    foreach (var (src, k) in (s?.Chain ?? []).Select((src, k) => (src, k)))
                        if (src?.Formula is { } cf) yield return ($"definition.effects[{i}].lines[{l}].set[{j}].chain[{k}].formula", cf.Expr);
                }
        }
        foreach (var (s, j) in (def.Amend?.ReleaseSet ?? []).Select((s, j) => (s, j)))
            if (s?.Formula is { } f) yield return ($"definition.amend.releaseSet[{j}].formula", f.Expr);
    }

    /// <summary>第一個 null 項目的路徑（效果、效果的 set、eachWhere 與其 optionIds、amend.releaseSet）；沒有時 null。</summary>
    private static string? NullItemPath(EventDefinition def)
    {
        for (var i = 0; i < def.Effects.Count; i++)
        {
            var fx = def.Effects[i];
            var path = $"definition.effects[{i}]";
            if (fx is null) return path;
            if (fx.Set?.FindIndex(s => s is null) is >= 0 and var s) return $"{path}.set[{s}]";
            if (fx.EachWhere?.FindIndex(w => w is null || w.OptionIds is null) is >= 0 and var w) return $"{path}.eachWhere[{w}]";
            if (fx.Lines?.FindIndex(l => l is null || l.Set?.Any(s => s is null) == true || l.EachWhere?.Any(x => x is null || x.OptionIds is null) == true) is >= 0 and var l)
                return $"{path}.lines[{l}]";
        }
        // amend.releaseSet（s2g4b 審查 B4）
        if (def.Amend?.ReleaseSet?.FindIndex(s => s is null) is >= 0 and var r) return $"definition.amend.releaseSet[{r}]";
        return null;
    }

    /// <summary>補連動（s2e §4.14）：效果全是 create；states 只在來源有狀態機時收，必須是狀態選項、不是取消類。是不是整合事件由執行時判斷（不是就 404）。</summary>
    private static void CheckCatchUp(Module source, EventDefinition def, Dictionary<string, MessageRef[]> errors)
    {
        if (def.CatchUp is not { } catchUp) return;
        if (def.Effects.Count == 0 || def.Effects.Any(fx => fx.Kind != "create"))
            errors.TryAdd("definition.catchUp", ["補連動的自動動作效果必須全是新增（create）"]);
        if (catchUp.States is not { } states) return;
        if (source.Workflow is not { } wf || states.Count == 0
            || states.Any(id => !wf.States.Any(st => st.OptionId == id) || wf.IsCancelledState(id)))
            errors.TryAdd("definition.catchUp.states", ["補連動的狀態必須是來源模組狀態流程裡、不是取消類的狀態"]);
    }

    /// <summary>
    /// 變更調和（s2f §6.1）：只能用在只有一個 create＋each 效果的事件；updateWhen 是目標狀態流程的一般狀態；set 是效果 set[].to 的子集合
    /// （不含 $row 追溯與狀態欄位）；cancelWhenZero 的欄位是來源明細的數字欄位、目標是取消類且每個 updateWhen 狀態都能轉過去；通知群組要存在。
    /// 設計器與套件同一套，錯誤掛 definition.amend。
    /// </summary>
    private async Task CheckAmendAsync(EventDefinition def, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        if (def.Amend is not { } amend) return;
        void Err(MessageRef message) => errors.TryAdd("definition.amend", [message]);
        if (amend.Mode is not null)
        {
            await CheckAmendModeAsync(def, amend, Err, ct);
            return;
        }
        if (def.Effects.Count != 1 || def.Effects[0] is not { Kind: "create" } fx || string.IsNullOrEmpty(fx.Each))
        {
            Err(MessageRef.Of(MessageText.EventAmendEffectShape));
            return;
        }
        var target = await modules.GetByKeyAsync(fx.TargetModuleKey ?? "", includeChildren: true, ct);
        var each = await modules.GetByKeyAsync(fx.Each, includeChildren: true, ct);
        if (target is null || each is null) return;   // 效果本身的驗證會報
        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var eachFields = each.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var effectSets = (fx.Set ?? []).GroupBy(x => x.To).ToDictionary(g => g.Key, g => g.Any(x => x.From is { Row: true }));
        if (Amend.AmendRules.FirstError(target.Workflow, amend.UpdateWhenStates ?? [], amend.SetFieldIds ?? [], effectSets, amend.CancelWhenZero,
                id => eachFields.TryGetValue(id, out var f) && Amend.AmendRules.IsNumeric(f.Type),
                id => (object?)targetFields.GetValueOrDefault(id)?.LabelI18n ?? id.ToString()) is { } amendError)
        {
            Err(amendError);
            return;
        }
        if (amend.NotifyGroupIds is { Count: > 0 } groupIds)
        {
            var existing = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
            foreach (var missing in groupIds.Where(g => !existing.Contains(g)).Take(1))
                Err(MessageRef.Of(MessageText.EventAmendNotifyGroup, missing.ToString()));
        }
    }

    /// <summary>
    /// 佔用效果的調和模式（s2g4 C-12）：resync 的效果全是 claim、ignore 的全是 release；有 mode 時不寫 s2f 的鍵；
    /// releaseSet（只限 resync）是常數，寫到所有 claim 的目標佔用帳上都有的欄位。
    /// </summary>
    private async Task CheckAmendModeAsync(EventDefinition def, EventAmend amend, Action<MessageRef> err, CancellationToken ct)
    {
        if (amend.UpdateWhenStates.Count > 0 || amend.SetFieldIds.Count > 0 || amend.CancelWhenZero is not null || amend.NotifyGroupIds is not null)
        {
            err(MessageRef.Of(MessageText.EventAmendModeShape));
            return;
        }
        var kind = amend.Mode switch { EventAmend.ResyncMode => EventEffect.ClaimKind, EventAmend.IgnoreMode => EventEffect.ReleaseKind, _ => null };
        if (kind is null || def.Effects.Count == 0 || def.Effects.Any(fx => fx.Kind != kind) || (amend.ReleaseSet is not null && kind != EventEffect.ClaimKind))
        {
            err(MessageRef.Of(MessageText.EventAmendModeShape));
            return;
        }
        if (amend.ReleaseSet is not { Count: > 0 } sets) return;
        foreach (var target in def.Effects.Select(fx => fx.TargetModuleKey).Distinct())
        {
            var module = await modules.GetByKeyAsync(target ?? "", includeChildren: true, ct);
            var ids = module?.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).Select(f => f.Id).ToHashSet() ?? [];
            if (sets.Any(x => x.From is not null || x.Formula is not null || x.Const is null || !ids.Contains(x.To)))
            {
                err(MessageRef.Of(MessageText.EventAmendModeShape));
                return;
            }
        }
    }

    private static void CheckTrigger(Module source, EventTrigger t, Dictionary<string, MessageRef[]> errors)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var fieldIds = source.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).Select(f => f.Id).ToHashSet();
        if (!t.IsManual && (t.At is not null || t.OrderBy is not null))
            Err("definition.trigger.at", MessageRef.Of(MessageText.EventTriggerManualShape));
        switch (t.On)
        {
            case EventTrigger.ActionOn or EventTrigger.ScheduleOn:
                // 手動動作與排程（s2g4 C-09、C-10）：from 是記錄目前的狀態；沒有 to、watch；排程要有 at，orderBy 是來源的啟用欄位
                if (t.ToState is not null || t.Watch is not null || (t.On == EventTrigger.ActionOn && (t.At is not null || t.OrderBy is not null)))
                    Err("definition.trigger.on", MessageRef.Of(MessageText.EventTriggerManualShape));
                if (t.FromStates is { Count: > 0 } froms && (source.Workflow is null || froms.Any(s => !source.Workflow.States.Any(x => x.OptionId == s))))
                    Err("definition.trigger.fromStates", "來源狀態必須是來源模組狀態流程裡的狀態");
                if (t.On == EventTrigger.ScheduleOn && !EventSchedule.TryParseAt(t.At, out _))
                    Err("definition.trigger.at", MessageRef.Of(MessageText.EventTriggerScheduleAt));
                if (t.OrderBy?.Any(id => !fieldIds.Contains(id)) == true) Err("definition.trigger.orderBy", MessageRef.Of(MessageText.EventTriggerManualShape));
                break;
            case "create": break;
            case "update":
                if (t.Watch?.Any(id => !fieldIds.Contains(id)) == true) Err("definition.trigger.watch", "監看的欄位必須是來源模組的啟用欄位");
                break;
            case "transition":
                if (source.Workflow is null) { Err("definition.trigger.on", "狀態轉移觸發需要來源模組有狀態流程"); break; }
                var states = source.Workflow.States.Select(s => s.OptionId).ToHashSet();
                if (t.ToState is not { } to || !states.Contains(to)) Err("definition.trigger.toState", "目標狀態必須是來源模組狀態流程裡的狀態");
                if (t.FromStates?.Any(s => !states.Contains(s)) == true) Err("definition.trigger.fromStates", "來源狀態必須是來源模組狀態流程裡的狀態");
                // 自動轉移驗證第 4 條（s2e §4.9）：排在事件之後，以它為觸發的事件永遠不會執行
                if (source.Workflow.AutoTransitions.Any(a => WorkflowService.Auto.AutoTransitionRules.TriggeredBy(a.From, a.To, t.FromStates, t.ToState)))
                    Err("definition.trigger.toState", EventMessages.TriggeredByAutoTransition);
                break;
            default: Err("definition.trigger.on", "觸發種類必須是 create、update、transition、action 或 schedule"); break;
        }
    }

    private async Task CheckWhenAsync(Module source, JsonElement? when, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        if (when is null or { ValueKind: JsonValueKind.Null }) return;
        if (when.Value.ValueKind != JsonValueKind.Object) { errors.TryAdd("definition.when", ["條件格式錯誤"]); return; }
        var parsed = ConditionParser.Parse(when.Value, source, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
        if (parsed.Error is not null) errors.TryAdd("definition.when", [$"條件不正確：{parsed.Error}"]);
    }

    private async Task CheckEffectAsync(
        EventInput input, Module source, EventEffect fx, string path,
        Dictionary<string, MessageRef[]> errors, List<string> warnings, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        if (fx.Kind == "custom")
        {
            var handler = handlers.Find(fx.Handler);
            if (handler is null) { Err($"{path}.handler", "找不到擴充處理器"); return; }
            foreach (var e in handler.ValidateArgs(fx.Args)) Err($"{path}.args", e);
            return;
        }
        if (fx.Kind is not ("create" or "update" or "reverse" or EventEffect.ClaimKind or EventEffect.ReleaseKind))
        { Err($"{path}.kind", "效果種類必須是 create、update、reverse 或 custom"); return; }
        if (fx.EachViaFieldId is not null || fx.TraceFieldId is not null || fx.Sync)
        {
            await CheckEachViaAsync(source, fx, path, errors, warnings, ct);
            return;
        }

        var target = await modules.GetByKeyAsync(fx.TargetModuleKey ?? "", includeChildren: true, ct);
        if (target is null || !target.IsWritable() || target.Kind != ModuleKind.Standalone || ModuleRelations.IsDetail(target))
        {
            Err($"{path}.targetModuleKey", "目標必須是啟用中的獨立模組，不能是明細或擴充模組");
            return;
        }

        if (fx.Kind == "reverse")
        {
            // 非流水帳的目標（s3c K-01）：只有沖「含明細樣板的新增效果」建的記錄，沖銷＝刪除表頭（明細跟著刪）
            if (await ledgers.GetByModuleAsync(target.Id, ct) is null && (await ReversedEffectAsync(input, fx))?.Lines is not { Count: > 0 })
            { Err($"{path}.targetModuleKey", "沖銷的目標必須是流水帳模組，或是含明細樣板（lines）的新增效果建立的記錄"); return; }
            await CheckReverseRefAsync(input, fx, target, path, errors, ct);
            if (fx.OfRecordFieldId is { } ofRecord) await CheckOfRecordAsync(input, source, fx, ofRecord, path, errors, ct);
            return;
        }
        if (fx.OfRecordFieldId is not null) Err($"{path}.ofRecord", "ofRecord 只能用在 reverse 效果");
        CheckMatchAndAs(fx, target, path, errors);
        if (!fx.IsAllocationKind && (fx.KeyFieldId is not null || fx.KeyFrom is not null || fx.Amount is not null || fx.AltRatio is not null || fx.OnShort is not null))
            Err($"{path}.kind", MessageRef.Of(MessageText.EventAllocationTarget));
        // 佔用不鎖來源（s4p3 K-10）：locksSource 只收 claim、release；inUseHint 只收不鎖來源的 claim（鎖來源的走事實鎖，提示永遠不會出現）
        if (fx.LocksSource is not null && !fx.IsAllocationKind) Err($"{path}.locksSource", "locksSource 只能用在 claim、release 效果");
        if (fx.InUseHint is not null && fx.Kind != EventEffect.ClaimKind) Err($"{path}.inUseHint", "inUseHint 只能用在 claim 效果");
        else if (fx.InUseHint is not null && fx.FactLocksSource) Err($"{path}.inUseHint", MessageRef.Of(MessageText.EventInUseHintLocked));

        Module? eachModule = null;
        if (Creates(fx.Kind) && !string.IsNullOrEmpty(fx.Each))
        {
            eachModule = await modules.GetByKeyAsync(fx.Each, includeChildren: true, ct);
            if (eachModule is null || (ModuleRelations.ParentKeyOf(eachModule) != source.Key && !await IsSubLineOfAsync(eachModule, source, ct)))
            {
                Err($"{path}.each", "必須是來源模組的明細模組");
                return;
            }
        }
        if (fx.Kind == "update")
        {
            var via = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fx.Via && f.Status == FieldStatus.Active);
            if (via is not { Type: FieldType.Reference } || via.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt || rt.Key != target.Key
                || via.Config.Relation == ReferenceRelation.Detail)
                Err($"{path}.via", "必須是來源模組上、指向目標模組的參照欄位");
        }

        if (fx.EachWhere is { } eachWhere)
        {
            if (!Creates(fx.Kind) || eachModule is null) Err($"{path}.eachWhere", "逐列條件只能用在有 each 的新增效果");
            else if (eachWhere.Count == 0) Err($"{path}.eachWhere", "逐列條件至少要有一項");
            else
                for (var k = 0; k < eachWhere.Count; k++)
                    if (!await EachWhereValidAsync(eachWhere[k], eachModule, ct))
                        Err($"{path}.eachWhere[{k}]", "逐列條件要是明細上的下拉欄位，或明細的一般參照指向模組上的下拉欄位（只讀一層），選項至少一個且都屬於該欄位；onEmpty 只能是 skip 或 fail");
        }
        await CheckSetsAsync(source, eachModule, target, fx, path, errors, warnings, ct);
        if (fx.Lines is { } lines)
        {
            // 明細樣板（s3c K-01）：不能和表頭 each（逐列建平面記錄）同時用
            if (fx.Kind != "create" || eachModule is not null || !string.IsNullOrEmpty(fx.Each))
                Err($"{path}.lines", "明細樣板只能用在沒有 each 的新增效果（不能和逐列建立同時用）");
            else if (lines.Count is 0 or > MaxLines) Err($"{path}.lines", $"明細樣板要有 1 到 {MaxLines} 個");
            else await CheckLinesAsync(source, target, fx, lines, path, errors, warnings, ct);
        }
        if (fx.IsAllocationKind) await CheckAllocationAsync(source, eachModule, target, fx, path, errors, ct);
    }

    /// <summary>
    /// 逐參照記錄的明細同步（s4p2 K-05）：只用在 create，each.via 是來源上指向模組 V 的一般參照，each.lines 是 V 的明細模組，
    /// 目標是來源自己的明細模組，trace 是目標上指向 each.lines 的唯讀明細追溯欄位，而且要 sync（不寫事實，所以不同步會重複建列）；
    /// 不能和 each、lines、match、as 同時用。set 的 line 側是 each.lines 的列，公式的 {$parent.x} 是來源表頭。
    /// </summary>
    private async Task CheckEachViaAsync(
        Module source, EventEffect fx, string path, Dictionary<string, MessageRef[]> errors, List<string> warnings, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        const string Shape = "each.via 只能用在新增效果，要同時寫 trace 與 sync，不能和 each（字串）、lines、match、as 同時用";
        if (fx.Kind != "create" || fx.EachViaFieldId is null || fx.TraceFieldId is null || !fx.Sync || !string.IsNullOrEmpty(fx.Each)
            || fx.Lines is not null || fx.Match is not null || fx.As is not null || fx.EachWhere is not null)
        { Err($"{path}.each", Shape); return; }
        var target = await modules.GetByKeyAsync(fx.TargetModuleKey ?? "", includeChildren: true, ct);
        if (target is null || !target.IsWritable() || ModuleRelations.ParentKeyOf(target) != source.Key)
        { Err($"{path}.targetModuleKey", "目標必須是來源模組的明細模組"); return; }
        var via = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fx.EachViaFieldId && f.Status == FieldStatus.Active);
        if (via is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } viaTarget }
            || via.Config.Relation is ReferenceRelation.Detail or ReferenceRelation.LineTrace)
        { Err($"{path}.each.via", "each.via 必須是來源模組上、指向某個模組的一般參照欄位"); return; }
        var lines = await modules.GetByKeyAsync(fx.EachViaLines ?? "", includeChildren: true, ct);
        if (lines is null || ModuleRelations.ParentKeyOf(lines) != viaTarget.Key)
        { Err($"{path}.each.lines", "each.lines 必須是 each.via 指向的模組的明細模組"); return; }
        var trace = target.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fx.TraceFieldId && f.Status == FieldStatus.Active);
        if (trace is not { Type: FieldType.Reference, Config.Relation: ReferenceRelation.LineTrace, Config.ReadOnly: true, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } traceTarget }
            || traceTarget.Key != lines.Key || trace.Config.LinePick is not null)
        { Err($"{path}.trace", "trace 必須是目標上指向 each.lines 的唯讀明細追溯欄位（不可手選）"); return; }
        await CheckSetsAsync(source, lines, target, fx, path, errors, warnings, ct);
    }

    /// <summary>名稱 → （目標模組鍵、each）：前面效果以 as 命名的結果（s2g5 C-08）；每次驗證重建。</summary>
    private readonly Dictionary<string, (string Target, string? Each)> _asTargets = new(StringComparer.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex AsPattern = new(CodeFormats.ResultName);

    /// <summary>each 是來源明細的子表（s2g5 C-05：逐子表列）。</summary>
    private async Task<bool> IsSubLineOfAsync(Module each, Module source, CancellationToken ct) =>
        ModuleRelations.ParentKeyOf(each) is { } lineKey && await modules.GetByKeyAsync(lineKey, includeChildren: true, ct) is { } line
        && ModuleRelations.ParentKeyOf(line) == source.Key;

    /// <summary>
    /// 新增依鍵比對與命名結果（s2g5 C-08）：只用在 create；match 的欄位是目標的啟用欄位、都由本效果的 set 寫入（比對值取自 set），
    /// 最多 5 個；mode 是 use 或 reject。as 的名稱格式同 schema。
    /// </summary>
    private static void CheckMatchAndAs(EventEffect fx, Module target, string path, Dictionary<string, MessageRef[]> errors)
    {
        void Err(string key, string message) => errors.TryAdd(key, [MessageRef.Literal(message)]);
        if ((fx.Match is not null || fx.As is not null) && fx.Kind != "create") { Err($"{path}.match", "match 與 as 只能用在 create 效果"); return; }
        if (fx.As is { } asName && !AsPattern.IsMatch(asName)) Err($"{path}.as", "結果名稱只能用英文與數字、英文小寫開頭，至多 40 字");
        if (fx.Match is not { } match) return;
        if (match.Mode is not (EventMatch.Use or EventMatch.Reject)) Err($"{path}.match.mode", "比對方式只能是 use 或 reject");
        var targetFields = target.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).Select(f => f.Id).ToHashSet();
        var written = (fx.Set ?? []).Select(x => x.To).ToHashSet();
        if (match.FieldIds is not { Count: > 0 and <= 5 } || match.FieldIds.Distinct().Count() != match.FieldIds.Count
            || match.FieldIds.Any(id => !targetFields.Contains(id) || !written.Contains(id)))
            Err($"{path}.match.fields", "比對欄位要是目標模組的啟用欄位、由本效果的 set 寫入、不重複，1 到 5 個");
        if (match.Message is { } message && (match.Mode != EventMatch.Reject
                || CheckService.CheckMessageFields.Tokens(message).Any(t => !long.TryParse(t, out var id) || !targetFields.Contains(id))))
            Err($"{path}.match.message", "撞號訊息只能用在 reject，欄位佔位 {f:…} 必須是目標模組的欄位");
    }

    /// <summary>新增類效果：create 與佔用帳的 claim／release（s2g4 C-06）都會建出目標記錄，共用 each、line 邊與 $row 的規則。</summary>
    private static bool Creates(string? kind) => kind is "create" or EventEffect.ClaimKind or EventEffect.ReleaseKind;

    /// <summary>
    /// 佔用與釋放（s2g4 C-06，設計 §15.3 D-43）：目標宣告了佔用；key 是目標上的參照或明細追溯欄位，佔用（與沒有 keyFrom 的釋放）指向 each 或來源，
    /// 有 keyFrom 的釋放指向 keyFrom 的目標；佔用必有數量公式，可以讀履約欄位（佔用量本來就要跟著履約現況算）；onShort、altRatio 只給佔用，keyFrom 只給釋放；
    /// 對應不能寫鍵、數量、次數量、沖銷欄位，釋放也不能寫維度；佔用要寫第一個維度。
    /// 不鎖來源的佔用（s4p3 D-84）：每個維度都要追得回一個來源欄位（來源守衛才守得住），只收直接讀或經參照讀一層的欄位與固定值。
    /// </summary>
    private async Task CheckAllocationAsync(Module source, Module? each, Module target, EventEffect fx, string path,
        Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string key, string text) => errors.TryAdd(key, [MessageRef.Of(text)]);
        if ((await ledgers.GetByModuleAsync(target.Id, ct))?.Definition is not { Allocation: { } alloc } ledgerDef)
        {
            Err($"{path}.targetModuleKey", MessageText.EventAllocationTarget);
            return;
        }
        var claim = fx.Kind == EventEffect.ClaimKind;
        var side = each ?? source;
        var targetFields = target.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var sideFields = side.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var key = fx.KeyFieldId is { } keyId ? targetFields.GetValueOrDefault(keyId) : null;
        if (key is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } keyTarget }
            || key.Config.Relation is ReferenceRelation.Detail
            || (fx.KeyFrom is null || claim) && keyTarget.Key != side.Key)
            Err($"{path}.key", MessageText.EventAllocationKey);

        if (fx.Amount is { } amount)
        {
            var parsed = amount.Side == (each is null ? "header" : "line") ? FormulaParser.Parse(amount.Expr, side) : null;
            if (parsed is null || parsed.Error is not null || parsed.Type == FormulaValueType.Date) Err($"{path}.amount", MessageText.EventAllocationAmount);
        }
        else if (claim) Err($"{path}.amount", MessageText.EventAllocationAmount);

        if (fx.OnShort is not null && (!claim || fx.OnShort is not (EventEffect.OnShortPartial or EventEffect.OnShortReject)))
            Err($"{path}.onShort", MessageText.EventAllocationOnShort);
        if (fx.AltRatio is { } ratio && (!claim || alloc.AltFieldId is null || ratio.Side != (each is null ? "header" : "line")
            || sideFields.GetValueOrDefault(ratio.FieldId) is not { Type: FieldType.Integer or FieldType.Decimal or FieldType.Formula }))
            Err($"{path}.altRatio", MessageText.EventAllocationAltRatio);
        // 隱藏來源（審查 R2）：數量公式與換算率的結果寫進佔用帳，沒有「允許複製被隱藏的值」可勾，讀到隱藏或限定可見的欄位一律拒絕
        var hiddenSide = await HiddenAsync(side, ct);
        if (fx.Amount is { } hiddenAmount && FormulaParser.Parse(hiddenAmount.Expr, side).FieldRefs.FirstOrDefault(hiddenSide.Contains) is var ha and not 0)
            errors.TryAdd($"{path}.amount", [MessageRef.Of(MessageText.EventAllocationHiddenSource, sideFields.GetValueOrDefault(ha)?.LabelI18n.Resolve(requestLocale.Current) ?? ha.ToString(CultureInfo.InvariantCulture))]);
        if (fx.AltRatio is { } hiddenRatio && hiddenSide.Contains(hiddenRatio.FieldId))
            errors.TryAdd($"{path}.altRatio", [MessageRef.Of(MessageText.EventAllocationHiddenSource, sideFields.GetValueOrDefault(hiddenRatio.FieldId)?.LabelI18n.Resolve(requestLocale.Current) ?? "")]);
        if (fx.KeyFrom is { } keyFrom && (claim || keyFrom.Side != (each is null ? "header" : "line")
            || sideFields.GetValueOrDefault(keyFrom.FieldId) is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } fromTarget }
            || key?.Config.RefTarget?.Key != fromTarget.Key))
            Err($"{path}.keyFrom", MessageText.EventAllocationKeyFrom);

        var written = (fx.Set ?? []).Select(x => x.To).ToHashSet();
        var reserved = new List<long?> { fx.KeyFieldId, alloc.QtyFieldId, alloc.AltFieldId, ledgerDef.ReversalFieldId };
        if (!claim) reserved.AddRange(alloc.Dims.Select(d => (long?)d));
        if (reserved.Any(id => id is { } r && written.Contains(r))) Err($"{path}.set", MessageText.EventAllocationSet);
        if (claim && !written.Contains(alloc.Dims[0])) Err($"{path}.set", MessageText.EventAllocationDims);
        if (claim && !fx.FactLocksSource && (fx.Set ?? []).Any(x => alloc.Dims.Contains(x.To)
                && !(x.Formula is null && x.Lookup is null && x.Chain is null && (x.From is { Row: false, As: null } || x.From is null && x.Const is not null))))
            Err($"{path}.set", MessageText.EventAllocationDimSource);
    }

    /// <summary>逐列條件（s2e §4.10）：同 pb1 D-09 的明細條件，via 是 each 模組的一般參照、field 是下拉欄位、in 是它的選項。</summary>
    private async Task<bool> EachWhereValidAsync(EventEachWhere w, Module each, CancellationToken ct)
    {
        if (w is null || w.OnEmpty is not (null or EventEachWhere.Skip or EventEachWhere.Fail)) return false;
        var owner = each;
        if (w.ViaFieldId is { } viaId)
        {
            var via = each.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == viaId);
            if (via is null || !ConversionService.ConversionValidator.IsWhereVia(via)
                || await modules.GetByKeyAsync(via.Config.RefTarget!.Key, includeChildren: true, ct) is not { } target || ModuleRelations.IsDetail(target)) return false;
            owner = target;
        }
        var field = owner.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == w.FieldId && f.Status == FieldStatus.Active);
        if (w.Is is not null) return field is { Type: FieldType.Boolean } && w.OptionIds.Count == 0;   // 布林條件（s2g5）
        return field is { Type: FieldType.Enum } && w.OptionIds is { Count: > 0 } ids && ids.Distinct().Count() == ids.Count
               && ids.All(id => field.Options.Any(o => o.Id == id && o.Active));
    }

    private async Task CheckReverseRefAsync(EventInput input, EventEffect fx, Module target, string path, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var ofEffect = await ReversedEffectAsync(input, fx);
        if (ofEffect is not { Kind: "create" } || ofEffect.TargetModuleKey != target.Key)
            Err($"{path}.ofEffect", "必須指向某個自動動作裡、目標相同的新增效果");
    }

    /// <summary>reverse 效果沖的那個效果（ofEvent 是本事件時看這次的輸入）；找不到回 null。</summary>
    private async Task<EventEffect?> ReversedEffectAsync(EventInput input, EventEffect fx)
    {
        EventDefinition? of = null;
        if (fx.OfEvent == input.Key) of = input.Definition;
        else if (!string.IsNullOrEmpty(fx.OfEvent) && await events.GetByKeyAsync(fx.OfEvent, CancellationToken.None) is { } e) of = e.Definition;
        return of?.Effects.FirstOrDefault(x => x?.Code == fx.OfEffect);
    }

    /// <summary>
    /// 明細樣板（s3c K-01）：只用在沒有 each 的 create；每個樣板的 module 是目標的明細模組，each 是來源的明細模組（不收子表），
    /// eachWhere 同效果的逐列條件，skipIfZero 是目標明細的數字欄位；set 照一般對應規則，目標是那個明細模組。
    /// </summary>
    private async Task CheckLinesAsync(Module source, Module target, EventEffect fx, List<EventLineTemplate> lines, string path,
        Dictionary<string, MessageRef[]> errors, List<string> warnings, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var targetDetails = await modules.ListDetailModulesAsync(target.Key, ct);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var lp = $"{path}.lines[{i}]";
            var child = targetDetails.FirstOrDefault(d => d.Child.Key == line.ModuleKey).Child;
            if (child is null || await modules.GetByKeyAsync(child.Key, includeChildren: true, ct) is not { } lineTarget || !lineTarget.IsWritable())
            { Err($"{lp}.moduleKey", "必須是目標模組底下啟用中的明細模組"); continue; }
            Module? each = null;
            if (!string.IsNullOrEmpty(line.Each))
            {
                each = await modules.GetByKeyAsync(line.Each, includeChildren: true, ct);
                if (each is null || ModuleRelations.ParentKeyOf(each) != source.Key) { Err($"{lp}.each", "必須是來源模組的明細模組"); continue; }
            }
            if (line.EachWhere is { } eachWhere)
            {
                if (each is null) Err($"{lp}.eachWhere", "逐列條件只能用在有 each 的明細樣板");
                else if (eachWhere.Count == 0) Err($"{lp}.eachWhere", "逐列條件至少要有一項");
                else
                    for (var k = 0; k < eachWhere.Count; k++)
                        if (!await EachWhereValidAsync(eachWhere[k], each, ct))
                            Err($"{lp}.eachWhere[{k}]", "逐列條件要是明細上的下拉欄位，或明細的一般參照指向模組上的下拉欄位（只讀一層），選項至少一個且都屬於該欄位；onEmpty 只能是 skip 或 fail");
            }
            var numeric = lineTarget.Blocks.SelectMany(b => b.Fields)
                .Where(f => f.Status == FieldStatus.Active && f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent)
                .Select(f => f.Id).ToHashSet();
            var written = (line.Set ?? []).Where(s => s is not null).Select(s => s.To).ToHashSet();
            if (line.SkipIfZero is { } skip && (skip.Count == 0 || skip.Any(id => !numeric.Contains(id) || !written.Contains(id))))
                Err($"{lp}.skipIfZero", "跳過 0 的欄位要是目標明細模組的數字欄位（不含公式）、由這個樣板的 set 寫入，至少一個");
            if (line.Set is not { Count: > 0 }) { Err($"{lp}.set", "明細樣板至少要有一個對應"); continue; }
            await CheckSetsAsync(source, each, lineTarget, fx, lp, errors, warnings, ct, line.Set);
        }
    }

    /// <summary>
    /// ofRecord（s2e §4.6）：來源模組上、指向來源模組自己的啟用參照欄位（沖銷記錄的「沖銷對象」）；ofEvent 必須是同一個來源模組上的事件。
    /// </summary>
    private async Task CheckOfRecordAsync(EventInput input, Module source, EventEffect fx, long ofRecord, string path,
        Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        var field = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == ofRecord && f.Status == FieldStatus.Active);
        if (field is not { Type: FieldType.Reference } || field.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt || rt.Key != source.Key)
            errors.TryAdd($"{path}.ofRecord", ["ofRecord 必須是來源模組上、指向來源模組自己的啟用參照欄位"]);
        var sameSource = fx.OfEvent == input.Key
            || (!string.IsNullOrEmpty(fx.OfEvent) && await events.GetByKeyAsync(fx.OfEvent, ct) is { } e && e.SourceModuleId == source.Id);
        if (!sameSource) errors.TryAdd($"{path}.ofEvent", ["有 ofRecord 時，ofEvent 必須是同一個來源模組上的自動動作"]);
    }

    /// <param name="lineSets">明細樣板（s3c K-01）的 set；有值時 target 是目標明細模組、each 是樣板的 each，path 是樣板的路徑。</param>
    private async Task CheckSetsAsync(
        Module source, Module? each, Module target, EventEffect fx, string path,
        Dictionary<string, MessageRef[]> errors, List<string> warnings, CancellationToken ct, List<EventSet>? lineSets = null)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var sets = lineSets ?? fx.Set ?? [];
        if (sets.Count > MaxSets) { Err($"{path}.set", $"每個效果至多 {MaxSets} 個對應"); return; }
        var targetFields = target.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var sourceFields = source.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var lineFields = each?.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var hiddenSource = await HiddenAsync(source, ct);
        var hiddenLine = each is null ? [] : await HiddenAsync(each, ct);
        var seen = new HashSet<long>();

        for (var j = 0; j < sets.Count; j++)
        {
            var s = sets[j];
            var sp = $"{path}.set[{j}]";
            if (!targetFields.TryGetValue(s.To, out var dst)) { Err($"{sp}.to", "目的欄位必須是目標模組的啟用欄位"); continue; }
            if (!seen.Add(s.To)) Err($"{sp}.to", "目的欄位不能重複");
            // $row（s2e §4.10）：目前列的 Id 寫進指向 each 模組的明細追溯欄位；寫入走系統鍵，挑選條件照系統身分驗證
            // $self（s3c 設計 §6.5，格式 34）：來源記錄本身的 Id 寫進指向來源模組的一般參照（例：分錄記下它的來源單據）；新增效果才有
            if (s.From is { Row: true, Side: "header" })
            {
                if (!Creates(fx.Kind)) Err($"{sp}.from", "$self 只能用在新增效果");
                else if (dst is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } selfTarget }
                         || dst.Config.Relation is ReferenceRelation.Detail or ReferenceRelation.LineTrace || selfTarget.Key != source.Key)
                    Err($"{sp}.to", $"$self 只能寫到指向「{source.NameI18n.Resolve(requestLocale.Current)}」的一般參照欄位");
                if (s.Formula is not null || s.Const is not null || s.Lookup is not null || s.Chain is not null) Err(sp, SourceOneOf);
                continue;
            }
            if (s.From is { Row: true } row)
            {
                if (!Creates(fx.Kind) || each is null || row.Side != "line")
                    Err($"{sp}.from", "$row 只能用在有 each 的新增效果、side 為 line");
                else if (dst is not { Type: FieldType.Reference, Config.Relation: ReferenceRelation.LineTrace, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } rowTarget }
                         || rowTarget.Key != each.Key)
                    Err($"{sp}.to", $"$row 只能寫到指向「{each.NameI18n.Resolve(requestLocale.Current)}」的明細追溯欄位");
                if (s.Formula is not null || s.Const is not null || s.Lookup is not null || s.Chain is not null) Err(sp, SourceOneOf);
                continue;
            }
            if (FieldRules.IsComputed(dst.Type) || dst.Type == FieldType.Reference && dst.Config.Relation is ReferenceRelation.Detail or ReferenceRelation.LineTrace)
                Err($"{sp}.to", "目的欄位不能是公式、彙總、自動編號、明細參照或明細追溯欄位");

            var kinds = (s.From is not null ? 1 : 0) + (s.Formula is not null ? 1 : 0) + (s.Const is not null ? 1 : 0)
                + (s.Lookup is not null ? 1 : 0) + (s.Chain is not null ? 1 : 0);
            if (kinds != 1) { Err(sp, SourceOneOf); continue; }
            if (s.Chain is { } chain)
            {
                // 取值鏈（s3c K-02）：每個來源各自照單一來源的規則檢查
                if (chain.Count is 0 or > MaxChain) { Err($"{sp}.chain", $"取值鏈要有 1 到 {MaxChain} 個來源"); continue; }
                for (var k = 0; k < chain.Count; k++)
                {
                    var src = chain[k];
                    if (src is null || (src.From is not null ? 1 : 0) + (src.Formula is not null ? 1 : 0) + (src.Const is not null ? 1 : 0) + (src.Lookup is not null ? 1 : 0) != 1)
                    { Err($"{sp}.chain[{k}]", "取值鏈的每個來源必須且只能指定 from、formula、const、lookup 其中之一"); continue; }
                    if (src.From is { Row: true } or { As: not null }) { Err($"{sp}.chain[{k}].from", "取值鏈的來源不能用 $row 或 as"); continue; }
                    await CheckOneAsync(new EventSet(s.To, src.From, src.Formula, src.Const, s.AllowHiddenSource) { Lookup = src.Lookup }, dst, $"{sp}.chain[{k}]");
                }
                continue;
            }
            await CheckOneAsync(s, dst, sp);
        }

        async Task CheckOneAsync(EventSet s, Field dst, string sp)
        {
            if (s.Lookup is { } lookup) { await CheckLookupAsync(lookup, s, dst, sp, fx, sourceFields, lineFields, errors, ct); return; }
            // from.as（s2g5 C-08）：前面效果命名的結果；目的是指向那個結果模組的一般參照；有 each 時要同一個 each（同一列的結果）或結果沒有 each
            if (s.From is { As: { } asRef })
            {
                if (!_asTargets.TryGetValue(asRef, out var produced))
                    Err($"{sp}.from.as", $"找不到前面效果命名的結果「{asRef}」");
                else if (dst is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } asTarget }
                         || dst.Config.Relation is ReferenceRelation.Detail or ReferenceRelation.LineTrace || asTarget.Key != produced.Target)
                    Err($"{sp}.to", "引用結果的目的欄位要是指向該結果模組的一般參照");
                else if (produced.Each is not null && produced.Each != fx.Each)
                    Err($"{sp}.from.as", "逐列建立的結果只能由同一個 each 的效果引用");
                return;
            }

            if (s.From is { ViaFieldId: { } viaId } viaFrom)
            {
                // set[].from.via（s2e §4.11）：side header、來源上的一般參照（不含明細與明細追溯）指向模組，讀一層；目標欄位規則同一般複製。
                // s2g5：side line 時是 each 模組上的參照，可以是指向所屬明細列的明細參照（子表列讀上一層），不含明細追溯
                var lineVia = viaFrom.Side == "line" && lineFields is not null;
                var via = lineVia ? lineFields!.GetValueOrDefault(viaId) : sourceFields.GetValueOrDefault(viaId);
                if (viaFrom.Side != "header" && !lineVia || via is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } viaTarget }
                    || via.Config.Relation is ReferenceRelation.LineTrace || via.Config.Relation is ReferenceRelation.Detail && !lineVia
                    || await modules.GetByKeyAsync(viaTarget.Key, includeChildren: true, ct) is not { } viaModule)
                {
                    Err($"{sp}.from.via", "via 必須是來源模組上、指向某個模組的一般參照欄位，side 為 header（或 each 模組上的參照，side 為 line）");
                    return;
                }
                var viaFields = viaModule.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
                if (!viaFields.TryGetValue(viaFrom.FieldId, out var viaSrc)) { Err($"{sp}.from.fieldId", "來源欄位不屬於 via 指向的模組"); return; }
                if (!FieldRules.CopyCompatible(viaSrc, dst, allowReference: true)) Err($"{sp}.from", "來源與目的欄位型別不相容");
                if ((await HiddenAsync(viaModule, ct)).Contains(viaSrc.Id) && !s.AllowHiddenSource) Err($"{sp}.allowHiddenSource", HiddenMessage(viaSrc));
                if (ModuleRelations.DependsOnRollup(viaModule, viaSrc)) Err($"{sp}.from.fieldId", RollupMessage(viaSrc));
                if (viaSrc.Config.TraceTotal is not null) Err($"{sp}.from.fieldId", TraceTotalMessage(viaSrc));
            }
            else if (s.From is { } from)
            {
                var fields = SideFields(from.Side, fx, sourceFields, lineFields, out var hidden, hiddenSource, hiddenLine);
                if (fields is null) { Err($"{sp}.from.side", "side 必須是 header，或有 each 的 line"); return; }
                if (!fields.TryGetValue(from.FieldId, out var src)) { Err($"{sp}.from.fieldId", "來源欄位不屬於該邊的模組"); return; }
                if (fx.Kind == "update" && from.Side != "header") Err($"{sp}.from.side", "update 效果只能用 header");
                if (!FieldRules.CopyCompatible(src, dst, allowReference: true)) Err($"{sp}.from", "來源與目的欄位型別不相容");
                if (hidden.Contains(src.Id) && !s.AllowHiddenSource) Err($"{sp}.allowHiddenSource", HiddenMessage(src));
                if (await VolatileRollupAsync(from.Side == "line" ? each! : source, src, ct)) Err($"{sp}.from.fieldId", RollupMessage(src));
                if (src.Config.TraceTotal is not null) Err($"{sp}.from.fieldId", TraceTotalMessage(src));
            }
            else if (s.Formula is { } formula)
            {
                var fields = SideFields(formula.Side, fx, sourceFields, lineFields, out var hidden, hiddenSource, hiddenLine);
                var module = formula.Side == "line" ? each : source;
                if (fields is null || module is null) { Err($"{sp}.formula.side", "side 必須是 header，或有 each 的 line"); return; }
                // 明細側公式可用 {$parent.x} 讀來源表頭（s4p2 K-05）
                var parsed = FormulaParser.Parse(formula.Expr, module, formula.Side == "line" ? source : null);
                if (parsed.Error is not null) { Err($"{sp}.formula", $"公式不正確：{parsed.Error}"); return; }
                if (!s.AllowHiddenSource && parsed.ParentRefs.FirstOrDefault(hiddenSource.Contains) is var hp and not 0)
                    Err($"{sp}.allowHiddenSource", HiddenMessage(sourceFields[hp]));
                var numeric = dst.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent;
                if (parsed.Type == FormulaValueType.Date ? dst.Type != FieldType.Date : !numeric)
                    Err($"{sp}.formula", "公式結果型別與目的欄位不相容");
                if (!s.AllowHiddenSource && parsed.FieldRefs.FirstOrDefault(hidden.Contains) is var h and not 0)
                    Err($"{sp}.allowHiddenSource", HiddenMessage(fields[h]));
                foreach (var rolled in parsed.FieldRefs.Where(fields.ContainsKey).Select(id => fields[id]))
                    if (await VolatileRollupAsync(module, rolled, ct)) { Err($"{sp}.formula", RollupMessage(rolled)); break; }
                if (parsed.FieldRefs.Where(fields.ContainsKey).Select(id => fields[id]).FirstOrDefault(f => f.Config.TraceTotal is not null) is { } total)
                    Err($"{sp}.formula", TraceTotalMessage(total));
            }
            else if (s.Const is { ValueKind: JsonValueKind.String } c && c.GetString() == "today" && dst.Type is not FieldType.Date)
                Err($"{sp}.const", "\"today\" 只能用在日期欄位");
        }

        if (Creates(fx.Kind))
        {
            var covered = sets.Select(s => s.To).ToHashSet();
            // 明細樣板：指向表頭的明細參照由建立流程寫入
            if (lineSets is not null && ModuleRelations.DetailFieldOf(target) is { } parentRef) covered.Add(parentRef.Id);
            // 逐參照記錄的明細同步（K-05）：表頭參照由修改流程寫入、追溯由效果寫入
            if (fx.EachViaFieldId is not null && ModuleRelations.DetailFieldOf(target) is { } syncParent) covered.Add(syncParent.Id);
            if (fx.TraceFieldId is { } traceField) covered.Add(traceField);
            // 佔用帳的鍵、數量、次數量由核心寫入
            if (fx.IsAllocationKind && (await ledgers.GetByModuleAsync(target.Id, ct))?.Definition.Allocation is { } a)
            {
                if (fx.KeyFieldId is { } k) covered.Add(k);
                covered.Add(a.QtyFieldId);
                if (a.AltFieldId is { } alt) covered.Add(alt);
                if (fx.Kind == EventEffect.ReleaseKind) covered.UnionWith(a.Dims);
            }
            foreach (var f in targetFields.Values.Where(f => f.Config is { Required: true, DefaultValue: null, DefaultToday: false } && !FieldRules.IsComputed(f.Type) && !covered.Contains(f.Id)))
                warnings.Add($"效果 {fx.Code}：目標模組的必填欄位「{f.LabelI18n.Resolve(requestLocale.Current)}」沒有對應也沒有預設值");
        }
    }

    /// <summary>
    /// 事件查表（s3c K-02）：查表模組是啟用、非明細的模組；取值欄位與目的欄位型別相容；啟用欄位是布林；條件 1 到 5 個，
    /// 每個是查表模組的欄位、值取自 from（表頭或 each 列的欄位，不經參照）或 const。以系統身分讀時，取值欄位對某些群組隱藏就要 allowHiddenSource。
    /// </summary>
    private async Task CheckLookupAsync(EventLookup lookup, EventSet s, Field dst, string sp, EventEffect fx,
        Dictionary<long, Field> sourceFields, Dictionary<long, Field>? lineFields, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);
        var module = await modules.GetByKeyAsync(lookup.ModuleKey ?? "", includeChildren: true, ct);
        if (module is null || !module.IsReadable() || ModuleRelations.IsDetail(module)) { Err($"{sp}.lookup.module", "查表模組必須是啟用中、不是明細的模組"); return; }
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        if (!fields.TryGetValue(lookup.ValueFieldId, out var value)) Err($"{sp}.lookup.value", "取值欄位必須是查表模組的啟用欄位");
        else
        {
            if (!FieldRules.CopyCompatible(value, dst, allowReference: true)) Err($"{sp}.lookup.value", "取值欄位與目的欄位型別不相容");
            if (lookup.AsSystem && !s.AllowHiddenSource && (await HiddenAsync(module, ct)).Contains(value.Id)) Err($"{sp}.allowHiddenSource", HiddenMessage(value));
            if (ModuleRelations.DependsOnRollup(module, value)) Err($"{sp}.lookup.value", RollupMessage(value));
        }
        if (lookup.ActiveFieldId is { } active && fields.GetValueOrDefault(active) is not { Type: FieldType.Boolean })
            Err($"{sp}.lookup.active", "啟用欄位必須是查表模組的布林欄位");
        if (lookup.Match is not { Count: > 0 and <= MaxLookupMatch }) { Err($"{sp}.lookup.match", $"查表條件要有 1 到 {MaxLookupMatch} 個"); return; }
        for (var k = 0; k < lookup.Match.Count; k++)
        {
            var m = lookup.Match[k];
            var mp = $"{sp}.lookup.match[{k}]";
            if (m is null || !fields.ContainsKey(m.FieldId)) { Err(mp, "查表條件的欄位必須是查表模組的啟用欄位"); continue; }
            if ((m.From is not null) == (m.Const is not null)) { Err(mp, "查表條件必須且只能指定 from 或 const 其中之一"); continue; }
            if (m.From is not { } from) continue;
            var sideFields = SideFields(from.Side, fx, sourceFields, lineFields, out _, [], []);
            if (from is { Row: true } or { As: not null } || from.ViaFieldId is not null || sideFields is null || !sideFields.ContainsKey(from.FieldId))
                Err($"{mp}.from", "查表條件的 from 必須是表頭（或有 each 時明細列）上的欄位，不經參照");
        }
    }

    /// <summary>
    /// 事件來源會不會隨記帳後的子記錄漂移（事件設計 §4.7）：彙總欄位或依賴彙總的公式一律算會漂移，
    /// 唯一例外是「本模組自己明細的彙總」且引用的明細欄位都不是履約欄位、履約衍生公式或彙總（s3c4：單據記帳時帶表頭合計）——
    /// 來源一經記帳，事實鎖連明細一起凍結（EventFactLock 擋新增與修改明細列、FactBackstopStage 兜底），這種彙總不會再變。
    /// 指向本模組的其他模組（非明細）的彙總、經參照讀一層的來源照舊擋。
    /// </summary>
    private async Task<bool> VolatileRollupAsync(Module m, Field f, CancellationToken ct, HashSet<long>? seen = null)
    {
        seen ??= [];
        if (!seen.Add(f.Id)) return false;
        if (f.Type == FieldType.Rollup)
        {
            if (f.Config.Rollup is not { } cfg || await modules.GetByFieldIdAsync(cfg.SourceFieldId, ct) is not { } owner
                || await modules.GetByIdAsync(owner.Id, includeChildren: true, ct) is not { } child
                || ModuleRelations.DetailFieldOf(child) is not { } parentRef || parentRef.Id != cfg.SourceFieldId || parentRef.Config.RefTarget?.Key != m.Key)
                return true;
            var derived = FormulaGraph.TraceDerived(child);
            var byId = child.Blocks.SelectMany(b => b.Fields).ToDictionary(x => x.Id);
            return ModuleRelations.RollupDependenciesOf(child, f).Any(id => byId.TryGetValue(id, out var dep)
                && (dep.Config.TraceTotal is not null || derived.Contains(id) || dep.Type == FieldType.Rollup));
        }
        if (f.Type != FieldType.Formula) return false;
        var fields = m.Blocks.SelectMany(b => b.Fields).ToDictionary(x => x.Id);
        foreach (var id in FormulaGraph.RefsOf(f))
            if (fields.TryGetValue(id, out var dep) && await VolatileRollupAsync(m, dep, ct, seen)) return true;
        return false;
    }

    /// <summary>履約欄位不能被事件讀取（s2e §4.4「其他」）：它隨來源單據重算，複製出去的事實會漂移。</summary>
    private string TraceTotalMessage(Field f) =>
        messages.Get(requestLocale.Current, MessageText.TraceTotalEventSource, f.LabelI18n.Resolve(requestLocale.Current));

    private string RollupMessage(Field f) =>
        $"來源欄位「{f.LabelI18n.Resolve(requestLocale.Current)}」是彙總欄位或依賴彙總的公式；彙總會隨子記錄變動，複製後與已記帳的帳務失配，不能當來源";

    private string HiddenMessage(Field f) =>
        $"來源欄位「{f.LabelI18n.Resolve(requestLocale.Current)}」對某些群組設為隱藏或限定可見；複製會把看不到的值帶到目標模組，必須在該對應明確允許（allowHiddenSource）";

    private static Dictionary<long, Field>? SideFields(
        string side, EventEffect fx, Dictionary<long, Field> sourceFields, Dictionary<long, Field>? lineFields,
        out HashSet<long> hidden, HashSet<long> hiddenSource, HashSet<long> hiddenLine)
    {
        hidden = side == "line" ? hiddenLine : hiddenSource;
        if (side == "header") return sourceFields;
        return side == "line" && Creates(fx.Kind) ? lineFields : null;
    }

    /// <summary>事件的 update 效果不能把目標的狀態改成需簽核轉移的目標狀態（簽核設計 §5.3）。</summary>
    private async Task CheckApprovalPushAsync(EventInput input, Dictionary<string, MessageRef[]> errors, CancellationToken ct)
    {
        var ev = new ModuleEvent { Key = input.Key, Definition = input.Definition };
        for (var i = 0; i < input.Definition.Effects.Count; i++)
        {
            var fx = input.Definition.Effects[i];
            if (fx.Kind != "update") continue;
            var target = await modules.GetByKeyAsync(fx.TargetModuleKey ?? "", includeChildren: true, ct);
            if (target?.Workflow is not { } wf) continue;
            var labels = target.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId)?.Options
                .ToDictionary(o => o.Id, o => o.LabelI18n.Resolve(requestLocale.Current)) ?? [];
            var single = new ModuleEvent { Key = ev.Key, Definition = ev.Definition with { Effects = [fx] } };
            if (ApprovalEventCrossCheck.Find(target, wf, [single]).FirstOrDefault() is { EventKey: not null } hit)
                errors.TryAdd($"definition.effects[{i}]", [ApprovalMessages.EventPushes(hit.EventKey, labels.GetValueOrDefault(hit.To) ?? hit.To.ToString())]);
        }
    }

    /// <summary>
    /// #5：目標記錄在簽核鎖定狀態時，寫入後盾只放行解鎖那一筆「之後」的變動。同一個自動動作裡把目標轉出鎖定狀態的效果（同目標、同參照），
    /// 它自己與排在它前面的效果改鎖定欄位會讓整次儲存失敗；最後一個狀態對應又設回鎖定狀態時，這個動作裡改鎖定欄位都會失敗。存檔時提醒（不擋：目標沒鎖定時照常可用）。狀態不是常數的對應判不出去向，不提醒。
    /// </summary>
    private async Task WarnLockedChangesAsync(EventDefinition def, List<string> warnings, CancellationToken ct)
    {
        foreach (var group in def.Effects.Where(fx => fx.Kind == "update").GroupBy(fx => (fx.TargetModuleKey, fx.Via)))
        {
            var target = await modules.GetByKeyAsync(group.Key.TargetModuleKey ?? "", includeChildren: true, ct);
            if (target?.Workflow is not { } wf) continue;
            var locked = await locks.ForModuleAsync(target, null, ct);
            if (locked.FieldIds.Count == 0) continue;
            var effects = group.ToList();
            var states = effects.SelectMany((fx, i) => (fx.Set ?? []).Where(s => s.To == wf.StatusFieldId)
                .Select(s => (Index: i, To: ApprovalEventCrossCheck.OptionOf(s.Const)))).ToList();
            var unlock = states.FindIndex(s => s.To is { } to && !locked.IsLockedState(to));
            if (unlock < 0) continue;
            // 後盾只在最後狀態不鎖定時認解鎖界線：最後又設回鎖定狀態時，界線之後的修改一樣被擋
            var relock = locked.IsLockedState(states[^1].To) ? effects[states[^1].Index] : null;
            var unlocking = effects[states[unlock].Index];
            foreach (var fx in relock is null ? effects.Take(states[unlock].Index + 1) : effects)
                foreach (var field in (fx.Set ?? []).Where(s => locked.FieldIds.Contains(s.To))
                    .Select(s => target.Blocks.SelectMany(b => b.Fields).First(f => f.Id == s.To)))
                    warnings.Add(messages.Get(requestLocale.Current,
                        relock is null ? MessageText.EventLockedFieldWarning : MessageText.EventRelockedFieldWarning,
                        fx.Code, field.LabelI18n.Resolve(requestLocale.Current), (relock ?? unlocking).Code));
        }
    }

    /// <summary>
    /// 對某些群組看不到的來源欄位：設為 Hidden 的欄位，加上限定可見的貢獻欄位（共用主檔 §6）與引用它們的公式（逐層，含停用中的公式），
    /// 後兩者和 PermissionResolver 算 hidden 的規則一致（審查必修 4）。
    /// </summary>
    public Task<HashSet<long>> HiddenAsync(Module m, CancellationToken ct) =>
        // 被任一群組設成隱藏的欄位與限定可見的貢獻欄位，一起做公式、表頭（$parent）與彙總的閉包（權限軸設計 M5 擴大、s3c4 複審必修 A）：
        // 引用它們的公式、經彙總或明細公式間接讀到它們的欄位都算隱藏來源，不能繞過「允許複製被隱藏的值」
        new HiddenClosure(modules, async (x, token) =>
        {
            var seed = (await permissions.LoadModuleRowsAsync(x, token)).FieldPermissions.Where(p => p.Access == FieldAccess.Hidden).Select(p => p.FieldId).ToHashSet();
            seed.UnionWith(x.Blocks.SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted).Select(f => f.Id));
            return seed;
        }).OfAsync(m, ct);

    /// <summary>此事件（啟用時）加入既有的啟用事件後，圖上是否有包含它的環。</summary>
    private async Task<List<string>?> FindCycleAsync(EventInput input, Module source, CancellationToken ct)
    {
        var all = (await events.ListAsync(ct)).Where(e => e.Active && e.Key != input.Key).ToList();
        var sourceKeys = await SourceKeysAsync(all, ct);
        var nodes = new List<EventGraph.Node>();
        foreach (var e in all)
            nodes.Add(await NodeAsync(e.Key, sourceKeys[e.SourceModuleId], e.Definition, ct));
        nodes.Add(await NodeAsync(input.Key, source.Key, input.Definition, ct));
        return EventGraph.FindCycleThrough(input.Key, nodes);
    }

    private async Task<Dictionary<long, string>> SourceKeysAsync(List<ModuleEvent> all, CancellationToken ct)
    {
        var result = new Dictionary<long, string>();
        foreach (var id in all.Select(e => e.SourceModuleId).Distinct())
            if (await modules.GetByIdAsync(id, includeChildren: false, ct) is { } m) result[id] = m.Key;
        return result;
    }

    /// <summary>把事件轉成圖節點。公開給執行期與套件開啟使用，同一套判斷。</summary>
    public async Task<EventGraph.Node> NodeAsync(string key, string sourceKey, EventDefinition def, CancellationToken ct)
    {
        var writes = new List<EventGraph.Write>();
        foreach (var fx in def.Effects)
        {
            if (fx.Kind == "custom")
            {
                foreach (var w in handlers.Find(fx.Handler)?.DeclareWrites(fx.Args) ?? [])
                    writes.Add(new EventGraph.Write(w.ModuleKey, w.Create, [], w.TouchesStatus));
                continue;
            }
            if (fx.TargetModuleKey is not { } targetKey) continue;
            if (Creates(fx.Kind) || fx.Kind == "reverse")
            {
                writes.Add(new EventGraph.Write(targetKey, true, [], false));
                // 明細樣板（s3c K-01）：同一請求建立的目標明細列也算建立
                foreach (var line in fx.Lines ?? []) writes.Add(new EventGraph.Write(line.ModuleKey, true, [], false));
                continue;
            }
            var target = await modules.GetByKeyAsync(targetKey, includeChildren: true, ct);
            var set = (fx.Set ?? []).Select(s => s.To).ToHashSet();
            // 設了公式的輸入欄位，同一筆記錄的公式欄位跟著變，監看公式欄位的 update 事件也可能被觸發
            var changed = target is null ? set : WithDependentFormulas(target, set);
            writes.Add(new EventGraph.Write(targetKey, false, changed, target?.Workflow is { } wf && set.Contains(wf.StatusFieldId)));
        }
        return new EventGraph.Node(key, sourceKey, def.Trigger, writes);
    }

    private static HashSet<long> WithDependentFormulas(Module target, HashSet<long> set)
    {
        var result = new HashSet<long>(set);
        var formulas = target.Blocks.SelectMany(b => b.Fields).Where(f => f is { Type: FieldType.Formula, Status: FieldStatus.Active }).ToList();
        bool grew;
        do
        {
            grew = false;
            foreach (var f in formulas)
                if (!result.Contains(f.Id) && FormulaGraph.RefsOf(f).Any(result.Contains)) { result.Add(f.Id); grew = true; }
        } while (grew);
        return result;
    }
}
