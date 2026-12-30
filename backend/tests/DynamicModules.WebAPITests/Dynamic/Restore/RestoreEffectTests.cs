using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Dynamic.AutoTransition;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>還原與連動事件（階段 5 設計 §8.3 第 7 點、U-14、D-08）。</summary>
[Trait("Category", "Postgres")]
public class RestoreEffectTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly RestoreRig _rig = new(app);

    /// <summary>T-V29d：沖銷時系統刪掉的單據不列、不能還原；停用原事件後仍然如此。</summary>
    [Fact]
    public async Task T_V29d_沖銷刪掉的單據不列也不能還原()
    {
        var p = await _rig.PostingAsync();
        var doc = await _rig.AddAsync(p.Doc, "單");
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Done}"));
        var invoice = _rig.Single(p.Invoice);
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Void}"));

        var batch = _rig.Batch(invoice);
        batch.Origin.Should().Be(RecordDeleteBatch.EffectOrigin);
        batch.MemberCount.Should().Be(2, "發票與它的明細");
        (await _rig.BinAsync(p.Invoice.Key)).GetProperty("totalCount").GetInt32().Should().Be(0);
        await _rig.RejectedAsync(invoice, HttpStatusCode.Conflict, "RestoreReversed");
        _rig.Change(db => db.Set<ModuleEvent>().Where(e => e.Key.StartsWith(p.CancelEvent.Substring(0, 13))).ToList().ForEach(e => e.Active = false));
        await _rig.RejectedAsync(invoice, HttpStatusCode.Conflict, "RestoreReversed");
        _rig.Audits("record.delete", invoice).Should().BeEmpty("系統沖銷記在事實裡，不另寫使用者的刪除稽核");
    }

    /// <summary>T-V29e：使用者先刪掉系統建的單據，來源之後才沖銷 → 標記已沖銷、不再列出、不能還原；Origin 仍是 user。</summary>
    [Fact]
    public async Task T_V29e_先刪掉再沖銷來源_標記已沖銷()
    {
        var p = await _rig.PostingAsync();
        var doc = await _rig.AddAsync(p.Doc, "單");
        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Done}"));
        var invoice = _rig.Single(p.Invoice);
        await _rig.DeleteAsync(invoice);
        (await _rig.BinAsync(p.Invoice.Key)).GetProperty("totalCount").GetInt32().Should().Be(1);
        var listed = _rig.Batch(invoice);

        await _rig.SetAsync(doc, (p.Status, $"opt_{p.Void}"));

        var batch = _rig.Batch(invoice);
        batch.Id.Should().Be(listed.Id);
        batch.Origin.Should().Be(RecordDeleteBatch.UserOrigin);
        batch.ReversedUtc.Should().NotBeNull();
        batch.RowVersion.Should().NotBe(listed.RowVersion, "還原、沖銷、清除三者互斥");
        (await _rig.BinAsync(p.Invoice.Key)).GetProperty("totalCount").GetInt32().Should().Be(0);
        await _rig.RejectedAsync(invoice, HttpStatusCode.Conflict, "RestoreReversed");
        _rig.Query(db => db.Set<EventFact>().Count(f => f.TargetRecordId == invoice)).Should().Be(1, "沖銷時沒有可刪的目標，不補事實");
    }

    /// <summary>T-V29e：只被佔用、釋放事實指到的記錄不算已沖銷；刪除請求帶 origin 也不生效。</summary>
    [Fact]
    public async Task T_V29e_有事實指到不等於已沖銷_請求帶origin無效()
    {
        var m = await _rig.ModuleAsync();
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲");
        _rig.Change(db => db.Set<EventFact>().Add(new EventFact { EventKey = "hold", EffectCode = "claim", SourceRecordId = 99999, ItemKey = 0, TargetRecordId = id, OperationId = "op" }));
        var rv = Uri.EscapeDataString((await _rig.GetAsync(id)).GetProperty("rowVersion").GetString()!);
        var req = new HttpRequestMessage(HttpMethod.Delete, $"{Base}/records/{id}?rowVersion={rv}&origin=effect") { Content = JsonContent.Create(new { origin = "effect" }) };
        (await _rig.Admin.SendAsync(req)).IsSuccessStatusCode.Should().BeTrue();

        _rig.Batch(id).Origin.Should().Be(RecordDeleteBatch.UserOrigin);
        await _rig.RestoreOkAsync(id);
    }

    /// <summary>T-V29p：還原出貨單讓來源訂單自動轉成完成；已出貨量、狀態與歷程正確，沒有任何事件執行。</summary>
    [Fact]
    public async Task T_V29p_還原出貨單讓訂單自動轉狀態_不執行事件()
    {
        var auto = new AutoTransitionRig(app);
        var a = await auto.SetupAsync();
        var r = a.R;
        var log = await _rig.ModuleAsync();
        await _rig.OpenAsync(log);
        var t = await auto.Trace.TargetAsync(r, 10);
        var ship = await auto.Trace.ShipOkAsync(r, r.Posted, (t.Lines[0], 10));
        (await auto.StateAsync(a, t.Id)).Should().Be(a.Done);
        await _rig.DeleteAsync(ship);
        (await auto.StateAsync(a, t.Id)).Should().Be(r.Open);
        // 出貨單的新增、修改與訂單的修改都設事件：還原時一個都不該執行
        await _rig.LogEventAsync(new RestoreRig.Mod(r.Ship, r.ShipTitle), log, "create");
        await _rig.LogEventAsync(new RestoreRig.Mod(r.Ship, r.ShipTitle), log, "update");
        await _rig.LogEventAsync(new RestoreRig.Mod(r.Tgt, r.TgtTitle), log, "update");
        var before = (await auto.StatusHistoryAsync(a, t.Id)).Length;

        await _rig.RestoreOkAsync(ship);

        (await auto.StateAsync(a, t.Id)).Should().Be(a.Done);
        (await _rig.GetAsync(t.Id)).GetProperty("details").GetProperty(r.TgtLine)[0].GetProperty("values").GetProperty(r.Got).GetDecimal().Should().Be(10);
        (await auto.StatusHistoryAsync(a, t.Id)).Length.Should().Be(before + 1);
        (await _rig.CountAsync(log)).Should().Be(0);
    }
}
