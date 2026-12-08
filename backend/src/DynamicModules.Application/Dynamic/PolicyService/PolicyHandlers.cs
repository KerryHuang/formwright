using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.PolicyService;

// 政策設定 API（設計 docs/superpowers/specs/2026-11-11-policy-settings-design.md §7）。
// 權限由 pipeline 負責：系統政策走 SystemAdminBehavior，模組政策走設計權（共用主檔另要系統管理員）。

public class GetSystemPoliciesHandler(IPolicyReader reader, PolicyOptionSource options, IOpsEnvironment env)
    : IRequestHandler<GetSystemPoliciesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetSystemPoliciesRequest request, CancellationToken ct)
    {
        var items = new List<SystemPolicyResponse>();
        // 只列目前版別適用的政策（O3 設計 §12.4）
        foreach (var def in PolicyCatalog.All.Where(d => d.AppliesToEdition(env.Edition)))
            items.Add(PolicyJson.System(def, await reader.ResolveAsync(def, null, ct), options.Of(def)));
        return ServiceResult.Success(items);
    }
}

public class UpdateSystemPolicyHandler(
    ISystemSettingRepository settings, IPolicyReader reader, IUnitOfWork uow, IAccountRepository accounts, IPermissionRepository permissions,
    AuditContext audit, IEnumerable<IPolicyChangeHook> hooks, CachedSystemPolicy cache, AfterCommitActions afterCommit,
    PolicyOptionSource options, IInstalledLocales installed, AuthSettings auth, IOpsEnvironment env)
    : IRequestHandler<UpdateSystemPolicyRequest, ServiceResult>
{
    /// <summary>
    /// 交易內（<c>ITransactionalRequest</c>）的順序：讀舊生效值 → 寫設定 → SaveChanges → 讀新生效值 → hooks → 登記快照更新。
    /// 設定的讀取是 AsNoTracking，SaveChanges 之前查不到新值，所以 hooks 在 SaveChanges 之後；hook 拒絕時外層交易整個回滾，
    /// 快照的更新登記在 <see cref="AfterCommitActions"/>，提交後才套用、回滾就丟掉（計畫判斷 20）。
    /// </summary>
    public const string AuthCategory = "auth";

    public async Task<ServiceResult> Handle(UpdateSystemPolicyRequest request, CancellationToken ct)
    {
        if (PolicyCatalog.Find(request.Code) is not { } def) return ServiceResult.NotFound(PolicyMessages.NotFound);
        // 代碼存在、只是這一版用不到：409，不寫值、不留稽核（O3 設計 §12.4、O3-AC30）
        if (!def.AppliesToEdition(env.Edition)) return PolicyMessages.NotApplicable();
        // Demo 站「帳號安全」分類唯讀（帳號安全設計 §8.7 末段、§10、§22 Demo 完整性守衛）：訪客都是 admin，改了會讓其他訪客的示範壞掉
        if (auth.DemoLoginEnabled && def.Category == AuthCategory)
            return ServiceResult.Forbidden(MessageRef.Of(MessageText.PolicyDemoSite), AccountService.TwoFactor.TwoFactorErrors.DemoSiteCode);
        // 稽核的舊值與新值：null＝出廠值（維運設計 §17.2.1）
        var old = await settings.GetValueAsync(def.SettingKey, ct);
        var oldEffective = (await reader.ResolveAsync(def, null, ct)).Effective;
        string? canonicalValue = null;
        if (request.Value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value)
        {
            if (PolicyJson.FromJson(def, value, options.Of(def)) is not { } canonical) return PolicyValueInvalid(def, value, options.Of(def));
            if (await RecipientCheck.MissingAsync(def, canonical, accounts, permissions, ct) is { Count: > 0 } missing)
                return ServiceResult.Invalid(new Dictionary<string, string[]> { ["value"] = [PolicyMessages.RecipientsMissing(missing)] });
            canonicalValue = canonical;
        }
        if (PolicyCatalog.IsLocaleOptions(def) && await LocaleRuleErrorAsync(def, canonicalValue, ct) is { } localeError)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["value"] = [localeError] });
        if (canonicalValue is not null) await settings.SetAsync(def.SettingKey, canonicalValue, ct);
        else await settings.RemoveAsync(def.SettingKey, ct);
        await uow.CommitAsync(ct);
        reader.Invalidate();
        var resolution = await reader.ResolveAsync(def, null, ct);
        var newEffective = resolution.Effective;
        if (newEffective != oldEffective)
            foreach (var hook in hooks)
                if (await hook.BeforeCommitAsync(def, oldEffective, newEffective, ct) is { } rejected) return rejected;
        if (def.Scope == PolicyScope.System)
        {
            // 交易內（已持有寫入鎖）配發序號：序號順序等於提交順序
            var seq = cache.NextSequence();
            afterCommit.Add("policy-cache", () => cache.Apply(def, newEffective, seq));
        }
        audit.Describe(new { Value = old }, new { Value = canonicalValue });
        return ServiceResult.Success(PolicyJson.System(def, resolution, options.Of(def)));
    }

    /// <summary>
    /// 語系三政策互相約束（計畫判斷 10）：這次的新值（null 時是上一層值）＋另外兩個目前的生效值；在寫設定之前檢查。
    /// </summary>
    private async Task<string?> LocaleRuleErrorAsync(PolicyDefinition def, string? canonical, CancellationToken ct)
    {
        async Task<string> ValueOf(PolicyDefinition d)
        {
            var r = await reader.ResolveAsync(d, null, ct);
            return ReferenceEquals(d, def) ? canonical ?? r.Factory : r.Effective;
        }
        static IReadOnlyList<string> List(string v) => v.Length == 0 ? [] : v.Split(',');
        var code = LocalePolicyRules.Check(
            await ValueOf(PolicyCatalog.LocaleDefault), List(await ValueOf(PolicyCatalog.LocaleEnabled)),
            List(await ValueOf(PolicyCatalog.LocaleRequiredText)), installed.Codes.ToList());
        return code is null ? null : PolicyMessages.LocaleRule(code, installed.Codes);
    }

    internal static ServiceResult PolicyValueInvalid(PolicyDefinition def, JsonElement value, IReadOnlyList<string>? options) =>
        ServiceResult.Invalid(new Dictionary<string, string[]>
        {
            ["value"] = [PolicyJson.ForbiddenItems(def, value) is { Count: > 0 } rejected ? PolicyMessages.Forbidden(rejected) : PolicyMessages.Invalid(def, options)]
        });
}

