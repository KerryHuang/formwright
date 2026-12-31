using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 安裝與恢復：savepoint 包住的 EnsureAsync；欄位、事件、檢查、轉換、履約來源各段在同名的 partial 檔。
public partial class IntegrationReconciler
{
    private Task<string?> EnsureInSavepointAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, IntegrationItems items, List<App> appList, bool allowCreate,
        List<string> warnings, CancellationToken ct) =>
        InSavepointAsync(owner.Id, decl, kept => EnsureAsync(owner, row, decl, items, appList, allowCreate, kept, ct), warnings, ct);

    /// <summary>在 savepoint 內跑一段；失敗（回原因或丟例外）就回滾、標 Blocked 並停用全部項目，回要給使用者看的警告。成功回 null。</summary>
    private async Task<string?> InSavepointAsync(long ownerId, AppIntegrationDecl decl, Func<List<string>, Task<string?>> run, List<string> warnings, CancellationToken ct)
    {
        await uow.CommitAsync(ct);
        var savepoint = await savepoints.CreateAsync(ct);
        string? failure;
        var kept = new List<string>();
        try
        {
            failure = await run(kept);
        }
        // 自動轉移失敗（s2e §4.9，複審 R2）不攔：穿過調和、讓最外層整筆 409 回滾，不降成這個整合的 Blocked
        catch (Exception ex) when (ex is not OperationCanceledException and not WorkflowService.Auto.AutoTransitionFailedException)
        {
            failure = $"error: {ex.Message}";
        }
        if (failure is null)
        {
            await savepoint.ReleaseAsync(ct);
            warnings.AddRange(kept);
            return null;
        }

        await savepoint.RollbackAsync(ct);
        await BlockAsync(ownerId, decl, failure, ct);
        return $"整合「{decl.Name.Resolve(requestLocale.Current)}」無法啟用：{failure}";
    }

    /// <summary>標 Blocked、記原因並停用全部項目；在回滾之後呼叫，重新讀整合列。</summary>
    private async Task BlockAsync(long ownerId, AppIntegrationDecl decl, string failure, CancellationToken ct)
    {
        var fresh = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == ownerId && r.Code == decl.Code);
        fresh.Status = IntegrationStatus.Blocked;
        fresh.Reason = failure;
        await uow.CommitAsync(ct);
        if (IntegrationRegistry.Items(fresh) is { } items) await SetActiveAsync(items, decl, false, ct);
    }

    /// <summary>回 null 代表成功（已寫入登記、Installed、Status），否則是失敗原因（呼叫端負責回滾）。</summary>
    private async Task<string?> EnsureAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, IntegrationItems old, List<App> appList, bool allowCreate,
        List<string> warnings, CancellationToken ct)
    {
        if (old.Rewire is { } pending && await ResumeRewireAsync(owner, row, decl, pending, appList, warnings, ct) is { } rewireFailure) return rewireFailure;
        var (world, problem) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, Permissions, ct);
        if (world is null) return $"unbound: {problem}";

        var created = IntegrationItems.Empty;
        // 各段依序執行，任一段回失敗原因就停
        if (await EnsureFieldsAsync(decl, old, world, created, allowCreate, ct) is { } fieldFailure) return fieldFailure;
        if (await EnsureEventsAsync(decl, old, world, created, allowCreate, ct) is { } eventFailure) return eventFailure;
        if (await EnsureChecksAsync(decl, old, world, created, allowCreate, ct) is { } checkFailure) return checkFailure;
        if (await EnsureConversionsAsync(decl, old, world, created, allowCreate, ct) is { } conversionFailure) return conversionFailure;
        if (await EnsureTraceTotalsAsync(owner, decl, world, created, ct) is { } traceFailure) return traceFailure;

        // 從任何沒在運作的狀態恢復（重試、停用再啟用、重開）：還沒接好、又沒有待改接紀錄的舊資料要說（#598）
        if (row.Status != IntegrationStatus.Active && old.Rewire is null) warnings.AddRange(await StaleReadersAsync(owner, row, decl, appList, ct));
        var fresh = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == owner.Id && r.Code == decl.Code);
        IntegrationRegistry.Save(fresh, created);
        fresh.Installed = true;
        fresh.Status = IntegrationStatus.Active;
        fresh.Reason = null;
        await uow.CommitAsync(ct);
        return null;
    }
}
