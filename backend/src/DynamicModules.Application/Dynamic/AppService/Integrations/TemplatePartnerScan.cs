using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 已安裝、且夥伴是範本的整合登記的事件鍵與檢查鍵：寫入管線（<see cref="EventService.EventStage"/>、<see cref="CheckService.CheckStage"/>）濾掉它們，
/// 夥伴種類已變、還沒調和時連動與檢查也不執行（範本套件設計 §7.5）。
/// 同一筆寫入只盤點一次：<c>RecordEffectsBehavior</c> 以 <see cref="BeginWrite"/> 包住寫入後階段，開始時與結束時（含失敗退出）都清掉結果
/// （同一個 scope 可能連續送多個請求）。
/// 應用程式清單只在寫入後階段內共用（<see cref="AppsAsync"/>）：結構目錄（s4p2）等要用的清單不另讀；寫入後階段以外每次都讀當下的清單，
/// 不讓中間開啟的應用程式被舊清單蓋掉（s4p2 修正第四輪）。
/// </summary>
public sealed class TemplatePartnerScan(IAppRepository apps)
{
    private (IReadOnlySet<string> Events, IReadOnlySet<string> Checks)? _items;
    private IReadOnlyList<Domain.Entities.Dynamic.App>? _apps;
    private int _depth;

    public void Reset() => (_items, _apps) = (null, null);

    /// <summary>開始一筆寫入的寫入後階段：清掉上一筆的結果；回傳的物件釋放時（成功或例外）最外層才再清掉，結果不留到之後的讀取。</summary>
    public IDisposable BeginWrite()
    {
        _depth++;
        Reset();
        return new WriteScope(this);
    }

    private sealed class WriteScope(TemplatePartnerScan owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            if (--owner._depth == 0) owner.Reset();
        }
    }

    /// <summary>應用程式清單：寫入後階段內共用一份（第一次用到時讀）；以外每次讀當下的清單。</summary>
    public async Task<IReadOnlyList<Domain.Entities.Dynamic.App>> AppsAsync(CancellationToken ct) =>
        _depth > 0 ? _apps ??= (await apps.ListAsync(ct)).ToList() : (await apps.ListAsync(ct)).ToList();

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
            if (owner is null || IntegrationDeclarations.TryFind(owner, row.Code).Decl is not { } decl   // 宣告讀不出來：入口守衛會擋下寫入（#578）
                || IntegrationReconciler.TemplatePartner(decl, appList) is null) continue;
            // 登記讀不出來就照宣告的代號濾，夥伴是範本時一樣不執行
            var items = IntegrationItems.TryParse(row.ItemsJson);
            eventKeys.UnionWith(items?.Events ?? decl.Events.Select(e => e.Code));
            checkKeys.UnionWith(items?.Checks ?? decl.Checks.Select(c => c.Code));
        }
        return (eventKeys, checkKeys);
    }
}
