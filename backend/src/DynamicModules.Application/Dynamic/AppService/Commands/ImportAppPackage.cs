using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Commands;

/// <summary>Content 是套件檔的位元組（v1 範本檔或 v2 套件檔）。</summary>
public record ImportAppPackageRequest(byte[] Content) : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("app.import", AuditTargets.App, null);
    public PermissionAction RequiredDesignerAction => PermissionAction.Add;
}

/// <summary>
/// 新的套件存進 Dynamic_AppPackage；id 已存在時一律 409，只有共用主檔例外：再匯入主檔是合併（共用主檔設計 §9），
/// 還沒開啟的只合併定義，已開啟或關閉的再依持久代號補進資料庫（只補不刪不覆寫），回 200 與 warnings。
/// </summary>
public class ImportAppPackageHandler(
    AppCatalog catalog, AppPackageSource packages, IAppPackageRepository repository, IAppRepository apps,
    IUnitOfWork uow, ICurrentUser user, IBusinessTime time, MasterMerger merger, AppExporter exporter, PackageLimitReader limits, AuditContext audit, DynamicModules.Application.Common.RequestLocale requestLocale,
    DynamicModules.Application.Common.Localization.IMessageCatalog messages)
    : IRequestHandler<ImportAppPackageRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ImportAppPackageRequest request, CancellationToken ct)
    {
        var parsed = AppJson.Parse(request.Content);
        var (package, readErrors) = await packages.ReadAsync(parsed, ct);
        if (package is null)
            return parsed.ErrorRefs is { } refs ? ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["package"] = [.. refs] }) : Invalid(readErrors);

        // 已知的主檔（內建與匯入）：requires.apps 不得列主檔，引用的主檔欄位要找得到（§4.6）；不在的主檔留到開啟時回 masterNotAvailable
        var known = await packages.ListAsync(ct);
        var masters = known.Where(k => k.Package.Manifest.IsMaster)
            .GroupBy(k => k.Package.Manifest.Id).ToDictionary(g => g.Key, g => g.First().Package);
        var validation = AppPackageValidator.Validate(package, masters, await packages.TemplateIdsAsync(ct));
        if (validation.Errors.Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["package"] = [.. validation.ErrorRefs] });
        if (ReservedPackageIds.All.Contains(package.Manifest.Id))
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["package"] = [MessageRef.Of(MessageText.AppImportReservedId, package.Manifest.Id)] });
        // 驗證過才補稽核目標：缺名稱的本文（例如 v1 的 {"formatVersion":1}）要回 400，不能在這裡遇到 null
        audit.Target(package.Manifest.Id, package.Manifest.Name.Resolve(requestLocale.SystemDefault));
        var limitErrors = await limits.ErrorsAsync(package, ct);
        if (limitErrors.Count > 0) return Invalid(limitErrors);

        var id = package.Manifest.Id;
        // 範本不能被依賴也不能當整合夥伴：已知套件與已開啟應用程式只要點名這個 id 就不能以範本匯入（範本套件設計 V6）
        if (package.Manifest.IsTemplate)
        {
            var opened = await apps.ListAsync(ct);
            // 整合宣告不可信（#578，含有整合卻找不到它的宣告）就不能確認它沒有把這個 id 當夥伴，先擋下
            var rows = await apps.ListIntegrationsAsync(ct);
            if (opened.FirstOrDefault(a => a.Key != id && (IntegrationRegistry.Declarations(a) is null
                    || rows.Any(r => r.AppId == a.Id && IntegrationRegistry.Read(a, r).Decl is null))) is { } unreadable)
                return ServiceResult.Invalid(new Dictionary<string, MessageRef[]>
                    { ["package"] = [MessageRef.Of(MessageText.AppImportPartnerUnreadable, id, unreadable.NameI18n)] });
            var dependents = known.Where(k => k.Package.Manifest.Id != id
                    && (k.Package.Manifest.Requires.Apps.Any(a => a.Id == id)
                        || k.Package.Integrations.Any(d => d.With.Any(w => w.Id == id))))
                .Select(k => k.Package.Manifest.Id)
                .Concat(opened.Where(a => a.Key != id
                        && (a.Requires.Apps.Any(r => r.Id == id)
                            || IntegrationRegistry.Declarations(a)!.Any(d => d.With.Any(w => w.Id == id))))
                    .Select(a => a.Key))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (dependents.Count > 0)
                return ServiceResult.Invalid(new Dictionary<string, MessageRef[]>
                    { ["package"] = [MessageRef.Of(MessageText.AppImportTemplateDepended, id, string.Join("、", dependents))] });
        }
        var stored = await repository.GetByKeyAsync(id, ct);
        var exists = catalog.BuiltIns.Any(p => p.Manifest.Id == id) || stored is not null;
        SourcedPackage? current = null;
        AppPackage? replace = null;
        // 已匯入過的一般應用程式（套件更新設計 §7.3）：版號較大就取代原文，已開啟的到更新頁套用；相同或較小照舊 409、帶目前版號
        if (!package.Manifest.IsMaster && stored is not null && catalog.BuiltIns.All(p => p.Manifest.Id != id)
            && (await packages.ReadAsync(stored.Json, ct)).Package is { Manifest.IsMaster: false })
        {
            if ((await packages.ReadAsync(stored.Json, ct)).Package!.Manifest.IsTemplate != package.Manifest.IsTemplate)
                return ServiceResult.Conflict(MessageRef.Of(
                    package.Manifest.IsTemplate ? MessageText.AppImportKindToTemplate : MessageText.AppImportKindToApp, id));
            if (!Upgrade.PackageVersion.IsNewer(package.Manifest.Version, stored.Version))
                return ServiceResult.Conflict(AppMessages.ImportVersionNotNewer(id, stored.Version));
            replace = stored;
        }
        else if (exists)
        {
            current = await packages.FindAsync(id, ct);
            var app = await apps.GetByKeyAsync(id, ct);
            if (!package.Manifest.IsMaster || current is null || !current.Package.Manifest.IsMaster || app is { Kind: not AppKind.Master })
                return ServiceResult.Conflict("積木包代碼已存在");
        }

        // requires（含 requires.masters）不得循環：把新套件加進「所有已知套件加上已開啟應用程式的 requires」的圖
        var edges = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var k in known)
            edges[k.Package.Manifest.Id] = AppDependencyGraph.RequiresOf(k.Package.Manifest.Requires);
        foreach (var app in await apps.ListAsync(ct)) edges[app.Key] = AppDependencyGraph.RequiresOf(app.Requires);
        edges[id] = AppDependencyGraph.RequiresOf(package.Manifest.Requires);
        if (AppDependencyGraph.FindCycle(edges.Select(kv => (kv.Key, kv.Value))) is { } cycle)
            return Invalid([$"requires 有循環：{string.Join(" → ", cycle)}"]);

        if (current is not null) return await MergeAsync(package, current.Package, stored, masters, ct);

        var c = request.Content;
        var skip = c.Length >= 3 && c[0] == 0xEF && c[1] == 0xBB && c[2] == 0xBF ? 3 : 0;
        if (replace is not null)
        {
            // 舊原文不留：已開啟的應用程式有自己的基準，還沒開啟的直接開新版
            replace.Version = package.Manifest.Version;
            replace.Json = Encoding.UTF8.GetString(c, skip, c.Length - skip);
            replace.StampModified(user.UserId, time.Now);
            repository.Update(replace);
            await uow.CommitAsync(ct);
            var opened = await apps.GetByKeyAsync(id, ct);
            return ServiceResult.Success(AppResponseBuilder.Summarize(new SourcedPackage(package, AppPackageSource.Imported),
                opened is null ? null : AppMapper.StatusName(opened.Status))
                with { Warnings = ReplacedWarnings(package, opened) });
        }
        var row = new AppPackage { Key = id, Version = package.Manifest.Version, Json = Encoding.UTF8.GetString(c, skip, c.Length - skip) };
        row.StampCreated(user.UserId, time.Now);
        repository.Add(row);
        await uow.CommitAsync(ct);
        return ServiceResult.Created(AppResponseBuilder.Summarize(new SourcedPackage(package, AppPackageSource.Imported), null));
    }

    /// <summary>取代舊版之後的提示：範本說已開啟的不會更新；一般積木包只有已開啟且使用中時提示到更新頁套用（#95 S11）。</summary>
    private List<string> ReplacedWarnings(AppPackageData package, App? opened) =>
        package.Manifest.IsTemplate ? [messages.Get(requestLocale.Current, MessageText.AppTemplateReimported)]
        : opened?.Status == AppStatus.Open ? [messages.Get(requestLocale.Current, MessageText.AppImportedUpgradeAvailable)]
        : [];

    /// <summary>
    /// 主檔合併：先合併定義並驗證，資料庫裡已有主檔就依持久代號補進去，最後把匯入的那份更新成合併結果。
    /// 資料庫裡已有主檔時，合併結果取資料庫匯出的主檔（避撞改名後的代號、沒有貢獻與孤兒），不取定義層的合併，
    /// 之後的匯出、重新採用與使用者套件的驗證才和資料庫一致（§9 情況 2，審查 P2-2）。
    /// </summary>
    private async Task<ServiceResult> MergeAsync(
        AppPackageData incoming, AppPackageData current, AppPackage? stored, IReadOnlyDictionary<string, AppPackageData> masters, CancellationToken ct)
    {
        var (merged, warnings) = MasterMerger.MergeDefinition(current, incoming, requestLocale.Current);
        var others = masters.Where(m => m.Key != merged.Manifest.Id).ToDictionary(m => m.Key, m => m.Value);
        var validation = AppPackageValidator.Validate(merged, others);
        if (validation.Errors.Count > 0) return Invalid(validation.Errors.Select(e => $"合併後的定義：{e}"));
        if (await limits.ErrorsAsync(merged, ct) is { Count: > 0 } limitErrors) return Invalid(limitErrors.Select(e => $"合併後的定義：{e}"));

        var app = await apps.GetByKeyAsync(merged.Manifest.Id, ct);
        if (app is not null)
        {
            var dbWarnings = new List<string>();
            if (await merger.MergeIntoDatabaseAsync(app, incoming, dbWarnings, ct) is { } failed) return failed;
            // 資料庫層的警告（實際補進去的結果）比定義層準；定義層只多出「沒有合併」的那幾類
            warnings = [.. dbWarnings, .. warnings.Where(w => w.Contains("沒有合併") && !dbWarnings.Contains(w))];
            // 資料庫匯出的主檔若不合乎主檔套件格式（例如基本區塊有指向外部實體的參照），存它會讓之後每次再匯入都被退回；
            // 這時退回存定義層的合併並警告
            var fromDbExport = await exporter.ExportAsync(app, ct);
            var fromDb = fromDbExport.Package;
            // 檔案層合併看不到設計器後來加的欄位、選項，政策上限要以資料庫的最終結果為準；超標就退回，交易整個回滾
            if (await limits.ErrorsAsync(fromDb, ct) is { Count: > 0 } dbLimitErrors)
                return Invalid(dbLimitErrors.Select(e => $"合併後的主檔：{e}"));
            // 匯出不了（例如資料範圍依據寫不出來）時同樣退回檔案層的合併，不存一份少了依據的定義
            var dbErrors = fromDbExport.Errors.Count > 0 ? fromDbExport.Errors : AppPackageValidator.Validate(fromDb, others).Errors;
            if (dbErrors.Count == 0) merged = fromDb;
            else warnings = [.. warnings, $"資料庫裡的主檔不合乎主檔積木包格式（{dbErrors[0]}），存下的是檔案層的合併結果，之後的匯出可能與資料庫不同"];
        }

        var json = JsonSerializer.Serialize(merged, TemplateJson.Options);
        if (stored is null)
        {
            stored = new AppPackage { Key = merged.Manifest.Id, Version = merged.Manifest.Version, Json = json };
            stored.StampCreated(user.UserId, time.Now);
            repository.Add(stored);
        }
        else
        {
            stored.Json = json;
            stored.Version = merged.Manifest.Version;
            stored.StampModified(user.UserId, time.Now);
            repository.Update(stored);
        }
        await uow.CommitAsync(ct);
        var status = app is null ? null : AppMapper.StatusName(app.Status);
        return ServiceResult.Success(AppResponseBuilder.Summarize(new SourcedPackage(merged, AppPackageSource.Imported), status)
            with { Merged = true, Warnings = warnings });
    }

    private static ServiceResult Invalid(IEnumerable<string> errors) =>
        ServiceResult.Invalid(new Dictionary<string, string[]> { ["package"] = [.. errors] });
}
