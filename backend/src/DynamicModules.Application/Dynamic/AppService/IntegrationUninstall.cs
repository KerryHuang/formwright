using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.DeleteService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 一個要卸除的整合（s2e §4.15）：它建立的欄位、事件、檢查、轉換、履約來源列，全部以 id 認（取自整合的登記）。
/// 刪除預檢與 DELETE 用同一份（<see cref="AppDeleteInspector"/> 產生），執行時在交易內重算。
/// </summary>
public sealed record IntegrationUninstallSet(
    AppIntegration Row, IReadOnlyList<(Module Module, Field Field)> Fields, IReadOnlyList<ModuleEvent> Events, IReadOnlyList<ModuleCheck> Checks,
    IReadOnlySet<long> ConversionIds, IReadOnlyList<TraceTotalSource> Sources);

/// <summary>
/// 刪除積木包時，別的積木包宣告、夥伴含它的已安裝整合：沒有歷史資料就一起卸除，有就整個刪除擋下（<see cref="DeleteBlockerKind.IntegrationHistory"/>）。
/// 擁有者自己被刪時，它的整合事件裡來源掛在別的模組上的（夥伴觸發事件）也一起刪。
/// </summary>
public sealed class IntegrationUninstallPlanner(
    IAppRepository apps, IEventRepository events, IEventFactRepository facts, ICheckRepository checks,
    ITraceTotalRepository traceTotals, IDeletionRepository deletion, IConversionRepository conversionList, IMessageCatalog messages, Common.RequestLocale requestLocale)
{
    /// <returns>Linked：掛在它身上的整合建立的全部欄位（不論能不能卸除），依賴檢查不再把它們算成向內參照，改由卸除規則判斷。</returns>
    public async Task<(List<IntegrationUninstallSet> Sets, List<DeleteBlocker> Blockers, HashSet<long> Linked)> PlanAsync(App app, CancellationToken ct)
    {
        var sets = new List<IntegrationUninstallSet>();
        var linked = new HashSet<long>();
        var blockers = new List<DeleteBlocker>();
        var appList = await apps.ListAsync(ct);
        var all = await deletion.ListModulesAsync(ct);
        foreach (var row in (await apps.ListIntegrationsAsync(ct)).Where(r => r.Installed).OrderBy(r => r.AppId).ThenBy(r => r.Code, StringComparer.Ordinal))
        {
            var owner = appList.FirstOrDefault(a => a.Id == row.AppId);
            if (owner is null) continue;
            // 宣告或登記項目讀不出來：無法判斷掛了什麼，整個刪除擋下並明說是宣告損壞（fail closed，不冒充「已有資料」）
            var read = IntegrationRegistry.Read(owner, row);
            if (read.Items is not { } items || owner.Id != app.Id && read.Decl is null
                || items.Fields.Any(f => all.FirstOrDefault(m => m.Blocks.Any(b => b.Fields.Any(x => x.Id == f.FieldId))) is { } holder
                    && !owner.Modules.Any(m => m.Code == f.Module && m.ModuleId == holder.Id)))   // 欄位 id 指到別的模組：照著刪會刪到別人的
            {
                blockers.Add(new(DeleteBlockerKind.IntegrationHistory, null, row.AppId,
                    messages.Get(requestLocale.Current, MessageText.IntegrationCorrupt, owner.NameI18n.Resolve(requestLocale.Current), row.Code)));
                continue;
            }
            if (owner.Id == app.Id)
            {
                // 擁有者被刪：它的整合事件（含來源在夥伴模組上的）一起刪，其餘照 #179 跟著模組或轉換移除。
                // 它的履約來源列也列進集合（s2g4 B6）：來源列隨擁有者移除，夥伴宣告接收它的履約欄位（如已預留）卸除時不再被它擋
                var own = new List<ModuleEvent>();
                foreach (var key in items.Events) if (await events.GetByKeyAsync(key, ct) is { } e) own.Add(e);
                sets.Add(new IntegrationUninstallSet(row, [], own, [], new HashSet<long>(), await traceTotals.ListSourcesOfAsync(row.AppId, row.Code, ct)));
                continue;
            }
            var decl = read.Decl!;
            if (decl.With.All(w => w.Id != app.Key)) continue;

            var set = await SetOfAsync(row, items, all, ct);
            linked.UnionWith(items.Fields.Select(f => f.FieldId));
            var history = new List<string>();
            foreach (var (module, field) in set.Fields)
            {
                // 含軟刪除記錄（清除時這些值也會不見）
                var count = (await deletion.ListRecordsWithKeysAsync(module.Id, [field.Key], ct)).Count;
                if (count > 0)
                    history.Add(messages.Get(requestLocale.Current, MessageText.IntegrationHistoryField, field.LabelI18n.Resolve(requestLocale.Current), count));
            }
            foreach (var e in set.Events)
                if (await facts.CountByEventAsync(e.Key, ct) is var n and > 0)
                    history.Add(messages.Get(requestLocale.Current, MessageText.IntegrationHistoryEvent, e.NameI18n.Resolve(requestLocale.Current), n));
            if (history.Count > 0)
            {
                var separator = messages.Get(requestLocale.Current, MessageText.ListSeparator);
                blockers.Add(new(DeleteBlockerKind.IntegrationHistory, null, row.AppId,
                    messages.Get(requestLocale.Current, MessageText.IntegrationHistory, owner.NameI18n.Resolve(requestLocale.Current),
                        decl.Name.Resolve(requestLocale.Current), string.Join(separator, history))));
                continue;
            }
            sets.Add(set);
        }
        return (sets, blockers, linked);
    }

    private async Task<IntegrationUninstallSet> SetOfAsync(AppIntegration row, IntegrationItems items, IReadOnlyList<Module> all, CancellationToken ct)
    {
        var fields = new List<(Module, Field)>();
        foreach (var item in items.Fields)
            if (all.FirstOrDefault(m => m.Blocks.Any(b => b.Fields.Any(f => f.Id == item.FieldId))) is { } module)
                fields.Add((module, module.Blocks.SelectMany(b => b.Fields).First(f => f.Id == item.FieldId)));
        var evs = new List<ModuleEvent>();
        foreach (var key in items.Events) if (await events.GetByKeyAsync(key, ct) is { } e) evs.Add(e);
        var cks = new List<ModuleCheck>();
        foreach (var key in items.Checks) if (await checks.GetByKeyAsync(key, ct) is { } c) cks.Add(c);
        // 代號和 id 都對得上才是它的（#578）：登記的 id 指到別的轉換時不能刪那一個
        var existing = (await conversionList.ListAsync(ct)).Select(c => KeyValuePair.Create(c.Key, c.Id)).ToHashSet();
        var conversions = items.ConversionIds.Where(x => items.Conversions.Contains(x.Key) && existing.Contains(x)).Select(x => x.Value).ToHashSet();
        return new IntegrationUninstallSet(row, fields, evs, cks, conversions, await traceTotals.ListSourcesOfAsync(row.AppId, row.Code, ct));
    }
}
