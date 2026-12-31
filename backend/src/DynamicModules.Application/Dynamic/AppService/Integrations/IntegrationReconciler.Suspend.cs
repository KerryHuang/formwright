using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 暫停、啟停與 Held：整合安裝出來的事件、檢查、轉換的開關。
public partial class IntegrationReconciler
{
    /// <summary>
    /// 整合自己停用全部項目，先把當下啟用的記進 suspendedActive（與先前記的合併：已停用的重複調和不會洗掉紀錄）。
    /// retry（管理員修復）時改記宣告為啟用的全部項目：被 Blocked 停用的項目此刻都是停用的，照當下狀態記會是空的，夥伴重開後又判回 Blocked。
    /// 例外是啟用開關屬於客戶的事件（D-45，審查 R10）：只有已在暫停紀錄裡、或此刻啟用的才記，客戶關掉的不會因重試被恢復時打開。
    /// </summary>
    private async Task SuspendAsync(AppIntegration row, IntegrationItems items, AppIntegrationDecl decl, bool retry, CancellationToken ct)
    {
        List<string> activeEvents, activeChecks, activeConversions;
        if (retry)
        {
            activeEvents = [];
            foreach (var k in items.Events.Where(k => decl.Events.FirstOrDefault(x => x.Code == k)?.Active ?? false))
                if (!ActiveIsPolicy(decl, k) || items.SuspendedActive?.Events.Contains(k) == true || await events.GetByKeyAsync(k, ct) is { Active: true })
                    activeEvents.Add(k);
            activeChecks = items.Checks.Where(k => decl.Checks.FirstOrDefault(x => x.Code == k)?.Active ?? false).ToList();
            activeConversions = (await NotForeignConversionsAsync(items, ct)).Where(k => DeclaredActive(decl, k)).ToList();
        }
        else
        {
            activeEvents = new List<string>(items.SuspendedActive?.Events ?? []);
            foreach (var key in items.Events)
                if (!activeEvents.Contains(key) && await events.GetByKeyAsync(key, ct) is { Active: true }) activeEvents.Add(key);
            activeChecks = new List<string>(items.SuspendedActive?.Checks ?? []);
            foreach (var key in items.Checks)
                if (!activeChecks.Contains(key) && await checks.GetByKeyAsync(key, ct) is { Active: true }) activeChecks.Add(key);
            activeConversions = new List<string>(items.SuspendedActive?.Conversions ?? []);
            foreach (var key in items.Conversions)
                if (!activeConversions.Contains(key) && await OwnedConversionAsync(items, key, ct) is { Active: true }) activeConversions.Add(key);
        }
        IntegrationRegistry.Save(row, items with { SuspendedActive = new IntegrationSuspendedItems(activeEvents, activeChecks, activeConversions) });
        await SetActiveAsync(items, decl, false, ct);
    }

    /// <summary>
    /// 直接切旗標：停用永遠要做得到（來源模組可能已經 Closed）；on 時只恢復宣告為啟用的項目。
    /// 重新啟用事件時補做簽核的定義時交叉檢查（簽核設計 §5.3）：會推動需簽核轉移的事件維持停用，回傳它們的代碼。
    /// </summary>
    public async Task<List<string>> SetActiveAsync(IntegrationItems items, AppIntegrationDecl decl, bool on, CancellationToken ct, bool includeConversions = true)
    {
        var pushing = new List<string>();
        foreach (var key in items.Events)
            if (await events.GetByKeyAsync(key, ct) is { } e)
            {
                var want = on && (decl.Events.FirstOrDefault(x => x.Code == key)?.Active ?? false)
                           // 啟用開關屬於客戶（s2g4 D-45）：打開時只還原整合自己停用的（suspendedActive），客戶停用的維持停用
                           && (!ActiveIsPolicy(decl, key) || items.SuspendedActive is null || items.SuspendedActive.Events.Contains(key));
                if (e.Active == want) continue;
                if (want && await ApprovalService.ApprovalEventCrossCheck.PushesAsync(e, modules, ct))
                {
                    pushing.Add(key);
                    continue;
                }
                e.Active = want;
                e.StampModified(user.UserId, time.Now);
            }
        foreach (var key in items.Checks)
            if (await checks.GetByKeyAsync(key, ct) is { } c)
            {
                var want = on && (decl.Checks.FirstOrDefault(x => x.Code == key)?.Active ?? false);
                if (c.Active == want) continue;
                c.Active = want;
                c.StampModified(user.UserId, time.Now);
            }
        // 轉換（pb1 D-14）：停用全部；打開時只還原整合自己停用的（suspendedActive），客戶自己停用的不打開。Held 打開時不碰轉換（includeConversions: false）
        foreach (var key in on && !includeConversions ? [] : items.Conversions)
            if (await OwnedConversionAsync(items, key, ct) is { } c
                && (on ? !c.Active && DeclaredActive(decl, key) && items.SuspendedActive?.Conversions.Contains(key) == true : c.Active))
            {
                c.Active = on;
                c.StampModified(user.UserId, time.Now);
            }
        await uow.CommitAsync(ct);
        return pushing;
    }

    /// <summary>
    /// Held（D-14、計畫 Step 3）：事件與檢查照常，轉換停用——當下啟用的併進 suspendedActive 再關掉（重複調和不洗掉紀錄），
    /// 回 Active 時 EnsureAsync 照同一份紀錄打開；客戶自己停用的不在紀錄裡，維持停用。
    /// </summary>
    private async Task<IntegrationItems> HoldConversionsAsync(AppIntegration row, IntegrationItems items, CancellationToken ct)
    {
        var active = new List<string>(items.SuspendedActive?.Conversions ?? []);
        foreach (var key in items.Conversions)
            if (await OwnedConversionAsync(items, key, ct) is { Active: true } c)
            {
                if (!active.Contains(key)) active.Add(key);
                c.Active = false;
                c.StampModified(user.UserId, time.Now);
            }
        if (active.Count == 0 && items.SuspendedActive is null) return items;
        var held = items with
        {
            SuspendedActive = new IntegrationSuspendedItems(
                new List<string>(items.SuspendedActive?.Events ?? []), new List<string>(items.SuspendedActive?.Checks ?? []), active)
        };
        IntegrationRegistry.Save(row, held);
        await uow.CommitAsync(ct);
        return held;
    }
}
