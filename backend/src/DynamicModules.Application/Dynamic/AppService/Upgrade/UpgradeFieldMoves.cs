using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 新版把整合的欄位搬到另一個整合（#575）：預覽列出搬了哪個欄位、幾筆既有記錄有舊值（舊值留在原欄位，不搬）、哪些欄位與事件會改讀新欄位；
/// 套用後照同一份清單，只留真的搬了、真的改接了的。判斷會不會改接用套用時同一套規則（<see cref="IntegrationReconciler.ReadersAsync"/>）。
/// </summary>
public sealed class UpgradeFieldMoves(
    IAppRepository apps, IModuleRepository modules, IRecordRepository records, IEventRepository events,
    IntegrationReconciler integrations, Common.Localization.IMessageCatalog messages, RequestLocale locale)
{
    /// <summary>搬移的一個欄位：從哪個整合到哪個整合、舊欄位有值的筆數、會跟著改讀的（含別的應用程式的）。</summary>
    public sealed record Move(long AppId, string From, string To, string Module, string Code, long OldFieldId, string Detail, int Count, IReadOnlyList<Reader> Readers);

    /// <summary>會改讀新欄位的一個欄位或事件；Before 是套用前的設定，套用後不同才算真的改接了。</summary>
    public sealed record Reader(long AppId, string Integration, IntegrationReconciler.WiredItem Item, string Before);

    /// <returns>附上影響說明的項目，與給 <see cref="CompletedAsync"/> 的清單。</returns>
    public async Task<(List<UpgradeItemResponse> Items, List<Move> Moves)> PreviewAsync(App app, AppPackageData n, List<UpgradeItemResponse> items, CancellationToken ct)
    {
        var moves = new List<Move>();
        var applicable = items.Where(i => i.Section == "integrations" && i.Applicable).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        if (applicable.Count == 0) return (items, moves);
        var rows = await apps.ListIntegrationsAsync(ct);
        List<App>? appList = null;
        foreach (var row in rows.Where(r => r.AppId == app.Id && r.Installed && applicable.Contains($"integration:{r.Code}")))
        {
            if (n.Integrations.FirstOrDefault(d => d.Code == row.Code) is not { } next || IntegrationItems.TryParse(row.ItemsJson) is not { } registered) continue;
            foreach (var f in registered.Fields.Where(f => !next.Fields.Any(x => x.Module == f.Module && x.Code == f.Code)))
            {
                if (n.Integrations.FirstOrDefault(d => d.Fields.Any(x => x.Module == f.Module && x.Code == f.Code)) is not { } target
                    || !applicable.Contains($"integration:{target.Code}")
                    || await FieldAsync(f.FieldId, ct) is not var (module, field)) continue;
                appList ??= await apps.ListAsync(ct);
                var count = await records.CountByModuleAsync(module.Id, ct) - await records.CountLiveMissingValueAsync(module.Id, field.Key, ct);
                var detail = $"{Text(module.NameI18n)} · {Text(field.LabelI18n)} ({Text(next.Name)} → {Text(target.Name)})";
                moves.Add(new Move(app.Id, row.Code, target.Code, f.Module, f.Code, f.FieldId, detail, count,
                    await ReadersAsync(app, n, applicable, rows, appList, $"{app.Key}/{f.Module}.{f.Code}", ct)));
            }
        }
        if (moves.Count == 0) return (items, moves);
        // 掛在新的來源那一項：勾它，欄位才會搬過去
        return (items.Select(i => moves.Where(m => i.Id == $"integration:{m.To}").ToList() is { Count: > 0 } mine
            ? i with { Impacts = [.. i.Impacts ?? [], .. mine.SelectMany(m => Impacts(m, m.Readers))] } : i).ToList(), moves);
    }

    /// <summary>套用完成、調和都做完之後：沒勾到或改接失敗的不列（失敗的原因另外在警告）。</summary>
    public async Task<List<UpgradeImpact>> CompletedAsync(IReadOnlyList<Move> moves, CancellationToken ct)
    {
        if (moves.Count == 0) return [];
        var rows = await apps.ListIntegrationsAsync(ct);
        long? Registered(Move m, string code) => rows.FirstOrDefault(r => r.AppId == m.AppId && r.Code == code) is { } row
            ? IntegrationItems.TryParse(row.ItemsJson)?.Fields.FirstOrDefault(f => f.Module == m.Module && f.Code == m.Code)?.FieldId : null;
        var done = new List<UpgradeImpact>();
        foreach (var m in moves.Where(m => Registered(m, m.From) is null))
        {
            var followed = new List<Reader>();
            if (Registered(m, m.To) is not null)
                foreach (var r in m.Readers)
                    if (rows.FirstOrDefault(x => x.AppId == r.AppId && x.Code == r.Integration) is { Status: not IntegrationStatus.Blocked } && await CurrentAsync(r.Item, ct) is { } now && now != r.Before)
                        followed.Add(r);
            done.AddRange(Impacts(m, followed));
        }
        return done;
    }

    private IEnumerable<UpgradeImpact> Impacts(Move move, IReadOnlyList<Reader> readers)
    {
        yield return new UpgradeImpact(UpgradeClassifier.ImpactFieldMoved, move.Count, move.Detail);
        if (readers.Count > 0)
            yield return new UpgradeImpact(UpgradeClassifier.ImpactFieldsRewired, Detail: string.Join(messages.Get(locale.Current, MessageText.ListSeparator), readers.Select(r => r.Item.Label)));
    }

    /// <summary>所有已安裝的整合裡會改讀新欄位的；這次一起更新、新版已經不再引用這個欄位的不算。</summary>
    private async Task<List<Reader>> ReadersAsync(
        App app, AppPackageData n, IReadOnlySet<string> applicable, IReadOnlyList<AppIntegration> rows, List<App> appList, string symbol, CancellationToken ct)
    {
        var owners = rows.Select(r => appList.First(a => a.Id == r.AppId)).ToList();
        var latest = rows.Select((r, i) => r.AppId == app.Id && applicable.Contains($"integration:{r.Code}")
            ? n.Integrations.FirstOrDefault(d => d.Code == r.Code) : IntegrationDeclarations.TryFind(owners[i], r.Code).Decl).ToList();
        var borrowed = IntegrationOrder.BorrowedFields(rows.Select((_, i) => new IntegrationOrder.Node(owners[i].Key, latest[i])).ToList());
        var found = new List<Reader>();
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Installed && borrowed[i].Any(b => b.Symbol == symbol) && IntegrationDeclarations.TryFind(owners[i], rows[i].Code).Decl is { } decl)
                foreach (var item in await integrations.ReadersAsync(owners[i], rows[i], decl, symbol, appList, ct))
                    if (await CurrentAsync(item, ct) is { } now) found.Add(new Reader(rows[i].AppId, rows[i].Code, item, now));
        return found;
    }

    private async Task<string?> CurrentAsync(IntegrationReconciler.WiredItem item, CancellationToken ct) => item.FieldId is { } id
        ? await FieldAsync(id, ct) is var (_, field) ? JsonSerializer.Serialize(field.Config) : null
        : await events.GetByKeyAsync(item.EventKey!, ct) is { } e ? JsonSerializer.Serialize(e.Definition) : null;

    private async Task<(Module Module, Field Field)?> FieldAsync(long id, CancellationToken ct) =>
        await modules.GetByFieldIdAsync(id, ct) is { } holder && await modules.GetByIdAsync(holder.Id, includeChildren: true, ct) is { } module
            && module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) is { } field ? (module, field) : null;

    private string Text(I18nText text) => text.Resolve(locale.Current);
}
