using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// 明細連回上層時，索引鍵要和上層記錄的 Id 逐字相同（vg1 設計第 10 節改成先轉成 Id 再走主鍵之後，結果不能變寬）：
/// 補零、超長、不是數字、空白的鍵都不成立，也不讓整個查詢失敗。
/// </summary>
[Trait("Category", "Postgres")]
public class ParentScopeKeyTests : DesignerTestBase
{
    [Fact]
    public async Task U3_Only_the_exact_parent_id_links_a_row_to_its_header()
    {
        await NewModule("pk-head");
        await NewModule("pk-line");
        var added = await MustAdd("pk-line", FieldType.Reference, RefTo("pk-head", ReferenceRelation.Detail), "表頭");
        foreach (var key in new[] { "pk-head", "pk-line" }) (await Send(new ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var link = await Db.Context.Set<Field>().AsNoTracking().SingleAsync(f => f.Id == added.Id);
        var head = await InsertAsync("pk-head");
        var id = head.Id.ToString();
        string?[] keys = [id, "0" + id, id + " ", "+" + id, id + ".0", "abc", "", new string('9', 30), null];
        var rows = new List<Record>();
        foreach (var key in keys)
        {
            var row = await InsertAsync("pk-line");
            Db.Context.Add(new RecordIndex { RecordId = row.Id, FieldId = link.Id, RefKey = key });
            rows.Add(row);
        }
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        var records = Svc<IRecordRepository>();
        foreach (var header in new[] { RecordScope.All, RecordScope.Owners(["admin"]) })
            (await records.ListVisibleIdsAsync(rows[0].ModuleId, rows.Select(r => r.Id).ToList(), header.UnderParent(link), default))
                .Should().Equal([rows[0].Id], "只有鍵和表頭 Id 完全相同的那一列連得回去");
    }

    private async Task<Record> InsertAsync(string moduleKey)
    {
        var row = new Record { ModuleId = (await Detail(moduleKey)).Id, Title = "row", OwnerUserId = "admin", ValuesJson = "{}", RowVersion = "v1" };
        row.StampCreated("admin", new DateTime(2026, 11, 4));
        Db.Context.Add(row);
        await Db.Context.SaveForTestsAsync();
        return row;
    }
}
