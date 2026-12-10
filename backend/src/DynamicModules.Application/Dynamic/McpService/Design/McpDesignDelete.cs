using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.DashboardService;
using DynamicModules.Application.Dynamic.DeleteService;
using DynamicModules.Application.Dynamic.DeleteService.Commands.DeleteField;
using DynamicModules.Application.Dynamic.DeleteService.Commands.DeleteModule;
using DynamicModules.Application.Dynamic.DeleteService.Data;
using DynamicModules.Application.Dynamic.DeleteService.Queries.CheckDelete;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ViewService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Design;

// mcp3d 刪欄位、刪模組（mcp3 設計 §7.7）：兩個工具都在地板、一律高風險。預演與執行共用同一份「刪除前預演」：
// 權限探測（設計器刪除權、共用主檔要系統管理員）→ 比對 moduleVersion → AI 看不到的欄位不刪（代為決定 D-01）→ 刪除前檢查（CheckDeleteRequest）。
// 確認時 McpWriteAuditBehavior 在交易內重跑預演、比對目標版本（模組 Version＋清除筆數＋排序後的擋下項目），不符就 confirmation_invalid。

/// <summary>
/// 刪除預演的結果：目標（<see cref="Kind"/> 是 <c>field</c> 或 <c>module</c>）、依請求語系的名稱與標籤、刪除前檢查、目標版本。
/// <see cref="Check"/> 的 <c>CanDelete</c> 一定為真（擋下時預演回 <see cref="McpDesignResults.DeleteBlocked"/>）。
/// </summary>
public sealed record McpDeletePreview(string Kind, string ModuleKey, string ModuleName, long? FieldId, string? FieldLabel,
    DeleteCheckResponse Check, string Fingerprint);

/// <summary>
/// 刪除預演（唯讀，只在 MCP 通道）：工具預演、確認時重算目標版本、外殼命令執行前都送它。不是交易、不是稽核、不是設計器請求——
/// 權限由裡面送的 <see cref="McpDesignAccessProbe"/> 與 <see cref="CheckDeleteRequest"/> 經既有 behavior 判斷。
/// </summary>
public sealed record McpDesignDeletePreviewRequest(string Tool, JsonElement Arguments) : IRequest<ServiceResult>;

