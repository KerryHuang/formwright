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
public class IntegrationConversionGate(IAppRepository apps, IConversionRepository conversions, IntegrationReconciler reconciler, Common.Security.GrantEpoch epoch)
{
    private readonly Dictionary<string, ServiceResult?> _rejected = new(StringComparer.Ordinal);
    private List<AppIntegration>? _rows;
    private List<App>? _apps;
    private List<Conversion>? _all;
    private int? _seen;

    public async Task<bool> IsUsableAsync(Conversion conversion, CancellationToken ct) => await RejectAsync(conversion, ct) is null;

    /// <summary>可用回 null；整合沒在運作回 404（和不存在相同），整合讀不出來回 409。</summary>
    public async Task<ServiceResult?> RejectAsync(Conversion conversion, CancellationToken ct)
    {
        if (epoch.RequestChanged(ref _seen))   // 定義跟著請求換代重讀（#638）
        {
            _rejected.Clear();
            (_rows, _apps, _all) = (null, null, null);
        }
        if (_rejected.TryGetValue(conversion.Key, out var known)) return known;
        _rows ??= (await apps.ListIntegrationsAsync(ct)).ToList();
        ServiceResult? rejected = null;
        foreach (var row in _rows)
        {
            _apps ??= await apps.ListAsync(ct);
            var owner = _apps.FirstOrDefault(a => a.Id == row.AppId);
            // 登記了它（照代號與 id 認）就是它的；沒登記而登記可信就不是，不可信要再看宣告
            // 登記的 id 指到別的轉換（#578），不是客戶刪掉後自建的：分不出是誰的，不能用
            if (owner is not null && IntegrationRegistry.Items(row) is { } listed && listed.Conversions.Contains(conversion.Key)
                && IntegrationReconciler.NotOwned(listed, conversion.Key, conversion)
                && IntegrationIdentity.ConversionMisplaced(listed, conversion, _all ??= await conversions.ListAsync(ct)))
            {
                rejected = ServiceResult.Conflict(IntegrationRegistry.Unreadable(owner, row));
                break;
            }
            var registered = IntegrationRegistry.Items(row) is { } items && items.Conversions.Contains(conversion.Key)
                && !IntegrationReconciler.NotOwned(items, conversion.Key, conversion);
            if (!registered && (owner is null || !await MayOwnAsync(owner, row, conversion, ct))) continue;
            if (await reconciler.IsRunningAsync(row, _apps, ct)) continue;
            rejected = owner is not null && IntegrationRegistry.Damage(owner, row) is not null
                ? ServiceResult.Conflict(IntegrationRegistry.Unreadable(owner, row))
                : ServiceResult.NotFound(Commands.ConvertRecord.ConvertRecordHandler.NotFound);
            break;
        }
        return _rejected[conversion.Key] = rejected;
    }

    /// <summary>
    /// 整合不可信時，這個轉換會不會是它的：整合轉換的目標一定是擁有者的模組；宣告可信就再看有沒有這個代號。宣告不可信時，登記裡沒有它證明不了什麼，
    /// 只有登記過別的 id（客戶刪掉後自建，#196）、別的可信整合登記了它、或查得出這個整合沒有宣告過它才確定不是。
    /// </summary>
    private async Task<bool> MayOwnAsync(App owner, AppIntegration row, Conversion conversion, CancellationToken ct)
    {
        if (!row.Installed || owner.Modules.All(m => m.ModuleId != conversion.TargetModuleId)) return false;
        var read = IntegrationRegistry.Read(owner, row);
        if (read.Damage is null) return false;
        if (read.Decl is { } decl) return read.Items is null && (decl.Conversions ?? []).Any(c => c.Code == conversion.Key);
        if (IntegrationRegistry.Items(row) is { } items && items.Conversions.Contains(conversion.Key)) return false;   // 前面已認過 id，走到這裡就是客戶自建的
        if (_rows!.Any(r => _apps!.FirstOrDefault(a => a.Id == r.AppId) is { } other && IntegrationRegistry.Read(other, r) is { Damage: null, Items: { } listed }
            && listed.Conversions.Contains(conversion.Key) && !IntegrationReconciler.NotOwned(listed, conversion.Key, conversion))) return false;
        return await IntegrationIdentity.MayDeclareAsync(apps, owner, row.Code, d => (d.Conversions ?? []).Select(c => c.Code), conversion.Key, ct);
    }
}
