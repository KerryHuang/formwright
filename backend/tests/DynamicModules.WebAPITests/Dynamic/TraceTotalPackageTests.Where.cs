using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.TraceTotalRig;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約來源的適用條件 traceTotals[].where（s2e 設計 §4.12；T-B3、T-B1(4)）：got 的交付來源只適用類型 = goods 的委託明細。
/// </summary>
public partial class TraceTotalPackageTests
{
    private async Task<long> KindAsync(string type)
    {
        var f = await FieldsByLabel(_admin, P.Kind);
        var typeKey = f["type"];
        var index = type == "goods" ? 0 : 1;
        var optionId = Db(db =>
        {
            var fieldId = db.Set<Field>().Single(x => x.Key == typeKey).Id;
            return db.Set<FieldOption>().Where(o => o.FieldId == fieldId).OrderBy(o => o.Sequence).ThenBy(o => o.Id).ToList()[index].Id;
        });
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{P.Kind}/records",
            new { values = new Dictionary<string, object> { [f["name"]] = type, [typeKey] = $"opt_{optionId}" } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> SetLineKindAsync(PlanDoc p, long? kind)
    {
        var line = await FieldsByLabel(_admin, P.PlanLine);
        var head = await JsonOf(await _admin.GetAsync($"{Base}/records/{p.Id}"));
        var row = head.GetProperty("details").GetProperty(P.PlanLine)[0];
        return await _admin.PutAsJsonAsync($"{Base}/records/{p.Id}", new
        {
            values = new { }, rowVersion = head.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [P.PlanLine] = [new { id = p.Line, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?> { [line["kind"]] = kind } }]
            }
        });
    }

    private async Task<PlanDoc> KindPlanAsync(long? kind)
    {
        var p = await PlanAsync(10);
        if (kind is not null) (await SetLineKindAsync(p, kind)).StatusCode.Should().Be(HttpStatusCode.OK);
        return p;
    }

    private async Task SetupWhereAsync(string? where = P.GoodsWhere)
    {
        await SetupAsync(owner: P.OwnerKindPackage(), partner: P.PartnerWherePackage(where));
        Grant(P.Kind);
        Row().Status.Should().Be(Application.Dynamic.AppService.Integrations.IntegrationStatus.Active, Row().Reason);
    }

    private Task<string> GotKey() => FieldsByLabel(_admin, P.PlanLine).ContinueWith(t => t.Result["got"]);

    [Fact]
    public async Task TB3_1_3_WhereDecidesLock_PerLine()
    {
        await SetupWhereAsync();
        var goods = await KindAsync("goods");
        var service = await KindAsync("service");
        var got = await GotKey();

        var g = await KindPlanAsync(goods);
        (await StatusBodyAsync(await SetGotAsync(g, 1), HttpStatusCode.BadRequest)).Should().Contain("不能手動修改");
        (await ManualAsync(g)).Should().BeEmpty();

        var s = await KindPlanAsync(service);
        (await ManualAsync(s)).Should().Equal(got);
        (await SetGotAsync(s, 1)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedAsync(s, "got")).Should().Be(1);

        var blank = await KindPlanAsync(null);   // 參照空白 → 判斷不到 → 不適用 → 可手記
        (await ManualAsync(blank)).Should().Equal(got);
        (await SetGotAsync(blank, 2)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 指向已刪除的主檔 → 同上
        var gone = await KindAsync("goods");
        var deleted = await KindPlanAsync(gone);
        SoftDeleteRecord(gone);
        (await ManualAsync(deleted)).Should().Equal(got);
        (await SetGotAsync(deleted, 1)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 匯出保留 where（T-B1(7)）
        var exported = await (await _admin.GetAsync($"{Apps}/{P.Partner}/export")).Content.ReadAsStringAsync();
        exported.Should().Contain("\"where\"").And.Contain("plan-line.kind");
    }

    private void SoftDeleteRecord(long id) => Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).DeleteFlag = true; return 0; });

