using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence.Dynamic.Dialects;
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

    /// <summary>記錄 Id 是正的 Int64，19 位也合法（第二輪 C1）：18 位、19 位、<see cref="long.MaxValue"/> 的表頭都連得回去；超出上限的鍵不成立，也不丟溢位錯誤。</summary>
    [Fact]
    public async Task U3_Every_positive_int64_header_id_links_its_rows()
    {
        await NewModule("pk-head");
        await NewModule("pk-line");
        var added = await MustAdd("pk-line", FieldType.Reference, RefTo("pk-head", ReferenceRelation.Detail), "表頭");
        foreach (var key in new[] { "pk-head", "pk-line" }) (await Send(new ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var link = await Db.Context.Set<Field>().AsNoTracking().SingleAsync(f => f.Id == added.Id);
        long[] heads = [100_000_000_000_000_000, 999_999_999_999_999_999, 1_000_000_000_000_000_000, long.MaxValue - 1, long.MaxValue];
        string[] outside = ["9223372036854775808", "9999999999999999999", "0100000000000000000", "10000000000000000000", "1000000000000000001"];
        // 列先建：表頭用掉最大的 Id 之後，SQLite 不能再自動編號
        var rows = new List<Record>();
        foreach (var key in heads.Select(h => h.ToString()).Concat(outside))
        {
            var row = await InsertAsync("pk-line");
            Db.Context.Add(new RecordIndex { RecordId = row.Id, FieldId = link.Id, RefKey = key });
            rows.Add(row);
        }
        foreach (var id in heads) await InsertAsync("pk-head", id);
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        var records = Svc<IRecordRepository>();
        var linked = rows.Take(heads.Length).ToList();
        foreach (var header in new[] { RecordScope.All, RecordScope.Owners(["admin"]) })
            (await records.ListVisibleIdsAsync(rows[0].ModuleId, rows.Select(r => r.Id).ToList(), header.UnderParent(link), default))
                .Should().BeEquivalentTo(linked.Select(r => r.Id));
        // 從表頭往下讀：讀得到列，也不會誤報「有列在範圍外」（單筆與列印據此整份回 404）
        foreach (var (id, row) in heads.Zip(linked))
        {
            var found = await records.ListByRefInScopeAsync(link.Id, id.ToString(), RecordScope.All.UnderParent(link), default);
            found.Rows.Select(r => r.Id).Should().Equal(row.Id);
            found.AnyOutside.Should().BeFalse();
        }
    }

    /// <summary><see cref="ISqlDialect.TextToId"/> 本身（計畫來源彙總與上層範圍共用）：合法的 Int64 都轉得出來，其餘是 NULL。</summary>
    [Fact]
    public async Task U3_Text_to_id_converts_every_non_negative_int64_and_nothing_else()
    {
        var sql = Svc<ISqlDialect>().TextToId("t.x");
#pragma warning disable EF1002 // 拼進去的只有方言的固定片段，值走參數
        async Task<long?> ConvertAsync(string text) =>
            (await Db.Context.Database.SqlQueryRaw<long?>($"SELECT {sql.Replace("{", "{{").Replace("}", "}}")} AS \"Value\" FROM (SELECT CAST({{0}} AS TEXT) AS x) t", text).ToListAsync()).Single();
#pragma warning restore EF1002
        foreach (var id in new[] { 0, 7, 999_999_999_999_999_999, 1_000_000_000_000_000_000, long.MaxValue - 1, long.MaxValue })
            (await ConvertAsync(id.ToString())).Should().Be(id);
        foreach (var bad in new[] { "9223372036854775808", "9999999999999999999", "10000000000000000000", new string('9', 30), "", " 7", "7 ", "-7", "+7", "7.0", "abc", "922337203685477580x" })
            (await ConvertAsync(bad)).Should().BeNull(bad);
    }

    private async Task<Record> InsertAsync(string moduleKey, long id = 0)
    {
        var row = new Record { Id = id, ModuleId = (await Detail(moduleKey)).Id, Title = "row", OwnerUserId = "admin", ValuesJson = "{}", RowVersion = "v1" };
        row.StampCreated("admin", new DateTime(2026, 11, 4));
        Db.Context.Add(row);
        await Db.Context.SaveForTestsAsync();
        return row;
    }
}
