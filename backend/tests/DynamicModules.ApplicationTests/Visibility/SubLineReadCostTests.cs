using System.Text.Json.Nodes;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>#589：讀三層單據時，子表的授權與查詢不隨明細列數成長；讀到的內容不變。</summary>
[Trait("Category", "Postgres")]
public class SubLineReadCostTests : DesignerTestBase
{
    private const string Head = "rc-head", Line = "rc-line", Sub = "rc-sub";

    protected override bool ScopePerRequest => true;

    private readonly Dictionary<string, string> _titles = [];
    private long _linkId, _amountId;

    /// <summary>表頭 → 明細 → 子表；回傳建一張指定明細列數（每列一筆子表列「子{i}」）單據的方法。</summary>
    private async Task<Func<int, Task<long>>> SetupAsync()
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

        foreach (var key in new[] { Head, Line, Sub }) _titles[key] = $"f_{(await Detail(key)).TitleFieldId}";
        (_linkId, _amountId) = (subLink.Id, amount.Id);

        async Task<long> CreateAsync(int lines)
        {
            var rows = Enumerable.Range(0, lines).Select(i => new DetailRowInput(null, new() { [_titles[Line]] = J($"\"列{i}\"") }, null,
                Details: new() { [Sub] = [new DetailRowInput(null, new() { [_titles[Sub]] = J($"\"子{i}\""), [$"f_{_amountId}"] = J($"{i + 1}") }, null)] })).ToList();
            var r = await Send(new CreateRecordRequest(Head, new() { [_titles[Head]] = J($"\"{lines}\"") }, Details: new() { [Line] = rows }));
            r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
            return ((DynamicRecordResponse)r.Data!).Id;
        }
        return CreateAsync;
    }

    private List<string?> SubTitles(DynamicRecordResponse body) =>
        body.Details![Line].Select(l => string.Join(",", l.Details![Sub].Select(s => s.Values[_titles[Sub]]!.Value.GetString()))).ToList<string?>();

    [Fact]
    public async Task Issue589_SubLine_queries_do_not_grow_with_the_number_of_lines()
    {
        var create = await SetupAsync();

        async Task<(int Queries, DynamicRecordResponse Body)> ReadAsync(long id)
        {
            var before = Db.Counter.Count;
            var r = await Send(new GetRecordRequest(id));
            r.IsSuccess.Should().BeTrue(r.Message);
            return (Db.Counter.Count - before, (DynamicRecordResponse)r.Data!);
        }

        var two = await create(2);
        var many = await create(20);
        await ReadAsync(two);   // 排除第一次載入的快取
        var small = await ReadAsync(two);
        var large = await ReadAsync(many);

        var lineRows = large.Body.Details![Line];
        lineRows.Should().HaveCount(20);
        SubTitles(large.Body).Should().Equal(Enumerable.Range(0, 20).Select(i => $"子{i}"), "每列只帶回自己的子表列");
        large.Queries.Should().Be(small.Queries, $"2 列 {small.Queries} 次、20 列 {large.Queries} 次");
    }

    /// <summary>
    /// 保存值和索引不一致（存量異常）：歸屬照索引，和逐列單鍵查詢的結果相同，不丟例外、不掛到別的上層列。
    /// </summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("sibling")]
    public async Task Issue589_SubLine_is_grouped_by_the_index_even_when_the_stored_value_disagrees(string how)
    {
        var create = await SetupAsync();
        var head = await create(2);
        var lines = ((DynamicRecordResponse)(await Send(new GetRecordRequest(head))).Data!).Details![Line];
        var subId = lines[0].Details![Sub].Single().Id;
        var row = Db.Context.Set<Record>().Single(x => x.Id == subId);
        var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
        if (how == "missing") values.Remove($"f_{_linkId}").Should().BeTrue();
        else values[$"f_{_linkId}"] = how == "null" ? null : JsonValue.Create(lines[1].Id);
        row.ValuesJson = values.ToJsonString();
        await Db.Context.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();

        var read = await Send(new GetRecordRequest(head));
        read.IsSuccess.Should().BeTrue(read.Message);
        SubTitles((DynamicRecordResponse)read.Data!).Should().Equal("子0", "子1");

        // 編輯等級用的另一條批次路徑（不帶範圍）
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(Head, true, default))!;
        var record = (await sp.GetRequiredService<IRecordRepository>().GetAsync(head, default))!;
        var edit = (await sp.GetRequiredService<IDynamicAccessGuard>().AuthorizeAsync(module, PermissionAction.Edit, default)).Permissions!;
        var written = sp.GetRequiredService<IRecordGate>().Written(module, edit, record);
        (await sp.GetRequiredService<DetailReader>().ManualTraceOpenAsync(written, default)).Should().BeFalse("沒有履約欄位");
    }
}
