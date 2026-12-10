using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.DashboardService.Data;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.DashboardService.Commands.SaveDashboardLayout;

public class SaveDashboardLayoutHandler(IDashboardRepository dashboards, IUnitOfWork uow, IBusinessTime time, DashboardAccess access, ReportAccess reportAccess,
    ReportLimitReader limitReader, RequiredTextGuard requiredText)
    : IRequestHandler<SaveDashboardLayoutRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SaveDashboardLayoutRequest request, CancellationToken ct)
    {
        var viewer = await reportAccess.ViewerAsync(ct);
        var scope = await access.FindAsync(request.Id, viewer, ct);
        if (scope is null) return ServiceResult.NotFound(DashboardRules.NotFound);

        var errors = DashboardRules.CheckLayout(request.Layout, await limitReader.GetAsync(ct), await limitReader.MaxCardsAsync(ct),
            scope.EffectiveLayout.Cards.Count, scope.EffectiveLayout.Cards);
        if (!scope.IsAssigned && request.Name is not null && ReportRules.CheckName(requiredText, request.Name, scope.Dashboard.NameI18n) is { } nameError) errors.Add(nameError);
        if (errors.Count == 0)
        {
            // 原本就在版面裡的報表不重驗可見性（取消分享後的卡片、指派版的卡片）
            var existing = scope.EffectiveLayout.ReportIds().Concat(scope.IsAssigned ? DashboardLayout.Parse(scope.Dashboard.LayoutJson).ReportIds() : []);
            if (await access.CheckReportsAsync(request.Layout, existing, viewer, ct) is { } reportError) errors.Add(MessageRef.Literal(reportError));
        }
        if (errors.Count > 0) return ServiceResult.Invalid(ReportRules.ToErrorRefs("layout", errors));

        var d = scope.Dashboard;
        // 第一次另存個人版才用載入時的版本當基準；超出 1 到目前版本就是畫面與伺服器對不上
        if (scope.IsAssigned && scope.Personal is null && request.Version is { } loaded && (loaded < 1 || loaded > d.Version))
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["version"] = [DashboardRules.BadVersion] });

        // 來源旗標只由伺服器決定：報表在目前指派版面內，或既有個人版已帶旗標才是 true，client 送的值一律覆寫
        var trusted = scope.AssignedReportIds().Union(
            scope.IsAssigned && scope.Personal is not null
                ? DashboardLayout.Parse(scope.Personal.LayoutJson).Cards.Where(c => c.FromAssigned).Select(c => c.ReportId)
                : []).ToHashSet();
        var layout = request.Layout.WithCleanTitles();
        var json = DashboardLayout.Serialize(scope.IsAssigned ? layout.WithFromAssigned(c => trusted.Contains(c.ReportId)) : layout.WithoutFromAssigned());
        if (!scope.IsAssigned)
        {
            d.LayoutJson = json;
            if (request.Name is not null) d.NameI18n = request.Name.Compacted();
            d.StampModified(viewer.UserId, time.Now);
            await uow.CommitAsync(ct);
            return ServiceResult.Success(await access.DetailAsync(scope, viewer, ct));
        }

        var personal = scope.Personal;
        if (personal is null)
        {
            personal = new DashboardPersonalVersion { DashboardId = d.Id, UserId = viewer.UserId, BaseVersion = request.Version ?? d.Version };
            dashboards.AddPersonal(personal);
        }
        personal.LayoutJson = json;
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await access.DetailAsync(scope with { Personal = personal }, viewer, ct));
    }
}
