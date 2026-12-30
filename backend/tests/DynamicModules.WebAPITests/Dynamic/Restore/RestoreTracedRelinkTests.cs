using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>T-V29h：接回的是已有追溯下游的明細參照 → 不接回，根記錄照樣還原（<c>TraceGuardStage</c> 的明細欄位鎖）。</summary>
public class RestoreTracedRelinkTests : AmendTestKit
{
    [Fact]
    public async Task T_V29h_有追溯下游的明細參照不接回()
    {
        await SetupAmendAsync();
        Db(db =>
        {
            var id = FieldIdOf($"{A.Line}.ref");
            var field = db.Set<Field>().Single(f => f.Id == id);
            field.Config = field.Config with { OnDelete = ReferenceOnDelete.SetNull };
            return db.SaveChanges();
        });
        var goods = await CreateAsync(A.Ref, new() { ["name"] = "甲料" });
        var doc = await DocAsync("SO-1", ("b", 10));
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["ref"] = goods }))).StatusCode.Should().Be(HttpStatusCode.OK);
        var rv = (await GetOkAsync(App, Admin, $"{Base}/records/{goods}")).GetProperty("rowVersion").GetString()!;
        var deleted = await Admin.DeleteAsync($"{Base}/records/{goods}?rowVersion={Uri.EscapeDataString(rv)}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        (await HasRefAsync()).Should().BeFalse("刪除時清空");
        // 刪除之後才轉下游單：明細的參照就鎖住了。乙類明細不會自動產生作業，單據沒有記帳，擋下來的只有追溯
        (await SetStatusAsync(A.Doc, doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        var ship = await Admin.PostAsJsonAsync($"{Base}/records/{doc.Id}/conversions/{A.Conversion}/convert", new { lines = new[] { new { sourceLineId = doc.Lines[0], quantity = 4 } } });
        ship.IsSuccessStatusCode.Should().BeTrue(await ship.Content.ReadAsStringAsync());

        var batch = Db(db => db.Set<RecordDeleteBatch>().AsNoTracking().Single(b => b.RootRecordId == goods));
        var res = await Admin.PostAsJsonAsync($"{Base}/deleted-batches/{batch.Id}/restore", new { rowVersion = batch.RowVersion });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var skipped = (await JsonOf(res)).GetProperty("skippedRelinks").EnumerateArray().Should().ContainSingle().Subject;
        skipped.GetProperty("recordId").GetInt64().Should().Be(doc.Lines[0]);
        skipped.GetProperty("reason").GetString().Should().Contain("已經有下游");
        (await HasRefAsync()).Should().BeFalse();

        async Task<bool> HasRefAsync() => await LineValueAsync(doc.Id, doc.Lines[0], "ref") is { ValueKind: not JsonValueKind.Null };
    }
}