public class GetModulePoliciesHandler(IModuleRepository modules, IPolicyReader reader, PolicyOptionSource options)
    : IRequestHandler<GetModulePoliciesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetModulePoliciesRequest request, CancellationToken ct)
    {
        // 要載入欄位：明細模組看啟用中的明細關聯欄位判斷
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(PolicyMessages.ModuleNotFound);
        var isDetail = ModuleRelations.IsDetail(module);
        var items = new List<ModulePolicyResponse>();
        foreach (var def in PolicyCatalog.All.Where(d => d.Scope == PolicyScope.Module && d.AppliesTo(isDetail)))
            items.Add(PolicyJson.Module(def, await reader.ResolveAsync(def, module.Id, ct), options.Of(def)));
        return ServiceResult.Success(items);
    }
}

public class UpdateModulePolicyHandler(
    IModuleRepository modules, IModulePolicyRepository overrides, IPolicyReader reader, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    IAccountRepository accounts, IPermissionRepository permissions, AuditContext audit, PolicyOptionSource options)
    : IRequestHandler<UpdateModulePolicyRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateModulePolicyRequest request, CancellationToken ct)
    {
        // 要載入欄位：明細模組看啟用中的明細關聯欄位判斷
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(PolicyMessages.ModuleNotFound);
        if (PolicyCatalog.Find(request.Code) is not { } def) return ServiceResult.NotFound(PolicyMessages.NotFound);
        if (def.Scope == PolicyScope.System)
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["code"] = [PolicyMessages.SystemOnly] });
        if (!def.AppliesTo(ModuleRelations.IsDetail(module)))
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["code"] = [PolicyMessages.NotForThisModule] });

        var existing = await overrides.GetTrackedAsync(module.Id, def.Code, ct);
        var old = existing?.Value;
        if (request.Value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value)
        {
            if (PolicyJson.FromJson(def, value, options.Of(def)) is not { } canonical) return UpdateSystemPolicyHandler.PolicyValueInvalid(def, value, options.Of(def));
            if (await RecipientCheck.MissingAsync(def, canonical, accounts, permissions, ct) is { Count: > 0 } missing)
                return ServiceResult.Invalid(new Dictionary<string, string[]> { ["value"] = [PolicyMessages.RecipientsMissing(missing)] });
            if (existing is null)
            {
                existing = new ModulePolicy { ModuleId = module.Id, Code = def.Code };
                overrides.Add(existing);
            }
            existing.Value = canonical;
            existing.ModifiedUserId = user.UserId;
            existing.ModifiedTime = time.Now;
        }
        else if (existing is not null)
        {
            overrides.Remove(existing);
            existing = null;
        }
        await uow.CommitAsync(ct);
        reader.Invalidate();
        audit.Describe(new { Value = old }, new { Value = existing?.Value });
        return ServiceResult.Success(PolicyJson.Module(def, await reader.ResolveAsync(def, module.Id, ct), options.Of(def)));
    }
}

