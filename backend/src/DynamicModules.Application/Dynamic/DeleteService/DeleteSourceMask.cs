using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.DashboardService;
using DynamicModules.Application.Dynamic.DeleteService.Data;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ViewService;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.DeleteService;

/// <summary>
/// 擋下項目依呼叫者的可見性遮罩（安全，寫死；mcp3 設計 D-12，#279 擴及設計器畫面）：引用檢查照樣看全庫（照樣擋刪），但呼叫者讀不到的檢視、
/// 報表、儀表板與別人的個人版，不回名稱與 id，同種類合併成一條「看不到的引用來源 N 個」（<see cref="DeleteBlocker.Hidden"/> 為 true）。
/// 系統管理員不例外，可見性沿用既有規則：檢視同檢視清單（<see cref="ViewReadAccess"/>：模組可讀、不是明細、有讀取權，且是共用或自己的）、
/// 報表同 <see cref="ReportAccess.CanView"/>、儀表板同 <see cref="DashboardAccess.FindAsync"/>。找不到來源當成看不到。
/// 刪除預檢與刪除命令被擋時的回應都經過這裡；MCP 刪除預演送的是同一個預檢，所以也是同一份遮罩。
/// 刪除積木包（#285）的盤點（AppDeleteInspector）回傳前也套這份，預檢與刪除被擋的 409 共用。
/// </summary>
public sealed class DeleteSourceMask(IModuleRepository modules, ReportAccess reportAccess, DashboardAccess dashboardAccess,
    IReportRepository reports, IListViewRepository views, ViewReadAccess viewAccess, IMessageCatalog messages, RequestLocale locale)
{
    private static readonly HashSet<string> MaskedKinds =
        [DeleteBlockerKind.View, DeleteBlockerKind.Report, DeleteBlockerKind.Dashboard, DeleteBlockerKind.PersonalDashboard];

    /// <param name="targetIds">這次要刪的欄位 id（刪模組是模組全部欄位）；判斷呼叫者自己的個人版是否也引用目標。</param>
    public async Task<DeleteCheckResponse> ApplyAsync(DeleteCheckResponse check, IReadOnlyCollection<long> targetIds, CancellationToken ct) =>
        check with { Blockers = await ApplyAsync(check.Blockers, targetIds, [], ct) };

    /// <param name="targetIds">這次要刪的欄位 id；判斷呼叫者自己的個人版是否也引用目標。</param>
    /// <param name="targetReportIds">一起刪的報表 id（刪除積木包時是它自己的報表）：帶 <see cref="DeleteBlocker.ReportName"/> 的儀表板個人版項目
    /// 是「報表還在儀表板上」，改看呼叫者自己的個人版有沒有放這些報表。</param>
    public async Task<IReadOnlyList<DeleteBlocker>> ApplyAsync(IReadOnlyList<DeleteBlocker> blockers, IReadOnlyCollection<long> targetIds,
        IReadOnlyCollection<long> targetReportIds, CancellationToken ct)
    {
        if (!blockers.Any(b => MaskedKinds.Contains(b.Kind))) return blockers;
        var viewer = await reportAccess.ViewerAsync(ct);
        var targets = targetIds.ToHashSet();
        var reportTargets = targetReportIds.ToHashSet();
        var moduleReadable = new Dictionary<long, bool>();
        var shown = new List<DeleteBlocker>();
        var hidden = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var b in blockers)
            if (await HiddenAsync(b, viewer, targets, reportTargets, moduleReadable, ct)) hidden[b.Kind] = hidden.GetValueOrDefault(b.Kind) + 1;
            else shown.Add(b);
        foreach (var (kind, count) in hidden)
            shown.Add(new DeleteBlocker(kind, null, null, DeleteMessages.HiddenSources(count).Resolve(messages, locale.Current), count, Hidden: true));
        return shown;
    }

    private async Task<bool> HiddenAsync(DeleteBlocker b, ReportViewer viewer, IReadOnlySet<long> targetIds, IReadOnlySet<long> targetReportIds,
        Dictionary<long, bool> moduleReadable, CancellationToken ct)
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
                // 讀不到就遮罩；讀得到時，只有呼叫者自己的個人版也引用目標才列出（判斷同盤點：DashboardReferences，版面讀不出來當成引用）。
                // 帶報表名稱的是「一起刪的報表還在儀表板上」（刪除積木包，#285）：目標是報表，看自己的個人版有沒有放那些報表
                if (b.Id is not { } parentId || await dashboardAccess.FindAsync(parentId, viewer, ct) is not { Personal: { } mine }) return true;
                if (DashboardReferences.TryFieldIdsOf(mine.LayoutJson) is not { } refs) return false;
                return b.ReportName is null ? !refs.Overlaps(targetIds) : !DashboardLayout.Parse(mine.LayoutJson).ReportIds().Overlaps(targetReportIds);
            default:
                return false;
        }
    }
}
