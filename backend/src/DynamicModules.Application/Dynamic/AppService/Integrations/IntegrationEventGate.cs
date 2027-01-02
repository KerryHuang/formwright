using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 手動動作與排程執行整合的自動動作之前的檢查（#578）：這兩條路直接套用效果，記錄本身沒有改，<see cref="IntegrationGuardStage"/> 看不出它們觸發了整合。
/// 判斷和入口守衛同一份（<see cref="IntegrationRegistry.Read"/>）：整合不可信、或上一次調和判定受阻，就不執行。
/// 選候選與交易內真正套用之前都要問；同一個請求內快取整合清單。
/// </summary>
public class IntegrationEventGate(IAppRepository apps, Common.Security.GrantEpoch epoch)
{
    private List<AppIntegration>? _rows;
    private List<App>? _apps;
    private int? _seen;

    /// <summary>可以執行回 null；否則是原因（409）。</summary>
    public async Task<MessageRef?> RejectAsync(ModuleEvent ev, CancellationToken ct)
    {
        if (epoch.RequestChanged(ref _seen)) (_rows, _apps) = (null, null);   // 定義跟著請求換代重讀（#638）
        _rows ??= (await apps.ListIntegrationsAsync(ct)).Where(r => r.Installed).ToList();
        if (_rows.Count == 0) return null;
        _apps ??= await apps.ListAsync(ct);
        foreach (var row in _rows)
        {
            if (_apps.FirstOrDefault(a => a.Id == row.AppId) is not { } owner) continue;
            var read = IntegrationRegistry.Read(owner, row);
            var registered = IntegrationRegistry.Items(row)?.Events.Contains(ev.Key) == true;
            // 登記裡沒有這個代號，只有整合可信又沒受阻時才代表不是它的（#578）：損壞或受阻時登記可能就是少了它
            if (!registered && (read.Damage is null && row.Status != IntegrationStatus.Blocked || !await MayOwnAsync(owner, row, read.Decl, ev, ct))) continue;
            if (read is not { Decl: { } decl, Items: not null }) return IntegrationRegistry.Unreadable(owner, row);
            if (row.Status == IntegrationStatus.Blocked) return MessageRef.Of(MessageText.IntegrationBlocked, decl.Name, row.Reason ?? "");
        }
        return null;
    }

    /// <summary>
    /// 登記裡沒有這個自動動作時，它會不會仍是這個整合的：宣告可信就看有沒有這個代號。宣告不可信時，
    /// 來源不是積木包的模組、別的可信整合登記了它、或查得出這個整合沒有宣告過它（<see cref="IntegrationIdentity.MayDeclareAsync"/>）才排除。
    /// </summary>
    private async Task<bool> MayOwnAsync(App owner, AppIntegration row, AppIntegrationDecl? decl, ModuleEvent ev, CancellationToken ct)
    {
        if (decl is not null) return decl.Events.Any(e => e.Code == ev.Key);
        if (!_apps!.Any(a => a.Modules.Any(m => m.ModuleId == ev.SourceModuleId))) return false;
        if (_rows!.Any(r => _apps!.FirstOrDefault(a => a.Id == r.AppId) is { } other
            && IntegrationRegistry.Read(other, r) is { Damage: null, Items: { } items } && items.Events.Contains(ev.Key))) return false;
        return await IntegrationIdentity.MayDeclareAsync(apps, owner, row.Code, d => d.Events.Select(e => e.Code), ev.Key, ct);
    }
}
