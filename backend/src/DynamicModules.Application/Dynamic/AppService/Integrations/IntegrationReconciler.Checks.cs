using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 整合檢查：安裝段、一致性比對與客戶政策保留。
public partial class IntegrationReconciler
{
    // ---- 檢查 ----
    private async Task<string?> EnsureChecksAsync(
        AppIntegrationDecl decl, IntegrationItems old, IntegrationWorld world, IntegrationItems created, bool allowCreate, CancellationToken ct)
    {
        foreach (var c in decl.Checks)
        {
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(c, world.Lookups(used));
            if (input is null) return $"unbound: 檢查 {c.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 檢查 {c.Code} 用到已停用或不存在的 {inactive}";
            var existing = await checks.GetByKeyAsync(c.Code, ct);
            if (existing is null)
            {
                if (old.Checks.Contains(c.Code) && !allowCreate) return Why(MessageText.IntegrationCheckMissingRetry, c.Code);
                var made = await sender.Send(new CreateCheckRequest(input), ct);
                if (!made.IsSuccess) return $"檢查 {c.Code}：{Describe(made)}";
            }
            else
            {
                if (!old.Checks.Contains(c.Code)) return Why(MessageText.IntegrationCheckCodeTaken, c.Code);
                if (CheckConflicts(existing, input)) return Why(MessageText.IntegrationCheckChanged, c.Code);
                if (!existing.Active && input.Active)
                {
                    if (!allowCreate && old.SuspendedActive?.Checks.Contains(c.Code) != true) return Why(MessageText.IntegrationCheckDisabled, c.Code);
                    var enabled = await sender.Send(new UpdateCheckRequest(c.Code, KeepPolicies(input, existing)), ct);
                    if (!enabled.IsSuccess) return $"檢查 {c.Code}：{Describe(enabled)}";
                }
            }
            created.Checks.Add(c.Code);
        }
        return null;
    }

    private static bool CheckConflicts(ModuleCheck existing, CheckInput input) =>
        Serialize(existing.Definition with { Severity = null }) != Serialize(input.Definition with { Severity = null });

    internal static CheckInput KeepPolicies(CheckInput input, ModuleCheck existing) =>
        input with { Definition = input.Definition with { Severity = existing.Definition.Severity } };
}