public sealed class McpDesignDeletePreviewHandler(IRequestChannel channel, ISender sender, IModuleRepository modules, McpDesignAiMask mask,
    RequestLocale locale, IMessageCatalog messages, ReportAccess reportAccess, DashboardAccess dashboardAccess, IReportRepository reports,
    IListViewRepository views, ViewReadAccess viewAccess) : IRequestHandler<McpDesignDeletePreviewRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(McpDesignDeletePreviewRequest request, CancellationToken ct)
    {
        if (channel.Channel != RequestChannel.Mcp) return ServiceResult.Forbidden();
        var a = McpArgs.Of(request.Arguments);
        Module? module;
        long? fieldId = null;
        int version;
        switch (request.Tool)
        {
            case "delete_field":
                if (McpDesignArgs.DeleteField(a) is not { } field) return Invalid(a);
                if (await DeniedAsync(new MasterDesignTarget(FieldId: field.FieldId), ct) is { } fieldDenied) return fieldDenied;
                module = await modules.GetByFieldIdAsync(field.FieldId, ct);
                if (module is null) return ServiceResult.NotFound(DeleteMessages.NotFound(DeleteTarget.Field));
                (fieldId, version) = (field.FieldId, field.Version);
                break;
            case "delete_module":
                if (McpDesignArgs.DeleteModule(a) is not { } target) return Invalid(a);
                if (await DeniedAsync(new MasterDesignTarget(ModuleKey: target.ModuleKey), ct) is { } moduleDenied) return moduleDenied;
                module = await modules.GetByKeyAsync(target.ModuleKey, includeChildren: true, ct);
                if (module is null) return ServiceResult.NotFound(DeleteMessages.NotFound(DeleteTarget.Module));
                version = target.Version;
                break;
            default:
                // 只有程式錯誤會走到這裡，fail closed
                return ServiceResult.Forbidden();
        }
        if (module.Version != version) return McpDesignResults.Stale();

        // AI 看不到的欄位（標了不提供給 AI 與依賴它的計算欄位）不刪，含這類欄位的模組也不刪（D-01，設計沒寫到的分岔照最保守）
        var hidden = await mask.ComputeAsync(module, ct);
        if (fieldId is { } hiddenCheck ? hidden.Contains(hiddenCheck) : hidden.Count > 0)
            return ServiceResult.Invalid(fieldId is null ? "moduleKey" : "fieldId", McpMessages.DeleteAiHidden);

        var checkResult = await sender.Send(fieldId is { } id
            ? new CheckDeleteRequest(DeleteTarget.Field, null, id)
            : new CheckDeleteRequest(DeleteTarget.Module, module.Key, 0), ct);
        if (!checkResult.IsSuccess) return checkResult;
        if (checkResult.Data is not DeleteCheckResponse check) return ServiceResult.Forbidden();
        if (!check.CanDelete)
        {
            IReadOnlySet<long> targetIds = fieldId is { } blockedId
                ? new HashSet<long> { blockedId }
                : module.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToHashSet();
            return McpDesignResults.DeleteBlocked(await VisibleAsync(check, targetIds, ct));
        }

        var label = fieldId is { } labelId ? module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == labelId) : null;
        return ServiceResult.Success(new McpDeletePreview(
            fieldId is null ? McpLoopTargets.Module : McpLoopTargets.Field, module.Key, Name(module.NameI18n, module.Key), fieldId,
            label is null ? null : Name(label.LabelI18n, label.Key), check, Fingerprint(fieldId, module, check)));
    }

    /// <summary>
    /// 擋下項目依呼叫者的可見性遮罩（審查 r1 M2、r2 M4／M5；安全，寫死）：引用檢查照樣看全庫（照樣擋刪），但呼叫者讀不到的檢視、報表、
    /// 儀表板與別人的個人版，不回名稱與 id，同種類合併成一條「看不到的引用來源 N 個」。可見性沿用既有規則：
    /// 檢視同檢視清單（<see cref="ViewReadAccess"/>：模組可讀、不是明細、有讀取權，且是共用或自己的）、報表同 <see cref="ReportAccess.CanView"/>
    /// （<c>describe_report</c>）、儀表板同 <see cref="DashboardAccess.FindAsync"/>。找不到來源當成看不到。
    /// 只影響擋下時的回應，不進目標版本（擋下時不建確認碼）。
    /// </summary>
    private async Task<DeleteCheckResponse> VisibleAsync(DeleteCheckResponse check, IReadOnlySet<long> targetIds, CancellationToken ct)
    {
        var viewer = await reportAccess.ViewerAsync(ct);
        var moduleReadable = new Dictionary<long, bool>();
        var shown = new List<DeleteBlocker>();
        var hidden = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var b in check.Blockers)
            if (await HiddenAsync(b, viewer, targetIds, moduleReadable, ct)) hidden[b.Kind] = hidden.GetValueOrDefault(b.Kind) + 1;
            else shown.Add(b);
        foreach (var (kind, count) in hidden)
            shown.Add(new DeleteBlocker(kind, null, null, McpMessages.DeleteHiddenSources(count).Resolve(messages, locale.Current), count));
        return check with { Blockers = shown };
    }

    private async Task<bool> HiddenAsync(DeleteBlocker b, ReportViewer viewer, IReadOnlySet<long> targetIds, Dictionary<long, bool> moduleReadable,
        CancellationToken ct)
    {
        switch (b.Kind)
        {
            case DeleteBlockerKind.View:
                if (b.Id is not { } viewId || await views.GetAsync(viewId, ct) is not { } v || !ViewReadAccess.OwnedOrShared(v, viewer.UserId)) return true;
                if (!moduleReadable.TryGetValue(v.ModuleId, out var readable))
                    moduleReadable[v.ModuleId] = readable = await modules.GetByIdAsync(v.ModuleId, includeChildren: true, ct) is { } owner
                        && (await viewAccess.ModuleAsync(owner, ct)).Permissions is not null;
                return !readable;
            case DeleteBlockerKind.Report:
                return b.Id is not { } reportId || await reports.GetAsync(reportId, ct) is not { } r || !ReportAccess.CanView(r, viewer);
            case DeleteBlockerKind.Dashboard:
                return b.Id is not { } dashboardId || await dashboardAccess.FindAsync(dashboardId, viewer, ct) is null;
            case DeleteBlockerKind.PersonalDashboard:
                // 個人版屬於各個使用者，盤點把同一張母版的個人版併成一條、不帶擁有者（DeletePlanner）。看得到母版不等於看得到別人的個人版，
                // 自己有個人版也不等於現在還讀得到母版（取消指派會保留個人版，審查 r3 M6）：先照儀表板讀取規則取得母版（DashboardAccess.FindAsync），
                // 讀不到就遮罩；讀得到時，只有呼叫者自己的個人版也引用目標才列出（判斷同盤點：DashboardReferences，版面讀不出來當成引用）
                return b.Id is not { } parentId || await dashboardAccess.FindAsync(parentId, viewer, ct) is not { Personal: { } mine }
                    || DashboardReferences.TryFieldIdsOf(mine.LayoutJson) is { } refs && !refs.Overlaps(targetIds);
            default:
                return false;
        }
    }

    private async Task<ServiceResult?> DeniedAsync(MasterDesignTarget target, CancellationToken ct) =>
        await sender.Send(new McpDesignAccessProbe(PermissionAction.Delete, [target]), ct) is { IsSuccess: false } denied ? denied : null;

    /// <summary>工具已用同一份解析驗過參數；這裡再錯只可能是程式錯誤，照 Invalid 回（不丟例外、不放行）。</summary>
    private static ServiceResult Invalid(McpArgs a) => ServiceResult.Invalid(a.Errors.ToDictionary(kv => kv.Key, kv => new[] { kv.Value }));

    private string Name(Domain.ValueObjects.I18nText? text, string fallback)
    {
        var resolved = text?.Resolve(locale.Current);
        return string.IsNullOrWhiteSpace(resolved) ? fallback : resolved;
    }

    /// <summary>
    /// 目標版本（§7.7）：目標、模組 id 與 <c>Version</c>、清除筆數與排序後的擋下項目的雜湊。擋下項目只取種類、所在模組、id、筆數，不取名稱
    /// （名稱依請求語系，同一個目標換語系不該變版本）。確認時在交易內重算，不符就 confirmation_invalid。
    /// 模組 id 不重用（審查 r1 M1）：預演後模組被刪、再建同代碼同版本的模組，id 不同，舊確認碼不會刪到沒預演過的新模組；欄位 id 同理。
    /// </summary>
    internal static string Fingerprint(long? fieldId, Module module, DeleteCheckResponse check)
    {
        var blockers = string.Join(";", check.Blockers.Select(b => $"{b.Kind}|{b.ModuleKey}|{b.Id}|{b.Count}").Order(StringComparer.Ordinal));
        var p = check.Purge;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var text = $"{fieldId?.ToString(inv) ?? module.Key}|{module.Id.ToString(inv)}|{module.Version}|{p.Records}/{p.IndexRows}/{p.HistoryRows}|{blockers}";
        return "designDelete:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}

/// <summary>
/// 刪除命令的共用流程：在外殼的交易內重跑刪除預演（權限、版本、AI 看不到的欄位、刪除前檢查都再判斷一次），通過才送既有刪除請求。
/// <c>Purged</c> 用這次重算的筆數——確認時 <c>McpWriteAuditBehavior</c> 已在同一個交易內比對過目標版本（含清除筆數），
/// 所以等於預演時的筆數；刪除 handler 的「交易內重算不符就拒絕」再擋一次。
/// </summary>
public abstract class McpDesignDeleteCommand(ISender sender) : McpDesignCommand(sender)
{
    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var r = await Sender.Send(new McpDesignDeletePreviewRequest(Tool, arguments), ct);
        if (!r.IsSuccess) return r;
        if (r.Data is not McpDeletePreview preview) return ServiceResult.Forbidden();
        return await Sender.Send(Delete(preview), ct);
    }

    protected abstract IRequest<ServiceResult> Delete(McpDeletePreview preview);
}

/// <summary><c>delete_field</c>：<see cref="DeleteFieldRequest"/>（巢狀，設計器刪除權、共用主檔、簽核中與鎖定資料守衛照 handler）。</summary>
public sealed class DeleteFieldCommand(ISender sender) : McpDesignDeleteCommand(sender)
{
    public override string Tool => "delete_field";

    protected override IRequest<ServiceResult> Delete(McpDeletePreview preview) =>
        new DeleteFieldRequest(preview.FieldId ?? throw new InvalidOperationException("刪除欄位的預演沒有欄位 id"), preview.Check.Purge.Records);
}

/// <summary><c>delete_module</c>：<see cref="DeleteModuleRequest"/>（巢狀；AI 不能停用模組，所以能刪的只有草稿或人已停用的模組）。</summary>
public sealed class DeleteModuleCommand(ISender sender) : McpDesignDeleteCommand(sender)
{
    public override string Tool => "delete_module";

    protected override IRequest<ServiceResult> Delete(McpDeletePreview preview) => new DeleteModuleRequest(preview.ModuleKey, preview.Check.Purge.Records);
}
