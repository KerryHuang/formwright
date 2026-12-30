using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>#589：讀三層單據時，子表的授權與查詢不隨明細列數成長；讀到的內容不變。</summary>
public class SubLineReadCostTests : DesignerTestBase
{
    private const string Head = "rc-head", Line = "rc-line", Sub = "rc-sub";

    protected override bool ScopePerRequest => true;

    [Fact]
    public async Task Issue589_SubLine_queries_do_not_grow_with_the_number_of_lines()
    {
        foreach (var key in new[] { Head, Line, Sub }) await NewModule(key);
        await MustAdd(Line, FieldType.Reference, RefTo(Head, ReferenceRelation.Detail), "表頭");
        // 設計器不能建子表的明細欄位（只有積木包能定義），先建一般參照再改成指向明細
        var subLink = await MustAdd(Sub, FieldType.Reference, RefTo(Head), "明細");
        var amount = await MustAdd(Sub, FieldType.Decimal, label: "金額");
        foreach (var key in new[] { Head, Line, Sub })
            (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var link = Db.Context.Set<Field>().Single(f => f.Id == subLink.Id);
        link.Config = link.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, Line), Relation = ReferenceRelation.Detail };
        await Db.Context.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();

        var titles = new Dictionary<string, string>();
        foreach (var key in new[] { Head, Line, Sub }) titles[key] = $"f_{(await Detail(key)).TitleFieldId}";

        async Task<long> CreateAsync(int lines)
        {
            var rows = Enumerable.Range(0, lines).Select(i => new DetailRowInput(null, new() { [titles[Line]] = J($"\"列{i}\"") }, null,
                Details: new() { [Sub] = [new DetailRowInput(null, new() { [titles[Sub]] = J($"\"子{i}\""), [$"f_{amount.Id}"] = J($"{i + 1}") }, null)] })).ToList();
            var r = await Send(new CreateRecordRequest(Head, new() { [titles[Head]] = J($"\"{lines}\"") }, Details: new() { [Line] = rows }));
            r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
            return ((DynamicRecordResponse)r.Data!).Id;
        }

        async Task<(int Queries, DynamicRecordResponse Body)> ReadAsync(long id)
        {
            var before = Db.Counter.Count;
            var r = await Send(new GetRecordRequest(id));
            r.IsSuccess.Should().BeTrue(r.Message);
            return (Db.Counter.Count - before, (DynamicRecordResponse)r.Data!);
        }

        var two = await CreateAsync(2);
        var many = await CreateAsync(20);
        await ReadAsync(two);   // 排除第一次載入的快取
        var small = await ReadAsync(two);
        var large = await ReadAsync(many);

        var lineRows = large.Body.Details![Line];
        lineRows.Should().HaveCount(20);
        // 每列只帶回自己的子表列
        lineRows.Select(l => l.Details![Sub].Single().Values[titles[Sub]]!.Value.GetString())
            .Should().Equal(Enumerable.Range(0, 20).Select(i => $"子{i}"));
        large.Queries.Should().Be(small.Queries, $"2 列 {small.Queries} 次、20 列 {large.Queries} 次");
    }
}
