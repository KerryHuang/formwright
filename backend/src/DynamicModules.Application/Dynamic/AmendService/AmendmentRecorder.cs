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
    IRecordRepository records, AmendmentScope scope, IUnitOfWork uow, IDatabaseErrors dbErrors, ICurrentUser user, IBusinessTime time,
    IWriteJournal journal)
{
    /// <summary>
    /// 進入變更狀態：已有未結束紀錄 → 409；有事實但產生事實的事件沒宣告 amend → 409（fail closed，定義不存在也擋）；
    /// 這次請求（含先前的事件效果）改了表頭內容或明細 → 400（看整個請求的寫入日誌）；
    /// 原因必填而空白、或過長 → 400；否則新增一筆變更紀錄（快照＝請求開始前的表頭＋各明細模組目前未刪除列）。
    /// </summary>
    /// <param name="reason">使用者的變更原因；事件效果進入時為 null。</param>
    public async Task<ServiceResult?> OpenAsync(Module module, JournalEntry entry, string? reason, CancellationToken ct)
    {
        var wf = module.Workflow!;
        var after = RecordValueProcessor.Parse(entry.AfterValues);
        var flag = wf.AmendingOf(wf.StateOf(after))!;
        if (await amendments.GetOpenAsync(entry.RecordId, ct) is not null) return AmendMessages.AlreadyOpen();
        // 整個請求對這筆的第一個寫入前值（請求開始前），不是單次 handler 的輸入：同一事件先改內容、再以另一效果進入也擋
        var requestBefore = RecordValueProcessor.Parse(journal.Entries.First(e => e.RecordId == entry.RecordId).BeforeValues ?? entry.AfterValues);
        if (AmendGate.HeaderEdited(module, requestBefore, after) || await DetailsEditedAsync(module, entry.RecordId, ct))
            return AmendMessages.EditWithTransition();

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
            SnapshotJson = AmendmentSnapshot.Serialize(await SnapshotAsync(module, entry.RecordId, requestBefore, ct)),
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

    /// <summary>
    /// 離開變更狀態（再確認或取消，s2f 設計 §4.5）：以進入時的快照比對目前的值算差異，填確認人、時間、目標狀態與是否以取消結束。
    /// 找不到未結束紀錄 → 409（整筆回滾；不當成「不必調和」放行）。
    /// </summary>
    public async Task<ServiceResult?> CloseAsync(Module module, JournalEntry entry, CancellationToken ct)
    {
        var wf = module.Workflow!;
        if (await amendments.GetOpenAsync(entry.RecordId, ct) is not { } open) return AmendMessages.Missing();
        var after = RecordValueProcessor.Parse(entry.AfterValues);
        var before = AmendmentSnapshot.Parse(open.SnapshotJson);
        var current = await SnapshotAsync(module, entry.RecordId, after, ct);
        var (ignoredHeader, ignoredLines) = await IgnoredKeysAsync(module, ct);
        var diff = AmendmentDiff.Compute(before, current, ignoredHeader, ignoredLines);
        var to = wf.StateOf(after);
        open.ClosedUserId = user.UserId;
        open.ClosedTime = time.Now;
        open.ClosedToOptionId = to;
        open.ClosedByCancel = wf.IsCancelledState(to);
        open.DiffJson = AmendmentDiffData.Serialize(diff);
        await uow.CommitAsync(ct);
        scope.Closed(entry.RecordId, new ClosedAmendment(open, before, diff));
        return null;
    }

    /// <summary>這次請求有沒有新增、修改或刪除這筆的明細列（寫入日誌裡，明細模組的列前或後指向本表頭）。</summary>
    private async Task<bool> DetailsEditedAsync(Module module, long recordId, CancellationToken ct)
    {
        var id = recordId.ToString(CultureInfo.InvariantCulture);
        var parents = new Dictionary<long, string>();
        foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, module, ct))
            if (ModuleRelations.DetailFieldOf(child) is { } pf) parents[child.Id] = pf.Key;
        return journal.Entries.Any(e => parents.TryGetValue(e.ModuleId, out var key) && (Points(e.BeforeValues, key) || Points(e.AfterValues, key)));

        bool Points(string? json, string key) =>
            json is not null && RecordValueProcessor.Parse(json).GetValueOrDefault(key) is { ValueKind: not System.Text.Json.JsonValueKind.Null } r
            && DynamicModules.Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(r) == id;
    }

    /// <summary>差異忽略的鍵：狀態欄位、彙總、履約欄位（由系統或下游改動，不是這次變更的內容）；公式照列。</summary>
    private async Task<(IReadOnlySet<string> Header, IReadOnlyDictionary<string, IReadOnlySet<string>> Lines)> IgnoredKeysAsync(Module module, CancellationToken ct)
    {
        static HashSet<string> Of(Module m) => m.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Id == m.Workflow?.StatusFieldId || f.Type == FieldType.Rollup || f.Config.TraceTotal is not null)
            .Select(f => f.Key).ToHashSet();
        var lines = new Dictionary<string, IReadOnlySet<string>>();
        foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, module, ct)) lines[child.Key] = Of(child);
        return (Of(module), lines);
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
