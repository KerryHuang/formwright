using System.Net;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>已刪除記錄還原（階段 5 設計 §8，票 #315、#375）：刪除批次、回收區清單、預覽與還原主流程。</summary>
[Trait("Category", "Postgres")]
public class RecordRestoreTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly PeriodLockRig _docs = new(app);
    private readonly RestoreRig _rig = new(app);

    /// <summary>T-V25：帶 3 列明細的單據刪掉後是一批，回收區只列一筆，標明一併刪除 3 筆。</summary>
    [Fact]
    public async Task T_V25_刪除帶明細的單據_回收區列一筆並標明一併刪除的筆數()
    {
        var d = await _docs.SetupAsync();
        var id = await _docs.DocAsync(d, "2020-01-05", null, 1, 2, 3);
        await _rig.DeleteAsync(id);

        var page = await _rig.BinAsync(d.Key);

        page.GetProperty("totalCount").GetInt32().Should().Be(1);
        var row = page.GetProperty("items")[0];
        row.GetProperty("recordId").GetInt64().Should().Be(id);
        row.GetProperty("title").GetString().Should().Be("D");
        row.GetProperty("alsoDeleted").GetInt32().Should().Be(3);
        row.GetProperty("deletedBy").GetString().Should().NotBeNullOrEmpty();
        row.GetProperty("daysLeft").GetInt32().Should().Be(30);
        row.GetProperty("deletedUtc").GetString().Should().EndWith("Z", "沒標 UTC 的話畫面會差一個時區");
        row.GetProperty("rowVersion").GetString().Should().NotBeNullOrEmpty();
        _rig.Members(row.GetProperty("id").GetInt64()).Should().HaveCount(4, "表頭與三列明細同一批");
        _rig.Query(db => db.Set<RecordDeleteBatch>().Count(b => b.RootRecordId == id)).Should().Be(1);
    }

    /// <summary>T-V26：還原後表頭與明細都回來、回收區不再列出、歷程有「還原」、刪除與還原各一筆稽核，目標只有模組代號與記錄編號。</summary>
    [Fact]
    public async Task T_V26_還原_表頭與明細一起回來_歷程與稽核各一筆()
    {
        var d = await _docs.SetupAsync();
        var id = await _docs.DocAsync(d, "2020-01-05", null, 1, 2, 3);
        await _rig.DeleteAsync(id);

        var res = await _rig.RestoreOkAsync(id);

        res.GetProperty("recordId").GetInt64().Should().Be(id);
        res.GetProperty("skippedRelinks").GetArrayLength().Should().Be(0);
        var back = await _docs.GetAsync(id);
        back.GetProperty("details").GetProperty(d.Line).EnumerateArray()
            .Select(x => x.GetProperty("values").GetProperty(d.Qty).GetDecimal()).Should().BeEquivalentTo([1m, 2m, 3m]);
        (await _rig.BinAsync(d.Key)).GetProperty("totalCount").GetInt32().Should().Be(0);
        _rig.Query(db => db.Set<Record>().Count(r => r.DeleteBatchId != null && r.Id >= id && r.Id <= id + 3)).Should().Be(0);
        _rig.Query(db => db.Set<RecordHistory>().Count(h => h.RecordId == id && h.Operation == RecordHistoryOperation.Restore)).Should().Be(1);
        foreach (var action in new[] { "record.delete", "record.restore" })
        {
            var entry = _rig.Audits(action, id).Should().ContainSingle(action).Subject;
            entry.TargetKind.Should().Be("record");
            entry.TargetLabel.Should().Be(d.Key, "稽核不留記錄標題");
        }
    }

    /// <summary>T-V26：刪掉的明細來源還原後，別張記錄上的彙總要重算；刪除期間來源變過的，還原的記錄自己的彙總也要是現在的值。</summary>
    [Fact]
    public async Task T_V26_還原後兩個方向的彙總都重算()
    {
        var customer = await _rig.ModuleAsync();
        var order = await _rig.ModuleAsync();
        var by = await _rig.RefAsync(order, customer, "restrict");
        var amount = await AddField(_rig.Admin, order.Key, "decimal", new { scale = 0 });
        await _rig.OpenAsync(customer, order);
        var sum = await AddField(_rig.Admin, customer.Key, "rollup", new { rollup = new { sourceFieldId = by.Id, function = "sum", aggregateFieldId = amount.Id } });
        var c = await _rig.AddAsync(customer, "甲");
        var o1 = await _rig.AddAsync(order, "一", (by.Key, c), (amount.Key, 5));
        await _rig.AddAsync(order, "二", (by.Key, c), (amount.Key, 7));
        decimal Sum(JsonElement r) => RestoreRig.Value(r, sum.Key)!.Value.GetDecimal();
        Sum(await _rig.GetAsync(c)).Should().Be(12);

        await _rig.DeleteAsync(o1);
        Sum(await _rig.GetAsync(c)).Should().Be(7);
        await _rig.RestoreOkAsync(o1);
        Sum(await _rig.GetAsync(c)).Should().Be(12);
    }

    /// <summary>預覽：明細跟著表頭、欄位值是刪除當時的；還原後再看是「已經還原過了」。</summary>
    [Fact]
    public async Task 預覽_唯讀帶明細_還原後再看回已還原()
    {
        var d = await _docs.SetupAsync();
        var id = await _docs.DocAsync(d, "2020-01-05", null, 4, 5);
        await _rig.DeleteAsync(id);
        var url = $"{Base}/deleted-batches/{_rig.Batch(id).Id}";

        var preview = await GetOkAsync(app, _rig.Admin, url);

        preview.GetProperty("batch").GetProperty("alsoDeleted").GetInt32().Should().Be(2);
        var record = preview.GetProperty("record");
        record.GetProperty("title").GetString().Should().Be("D");
        RestoreRig.Value(record, d.Date)!.Value.GetString().Should().Be("2020-01-05");
        record.GetProperty("details").GetProperty(d.Line).EnumerateArray()
            .Select(x => x.GetProperty("values").GetProperty(d.Qty).GetDecimal()).Should().Equal(4, 5);

        await _rig.RestoreOkAsync(id);
        (await PeriodLockRig.ConflictMessageAsync(await _rig.Admin.GetAsync(url))).Should().Be("這筆已經還原過了");
    }

    /// <summary>T-V29b：編輯表頭時移除的明細列不進回收區。</summary>
    [Fact]
    public async Task T_V29b_編輯時移除的明細列不進回收區()
    {
        var d = await _docs.SetupAsync();
        var id = await _docs.DocAsync(d, "2020-01-05", null, 1, 2);
        var line = (await _docs.GetAsync(id)).GetProperty("details").GetProperty(d.Line)[0].GetProperty("id").GetInt64();
        (await _docs.SetLinesAsync(id, d.Line, (line, null))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await _rig.BinAsync(d.Key)).GetProperty("totalCount").GetInt32().Should().Be(0);
        _rig.Query(db => db.Set<Record>().AsNoTracking().Single(r => r.Id == line)).DeleteBatchId.Should().BeNull();
        await _rig.DeleteAsync(id);
        await _rig.RestoreOkAsync(id);
        (await _docs.GetAsync(id)).GetProperty("details").GetProperty(d.Line).GetArrayLength().Should().Be(1, "先前移除的那列不會跟著回來");
    }

    /// <summary>T-V29k：刪除期間把欄位改成可篩選，還原後用那個欄位篩得到（索引整筆重寫）。</summary>
    [Fact]
    public async Task T_V29k_刪除後改成可篩選的欄位_還原後篩得到()
    {
        var m = await _rig.ModuleAsync();
        var note = await AddField(_rig.Admin, m.Key, "text", new { isFilterable = false });
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲", (note.Key, "找得到"));
        await _rig.DeleteAsync(id);
        _rig.Query(db => db.Set<RecordIndex>().Any(i => i.RecordId == id && i.FieldId == note.Id)).Should().BeFalse("刪除當時沒有建索引");
        _rig.Change(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == note.Id);
            f.Config = f.Config with { IsFilterable = true };
        });

        await _rig.RestoreOkAsync(id);

        _rig.Query(db => db.Set<RecordIndex>().Any(i => i.RecordId == id && i.FieldId == note.Id)).Should().BeTrue();
    }

    /// <summary>T-V29m：刪除（A）→ 還原 → 再刪（B）是兩批；重送還原 A 回已還原，B 仍可還原；版本過舊回 409；到期但排程還沒跑也不能還原。</summary>
    [Fact]
    public async Task T_V29m_重送_再刪一次_版本過舊_到期()
    {
        using var own = new TestApp();
        var rig = new RestoreRig(own);
        var m = await rig.ModuleAsync();
        await rig.OpenAsync(m);
        var id = await rig.AddAsync(m, "甲");
        await rig.DeleteAsync(id);
        var a = rig.Batch(id);
        var stale = await rig.RestoreAsync(a, rowVersion: "舊版本");
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JsonOf(stale)).GetProperty("code").GetString().Should().Be("stale");
        await rig.RestoreOkAsync(id);
        (await PeriodLockRig.ConflictMessageAsync(await rig.RestoreAsync(a))).Should().Be("這筆已經還原過了");

        await rig.DeleteAsync(id);
        rig.Batch(id).Id.Should().NotBe(a.Id);
        (await PeriodLockRig.ConflictMessageAsync(await rig.RestoreAsync(a))).Should().Be("這筆已經還原過了");
        await rig.RestoreOkAsync(id);

        await rig.DeleteAsync(id);
        own.Time.Advance(TimeSpan.FromDays(29));
        (await rig.BinAsync(m.Key)).GetProperty("items")[0].GetProperty("daysLeft").GetInt32().Should().Be(1);
        own.Time.Advance(TimeSpan.FromDays(1));
        (await rig.BinAsync(m.Key)).GetProperty("totalCount").GetInt32().Should().Be(0);
        (await PeriodLockRig.ConflictMessageAsync(await rig.RestoreAsync(rig.Batch(id)))).Should().Be("這筆已超過保留期限，不能還原");
    }
}
