using System.Reflection;
using DynamicModules.Application.Dynamic.DeleteService;
using DynamicModules.Application.Dynamic.DeleteService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.TestSupport;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// <see cref="DeleteSourceMask"/> 的邊角（#285 審查建議）：API 造不出的盤點結果直接餵給遮罩。
/// <c>DeleteBlocker.SourceReportId</c> 是 Application 的 internal 屬性（不進回應、不開 InternalsVisibleTo），這裡用反射設值。資料全是虛構。
/// </summary>
public class DeleteSourceMaskTests : DesignerTestBase
{
    private const long ReportOnMyVersion = 4101;
    private const long MissingReport = 4199;

    private static string Layout(long reportId) => DashboardLayout.Serialize(new DashboardLayout(
        [new DashboardCard("c1", reportId, null, "bar", 0, 0, 6, 4, CardOptions.None)]));

    private static DeleteBlocker WithSourceReport(DeleteBlocker b, long reportId)
    {
        var copy = b with { };
        typeof(DeleteBlocker).GetProperty("SourceReportId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(copy, reportId);
        return copy;
    }

    /// <summary>指派給 admin 所在群組的儀表板，admin 的個人版只放了報表 <see cref="ReportOnMyVersion"/>；回儀表板 id。</summary>
    private long AssignedWithMyVersion()
    {
        var db = Db.Context;
        var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + Guid.NewGuid().ToString("N")[..8], NameI18n = new() };
        db.Add(group);
        db.SaveForTests();
        db.Add(new UserGroupMapping { GroupId = group.Id, UserId = "admin" });
        var dashboard = new Dashboard
        {
            OwnerUserId = null, NameI18n = Text("共用看板"), LayoutJson = Layout(ReportOnMyVersion),
            Assignments = [new DashboardAssignment { GroupId = group.Id }],
        };
        db.Add(dashboard);
        db.SaveForTests();
        db.Add(new DashboardPersonalVersion { DashboardId = dashboard.Id, UserId = "admin", LayoutJson = Layout(ReportOnMyVersion), BaseVersion = 1 });
        db.SaveForTests();
        return dashboard.Id;
    }

    /// <summary>
    /// 「報表還在個人版上」的項目，報表本身查不到（盤點時 ReportName 為 null）或自己的個人版沒放那一張時，照樣遮罩；
    /// 自己的個人版放了那一張，即使報表名稱查不到也列出（判斷看確切報表 id，不看名稱）。
    /// </summary>
    [Fact]
    public async Task PersonalVersion_SourceReportMissingOrNotOnMyVersion_StillMasked()
    {
        var d = AssignedWithMyVersion();
        var mine = WithSourceReport(new DeleteBlocker(DeleteBlockerKind.PersonalDashboard, null, d, "共用看板"), ReportOnMyVersion);
        var missing = WithSourceReport(new DeleteBlocker(DeleteBlockerKind.PersonalDashboard, null, d, "共用看板"), MissingReport);
        var missingNamed = WithSourceReport(new DeleteBlocker(DeleteBlockerKind.PersonalDashboard, null, d, "共用看板", ReportName: "別張報表"), MissingReport);

        var result = await Svc<DeleteSourceMask>().ApplyAsync([mine, missing, missingNamed], [], CancellationToken.None);

        result.Should().HaveCount(2);
        result[0].Should().Be(mine);
        result[1].Should().Match<DeleteBlocker>(b => b.Kind == DeleteBlockerKind.PersonalDashboard && b.Hidden == true && b.Id == null && b.Count == 1,
            "兩筆都指向同一張母版，看不到的來源只算一個");
    }

    /// <summary>擋下項目沒有來源 id：判為看不到（找不到來源當成看不到），而且無法判斷是不是同一個來源，各算一個；有 id 的照種類＋id 去重。</summary>
    [Fact]
    public async Task NoSourceId_MaskedAndCountedSeparately()
    {
        DeleteBlocker Of(string kind, long? id) => new(kind, null, id, "來源");
        var blockers = new[]
        {
            Of(DeleteBlockerKind.Report, null), Of(DeleteBlockerKind.Report, null), Of(DeleteBlockerKind.Report, 999_001), Of(DeleteBlockerKind.Report, 999_001),
            Of(DeleteBlockerKind.Dashboard, null), Of(DeleteBlockerKind.Dashboard, null),
            Of(DeleteBlockerKind.PersonalDashboard, null),
            Of(DeleteBlockerKind.View, null),
        };

        var result = await Svc<DeleteSourceMask>().ApplyAsync(blockers, [], CancellationToken.None);

        result.Should().OnlyContain(b => b.Hidden == true && b.Id == null && b.ModuleKey == null);
        result.ToDictionary(b => b.Kind, b => b.Count).Should().BeEquivalentTo(new Dictionary<string, int?>
        {
            [DeleteBlockerKind.Report] = 3,
            [DeleteBlockerKind.Dashboard] = 2,
            [DeleteBlockerKind.PersonalDashboard] = 1,
            [DeleteBlockerKind.View] = 1,
        });
    }
}
