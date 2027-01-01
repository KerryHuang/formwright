using System.Security.Cryptography;
using System.Text;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 執行紀錄的讀取遮罩（s4p 設計 §8.3、§9.3，U-34、U-47），掛在權限守衛的出口，所有讀取路徑共用：
/// 讀者讀不完整的來源，該欄與供給合計一起隱藏；產出單號對所有人隱藏原值（不能篩選、排序、搜尋、進報表），
/// 另記在 <see cref="EffectivePermissions.ComposedFieldIds"/>，由 <see cref="PlanOutputText"/> 依讀者組字後才顯示。
/// 判斷不了（宣告失效、來源不在、讀不到）一律隱藏。
/// </summary>
public class PlanReadMask(PlanCatalog catalog, PlanDependencies dependencies, ICurrentUser user, ISystemIdentity system, IRequestChannel channel)
{
    private sealed record Mask(IReadOnlySet<long> Hidden, IReadOnlySet<long> Outputs);

    /// <summary>來源讀不讀得到，系統身分與 MCP 通道的答案和使用者自己在畫面上不同，要分開記。</summary>
    private readonly Dictionary<(string Plan, string User, bool System, RequestChannel Channel), Mask?> _cache = [];

    /// <param name="guard">由守衛傳自己進來（來源的讀取權也由它判斷），避免建構時循環。</param>
    public async Task<EffectivePermissions> ApplyAsync(Module module, EffectivePermissions perms, IDynamicAccessGuard guard, CancellationToken ct)
    {
        if (module.PlanKey is not { } key) return perms;
        var reader = (key, user.UserId, system.Active, channel.Channel);
        if (!_cache.TryGetValue(reader, out var mask)) _cache[reader] = mask = await BuildAsync(key, guard, ct);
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
            if (plan?.Supply.FirstOrDefault(s => s.Code == code) is not { } source || !await ReadableAsync(source, guard, ct)) hidden.Add(fieldId);
        if (hidden.Count > 0) hidden.Add(log.Total);
        return new Mask(hidden, log.Outputs);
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
