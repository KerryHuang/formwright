using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>變更紀錄的開啟與結束（s2f 設計 §4.2、§4.5、§4.6）。由 <see cref="AmendmentStage"/> 依寫入日誌呼叫。</summary>
public class AmendmentRecorder(
    IRecordAmendmentRepository amendments, IEventFactRepository facts, IEventRepository events, IModuleRepository modules,
    IRecordRepository records, AmendmentScope scope, IUnitOfWork uow, IDatabaseErrors dbErrors, ICurrentUser user, IBusinessTime time)
{
    /// <summary>
    /// 進入變更狀態：已有未結束紀錄 → 409；有事實但產生事實的事件沒宣告 amend → 409（fail closed，定義不存在也擋）；
    /// 原因必填而空白、或過長 → 400；否則新增一筆變更紀錄（快照＝寫入後表頭＋各明細模組目前未刪除列）。
    /// </summary>
    /// <param name="reason">使用者的變更原因；事件效果進入時為 null。</param>
    public async Task<ServiceResult?> OpenAsync(Module module, JournalEntry entry, string? reason, CancellationToken ct)
    {
        var wf = module.Workflow!;
        var after = RecordValueProcessor.Parse(entry.AfterValues);
        var flag = wf.AmendingOf(wf.StateOf(after))!;
        if (await amendments.GetOpenAsync(entry.RecordId, ct) is not null) return AmendMessages.AlreadyOpen();

        var unsupported = new List<object>();
        foreach (var key in (await facts.ListBySourceAsync(entry.RecordId, ct)).Select(f => f.EventKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var ev = await events.GetByKeyAsync(key, ct);
            if (ev?.Definition.Amend is null) unsupported.Add((object?)ev?.NameI18n ?? key);
        }
        if (unsupported.Count > 0) return AmendMessages.NotSupported(unsupported);

        var trimmed = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (flag.ReasonRequired && trimmed is null) return AmendMessages.ReasonRequired(wf.StatusFieldKey);
        if (trimmed is { Length: > RecordAmendment.MaxReasonLength }) return AmendMessages.ReasonTooLong(wf.StatusFieldKey);

        var amendment = new RecordAmendment
        {
            RecordId = entry.RecordId, ModuleId = module.Id, Seq = await amendments.CountAsync(entry.RecordId, ct) + 1,
            StateOptionId = wf.StateOf(after)!.Value, Reason = trimmed, OpenedUserId = user.UserId, OpenedTime = time.Now,
            SnapshotJson = AmendmentSnapshot.Serialize(await SnapshotAsync(module, entry.RecordId, after, ct)),
        };
        amendments.Add(amendment);
        try
        {
            await uow.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (dbErrors.IsUniqueViolation(e))
        {
            // 並行進入：另一個請求已開了未結束紀錄（部分唯一索引）。交易已失效，只回失敗、不再發 SQL
            return AmendMessages.AlreadyOpen();
        }
        scope.Opened(entry.RecordId, amendment);
        return null;
    }

    /// <summary>表頭值＋各可讀明細模組的未刪除列（依列 Id 遞增）。</summary>
    internal async Task<AmendmentSnapshot> SnapshotAsync(
        Module module, long recordId, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> header, CancellationToken ct)
    {
        var details = new Dictionary<string, List<AmendmentRow>>();
        foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, module, ct))
        {
            var parentField = ModuleRelations.DetailFieldOf(child)!;
            var rows = await records.ListByRefAsync(parentField.Id, recordId.ToString(CultureInfo.InvariantCulture), ct);
            details[child.Key] = rows.OrderBy(r => r.Id).Select(r => new AmendmentRow(r.Id, RecordValueProcessor.Parse(r.ValuesJson))).ToList();
        }
        return new AmendmentSnapshot(new Dictionary<string, System.Text.Json.JsonElement?>(header), details);
    }
}
