using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 已安裝、且夥伴是範本的整合登記的事件鍵與檢查鍵：寫入管線（<see cref="EventService.EventStage"/>、<see cref="CheckService.CheckStage"/>）濾掉它們，
/// 夥伴種類已變、還沒調和時連動與檢查也不執行（範本套件設計 §7.5）。
/// 同一筆寫入只盤點一次：結果留到 <c>RecordEffectsBehavior</c> 開始下一筆寫入時 <see cref="Reset"/>（同一個 scope 可能連續送多個請求）。
/// 應用程式清單也在同一筆寫入內共用（<see cref="AppsAsync"/>）：結構目錄（s4p2）等寫入後階段要用的清單不另讀。
/// </summary>
public sealed class TemplatePartnerScan(IAppRepository apps)
{
    private (IReadOnlySet<string> Events, IReadOnlySet<string> Checks)? _items;
    private IReadOnlyList<Domain.Entities.Dynamic.App>? _apps;

    public void Reset() => (_items, _apps) = (null, null);

    /// <summary>這一筆寫入的應用程式清單（第一次用到時讀，<see cref="Reset"/> 後重讀）。</summary>
    public async Task<IReadOnlyList<Domain.Entities.Dynamic.App>> AppsAsync(CancellationToken ct) => _apps ??= (await apps.ListAsync(ct)).ToList();

    /// <summary>一次讀整合與應用程式清單，沒有已安裝的整合時只有一次查詢。</summary>
    public async Task<(IReadOnlySet<string> Events, IReadOnlySet<string> Checks)> ItemsAsync(CancellationToken ct) =>
        _items ??= await ReadAsync(ct);

    private async Task<(IReadOnlySet<string> Events, IReadOnlySet<string> Checks)> ReadAsync(CancellationToken ct)
    {
        var eventKeys = new HashSet<string>();
        var checkKeys = new HashSet<string>();
        var rows = (await apps.ListIntegrationsAsync(ct)).Where(r => r.Installed).ToList();
        if (rows.Count == 0) return (eventKeys, checkKeys);
        var appList = await AppsAsync(ct);
        foreach (var row in rows)
        {
            var owner = appList.FirstOrDefault(a => a.Id == row.AppId);
            if (owner is null || IntegrationDeclarations.Find(owner, row.Code) is not { } decl
                || IntegrationReconciler.TemplatePartner(decl, appList) is null) continue;
            var items = IntegrationItems.Parse(row.ItemsJson);
            eventKeys.UnionWith(items.Events);
            checkKeys.UnionWith(items.Checks);
        }
        return (eventKeys, checkKeys);
    }
}
