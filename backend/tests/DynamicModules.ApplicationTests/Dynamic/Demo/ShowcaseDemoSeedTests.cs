using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DashboardService.Data;
using DynamicModules.Application.Dynamic.DashboardService.Queries.GetDashboard;
using DynamicModules.Application.Dynamic.DashboardService.Queries.GetDashboards;
using DynamicModules.Application.Dynamic.DashboardService.Queries.RunCard;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Queries.GetModulePermissions;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.RuleService.Queries.GetRules;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>情境跑完後補的示範（<see cref="DemoShowcase"/>）：個人權限、停用選項、個人檢視、個人調整版、任務規則、下拉連動。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class ShowcaseDemoSeedTests(DemoGeneratedFixture fx)
{
    private const string Repair = "maint-repair", Care = "maint-care", Equipment = "master-equipment";

    [Fact]
    public async Task Demo_PersonalPrivilege_AddsPricingToFloor02Only()
    {
        fx.Generated();
        var permissions = (ModulePermissionsResponse)(await fx.Host.Send(new GetModulePermissionsRequest(Care))).Data!;
        var personal = permissions.Users.Should().ContainSingle().Subject;
        personal.UserId.Should().Be("floor02");
        personal.Privileges.Should().Be(new PrivilegesDto(false, false, false, false, false, true, false));

        var cost = await fx.Key(Care, "費用");
        (await fx.Records(Care, "floor02")).Should().Contain(r => r.Values.ContainsKey(cost) && r.Values[cost] != null);
        (await fx.Records(Care, "floor01")).Should().OnlyContain(r => !r.Values.ContainsKey(cost));
    }

    [Fact]
    public async Task Demo_PersonalPrivilege_ShowsCostCardToFloor02Only()
    {
        fx.Generated();
        async Task<string> CostCardState(string user)
        {
            var list = (DashboardList)(await fx.As(user, new GetDashboardsRequest())).Data!;
            var id = list.Assigned.Single(d => d.Name.Resolve("zh-TW") == DemoDashboards.Equipment).Id;
            var detail = (DashboardDetail)(await fx.As(user, new GetDashboardRequest(id))).Data!;
            var card = detail.Layout.Cards.Single(c => c.Title?.Resolve("zh-TW") == "保養費用前 6 名的設備");
            var run = await fx.As(user, new RunCardRequest(id, card.Id, null, "zh-TW"));
            run.IsSuccess.Should().BeTrue(run.Message);
            return ((ReportResult)run.Data!).State;
        }

        (await CostCardState("floor02")).Should().Be("ok");
        (await CostCardState("floor01")).Should().Be("restricted");
    }

    [Fact]
    public async Task Demo_RetiredOption_StillShownOnOldRecords()
    {
        fx.Generated();
        var category = await fx.Key(Repair, "故障類別");
        var option = (await fx.Module(Repair)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == category)
            .Options.Single(o => o.Label.Resolve("zh-TW") == "破裂");
        option.Active.Should().BeFalse();
        (await fx.Records(Repair)).Should().Contain(r => DemoGeneratedFixture.Text(r, category) == option.Value, "舊報修照常帶著停用的值");
    }

    [Fact]
    public async Task Demo_PersonalListView_BelongsToMaint01()
    {
        fx.Generated();
        var view = await fx.Host.Db.Context.Set<ListView>().AsNoTracking().SingleAsync(v => v.OwnerUserId != null);
        view.OwnerUserId.Should().Be("maint01");
        view.NameI18n.Resolve("zh-TW").Should().Be(DemoShowcase.PersonalViewName);
        view.IsDefault.Should().BeFalse("不蓋掉「未結案報修」這個共用預設檢視");
    }

    [Fact]
    public async Task Demo_PersonalDashboard_Maint01Adjusted_Floor01Unchanged()
    {
        fx.Generated();
        async Task<(bool Adjusted, DashboardDetail Detail)> Equipment(string user)
        {
            var list = (DashboardList)(await fx.As(user, new GetDashboardsRequest())).Data!;
            var item = list.Assigned.Single(d => d.Name.Resolve("zh-TW") == DemoDashboards.Equipment);
            return (item.Adjusted, (DashboardDetail)(await fx.As(user, new GetDashboardRequest(item.Id))).Data!);
        }

        var mine = await Equipment("maint01");
        var others = await Equipment("floor01");
        mine.Adjusted.Should().BeTrue();
        others.Adjusted.Should().BeFalse();
        int X(DashboardDetail d, string viz) => d.Layout.Cards.Single(c => c.Viz == viz).X;
        X(mine.Detail, "table").Should().Be(X(others.Detail, "donut"));
        X(mine.Detail, "donut").Should().Be(X(others.Detail, "table"));
        mine.Detail.Layout.Cards.Should().HaveCount(others.Detail.Layout.Cards.Count, "只對調位置，卡片一張不少");
    }

    [Fact]
    public async Task Demo_TaskRules_CoverAllFourTriggers_AndTwoApplied()
    {
        fx.Generated();
        var rules = await fx.Host.Db.Context.Set<TaskRule>().AsNoTracking().ToListAsync();
        rules.Select(r => r.Trigger.On).Distinct().Should().BeEquivalentTo("onCreate", "onFieldBecomes", "onUpdateMatch", "manual");

        var tasks = await fx.Host.Db.Context.Set<TaskItem>().AsNoTracking().ToListAsync();
        var urgent = tasks.Where(t => t.Title == DemoShowcase.UrgentTaskTitle).Should().ContainSingle().Subject;
        var review = tasks.Where(t => t.Title == DemoShowcase.ReviewTaskTitle).Should().ContainSingle().Subject;
        new[] { urgent.AssigneeUserId, review.AssigneeUserId }.Should().OnlyContain(u => u == "maint01");
        review.RecordId.Should().NotBe(urgent.RecordId);
    }

    [Fact]
    public async Task Demo_ManualRule_CanStillBeAppliedByHand_AndBlocksSecondApply()
    {
        fx.Generated();
        var applied = (await fx.Host.Db.Context.Set<TaskItem>().AsNoTracking().SingleAsync(t => t.Title == DemoShowcase.ReviewTaskTitle)).RecordId!.Value;
        var status = await fx.Key(Repair, "狀態");
        var working = await fx.Opt(Repair, "狀態", "處理中");
        var fresh = (await fx.Records(Repair)).First(r => r.Id != applied && DemoGeneratedFixture.Text(r, status) == working);

        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("maint01");
        (await host.Send(new ApplyTaskRuleRequest(applied, DemoShowcase.ReviewRuleKey))).IsConflict.Should().BeTrue("僅一次，已套用過");
        var result = await host.Send(new ApplyTaskRuleRequest(fresh.Id, DemoShowcase.ReviewRuleKey));
        result.IsSuccess.Should().BeTrue(result.Message);
    }

    [Fact]
    public async Task Demo_EquipmentSubcategory_FilteredByCategory()
    {
        fx.Generated();
        var module = await fx.Module(Equipment);
        var fields = module.Blocks.SelectMany(b => b.Fields).ToList();
        var category = fields.Single(f => f.Label.Resolve("zh-TW") == "類別");
        var sub = fields.Single(f => f.Label.Resolve("zh-TW") == DemoShowcase.SubcategoryLabel);
        var rules = ((IEnumerable<RuleResponse>)(await fx.Host.Send(new GetRulesRequest(Equipment))).Data!)
            .Where(r => r.Kind == RuleKind.OptionFilter).ToList();

        rules.Should().HaveCount(category.Options.Count, "每個類別一條");
        rules.Should().OnlyContain(r => r.Active && r.Targets.Single() == $"field:{sub.Id}");
        rules.SelectMany(r => r.OptionIds).Should().BeEquivalentTo(sub.Options.Select(o => o.Id), "每個子類別只屬於一個類別");

        var records = await fx.Records(Equipment);
        records.Should().HaveCount(12).And.OnlyContain(r => DemoGeneratedFixture.Text(r, sub.Key) != null);

        // 失敗分支：生產設備填車輛的子類別被伺服器擋下
        var machine = records.First(r => DemoGeneratedFixture.Text(r, category.Key) == category.Options.Single(o => o.Label.Resolve("zh-TW") == "生產設備").Value);
        var wrong = sub.Options.Single(o => o.Label.Resolve("zh-TW") == "配送車輛").Value;
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("maint01");
        var full = (DynamicRecordResponse)(await host.Send(new GetRecordRequest(machine.Id))).Data!;
        var result = await host.Send(new UpdateRecordRequest(full.Id, new() { [sub.Key] = JsonSerializer.SerializeToElement(wrong) }, full.RowVersion));
        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().ContainKey(sub.Key);
    }
}
