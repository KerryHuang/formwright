using System.Security.Cryptography;
using System.Text;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 執行紀錄的讀取遮罩（s4p 設計 §8.3、§9.3，U-34、U-47），掛在權限守衛的出口，所有讀取路徑共用：
/// 讀者讀不完整的供給來源，該欄與供給合計一起隱藏；讀不完整的需求來源，總需求隱藏；其中任一邊讀不完整，淨需求也隱藏（和另一邊加減就得出來，D-110）；產出單號對所有人隱藏原值（不能篩選、排序、搜尋、進報表），
/// 另記在 <see cref="EffectivePermissions.ComposedFieldIds"/>，由 <see cref="PlanOutputText"/> 依讀者組字後才顯示。
/// 判斷不了（宣告失效、來源不在、讀不到）一律隱藏。每次授權各自判斷、不留結果：同一個 scope 會連送好幾個請求，中間來源的權限可能變了。
/// </summary>
public class PlanReadMask(PlanCatalog catalog, PlanDependencies dependencies, IAppRepository apps)
{
    private sealed record Mask(IReadOnlySet<long> Hidden, IReadOnlySet<long> Outputs);

    /// <param name="guard">由守衛傳自己進來（來源的讀取權也由它判斷），避免建構時循環。</param>
    public async Task<EffectivePermissions> ApplyAsync(Module module, EffectivePermissions perms, IDynamicAccessGuard guard, CancellationToken ct)
    {
        if (module.PlanKey is not { } key) return perms;
        var mask = await BuildAsync(key, guard, ct);
        // 不知道哪些欄位該遮就全部遮
        var fields = module.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToList();
        var hidden = mask is null ? fields.ToHashSet() : fields.Where(id => mask.Hidden.Contains(id) || mask.Outputs.Contains(id)).ToHashSet();
        if (hidden.Count == 0) return perms;
        var composed = mask is null ? [] : fields.Where(id => mask.Outputs.Contains(id) && !perms.HiddenFieldIds.Contains(id)).ToHashSet();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{perms.Hash}|p:{string.Join(",", hidden.Order())}")))[..8].ToLowerInvariant();
        return perms with { HiddenFieldIds = perms.HiddenFieldIds.Union(hidden).ToHashSet(), ComposedFieldIds = composed, Hash = hash };
    }

    private async Task<Mask?> BuildAsync(string planKey, IDynamicAccessGuard guard, CancellationToken ct)
    {
        if (await catalog.LogFieldsAsync(planKey, ct) is not { } log) return null;
        var plan = (await catalog.FindAsync(planKey, ct)).Plan;
        var hidden = new HashSet<long>();
        foreach (var (code, fieldId) in log.Supply)
            if (plan?.Supply.FirstOrDefault(s => s.Code == code) is not { } source
                || !await ReadableAsync(source, guard, ct) && !await NeverCountedAsync(plan, source, ct)) hidden.Add(fieldId);
        if (hidden.Count > 0) hidden.Add(log.Total);
        if (log.Demand is { } demand)
            foreach (var source in plan?.Demand ?? [])
                if (!await ReadableAsync(source, guard, ct) && !await NeverCountedAsync(plan!, source, ct)) hidden.Add(demand);
        if (plan is null && log.Demand is { } unknown) hidden.Add(unknown);
        if (log.Net is { } net && hidden.Count > 0) hidden.Add(net);
        return new Mask(hidden, log.Outputs);
    }

    /// <summary>
    /// 夥伴從沒開過的來源沒有東西可以遮；不然沒開夥伴應用程式的客戶，連自己有權讀的合計都看不到。
    /// 要證明得了才算：和那個夥伴的每一個整合（不只這個來源現在掛的）都沒裝過、登記也從沒寫過，也沒有宣告已經不在的整合留著登記。
    /// 夥伴移除時會改回沒裝過，但登記寫過，舊紀錄照樣遮。
    /// </summary>
    private async Task<bool> NeverCountedAsync(ResolvedPlan plan, PlanSource source, CancellationToken ct)
    {
        if (source is not { Module: null, Partner: { } partner, Decl: { Integration: { } code, Required: not true } }) return false;
        var rows = (await apps.ListIntegrationsAsync(ct)).Where(r => r.AppId == plan.App.Id).ToList();
        return rows.Any(r => r.Code == code)
            && rows.Where(r => IntegrationRegistry.Declaration(plan.App, r.Code)?.With.All(w => w.Id != partner) != true)
                .All(r => r is { Installed: false } && IntegrationRegistry.Items(r) is { Unwritten: true });
    }

    private async Task<bool> ReadableAsync(PlanSource source, IDynamicAccessGuard guard, CancellationToken ct)
    {
        try
        {
            var reads = await dependencies.OfSourceAsync(source, ct);
            if (reads.Count == 0) return false;
            foreach (var read in reads)
                if (!read.Module.IsReadable() || read.Header is { } h && !h.IsReadable() || await PlanAccess.UnreadableAsync(guard, read, ct) is not null) return false;
            return true;
        }
        catch (AllocationService.AllocationIndexIncompleteException)
        {
            return false;
        }
    }
}
