using System.Net;
using System.Net.Http.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>set[].from.via 與 reverse 的 ofRecord（s2e 設計 §4.6、§4.11；驗收 T-B5）。分錄 rep 參照主表 job，job 的整合欄位「入帳倉」參照夥伴 Z 的 store。</summary>
[Trait("Category", "Postgres")]
public class PartnerReverseTests : PartnerEventTestKit
{
    private async Task<long> StoreAsync(string name = "W1") => await CreateAsync(P.Store, new() { ["name"] = name });

    private async Task<long> JobAsync(long? store) =>
        await CreateAsync(P.Job, store is null ? new() { ["qty"] = 1 } : new() { ["qty"] = 1, ["入帳倉"] = store });

    private async Task<HttpResponseMessage> RepAsync(string no, long job, decimal good, HttpClient? as_ = null)
    {
        var f = await FieldsByLabel(Admin, P.Rep);
        return await (as_ ?? Admin).PostAsJsonAsync($"{Base}/modules/{P.Rep}/records",
            new { values = new Dictionary<string, object?> { [f["no"]] = no, [f["job"]] = job, [f["good"]] = good } });
    }

    private async Task<long> RepOkAsync(string no, long job, decimal good)
    {
        var res = await RepAsync(no, job, good);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private Task<HttpResponseMessage> ReverseAsync(long id) => Admin.PostAsJsonAsync($"{Base}/records/{id}/reverse", new { });

    private decimal StoreQty() => Rows(P.Mv).Sum(r => r.Values.TryGetProperty(MvQtyKey, out var q) && q.ValueKind == System.Text.Json.JsonValueKind.Number ? q.GetDecimal() : 0);

    private string MvQtyKey = "";

    private async Task InitAsync()
    {
        await SetupAsync();
        MvQtyKey = await KeyAsync(P.Mv, "qty");
    }

    [Fact]
    public async Task Create_ReadsHeaderThroughVia_EvenWhenFieldHidden()   // T-B5(1)
    {
        await InitAsync();
        var w1 = await StoreAsync();
        var job = await JobAsync(w1);
        var empty = await JobAsync(null);
        // 一般使用者：主表 job 的「入帳倉」對他隱藏（讀不到），經 via 的讀取照系統身分（同 pb1 D-11）
        var wh = long.Parse((await KeyAsync(P.Job, "入帳倉"))[2..]);
        Db(db =>
        {
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = wh, Access = FieldAccess.Hidden });
            return 0;
        });
        var user = App.AsUser("sales01");
        var res = await RepAsync("R1", job, 10, user);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var mv = Rows(P.Mv).Single().Values;
        mv.GetProperty(await KeyAsync(P.Mv, "store")).ToString().Should().Contain(w1.ToString());
        mv.GetProperty(MvQtyKey).GetDecimal().Should().Be(10);

        // 主表的倉空白 → 目標必填擋下，409，R2 不成立
        var blank = await RepAsync("R2", empty, 5);
        blank.StatusCode.Should().Be(HttpStatusCode.Conflict, await blank.Content.ReadAsStringAsync());
        Rows(P.Rep).Should().HaveCount(1);
        Rows(P.Mv).Should().HaveCount(1);
    }

    [Fact]
    public async Task Reverse_OfRecord_ReversesOriginalsFacts_Idempotent()   // T-B5(2)
    {
        await InitAsync();
        var job = await JobAsync(await StoreAsync());
        var r1 = await RepOkAsync("R1", job, 10);
        StoreQty().Should().Be(10);

        var reversed = await ReverseAsync(r1);
        reversed.StatusCode.Should().Be(HttpStatusCode.Created, await reversed.Content.ReadAsStringAsync());
        var r2 = (await JsonOf(reversed)).GetProperty("id").GetInt64();
        StoreQty().Should().Be(0);
        var originalMv = Rows(P.Mv)[0].Id;
        var fact = Db(db => db.Set<EventFact>().AsNoTracking().Single(f => f.EventKey == P.Undo));
        fact.SourceRecordId.Should().Be(r2);
        fact.ItemKey.Should().Be(originalMv);
        // 再沖一次（重送）：R1 已被沖銷，不再建 R2，也不重複沖庫存
        (await ReverseAsync(r1)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        Facts(P.Undo).Should().Be(1);
        Rows(P.Mv).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reverse_IntegrationNotRunning_LinkedBlocked_UnlinkedPasses(bool closePartner)   // T-B5(3)
    {
        await InitAsync();
        var job = await JobAsync(await StoreAsync());
        var linked = await RepOkAsync("R1", job, 10);
        if (closePartner) await CloseAsync(P.Z); else await SetIntegrationAsync(P.X, P.ToZ, false);
        Integration(P.ToZ).Status.Should().Be(closePartner ? IntegrationStatus.Suspended : IntegrationStatus.Disabled);

        // 已連動的 R1：沖銷 409，R2 不成立
        var res = await ReverseAsync(linked);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        Rows(P.Rep).Should().HaveCount(1);

        // 關閉期間報的工沒連動過：沖銷照常成立，什麼都不沖
        var unlinked = await RepOkAsync("R3", job, 4);
        (await ReverseAsync(unlinked)).StatusCode.Should().Be(HttpStatusCode.Created);
        Facts(P.Undo).Should().Be(0);

        // 恢復後再沖 R1：依 R1 的事實沖回
        if (closePartner) await ReopenAsync(P.Z); else await SetIntegrationAsync(P.X, P.ToZ, true);
        (await ReverseAsync(linked)).StatusCode.Should().Be(HttpStatusCode.Created);
        StoreQty().Should().Be(0);
        Facts(P.Undo).Should().Be(1);
    }

    [Fact]
    public async Task Package_ViaAndOfRecord_Shape()   // T-B1：格式 16 帶 via、ofRecord 拒絕；ofRecord 只在 reverse
    {
        (await RejectedAsync(P.XPackage(formatVersion: 16, events: "")))
            .Should().Contain("formatVersion 17 才支援 from.via").And.Contain("formatVersion 17 才支援 ofRecord");
        var badOfRecord = P.XPackage(toZEvents: P.PostEvent().Replace("\"kind\": \"create\"", "\"kind\": \"create\", \"ofRecord\": \"rep.reverses\""));
        (await RejectedAsync(badOfRecord)).Should().Contain("ofRecord: 只能用在 reverse 效果");
    }
}
