using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 新版改由另一個整合宣告同一個欄位（#575）：預覽列出搬了哪個欄位、幾筆既有記錄有舊值（舊值留在原欄位，不搬）、哪些欄位與事件會改讀新欄位。
/// 判斷看「這個符號套用前後各解析到哪個欄位」：新的來源一建出欄位，引用它的就改讀新欄位（<see cref="IntegrationWorld"/> 同名時取最後建立的），
/// 和原本的來源這次有沒有一起更新無關。套用後照實際結果列，只留真的換了欄位、真的由舊欄位改讀新欄位的。
/// </summary>
public sealed class UpgradeFieldMoves(
    IAppRepository apps, IModuleRepository modules, IRecordRepository records, IEventRepository events,
    IntegrationReconciler integrations, Common.Localization.IMessageCatalog messages, RequestLocale locale)
{
    /// <summary>換了來源的一個欄位：符號原本解析到的欄位、改由哪個整合提供、舊欄位有值的筆數、現在讀舊欄位而會改讀的（含別的應用程式的）。</summary>
    public sealed record Move(long AppId, string To, string Module, string Code, long OldFieldId, string Detail, int Count, IReadOnlyList<IntegrationReconciler.WiredItem> Readers);

    /// <returns>附上影響說明的項目，與給 <see cref="CompletedAsync"/> 的清單。</returns>
    public async Task<(List<UpgradeItemResponse> Items, List<Move> Moves)> PreviewAsync(App app, AppPackageData n, List<UpgradeItemResponse> items, CancellationToken ct)
    {
        var moves = new List<Move>();
        var applicable = items.Where(i => i.Section == "integrations" && i.Applicable).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        if (applicable.Count == 0) return (items, moves);
        var rows = await apps.ListIntegrationsAsync(ct);
        var mine = rows.Where(r => r.AppId == app.Id).ToList();
        List<App>? appList = null;
        foreach (var target in n.Integrations.Where(d => applicable.Contains($"integration:{d.Code}")))
        {
            var row = mine.FirstOrDefault(r => r.Code == target.Code);
            var own = row is { Installed: true } ? IntegrationRegistry.Items(row) : null;
            foreach (var f in target.Fields.Where(f => own?.Fields.Any(x => x.Module == f.Module && x.Code == f.Code) != true))
            {
                if (await ResolveAsync(rows, app.Id, f.Module, f.Code, ct) is not var (from, module, field)) continue;
                appList ??= await apps.ListAsync(ct);
                if (row is not { Installed: true } && !await WillInstallAsync(app, row, target, appList, ct)) break;
                var count = await records.CountByModuleAsync(module.Id, ct) - await records.CountLiveMissingValueAsync(module.Id, field.Key, ct);
                var source = n.Integrations.FirstOrDefault(d => d.Code == from.Code)?.Name ?? IntegrationRegistry.Declaration(app, from.Code)?.Name;
                var detail = $"{Text(module.NameI18n)} · {Text(field.LabelI18n)} ({(source is null ? from.Code : Text(source))} → {Text(target.Name)})";
                moves.Add(new Move(app.Id, target.Code, f.Module, f.Code, field.Id, detail, count,
                    await ReadersAsync(app, n, applicable, rows, appList, $"{app.Key}/{f.Module}.{f.Code}", field.Id, ct)));
            }
        }
        if (moves.Count == 0) return (items, moves);
        // 掛在新的來源那一項：勾它，欄位才會換過去
        return (items.Select(i => moves.Where(m => i.Id == $"integration:{m.To}").ToList() is { Count: > 0 } here
            ? i with { Impacts = [.. i.Impacts ?? [], .. here.SelectMany(m => Impacts(m, m.Readers.Where(r => r.Listed).ToList()))] } : i).ToList(), moves);
    }

    /// <summary>套用完成、調和都做完之後：符號仍解析到原本欄位的（沒勾新的來源、它沒裝起來）不列；沒改讀新欄位的（改接失敗、改成不引用了）不列。</summary>
    public async Task<List<UpgradeImpact>> CompletedAsync(IReadOnlyList<Move> moves, CancellationToken ct)
    {
        if (moves.Count == 0) return [];
        var rows = await apps.ListIntegrationsAsync(ct);
        var done = new List<UpgradeImpact>();
        foreach (var m in moves)
        {
            if (await ResolveAsync(rows, m.AppId, m.Module, m.Code, ct) is not var (_, _, now) || now.Id == m.OldFieldId) continue;
            var followed = new List<IntegrationReconciler.WiredItem>();
            foreach (var r in m.Readers)
                if (await ReadsAsync(r, now.Id, ct)) followed.Add(r);
            done.AddRange(Impacts(m, followed));
        }
        return done;
    }

    private IEnumerable<UpgradeImpact> Impacts(Move move, IReadOnlyList<IntegrationReconciler.WiredItem> readers)
    {
        yield return new UpgradeImpact(UpgradeClassifier.ImpactFieldMoved, move.Count, move.Detail);
        if (readers.Count > 0)
            yield return new UpgradeImpact(UpgradeClassifier.ImpactFieldsRewired, Detail: string.Join(messages.Get(locale.Current, MessageText.ListSeparator), readers.Select(r => r.Label)));
    }

    /// <summary>這個應用程式的整合欄位符號此刻解析到哪個欄位、由哪個整合登記；同名取還在的、最後建立的（同 <see cref="IntegrationWorld"/>）。</summary>
    private async Task<(AppIntegration From, Module Module, Field Field)?> ResolveAsync(
        IReadOnlyList<AppIntegration> rows, long appId, string moduleCode, string code, CancellationToken ct)
    {
        var registered = rows.Where(r => r.AppId == appId && r.Installed)
            .SelectMany(r => (IntegrationRegistry.Items(r)?.Fields ?? []).Where(x => x.Module == moduleCode && x.Code == code).Select(x => (Row: r, x.FieldId)));
        foreach (var (row, id) in registered.OrderByDescending(x => x.FieldId))
            if (await FieldAsync(id, ct) is var (module, field)) return (row, module, field);
        return null;
    }

    /// <summary>還沒安裝的新來源套用後會不會裝起來（全新的整合：內建的預設啟用，匯入的要管理員逐一啟用）；不會裝就不會換欄位。</summary>
    private async Task<bool> WillInstallAsync(App app, AppIntegration? row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct) =>
        IntegrationReconciler.TemplatePartner(decl, appList) is null
        && (await integrations.CurrentTargetAsync(app, row ?? new AppIntegration { AppId = app.Id, Code = decl.Code, Enabled = app.Source == AppPackageSource.BuiltIn }, decl, appList, ct))
            .Target == IntegrationTarget.Install;

    /// <summary>所有已安裝的整合裡，現在讀舊欄位、會改讀新欄位的。</summary>
    private async Task<List<IntegrationReconciler.WiredItem>> ReadersAsync(
        App app, AppPackageData n, IReadOnlySet<string> applicable, IReadOnlyList<AppIntegration> rows, List<App> appList, string symbol, long oldFieldId, CancellationToken ct)
    {
        var found = new List<IntegrationReconciler.WiredItem>();
        foreach (var row in rows.Where(r => r.Installed))
        {
            var owner = appList.First(a => a.Id == row.AppId);
            if (IntegrationRegistry.Declaration(owner, row.Code) is not { } decl) continue;
            var next = row.AppId == app.Id && applicable.Contains($"integration:{row.Code}") ? n.Integrations.FirstOrDefault(d => d.Code == row.Code) : null;
            found.AddRange(await integrations.ReadersAsync(owner, row, decl, next, symbol, oldFieldId, appList, ct));
        }
        return found;
    }

    private async Task<bool> ReadsAsync(IntegrationReconciler.WiredItem item, long fieldId, CancellationToken ct) => item.FieldId is { } id
        ? await FieldAsync(id, ct) is var (_, field) && IntegrationReconciler.Mentions(field.Config, fieldId)
        : await events.GetByKeyAsync(item.EventKey!, ct) is { } e && IntegrationReconciler.Mentions(e.Definition, fieldId);

    private async Task<(Module Module, Field Field)?> FieldAsync(long id, CancellationToken ct) =>
        await modules.GetByFieldIdAsync(id, ct) is { } holder && await modules.GetByIdAsync(holder.Id, includeChildren: true, ct) is { } module
            && module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) is { } field ? (module, field) : null;

    private string Text(I18nText text) => text.Resolve(locale.Current);
}
