using System.Net;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using S = DynamicModules.WebAPITests.Dynamic.AppTestPackagesS4p2;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #539 修正第三輪必修 4：結構展開讀到根記錄之後根記錄移出範圍（用料列因此被範圍排除），讀完用料列又移回範圍。
/// 最後的「展開過的表頭都還讀得到」會通過，但結果已少了用料，要和讀不到同一個 404，不回內容不完整的成功結果。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class StructureScopeRaceTests() : PartnerEventTestKit(new ScopeHookApp())
{
    private ScopeHookApp Hook => (ScopeHookApp)App;

    private void SetOwner(long id, string owner) =>
        Db(db => db.Set<Record>().Where(r => r.Id == id).ExecuteUpdate(u => u.SetProperty(r => r.OwnerUserId, owner)));

    [Fact]
    public async Task Explode_root_moved_out_and_back_while_reading_lines_is_not_found()
    {
        await ImportOkAsync(S.Package());
        await OpenAsync(S.Id);
        var (top, wood) = (await CreateAsync(S.Part, new() { ["name"] = "桌" }), await CreateAsync(S.Part, new() { ["name"] = "木" }));
        var plan = await CreateAsync(S.Plan, new() { ["part"] = top, ["label"] = "V1", ["from"] = "2026-01-01", ["baseQty"] = 1 },
            new() { [S.PlanPart] = [new() { ["part"] = wood, ["qty"] = 2, ["scrap"] = null }] });
        Db(db =>
        {
            foreach (var key in new[] { S.Plan, S.PlanPart, S.Part })
            {
                var code = db.Set<Module>().Single(m => m.Key == key).ProgramCode;
                foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                    db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = code, CanRead = true });
            }
            var planModule = db.Set<Module>().Single(m => m.Key == S.Plan).Id;
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList())
                db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = planModule, GroupId = group, Scope = DataScope.Own });
            return 0;
        });
        SetOwner(plan, "sales01");
        var sales = App.AsUser("sales01");
        var before = await GetOkAsync(App, sales, $"{Base}/structures/plan/explode?record={plan}");
        before.GetProperty("rows").GetArrayLength().Should().Be(1, "對照：根記錄在範圍內時展開得到用料");

        Hook.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        Hook.AfterScopeCheck = (plan, () =>
        {
            SetOwner(plan, "admin");
            Hook.HookMethods = [nameof(IRecordRepository.ListByRefInScopeAsync)];
            Hook.AfterScopeCheck = (plan, () => SetOwner(plan, "sales01"));
        });
        var res = await sales.GetAsync($"{Base}/structures/plan/explode?record={plan}");
        var body = await res.Content.ReadAsStringAsync();
        Hook.AfterScopeCheck.Should().BeNull("兩個掛鉤都要觸發（讀根記錄、讀用料列）");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "用料在根記錄移出範圍時被排除，不回缺用料的展開：" + body);
    }
}