    [Fact]
    public async Task TB3_2_GoodsLineWithSource_ChangedToService_SourcesStillCount()
    {
        await SetupWhereAsync();
        var goods = await KindAsync("goods");
        var service = await KindAsync("service");
        var p = await KindPlanAsync(goods);
        await HandAsync(p.Line, 2);
        (await SavedAsync(p, "got")).Should().Be(2);
        (await SetLineKindAsync(p, service)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedAsync(p, "got")).Should().Be(2, "來源合計照算，不看適用");
        (await StatusBodyAsync(await SetGotAsync(p, 1), HttpStatusCode.BadRequest)).Should().Contain("2");
        (await SetGotAsync(p, 5)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedAsync(p, "got")).Should().Be(5);
        Db(db => db.Set<TraceTotalBaseline>().Single(b => b.RecordId == p.Line).Qty).Should().Be(3);
    }

    [Fact]
    public async Task TB3_4_WhereFieldGuarded_BrokenFailsClosed()
    {
        await SetupWhereAsync();
        var service = await KindAsync("service");
        var p = await KindPlanAsync(service);
        var typeKey = (await FieldsByLabel(_admin, P.Kind))["type"];
        var typeId = Db(db => db.Set<Field>().Single(f => f.Key == typeKey).Id);
        (await StatusBodyAsync(await _admin.PutAsJsonAsync($"{Base}/fields/{typeId}/status", new { status = "Inactive" }), HttpStatusCode.BadRequest))
            .Should().Contain("履約");
        // 夾具弄壞：條件欄位直接停用
        Db(db => { db.Set<Field>().Single(f => f.Id == typeId).Status = FieldStatus.Inactive; return 0; });
        (await SetGotAsync(p, 1)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _admin.GetAsync($"{Base}/records/{p.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ManualAsync(p)).Should().BeEmpty("判斷不到的列不列入可手記（fail closed）");
    }

    public enum WhereBreak { FieldInactive, ViaInactive, OptionInactive }

    /// <summary>夾具弄壞 where 的依賴（設計器擋得住的，直接改庫）。</summary>
    private async Task BreakWhereAsync(WhereBreak how)
    {
        var typeKey = (await FieldsByLabel(_admin, P.Kind))["type"];
        var kindKey = (await FieldsByLabel(_admin, P.PlanLine))["kind"];
        Db(db =>
        {
            var type = db.Set<Field>().Single(f => f.Key == typeKey);
            switch (how)
            {
                case WhereBreak.FieldInactive: type.Status = FieldStatus.Inactive; break;
                case WhereBreak.ViaInactive: db.Set<Field>().Single(f => f.Key == kindKey).Status = FieldStatus.Inactive; break;
                case WhereBreak.OptionInactive:
                    db.Set<FieldOption>().Where(o => o.FieldId == type.Id).OrderBy(o => o.Sequence).ThenBy(o => o.Id).First().Active = false; break;
            }
            return 0;
        });
    }

    [Theory]
    [InlineData(WhereBreak.FieldInactive)]
    [InlineData(WhereBreak.ViaInactive)]
    [InlineData(WhereBreak.OptionInactive)]
    public async Task TB3_4_WhereBroken_SourceOnlyPost_409_AndNotManual(WhereBreak how)   // 審查 3：只過帳來源、不手記也要 409
    {
        await SetupWhereAsync();
        var goods = await KindAsync("goods");
        var service = await KindAsync("service");
        var g = await KindPlanAsync(goods);
        var s = await KindPlanAsync(service);
        (await ManualAsync(s)).Should().NotBeEmpty();
        var draft = await HandAsync(g.Line, 2, post: false);
        await BreakWhereAsync(how);

        (await SetHandStatusAsync(draft, "posted")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await SavedAsync(g, "got") ?? 0).Should().Be(0);
        (await ManualAsync(s)).Should().BeEmpty("判斷不到就不列可手記（fail closed）");
        (await SetGotAsync(s, 1)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task TB3_4_WhereOption_DeactivateViaApi_400()   // 審查 3：選項移除保護
    {
        await SetupWhereAsync();
        var typeKey = (await FieldsByLabel(_admin, P.Kind))["type"];
        var (goodsId, serviceId) = Db(db =>
        {
            var fieldId = db.Set<Field>().Single(f => f.Key == typeKey).Id;
            var ids = db.Set<FieldOption>().Where(o => o.FieldId == fieldId).OrderBy(o => o.Sequence).ThenBy(o => o.Id).Select(o => o.Id).ToList();
            return (ids[0], ids[1]);
        });
        async Task<HttpResponseMessage> Deactivate(long id) => await _admin.PutAsJsonAsync($"{Base}/options/{id}",
            new { label = new Dictionary<string, string> { ["zh-TW"] = "x" }, color = (string?)null, active = false });
        (await StatusBodyAsync(await Deactivate(goodsId), HttpStatusCode.BadRequest)).Should().Contain("適用條件");
        Db(db => db.Set<FieldOption>().Single(o => o.Id == goodsId).Active).Should().BeTrue();
        (await Deactivate(serviceId)).StatusCode.Should().Be(HttpStatusCode.OK, "沒被引用的選項照常可停用");
    }

    [Fact]
    public async Task TB3_6_UpgradeOnlyWhere_SyncsSourceRow()
    {
        await SetupWhereAsync(where: null);
        var service = await KindAsync("service");
        var p = await KindPlanAsync(service);
        (await SetGotAsync(p, 1)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "沒有 where：一律鎖住");

        async Task UpgradePartnerAsync(string json)
        {
            var imported = await ImportAsync(json);
            imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
            var preview = await JsonOf(await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade/preview", new { }));
            var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean())
                .Select(i => i.GetProperty("id").GetString()).ToArray();
            items.Should().Contain($"integration:{P.Integration}", preview.ToString());
            var res = await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        }

        await UpgradePartnerAsync(P.PartnerWherePackage(version: "1.1.0"));
        Db(db => db.Set<TraceTotalSource>().Count(s => s.Where != null)).Should().Be(1);
        (await SetGotAsync(p, 1)).StatusCode.Should().Be(HttpStatusCode.OK);

        await UpgradePartnerAsync(P.PartnerWherePackage(where: null, version: "1.2.0"));
        Db(db => db.Set<TraceTotalSource>().Count(s => s.Where != null)).Should().Be(0);
        (await SetGotAsync(p, 2)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData($$"""{ "via": "{{P.Owner}}/plan-line.qty", "field": "{{P.Owner}}/kind.type", "in": ["goods"] }""", "via")]
    [InlineData($$"""{ "via": "{{P.Owner}}/plan-line.kind", "field": "{{P.Owner}}/kind.name", "in": ["goods"] }""", "field")]
    [InlineData($$"""{ "via": "{{P.Owner}}/plan-line.kind", "field": "{{P.Owner}}/kind.type", "in": ["nope"] }""", "in")]
    public async Task TB1_4_WhereInvalid_Blocked(string where, string what)
    {
        await SetupAsync(owner: P.OwnerKindPackage(), partner: P.PartnerWherePackage(where));
        var row = Row();
        row.Status.Should().Be(Application.Dynamic.AppService.Integrations.IntegrationStatus.Blocked, what);
        Sources().Should().Be(0);
    }

    [Fact]
    public async Task TB1_4_WhereEmptyIn_400()
    {
        var json = P.PartnerWherePackage($$"""{ "via": "{{P.Owner}}/plan-line.kind", "field": "{{P.Owner}}/kind.type", "in": [] }""");
        (await RejectedAsync(json)).Should().Contain("where.in");
    }

    [Fact]
    public async Task TB1_1_Format15WithWhere_400()
    {
        var json = P.Swap(P.PartnerWherePackage(), "\"formatVersion\": 16", "\"formatVersion\": 15");
        (await RejectedAsync(json)).Should().Contain("where");
    }
}
