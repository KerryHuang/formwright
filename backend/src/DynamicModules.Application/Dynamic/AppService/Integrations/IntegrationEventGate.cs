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
public class IntegrationEventGate(IAppRepository apps)
{
    private List<AppIntegration>? _rows;
    private List<App>? _apps;

    /// <summary>可以執行回 null；否則是原因（409）。</summary>
    public async Task<MessageRef?> RejectAsync(ModuleEvent ev, CancellationToken ct)
    {
        _rows ??= (await apps.ListIntegrationsAsync(ct)).Where(r => r.Installed).ToList();
        if (_rows.Count == 0) return null;
        _apps ??= await apps.ListAsync(ct);
        foreach (var row in _rows)
        {
            if (_apps.FirstOrDefault(a => a.Id == row.AppId) is not { } owner) continue;
            var read = IntegrationRegistry.Read(owner, row);
            var registered = IntegrationRegistry.Items(row)?.Events.Contains(ev.Key) == true;
            if (!registered && (read.Items is not null || !MayOwn(read.Decl, ev))) continue;
            if (read is not { Decl: { } decl, Items: not null }) return IntegrationRegistry.Unreadable(owner, row);
            if (row.Status == IntegrationStatus.Blocked) return MessageRef.Of(MessageText.IntegrationBlocked, decl.Name, row.Reason ?? "");
        }
        return null;
    }

    /// <summary>
    /// 登記不可信時，這個自動動作會不會是它的：宣告可信就看有沒有這個代號。宣告也不可信時，來源是積木包的模組、又沒有別的整合可信地登記它，
    /// 就排除不了（同入口守衛：整合的來源可能是擁有者或任何夥伴的模組），不放行。
    /// </summary>
    private bool MayOwn(AppIntegrationDecl? decl, ModuleEvent ev) =>
        decl is not null ? decl.Events.Any(e => e.Code == ev.Key)
        : _apps!.Any(a => a.Modules.Any(m => m.ModuleId == ev.SourceModuleId))
          && !_rows!.Any(r => _apps!.FirstOrDefault(a => a.Id == r.AppId) is { } other && IntegrationRegistry.Read(other, r).Items?.Events.Contains(ev.Key) == true);
}
