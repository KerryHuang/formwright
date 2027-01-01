using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Observability;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.CheckService;

/// <summary>
/// 寫入後的跨記錄驗證（設計 §2 步驟 10、§5.2）：對本次請求寫過的每一筆記錄，取「寫入前」與「寫入後」兩個狀態，
/// 符合 where 的狀態各自決定一個組，去重後逐組聚合比對。互斥由 SQLite 的 BEGIN IMMEDIATE 提供（設計 §7），
/// 這裡只負責「在同一個交易、寫完之後」求值。
/// </summary>
public partial class CheckStage(
    IWriteJournal journal, IModuleRepository modules, IRecordRepository records, ICheckRepository checks, IUnitOfWork uow, CheckEvaluator evaluator, RuleFailureNote notes,
    IPolicyReader policies, RequestLocale requestLocale, AppService.Integrations.TemplatePartnerScan templatePartners,
    WriteAcknowledgement acknowledgement, Domain.FieldTypes.FieldTypeRegistry registry, Common.Time.IBusinessTime time,
    References.ErrorAudience audience, Common.Localization.IMessageCatalog catalog)
    : IWriteStage
{
    public const string TooBig = "數值太大，無法精確加總（此欄位被存檔檢查引用）";

    public int Order => 11;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) => EvaluateAsync(JournalView.Merge(journal.Entries), ct, journal.Entries);

    /// <summary>
    /// 對指定的（已合併）日誌項目跑檢查：寫入前與寫入後兩邊的組都驗。管線外的自動轉移協調者（s2e §4.9「管線外的狀態後檢查」）
    /// 在整批狀態寫入完成後，以本批的項目呼叫同一份評估，語意與這個階段相同。
    /// <paramref name="raw"/>：未合併的日誌；進入狀態時才驗的檢查（D-105）依它逐筆找「實際發生的狀態進入」，
    /// 同一個請求連續轉移（A → B → C）時中間狀態 B 也會驗（fix2 N4）。沒給就用合併後的項目。
    /// </summary>
    public async Task<ServiceResult?> EvaluateAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct, IReadOnlyList<JournalEntry>? raw = null)
    {
        if (merged.Count == 0) return null;
        merged = await WithDetailsOfCancelToggledAsync(merged, ct);

        var violations = new List<string>();
        var warnings = new List<WriteWarning>();   // 警告等級（s2g4 C-07）：確認後放行
        var flushed = false;
        var groupCount = 0;
        List<string>? templatePartnerChecks = null;
        async Task<IReadOnlyList<ModuleCheck>> ActiveAsync(long moduleId, bool onEnter)
        {
            var active = (await checks.ListActiveByModuleAsync(moduleId, ct)).Where(c => c.Definition.OnEnter is not null == onEnter).ToList();
            if (active.Count == 0) return active;
            // 夥伴是範本的整合登記的檢查不執行，即使調和還沒把它停用（範本套件設計 §7.5）
            templatePartnerChecks ??= [.. (await templatePartners.ItemsAsync(ct)).Checks];   // 有候選檢查時才讀
            return templatePartnerChecks.Count == 0 ? active : active.Where(c => !templatePartnerChecks.Contains(c.Key)).ToList();
        }
        async Task FlushAsync()
        {
            if (flushed) return;
            await uow.CommitAsync(ct);   // 先把本次請求的變更刷進資料庫，聚合才看得到
            flushed = true;
        }

        foreach (var byModule in merged.GroupBy(e => e.ModuleId))
        {
            var active = await ActiveAsync(byModule.Key, onEnter: false);
            if (active.Count == 0) continue;
            await FlushAsync();
            var module = (await modules.GetByIdAsync(byModule.Key, includeChildren: true, ct))!;
            foreach (var check in active)
                if (await EvaluateCheckAsync(module, check, [.. byModule], null) is { } failure) return failure;
        }

        // 進入狀態時才驗的檢查（D-105）：表頭進入指定狀態時，把它底下屬於檢查模組的列全部當成寫入後的狀態評估
        // 去重在 when 成立、asOf 求出之後（最終審查 F檢1）：同一個請求兩次進入同一狀態時，各次依當次的表頭值判斷；
        // 只有「同一表頭、同一檢查、同一個 asOf」才視為重複（列都讀自目前資料，結果相同），違規訊息另由 violations 去重
        var evaluatedOnce = new HashSet<(long RecordId, long CheckId, DateOnly? AsOf)>();
        foreach (var (header, entry) in await StatusChangedHeadersAsync(raw ?? merged, ct))
        {
            var statusKey = header.Workflow!.StatusFieldKey;
            var now = OptionOf(RecordValueProcessor.Parse(entry.AfterValues), statusKey);
            var was = entry.BeforeValues is null ? null : OptionOf(RecordValueProcessor.Parse(entry.BeforeValues), statusKey);
            foreach (var (child, rowsAsync) in await DescendantsAsync(header, entry.RecordId, ct))
            {
                var entering = (await ActiveAsync(child.Id, onEnter: true)).Where(c => c.Definition.OnEnter is { } on
                    && on.StatusFieldId == header.Workflow.StatusFieldId && now is { } n && on.States.Contains(n) && (was is not { } w || !on.States.Contains(w))).ToList();
                if (entering.Count == 0) continue;
                await FlushAsync();
                var entries = (await rowsAsync()).Select(r => new JournalEntry(0, r.Id, child.Id, JournalKind.Modified, null, false, r.ValuesJson, false, true, r.OwnerUserId)).ToList();
                if (entries.Count == 0) continue;
                var headerValues = RecordValueProcessor.Parse(entry.AfterValues);
                // 明細清單只帶欄位、沒帶下拉選項；條件引用下拉欄位要載完整的模組，否則選項值被當成格式錯誤
                var full = (await modules.GetByIdAsync(child.Id, includeChildren: true, ct))!;
                foreach (var check in entering)
                {
                    if (check.Definition.OnEnter!.When is { ValueKind: System.Text.Json.JsonValueKind.Object } when)
                    {
                        var parsed = ConditionParser.Parse(when, header, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
                        if (parsed.Error is not null)
                        {
                            notes.Add(RuleFailureTag.Check, check.Id, RuleErrorCodes.CheckConditionInvalid, child.Key, check.Key, RuleIncidents.EditorOf(check));
                            return ServiceResult.Conflict($"檢查「{check.Key}」的條件已不可用：{parsed.Error}", RuleErrorCodes.CheckConditionInvalid);
                        }
                        if (!ConditionEvaluator.Evaluate(parsed.Node, headerValues, registry, time.Today)) continue;
                    }
                    DateOnly? asOf = check.Definition.OnEnter!.AsOfFieldId is { } d && headerValues.GetValueOrDefault($"f_{d}") is { ValueKind: System.Text.Json.JsonValueKind.String } text
                        && DateOnly.TryParse(text.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var day) ? day : null;
                    if (!evaluatedOnce.Add((entry.RecordId, check.Id, asOf))) continue;
                    if (await EvaluateCheckAsync(full, check, entries, asOf) is { } failure) return failure;
                }
            }
        }

        async Task<ServiceResult?> EvaluateCheckAsync(Module module, ModuleCheck check, IReadOnlyList<JournalEntry> byModule, DateOnly? asOf)
        {
            try
            {
                var (prepared, failure) = await evaluator.PrepareAsync(module, check, ct);
                if (prepared is not null) prepared.AsOf = asOf;
                if (failure is not null)
                {
                    // 條件已不可用（引用的欄位被刪等）：已知錯誤碼，請求失敗時開客戶設定事件（維運設計 §17.2.2）；設計器試算不經這裡
                    if (failure.IsConflict)
                        notes.Add(RuleFailureTag.Check, check.Id, RuleErrorCodes.CheckConditionInvalid, module.Key, check.Key, RuleIncidents.EditorOf(check));
                    return failure.IsConflict ? ServiceResult.Conflict(failure.Message, RuleErrorCodes.CheckConditionInvalid) : failure;
                }

                if (await TooLargeAsync(module, prepared!, byModule, ct) is { } big) return ServiceResult.Invalid(
                    new Dictionary<string, string[]> { [RecordValueProcessor.RecordErrorKey] = [big] });

                // 寫入後的狀態先收：上限若讀自本筆記錄（field／via），以「現在」的值為準，同組的寫入前狀態不再求值
                // （否則把上限改小時，會拿舊上限比較而放行）。同組多筆記錄的上限不同時各自求值。
                var groups = new Dictionary<string, CheckGroup>();
                var afterIds = new HashSet<string>();
                foreach (var entry in byModule)
                    if (!entry.AfterDeleted && evaluator.GroupOf(prepared!, RecordValueProcessor.Parse(entry.AfterValues), entry.RecordId) is { } after)
                    {
                        afterIds.Add(after.Id);
                        groups.TryAdd(after.Id + "\u0000" + LimitKey(prepared!.Check.Definition.Assert.Limit, after), after);
                    }
                foreach (var entry in byModule)
                    if (entry.BeforeValues is not null && !entry.BeforeDeleted && entry.Kind == JournalKind.Modified
                        && evaluator.GroupOf(prepared!, RecordValueProcessor.Parse(entry.BeforeValues), entry.RecordId) is { } before
                        && !afterIds.Contains(before.Id))
                        groups.TryAdd(before.Id + "\u0000" + LimitKey(prepared!.Check.Definition.Assert.Limit, before), before);
                var maxGroups = await policies.IntAsync(PolicyCatalog.CheckMaxGroupsPerWrite, null, ct);   // 同一個請求有快取
                if ((groupCount += groups.Count) > maxGroups)
                    return ServiceResult.Conflict(CheckMessages.TooManyGroups(maxGroups));

                foreach (var group in groups.Values)
                {
                    var outcome = await evaluator.EvaluateAsync(prepared!, group, ct);
                    if (outcome.Failure is not null) return outcome.Failure;
                    if (outcome.Violation is null) continue;
                    if (check.Definition.Warns)
                    {
                        if (!warnings.Any(w => w.Key == check.Key && w.Message == outcome.Violation)) warnings.Add(new WriteWarning(check.Key, outcome.Violation));
                    }
                    else if (!violations.Contains(outcome.Violation)) violations.Add(outcome.Violation);
                }
            }
            catch (Exception e) when (RuleFailureTag.Mark(e, RuleFailureTag.Check, check.Id)) { throw; }
            return null;
        }

        if (violations.Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { [RecordValueProcessor.RecordErrorKey] = [.. violations] });
        return WriteWarnings.Unacknowledged(warnings, acknowledgement,
            MessageRef.Of(MessageText.CheckWarning, MessageRef.Literal(string.Join("；", warnings.Select(w => w.Message)))), MessageText.CheckWarning);
    }

    /// <summary>
    /// 表頭從取消類狀態還原成非取消類時，明細模組檢查的加總會變多（取消排除，s2g2 設計 D-34），明細列本身卻沒有寫入：
    /// 把這些表頭的明細列當成本次寫過（寫入後＝目前值）一起驗（審查 M2）。已在日誌裡的明細列不重複加。
    /// 進入取消類狀態不展開（主控裁決 fix2，審查 N1）：取消只會減少計入量，不讓明細的下限檢查（例：count ≥ 1）擋住取消。
    /// </summary>
    private async Task<IReadOnlyList<JournalEntry>> WithDetailsOfCancelToggledAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var extra = new List<JournalEntry>();
        var seen = merged.Select(e => e.RecordId).ToHashSet();
        var detailModules = new Dictionary<string, IReadOnlyList<(Module Child, Field ParentField)>>();
        foreach (var byModule in merged.Where(e => e is { Kind: JournalKind.Modified, BeforeValues: not null, BeforeDeleted: false, AfterDeleted: false })
                     .GroupBy(e => e.ModuleId))
        {
            if (await modules.GetByIdAsync(byModule.Key, includeChildren: true, ct) is not { Workflow: { } wf } module) continue;
            var cancelled = wf.States.Where(x => x.Cancelled).Select(x => $"opt_{x.OptionId}").ToHashSet();
            var status = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId);
            if (cancelled.Count == 0 || status is null) continue;
            bool IsCancelled(string? json) => RecordValueProcessor.Parse(json ?? "{}").TryGetValue(status.Key, out var v)
                && v is { ValueKind: System.Text.Json.JsonValueKind.String } text && cancelled.Contains(text.GetString()!);
            var toggled = byModule.Where(e => IsCancelled(e.BeforeValues) && !IsCancelled(e.AfterValues)).ToList();
            if (toggled.Count == 0) continue;
            // 明細與子表（D-110）都要：聚合依兩層上的表頭排除取消單的子表列，轉回來時子表列也重新計入
            var pending = new Queue<(string ModuleKey, long RecordId)>(toggled.Select(e => (module.Key, e.RecordId)));
            while (pending.TryDequeue(out var parent))
                foreach (var (child, detailField) in detailModules.TryGetValue(parent.ModuleKey, out var known) ? known
                             : detailModules[parent.ModuleKey] = await modules.ListDetailModulesAsync(parent.ModuleKey, ct))
                {
                    var rows = await records.ListByRefAsync(detailField.Id, parent.RecordId.ToString(), ct);
                    foreach (var row in rows)
                    {
                        if (seen.Add(row.Id))
                            extra.Add(new JournalEntry(0, row.Id, child.Id, JournalKind.Modified, null, false, row.ValuesJson, false, true, row.OwnerUserId));
                        pending.Enqueue((child.Key, row.Id));
                    }
                }
        }
        return extra.Count == 0 ? merged : [.. merged, .. extra];
    }

    /// <summary>本次寫入裡流程狀態有變（含新增）的最上層表頭記錄。</summary>
    private async Task<List<(Module Header, JournalEntry Entry)>> StatusChangedHeadersAsync(IReadOnlyList<JournalEntry> entries, CancellationToken ct)
    {
        var result = new List<(Module, JournalEntry)>();
        // 依日誌順序：同一筆的每一次轉移各算一次（未合併時），asOf、when 用該次寫入後的表頭值
        foreach (var byModule in entries.Where(e => !e.AfterDeleted && e.RecordId > 0).GroupBy(e => e.ModuleId))
        {
            if (await modules.GetByIdAsync(byModule.Key, includeChildren: true, ct) is not { Workflow: { } wf } module || ModuleRelations.IsDetail(module)) continue;
            foreach (var entry in byModule)
                if (OptionOf(RecordValueProcessor.Parse(entry.AfterValues), wf.StatusFieldKey)
                    != (entry.BeforeValues is null ? null : OptionOf(RecordValueProcessor.Parse(entry.BeforeValues), wf.StatusFieldKey)))
                    result.Add((module, entry));
        }
        return result;
    }

    /// <summary>表頭底下的明細模組與子表模組，各附一個讀出該表頭底下全部列的函式（子表經明細列找）。</summary>
    private async Task<List<(Module Module, Func<Task<List<Record>>> Rows)>> DescendantsAsync(Module header, long headerId, CancellationToken ct)
    {
        var result = new List<(Module, Func<Task<List<Record>>>)>();
        foreach (var (child, detailField) in await modules.ListDetailModulesAsync(header.Key, ct))
        {
            async Task<List<Record>> Lines() => [.. await records.ListByRefAsync(detailField.Id, headerId.ToString(), ct)];
            result.Add((child, Lines));
            foreach (var (grand, subField) in await modules.ListDetailModulesAsync(child.Key, ct))
                result.Add((grand, async () =>
                {
                    var rows = new List<Record>();
                    foreach (var line in await Lines()) rows.AddRange(await records.ListByRefAsync(subField.Id, line.Id.ToString(), ct));
                    return rows;
                }));
        }
        return result;
    }

    /// <summary>狀態欄位的選項 Id（值是 opt_&lt;Id&gt;）；沒有值回 null。</summary>
    private static long? OptionOf(IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, string statusKey) =>
        values.GetValueOrDefault(statusKey) is { ValueKind: System.Text.Json.JsonValueKind.String } v && v.GetString() is { } text
        && text.StartsWith("opt_", StringComparison.Ordinal) && long.TryParse(text.AsSpan(4), out var id) ? id : null;

    private static string LimitKey(CheckLimit limit, CheckGroup group)
    {
        var field = limit.Via ?? limit.Field;
        if (limit.Const is not null || field is not { } id) return "";
        return group.Source.TryGetValue($"f_{id}", out var v) && v is { } e ? e.GetRawText() : "";
    }

    /// <summary>被加總的欄位放大後超出 64 位元整數：寫入時就擋（fail-closed），不悄悄少算。操作者看不到那個欄位就不說名稱（#637）。</summary>
    private async Task<string?> TooLargeAsync(Module module, CheckEvaluator.Prepared p, IEnumerable<JournalEntry> entries, CancellationToken ct)
    {
        if (p.Check.Definition is not { Function: "sum", FieldId: { } fid } || !p.Fields.TryGetValue(fid, out var field)) return null;
        foreach (var entry in entries.Where(e => !e.AfterDeleted))
        {
            var values = RecordValueProcessor.Parse(entry.AfterValues);
            if (values.TryGetValue(field.Key, out var v) && v is { ValueKind: System.Text.Json.JsonValueKind.Number }
                && ScaledNumber.Of(field, v.Value) is null)
            {
                var label = await audience.OfOperator(module, entry).SeesAsync(field, ct)
                    ? field.LabelI18n.Resolve(requestLocale.Current) : catalog.Get(requestLocale.Current, MessageText.HiddenFieldName);
                return $"{label}：{TooBig}";
            }
        }
        return null;
    }
}
