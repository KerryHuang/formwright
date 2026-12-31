using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 整合轉換的執行時檢查（pb1 設計 TD-02）：轉換登記在某個整合的登記（Conversions）裡時，除了 <see cref="Conversion.Active"/>，
/// 該整合此刻還要推導為運作中（和入口守衛同一份推導，<see cref="IntegrationReconciler.IsRunningAsync"/>），否則當轉換不存在。
/// 陷阱：夥伴剛關閉、調和還沒跑時 Active 旗標還是開的，所以不能只看旗標。不在任何整合裡的轉換一律可用；
/// 代號有登記但轉換 id 不同（客戶刪掉整合轉換後自建的，<see cref="IntegrationReconciler.NotOwned"/>）也不屬於整合（#196），
/// 沒有 id 的舊登記照代號認。同一個請求內快取。
/// 整合讀不出來（#578）時，屬於它或分不出是不是屬於它的轉換都不能用，<see cref="RejectAsync"/> 回 409 說明是哪個整合。
/// </summary>
public class IntegrationConversionGate(IAppRepository apps, IntegrationReconciler reconciler)
{
    private readonly Dictionary<string, ServiceResult?> _rejected = new(StringComparer.Ordinal);
    private List<AppIntegration>? _rows;
    private List<App>? _apps;

    public async Task<bool> IsUsableAsync(Conversion conversion, CancellationToken ct) => await RejectAsync(conversion, ct) is null;

    /// <summary>可用回 null；整合沒在運作回 404（和不存在相同），整合讀不出來回 409。</summary>
    public async Task<ServiceResult?> RejectAsync(Conversion conversion, CancellationToken ct)
    {
        if (_rejected.TryGetValue(conversion.Key, out var known)) return known;
        _rows ??= (await apps.ListIntegrationsAsync(ct)).ToList();
        ServiceResult? rejected = null;
        foreach (var row in _rows)
        {
            _apps ??= await apps.ListAsync(ct);
            var owner = _apps.FirstOrDefault(a => a.Id == row.AppId);
            // 登記了它（照代號與 id 認）就是它的；沒登記而登記可信就不是，不可信要再看宣告
            var registered = IntegrationRegistry.Items(row) is { } items && items.Conversions.Contains(conversion.Key)
                && !IntegrationReconciler.NotOwned(items, conversion.Key, conversion);
            if (!registered && (owner is null || !MayOwn(owner, row, conversion))) continue;
            if (await reconciler.IsRunningAsync(row, _apps, ct)) continue;
            rejected = owner is not null && IntegrationRegistry.Damage(owner, row) is not null
                ? ServiceResult.Conflict(IntegrationRegistry.Unreadable(owner, row))
                : ServiceResult.NotFound(Commands.ConvertRecord.ConvertRecordHandler.NotFound);
            break;
        }
        return _rejected[conversion.Key] = rejected;
    }

    /// <summary>登記不可信時，這個轉換會不會是它的：整合轉換的目標一定是擁有者的模組；宣告可信就再看有沒有這個代號。</summary>
    private static bool MayOwn(App owner, AppIntegration row, Conversion conversion) =>
        row.Installed && owner.Modules.Any(m => m.ModuleId == conversion.TargetModuleId)
        && IntegrationRegistry.Read(owner, row) is { Items: null, Decl: var decl }
        && (decl is null || (decl.Conversions ?? []).Any(c => c.Code == conversion.Key));
}