public class GetEffectivePoliciesHandler(IModuleRepository modules, IPolicyReader reader, LocaleRegistry registry)
    : IRequestHandler<GetEffectivePoliciesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetEffectivePoliciesRequest request, CancellationToken ct)
    {
        long? moduleId = null;
        if (request.ModuleKey is { } key)
        {
            var module = await modules.GetByKeyAsync(key, includeChildren: false, ct);
            if (module is null) return ServiceResult.NotFound(PolicyMessages.ModuleNotFound);
            moduleId = module.Id;
        }
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        // 收件人類政策不出現：前端執行畫面用不到，回應還會帶出使用者帳號
        foreach (var def in PolicyCatalog.All.Where(d => d.Kind != PolicyKind.Recipients))
            values[def.Code] = PolicyJson.ToJson(def, (await reader.ResolveAsync(def, moduleId, ct)).Effective);
        // uiHash 用這份回應自己的預設語系，同一份回應裡兩者一致（i4b 計畫判斷 10）
        var defaultLocale = values.TryGetValue("locale.default", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() is { Length: > 0 } s
            ? s : I18nText.FallbackLocale;
        return ServiceResult.Success(new EffectivePoliciesResponse(request.ModuleKey, values,
            registry.Locales.Select(l => LocaleInfoResponse.Of(l, registry.UiHash(l.Code, defaultLocale))).ToList()));
    }
}

/// <summary>收件人政策存檔時檢查：群組存在、使用者存在且啟用；回傳找不到或已停用的項目。</summary>
internal static class RecipientCheck
{
    public static async Task<List<string>> MissingAsync(
        PolicyDefinition def, string canonical, IAccountRepository accounts, IPermissionRepository permissions, CancellationToken ct)
    {
        var missing = new List<string>();
        if (def.Kind != PolicyKind.Recipients) return missing;
        foreach (var item in PolicyDefinition.RecipientItems(canonical))
        {
            if (item.StartsWith("group:", StringComparison.Ordinal))
            {
                if (!await accounts.GroupsExistAsync([long.Parse(item[6..])], ct)) missing.Add(item);
            }
            else if (item.StartsWith("user:", StringComparison.Ordinal))
            {
                if (await permissions.GetUserAsync(item[5..], ct) is not { IsActive: true }) missing.Add(item);
            }
        }
        return missing;
    }
}
