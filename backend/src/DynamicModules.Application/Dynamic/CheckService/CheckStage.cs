using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Observability;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.CheckService;

/// <summary>
/// 寫入後的跨記錄驗證（設計 §2 步驟 10、§5.2）：對本次請求寫過的每一筆記錄，取「寫入前」與「寫入後」兩個狀態，
/// 符合 where 的狀態各自決定一個組，去重後逐組聚合比對。互斥由 SQLite 的 BEGIN IMMEDIATE 提供（設計 §7），
/// 這裡只負責「在同一個交易、寫完之後」求值。
/// </summary>
public class CheckStage(
    IWriteJournal journal, IModuleRepository modules, IRecordRepository records, ICheckRepository checks, IUnitOfWork uow, CheckEvaluator evaluator, RuleFailureNote notes,
    IPolicyReader policies, RequestLocale requestLocale, AppService.Integrations.TemplatePartnerScan templatePartners,
    WriteAcknowledgement acknowledgement)
    : IWriteStage
{
    public const string TooBig = "數值太大，無法精確加總（此欄位被存檔檢查引用）";

    public int Order => 11;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) => EvaluateAsync(JournalView.Merge(journal.Entries), ct);

    /// <summary>
    /// 對指定的（已合併）日誌項目跑檢查：寫入前與寫入後兩邊的組都驗。管線外的自動轉移協調者（s2e §4.9「管線外的狀態後檢查」）
    /// 在整批狀態寫入完成後，以本批的項目呼叫同一份評估，語意與這個階段相同。
    /// </summary>
    public async Task<ServiceResult?> EvaluateAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        if (merged.Count == 0) return null;
        merged = await WithDetailsOfCancelToggledAsync(merged, ct);

        var violations = new List<string>();
        var warnings = new List<WriteWarning>();   // 警告等級（s2g4 C-07）：確認後放行
        var flushed = false;
        var groupCount = 0;
        foreach (var byModule in merged.GroupBy(e => e.ModuleId))
        {
            var active = await checks.ListActiveByModuleAsync(byModule.Key, ct);
            if (active.Count == 0) continue;
            // 夥伴是範本的整合登記的檢查不執行，即使調和還沒把它停用（範本套件設計 §7.5）
            var templatePartnerChecks = (await templatePartners.ItemsAsync(ct)).Checks;   // 有候選檢查時才讀
            if (templatePartnerChecks.Count > 0)
            {
                active = active.Where(c => !templatePartnerChecks.Contains(c.Key)).ToList();
                if (active.Count == 0) continue;
            }
            if (!flushed)
            {
                await uow.CommitAsync(ct);   // 先把本次請求的變更刷進資料庫，聚合才看得到
                flushed = true;
            }
            var module = (await modules.GetByIdAsync(byModule.Key, includeChildren: true, ct))!;
            foreach (var check in active)
            {
                try
                {
                    var (prepared, failure) = await evaluator.PrepareAsync(module, check, ct);
                    if (failure is not null)
                    {
                        // 條件已不可用（引用的欄位被刪等）：已知錯誤碼，請求失敗時開客戶設定事件（維運設計 §17.2.2）；設計器試算不經這裡
                        if (failure.IsConflict)
                            notes.Add(RuleFailureTag.Check, check.Id, RuleErrorCodes.CheckConditionInvalid, module.Key, check.Key, RuleIncidents.EditorOf(check));
                        return failure.IsConflict ? ServiceResult.Conflict(failure.Message, RuleErrorCodes.CheckConditionInvalid) : failure;
                    }

                    if (TooLarge(prepared!, byModule) is { } big) return ServiceResult.Invalid(
                        new Dictionary<string, string[]> { [RecordValueProcessor.RecordErrorKey] = [big] });

                    // 寫入後的狀態先收：上限若讀自本筆記錄（field／via），以「現在」的值為準，同組的寫入前狀態不再求值
                    // （否則把上限改小時，會拿舊上限比較而放行）。同組多筆記錄的上限不同時各自求值。
                    var groups = new Dictionary<string, CheckGroup>();
                    var afterIds = new HashSet<string>();
                    foreach (var entry in byModule)
                        if (!entry.AfterDeleted && evaluator.GroupOf(prepared!, RecordValueProcessor.Parse(entry.AfterValues)) is { } after)
                        {
                            afterIds.Add(after.Id);
                            groups.TryAdd(after.Id + "\u0000" + LimitKey(prepared!.Check.Definition.Assert.Limit, after), after);
                        }
                    foreach (var entry in byModule)
                        if (entry.BeforeValues is not null && !entry.BeforeDeleted && entry.Kind == JournalKind.Modified
                            && evaluator.GroupOf(prepared!, RecordValueProcessor.Parse(entry.BeforeValues)) is { } before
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
            }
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
            var details = await modules.ListDetailModulesAsync(module.Key, ct);
            foreach (var entry in toggled)
                foreach (var (child, detailField) in details)
                    foreach (var row in await records.ListByRefAsync(detailField.Id, entry.RecordId.ToString(), ct))
                        if (seen.Add(row.Id))
                            extra.Add(new JournalEntry(0, row.Id, child.Id, JournalKind.Modified, null, false, row.ValuesJson, false, true, row.OwnerUserId));
        }
        return extra.Count == 0 ? merged : [.. merged, .. extra];
    }

    private static string LimitKey(CheckLimit limit, CheckGroup group)
    {
        var field = limit.Via ?? limit.Field;
        if (limit.Const is not null || field is not { } id) return "";
        return group.Source.TryGetValue($"f_{id}", out var v) && v is { } e ? e.GetRawText() : "";
    }

    /// <summary>被加總的欄位放大後超出 64 位元整數：寫入時就擋（fail-closed），不悄悄少算。</summary>
    private string? TooLarge(CheckEvaluator.Prepared p, IEnumerable<JournalEntry> entries)
    {
        if (p.Check.Definition is not { Function: "sum", FieldId: { } fid } || !p.Fields.TryGetValue(fid, out var field)) return null;
        foreach (var entry in entries.Where(e => !e.AfterDeleted))
        {
            var values = RecordValueProcessor.Parse(entry.AfterValues);
            if (values.TryGetValue(field.Key, out var v) && v is { ValueKind: System.Text.Json.JsonValueKind.Number }
                && ScaledNumber.Of(field, v.Value) is null)
                return $"{field.LabelI18n.Resolve(requestLocale.Current)}：{TooBig}";
        }
        return null;
    }
}
