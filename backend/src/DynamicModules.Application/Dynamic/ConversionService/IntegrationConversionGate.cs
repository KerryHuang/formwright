using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 整合轉換的執行時檢查（pb1 設計 TD-02）：轉換登記在某個整合的 ItemsJson.Conversions 裡時，除了 <see cref="Conversion.Active"/>，
/// 該整合此刻還要推導為運作中（和入口守衛同一份推導，<see cref="IntegrationReconciler.IsRunningAsync"/>），否則當轉換不存在。
/// 陷阱：夥伴剛關閉、調和還沒跑時 Active 旗標還是開的，所以不能只看旗標。不在任何整合裡的轉換一律可用；
/// 代號有登記但轉換 id 不同（客戶刪掉整合轉換後自建的，<see cref="IntegrationReconciler.NotOwned"/>）也不屬於整合（#196），
/// 沒有 id 的舊登記照代號認。同一個請求內快取。
/// </summary>
public class IntegrationConversionGate(IAppRepository apps, IntegrationReconciler reconciler)
{
    private readonly Dictionary<string, bool> _usable = new(StringComparer.Ordinal);
    private List<AppIntegration>? _rows;
    private List<App>? _apps;

    public async Task<bool> IsUsableAsync(Conversion conversion, CancellationToken ct)
    {
        if (_usable.TryGetValue(conversion.Key, out var known)) return known;
        _rows ??= (await apps.ListIntegrationsAsync(ct)).ToList();
        var usable = true;
        foreach (var row in _rows)
        {
            var items = IntegrationItems.Parse(row.ItemsJson);
            if (!items.Conversions.Contains(conversion.Key) || IntegrationReconciler.NotOwned(items, conversion.Key, conversion)) continue;
            _apps ??= await apps.ListAsync(ct);
            if (await reconciler.IsRunningAsync(row, _apps, ct)) continue;
            usable = false;
            break;
        }
        return _usable[conversion.Key] = usable;
    }
}
