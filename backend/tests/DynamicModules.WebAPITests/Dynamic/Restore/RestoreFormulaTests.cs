using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>刪除期間公式改過、還原時照現在的設定重算（階段 5 設計 §8.6a）：結果要和同模組沒刪過的單據一致。</summary>
[Trait("Category", "Postgres")]
public class RestoreFormulaTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly RestoreRig _rig = new(app);

    /// <summary>單據（匯率、合計彙總、合計加匯率）＋明細（數量、金額公式）。</summary>
    private sealed record Doc(RestoreRig.Mod Head, RestoreRig.Mod Line, (long Id, string Key) Rate, (long Id, string Key) Qty,
        (long Id, string Key, long BlockId) Amount, string Total, string Grand);

    private async Task<Doc> DocAsync()
    {
        var (head, line) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var parent = await _rig.RefAsync(line, head, detail: true);
        var rate = await AddField(_rig.Admin, head.Key, "decimal", new { scale = 2 });
        var qty = await AddField(_rig.Admin, line.Key, "decimal", new { scale = 0 });
        var amount = await AddField(_rig.Admin, line.Key, "formula", new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0, isFilterable = true });
        var total = await AddField(_rig.Admin, head.Key, "rollup", new { rollup = new { sourceFieldId = parent.Id, function = "sum", aggregateFieldId = amount.Id } });
        var grand = await AddField(_rig.Admin, head.Key, "formula", new { formula = $"{{{total.Id}}} + {{{rate.Id}}}", resultType = "number", scale = 2 });
        await _rig.OpenAsync(line, head);
        return new Doc(head, line, (rate.Id, rate.Key), (qty.Id, qty.Key), amount, total.Key, grand.Key);
    }

    private async Task<long> CreateAsync(Doc d, params decimal[] lines)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{d.Head.Key}/records", new
        {
            values = new Dictionary<string, object?> { [d.Head.Title] = "單", [d.Rate.Key] = 1.25m },
            details = new Dictionary<string, object[]>
            {
                [d.Line.Key] = lines.Select(q => (object)new { values = new Dictionary<string, object> { [d.Line.Title] = "列", [d.Qty.Key] = q } }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private Task ChangeAsync((long Id, string Key, long BlockId) field, object config) => _rig.PutOkAsync($"{Base}/fields/{field.Id}",
        new { type = "formula", label = RestoreRig.Zh("欄位"), config, blockId = field.BlockId });

    /// <summary>表頭與每列明細的值（參照表頭的欄位除外），可以直接和另一張比對。</summary>
    private async Task<(string Head, string[] Lines)> ValuesAsync(Doc d, long id)
    {
        var record = await _rig.GetAsync(id);
        string Text(JsonElement r, string? skip) => string.Join("；", r.GetProperty("values").EnumerateObject()
            .Where(p => p.Name != skip && p.Value.ValueKind != JsonValueKind.Null).OrderBy(p => p.Name).Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        var link = _rig.Query(db => db.Set<Field>().Single(f => f.Type == FieldType.Reference && f.ModuleId == db.Set<Module>().Single(m => m.Key == d.Line.Key).Id).Key);
        return (Text(record, null), record.GetProperty("details").GetProperty(d.Line.Key).EnumerateArray().Select(l => Text(l, link)).ToArray());
    }

    private double[] AmountIndex(Doc d, long head) => _rig.Query(db =>
    {
        var link = db.Set<Field>().Single(f => f.Type == FieldType.Reference && f.ModuleId == db.Set<Module>().Single(m => m.Key == d.Line.Key).Id).Id;
        var lines = db.Set<RecordIndex>().Where(i => i.FieldId == link && i.RefKey == head.ToString()).Select(i => i.RecordId);
        return db.Set<RecordIndex>().Where(i => i.FieldId == d.Amount.Id && lines.Contains(i.RecordId)).Select(i => i.NumberValue!.Value).OrderBy(v => v).ToArray();
    });

    [Fact]
    public async Task 刪除後改公式_還原照新公式算_彙總與索引一起對()
    {
        var d = await DocAsync();
        var (kept, gone) = (await CreateAsync(d, 3, 4), await CreateAsync(d, 3, 4));
        await _rig.DeleteAsync(gone);
        // 公式、小數位都改；明細公式改成引用表頭
        await ChangeAsync(d.Amount, new { formula = $"{{{d.Qty.Id}}} * {{$parent.{d.Rate.Id}}} / 3", resultType = "number", scale = 3, isFilterable = true });

        await _rig.RestoreOkAsync(gone);

        var (expected, actual) = (await ValuesAsync(d, kept), await ValuesAsync(d, gone));
        actual.Head.Should().Be(expected.Head);
        actual.Lines.Should().Equal(expected.Lines);
        (await _rig.GetAsync(gone)).GetProperty("values").GetProperty(d.Total).GetDecimal().Should().Be(1.25m + 1.667m, "3×1.25÷3 與 4×1.25÷3 取三位");
        AmountIndex(d, gone).Should().Equal(AmountIndex(d, kept)).And.HaveCount(2);
    }

    [Fact]
    public async Task 刪除後新增公式欄位_還原時補算()
    {
        var d = await DocAsync();
        var (kept, gone) = (await CreateAsync(d, 5), await CreateAsync(d, 5));
        await _rig.DeleteAsync(gone);
        var twice = await AddField(_rig.Admin, d.Head.Key, "formula", new { formula = $"{{{d.Rate.Id}}} * 2", resultType = "number", scale = 2 });
        // 表頭公式先算，引用它的明細公式才會用新值
        var byHead = await AddField(_rig.Admin, d.Line.Key, "formula", new { formula = $"{{{d.Qty.Id}}} * {{$parent.{twice.Id}}}", resultType = "number", scale = 2 });

        await _rig.RestoreOkAsync(gone);

        var record = await _rig.GetAsync(gone);
        record.GetProperty("values").GetProperty(twice.Key).GetDecimal().Should().Be(2.5m);
        record.GetProperty("details").GetProperty(d.Line.Key)[0].GetProperty("values").GetProperty(byHead.Key).GetDecimal().Should().Be(12.5m);
        var (expected, actual) = (await ValuesAsync(d, kept), await ValuesAsync(d, gone));
        actual.Head.Should().Be(expected.Head);
        actual.Lines.Should().Equal(expected.Lines);
    }

    /// <summary>已固定的單據（這裡是唯讀的取消狀態）不隨公式變更重算，還原後也保留原值，和同狀態沒刪過的一樣。</summary>
    [Fact]
    public async Task 已固定的單據還原後保留原值()
    {
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        var amount = await AddField(_rig.Admin, d.Line, "formula", new { formula = $"{{{d.QtyId}}} * 2", resultType = "number", scale = 0 });
        var link = _rig.Query(db => db.Set<Field>().Single(f => f.Type == FieldType.Reference && f.ModuleId == db.Set<Module>().Single(m => m.Key == d.Line).Id).Id);
        var total = await AddField(_rig.Admin, d.Key, "rollup", new { rollup = new { sourceFieldId = link, function = "sum", aggregateFieldId = amount.Id } });
        var grand = await AddField(_rig.Admin, d.Key, "formula", new { formula = $"{{{total.Id}}} + 1", resultType = "number", scale = 0 });
        var (kept, gone) = (await docs.DocAsync(d, "2020-01-05", null, 4), await docs.DocAsync(d, "2020-01-05", null, 4));
        (await docs.SetAsync(kept, new() { [d.Status] = $"opt_{d.Cancel}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await _rig.DeleteAsync(gone);
        // 取消是唯讀、本來刪不掉；已刪除的單據會變成取消狀態只有直接改資料這一種來路
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == gone);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[d.Status] = $"opt_{d.Cancel}";
            record.ValuesJson = values.ToJsonString();
        });
        await ChangeAsync(amount, new { formula = $"{{{d.QtyId}}} * 100", resultType = "number", scale = 0 });
        await ChangeAsync(grand, new { formula = $"{{{total.Id}}} + 5000", resultType = "number", scale = 0 });

        await _rig.RestoreOkAsync(gone);

        foreach (var id in new[] { kept, gone })
        {
            var record = await _rig.GetAsync(id);
            var values = record.GetProperty("values");
            (record.GetProperty("details").GetProperty(d.Line)[0].GetProperty("values").GetProperty(amount.Key).GetDecimal(),
                values.GetProperty(total.Key).GetDecimal(), values.GetProperty(grand.Key).GetDecimal()).Should().Be((8m, 8m, 9m), id == kept ? "沒刪過的" : "還原的");
        }
    }

    /// <summary>已固定的記錄，刪除時被清空的來源沒接回來：是資料變了，筆數要跟著少，不能留著舊的彙總。一筆都沒接回時，沒有接回的寫入會順帶重算，全靠還原自己算。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task 已固定的單據_沒接回的來源不留在彙總裡(int relinked)
    {
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        var note = await _rig.ModuleAsync();
        var by = await _rig.RefAsync(note, new RestoreRig.Mod(d.Key, d.Title), "setNull");
        await _rig.OpenAsync(note);
        var count = await AddField(_rig.Admin, d.Key, "rollup", new { rollup = new { sourceFieldId = by.Id, function = "count" } });
        var (doc, other) = (await docs.DocAsync(d, "2020-01-05"), await docs.DocAsync(d, "2020-01-05"));
        for (var i = 0; i < relinked; i++) await _rig.AddAsync(note, "仍空", (by.Key, doc));
        var moved = await _rig.AddAsync(note, "改掉了", (by.Key, doc));
        await _rig.DeleteAsync(doc);
        await _rig.SetAsync(moved, (by.Key, other));
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == doc);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[d.Status] = $"opt_{d.Cancel}";
            record.ValuesJson = values.ToJsonString();
        });

        (await _rig.RestoreOkAsync(doc)).GetProperty("skippedRelinks").GetArrayLength().Should().Be(1);

        RestoreRig.Value(await _rig.GetAsync(doc), count.Key)!.Value.GetDecimal().Should().Be(relinked);
        RestoreRig.Value(await _rig.GetAsync(other), count.Key)!.Value.GetDecimal().Should().Be(1);
    }

    /// <summary>刪除期間公式的結果型別改了，已刪除記錄存的還是舊型別的值：之後重建這個欄位的索引不能失敗，還原後用新型別的值。</summary>
    [Fact]
    public async Task 刪除後公式改結果型別_重建索引不失敗()
    {
        var m = await _rig.ModuleAsync();
        var date = await AddField(_rig.Admin, m.Key, "date");
        var formula = await AddField(_rig.Admin, m.Key, "formula", new { formula = "1 + 1", resultType = "number", scale = 0 });
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲", (date.Key, "2020-01-31"));
        await _rig.DeleteAsync(id);
        var next = $"DATEADD({{{date.Id}}}, 1)";
        await ChangeAsync(formula, new { formula = next, resultType = "date" });
        await ChangeAsync(formula, new { formula = next, resultType = "date", isFilterable = true });

        await _rig.RestoreOkAsync(id);

        RestoreRig.Value(await _rig.GetAsync(id), formula.Key)!.Value.GetString().Should().Be("2020-02-01");
        _rig.Query(db => db.Set<RecordIndex>().Single(i => i.FieldId == formula.Id && i.RecordId == id).DateValue).Should().Be(new DateTime(2020, 2, 1));
    }
}
