using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 佔用不鎖來源時的來源守衛（s4p3 K-10、U-46，設計 §7.4）：佔用效果寫 <c>locksSource: false</c> 時來源不會變成已記帳，
/// 改了佔用維度或刪了列，佔用帳上的量會一直佔著沒人釋放（佔用帳不算下游，追溯守衛擋不到）。
/// 所以本次寫入之後，來源列（有 each 時是明細列，否則是來源記錄）在佔用帳上還有未釋放的量時：
/// 對應佔用維度的來源欄位不能改、列不能刪，整筆 409 <see cref="MessageText.AllocationSourceInUse"/>。數量、說明等其他欄位照常可改。
/// 掛在寫入日誌上，所以一般 API、批次、匯入、MCP、事件效果、明細同步都經過這裡。
/// 只看 locksSource: false 的 claim（含停用的事件，事實優先）；鎖來源的佔用由事實鎖與變更調和處理（D-72）。
/// 數量依操作者權限顯示：讀不到佔用帳、也看不到來源列上加總這本佔用帳的履約欄位時不帶數量；守衛照完整資料判斷，不因看不到就放行。
/// 套件的 <see cref="EventEffect.InUseHint"/> 接在核心訊息後面（寫做得到的步驟）。只讀不寫。
/// </summary>
public class AllocationSourceInUseStage(
    IWriteJournal journal, IEventRepository events, IModuleRepository modules, IRecordRepository records, ITraceTotalRepository traceTotals,
    AvailabilityCalculator availability, IDynamicAccessGuard guard, IUnitOfWork uow)
    : IWriteStage
{
    public int Order => 9;

    /// <summary>一組受守衛的佔用：來源列模組、來源表頭模組、佔用設定、佔用帳上指向來源列的鍵欄位、對應維度的來源欄位、套件提示。</summary>
    private sealed record Guarded(Module Line, Module Header, AllocationSetup Setup, long KeyFieldId, IReadOnlyList<Field> DimFields, Domain.ValueObjects.I18nText? Hint);

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var entries = JournalView.Merge(journal.Entries).Where(e => e.Kind == JournalKind.Modified && e.BeforeValues is not null && !e.BeforeDeleted).ToList();
        if (entries.Count == 0) return null;
        var claims = (await events.ListAsync(ct))
            .SelectMany(ev => ev.Definition.Effects.Where(fx => fx.Kind == EventEffect.ClaimKind && !fx.FactLocksSource && fx.KeyFieldId is not null)
                .Select(fx => (Event: ev, Effect: fx)))
            .OrderBy(x => x.Event.Key, StringComparer.Ordinal).ThenBy(x => x.Effect.Code, StringComparer.Ordinal).ToList();
        if (claims.Count == 0) return null;

        var guardedByModule = new Dictionary<long, List<Guarded>>();
        foreach (var (ev, fx) in claims)
        {
            if (await modules.GetByIdAsync(ev.SourceModuleId, includeChildren: true, ct) is not { } header) continue;
            var line = string.IsNullOrEmpty(fx.Each) ? header : await modules.GetByKeyAsync(fx.Each, includeChildren: true, ct);
            if (line is null || await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct) is not { } target) continue;
            if (await availability.SetupAsync(target, ct) is not { } setup) continue;
            var lineFields = line.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            var dimIds = setup.AllocDims.Select(d => d.Id).ToHashSet();
            // 佔用維度取自來源列的欄位（set 的 to 是維度、from 讀本列；經參照讀一層時守那個參照欄位）
            var side = string.IsNullOrEmpty(fx.Each) ? "header" : "line";
            var dimFields = (fx.Set ?? []).Where(s => dimIds.Contains(s.To) && s.From is { Row: false, As: null } f && f.Side == side)
                .Select(s => lineFields.GetValueOrDefault(s.From!.ViaFieldId ?? s.From.FieldId)).OfType<Field>().DistinctBy(f => f.Id).ToList();
            if (!guardedByModule.TryGetValue(line.Id, out var list)) guardedByModule[line.Id] = list = [];
            // 同一佔用帳、同一鍵欄位的多個 claim（不同觸發時機的佔用事件）合成一組：維度欄位聯集，提示取第一個有寫的
            if (list.FirstOrDefault(g => g.Setup.Allocation.Id == setup.Allocation.Id && g.KeyFieldId == fx.KeyFieldId) is { } same)
                list[list.IndexOf(same)] = same with { DimFields = same.DimFields.Concat(dimFields).DistinctBy(f => f.Id).ToList(), Hint = same.Hint ?? fx.InUseHint };
            else list.Add(new Guarded(line, header, setup, fx.KeyFieldId!.Value, dimFields, fx.InUseHint));
        }

        var flushed = false;
        foreach (var entry in entries)
        {
            if (!guardedByModule.TryGetValue(entry.ModuleId, out var guards)) continue;
            var before = RecordValueProcessor.Parse(entry.BeforeValues!);
            var after = RecordValueProcessor.Parse(entry.AfterValues);
            foreach (var g in guards)
            {
                var changed = entry.AfterDeleted ? null : g.DimFields.FirstOrDefault(f => Raw(before, f.Key) != Raw(after, f.Key));
                if (!entry.AfterDeleted && changed is null) continue;
                if (!flushed)
                {
                    await uow.CommitAsync(ct);   // 先刷進資料庫，佔用帳的加總才看得到本次請求的釋放（比照 CheckStage）
                    flushed = true;
                }
                var outstanding = await OutstandingAsync(g, entry.RecordId, ct);
                if (outstanding <= 0) continue;
                return ServiceResult.Conflict(await MessageAsync(g, entry.RecordId, before, changed, outstanding, ct), MessageText.AllocationSourceInUse);
            }
        }
        return null;
    }

    /// <summary>佔用帳上指向這一列的未釋放量；索引不完整丟例外（fail closed，不當成沒有佔用）。</summary>
    private async Task<decimal> OutstandingAsync(Guarded g, long key, CancellationToken ct)
    {
        var rows = await records.SumBalanceAsync(new BalanceSumQuery(g.Setup.Allocation.Id, g.Setup.AllocQty.Id, [g.KeyFieldId],
            [key.ToString(CultureInfo.InvariantCulture)], []), ct);
        if (rows.Any(r => r.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        return rows.Sum(r => AvailabilityCalculator.Scaled(r.ScaledSum, g.Setup.AllocQty));
    }

    private async Task<MessageRef> MessageAsync(
        Guarded g, long rowId, IReadOnlyDictionary<string, JsonElement?> values, Field? changed, decimal outstanding, CancellationToken ct)
    {
        var detail = g.Line.Id != g.Header.Id;
        var perms = detail
            ? (await guard.AuthorizeDetailAsync(g.Header, g.Line, PermissionAction.Read, ct)).Permissions
            : (await guard.AuthorizeAsync(g.Line, PermissionAction.Read, ct)).Permissions;
        // 列次：明細依表頭編號（看得到時），沒有或看不到時用列 Id；不是明細時不寫列次
        MessageRef row = detail && perms is not null
            ? MessageRef.Of(MessageText.AllocationSourceRow, RecordAutoNumbers.LineNoOf(g.Line, perms, rowId, values))
            : detail ? MessageRef.Of(MessageText.AllocationSourceRow, rowId.ToString(CultureInfo.InvariantCulture)) : MessageRef.Literal("");
        var qty = await QtyVisibleAsync(g, perms, ct) ? outstanding.ToString("0.############", CultureInfo.InvariantCulture) : null;
        var core = (changed, qty) switch
        {
            (null, null) => MessageRef.Of(MessageText.AllocationSourceInUseDeleteHidden, row),
            (null, { } q) => MessageRef.Of(MessageText.AllocationSourceInUseDelete, row, q),
            ({ } f, null) => MessageRef.Of(MessageText.AllocationSourceInUseHidden, row, f.LabelI18n),
            ({ } f, { } q) => MessageRef.Of(MessageText.AllocationSourceInUse, row, q, f.LabelI18n),
        };
        return g.Hint is { } hint ? MessageRef.Of(MessageText.AllocationSourceHint, core, hint) : core;
    }

    /// <summary>讀得到佔用帳，或看得到來源列上加總這本佔用帳的履約欄位，才顯示數量。</summary>
    private async Task<bool> QtyVisibleAsync(Guarded g, EffectivePermissions? linePerms, CancellationToken ct)
    {
        if ((await guard.AuthorizeAsync(g.Setup.Allocation, PermissionAction.Read, ct)).Permissions is not null) return true;
        if (linePerms is null) return false;
        var totals = (await traceTotals.ListSourcesAsync(ct)).Where(s => s.SourceModuleId == g.Setup.Allocation.Id && s.TargetModuleId == g.Line.Id)
            .Select(s => s.TargetFieldId).ToHashSet();
        return g.Line.Blocks.SelectMany(b => b.Fields).Any(f => totals.Contains(f.Id) && linePerms.CanSee(f));
    }

    private static string? Raw(IReadOnlyDictionary<string, JsonElement?> d, string key) =>
        d.TryGetValue(key, out var v) && v is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } e ? e.GetRawText() : null;
}
