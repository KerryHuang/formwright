using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約欄位能不能手填、事件逐列條件（vg1 設計 §7.4、§7.5，VG-35～VG-38）：條件是申請明細的類型主檔（類型＝甲由系統算、方式沒值擋下）。
/// 倉管（keeper01）看不到條件，管理者看得到。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class VisibilityConditionTests : PartnerEventTestKit
{
    private const string KeeperUser = ConversionQuantityRig.KeeperUser, Warehouse = ConversionQuantityRig.WarehouseGroup;
    private const string Generic = "此記錄目前不可修改";
    private const string MissingHidden = "自動動作「核准建作業」無法執行：有資料沒有設定，請洽管理員";

    private HttpClient Keeper => App.AsUser(KeeperUser);

    /// <summary>對倉管藏起條件：field（類型主檔的條件欄位）、via（明細的類型參照）、module（類型主檔沒有讀取權）、scope（只看得到自己的類型主檔）。</summary>
    private async Task HideAsync(string how, string field = "類型")
    {
        switch (how)
        {
            case "field": VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(P.Kind, field))[2..]), Warehouse); break;
            case "via": VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(P.ReqLine, "kind"))[2..]), Warehouse); break;
            case "scope": VisibilityTestKit.OwnOnly(App, P.Kind, Warehouse); break;
            case "module":
                Db(db =>
                {
                    var code = db.Set<Module>().Single(m => m.Key == P.Kind).ProgramCode;
                    var group = db.Set<PermissionGroup>().Single(g => g.Key == Warehouse).Id;
                    db.Set<GroupProgramPrivilege>().Remove(db.Set<GroupProgramPrivilege>().Single(p => p.GroupId == group && p.ProgramCode == code));
                    return 0;
                });
                break;
            default: throw new ArgumentOutOfRangeException(nameof(how));
        }
    }

    private decimal? Baseline(long lineId) =>
        Db(db => db.Set<TraceTotalBaseline>().AsNoTracking().Where(b => b.RecordId == lineId).Select(b => (decimal?)b.Qty).FirstOrDefault());

    private async Task<HttpResponseMessage> TypeAsync(HttpClient client, long req, long line, Dictionary<string, object?> values)
    {
        var rec = await RecordAsync(req);
        var row = rec.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == line);
        return await client.PutAsJsonAsync($"{Base}/records/{req}", new
        {
            values = new { }, rowVersion = rec.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [P.ReqLine] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values }] }
        });
    }

    private static List<List<string>> ManualOf(JsonElement record) => record.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray()
        .Select(x => x.GetProperty("manualTraceFields").EnumerateArray().Select(k => k.GetString()!).ToList()).ToList();

    [Theory]
    [InlineData("field")]
    [InlineData("via")]
    [InlineData("module")]
    [InlineData("scope")]
    public async Task VG36_37_HiddenCondition_CannotTypeTheTotal_WhateverTheConditionIs(string how)
    {
        await SetupAsync(withZ: false);
        await HideAsync(how);
        var kind = await KindAsync("乙", "建");
        var (type, a, b) = (await KeyAsync(P.Kind, "類型"), await OptionAsync(P.Kind, "類型", "甲"), await OptionAsync(P.Kind, "類型", "乙"));
        var (got, item) = (await KeyAsync(P.ReqLine, "got"), await KeyAsync(P.ReqLine, "item"));
        var req = await ReqAsync("R-1", (kind, 5));
        var line = req.Lines[0];
        ManualOf(await RecordAsync(req.Id)).Single().Should().Contain(got, "看得到條件的人：乙沒有適用的來源，可以手填");

        var reads = new List<string>();
        var writes = new List<string>();
        foreach (var value in new[] { b, a })
        {
            VisibilityTestKit.SetValue(App, kind, type, JsonValue.Create(value));
            var read = await Keeper.GetAsync($"{Base}/records/{req.Id}");
            reads.Add(await VisibilityTestKit.OutcomeAsync(read));
            ManualOf(await JsonOf(await Keeper.GetAsync($"{Base}/records/{req.Id}"))).Single().Should().BeEmpty();
            writes.Add(await VisibilityTestKit.OutcomeAsync(await TypeAsync(Keeper, req.Id, line, new() { [got] = 2 })));
        }
        reads[1].Should().Be(reads[0], "整份回應（含編輯等級）不隨看不到的條件改變");
        writes[0].Should().StartWith("409").And.Contain(Generic).And.NotContain("自動計算").And.NotContain("got");
        writes[1].Should().Be(writes[0]);
        Baseline(line).Should().BeNull();

        // 沒有動履約欄位的修改照常；看得到的人契約不變：甲擋下（400）、乙可以手填
        (await TypeAsync(Keeper, req.Id, line, new() { [item] = "改名" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await VisibilityTestKit.OutcomeAsync(await TypeAsync(Admin, req.Id, line, new() { [got] = 2 }))).Should().StartWith("400").And.Contain("自動計算");
        VisibilityTestKit.SetValue(App, kind, type, JsonValue.Create(b));
        (await TypeAsync(Admin, req.Id, line, new() { [got] = 2 })).StatusCode.Should().Be(HttpStatusCode.OK);
        Baseline(line).Should().Be(2);
    }

    /// <summary>VG-37：系統寫入照真實條件；來源沒有運作（整合停用）時沒有條件要判斷，看不到條件的人照樣可以手填。</summary>
    [Fact]
    public async Task VG37_SystemWrite_And_NoRunningSource_AreNotBlocked()
    {
        await SetupAsync(withZ: false);
        await HideAsync("field");
        var got = await KeyAsync(P.ReqLine, "got");
        var req = await ReqAsync("R-1", (await KindAsync("乙", "建"), 5), (await KindAsync("甲", "建"), 5));
        async Task<DynamicModules.Application.Common.ServiceResult> System(long line, decimal value)
        {
            var rec = await RecordAsync(req.Id);
            var row = rec.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == line);
            using var acting = ActingScope.Begin(KeeperUser);
            using var scope = App.Services.CreateScope();
            using var system = scope.ServiceProvider.GetRequiredService<ISystemIdentity>().Enter(null);
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new UpdateRecordRequest(req.Id, [], rec.GetProperty("rowVersion").GetString()!,
                new() { [P.ReqLine] = [new DetailRowInput(line, new() { [got] = JsonSerializer.SerializeToElement(value) }, row.GetProperty("rowVersion").GetString())] }));
        }
        (await System(req.Lines[0], 3)).IsSuccess.Should().BeTrue("乙沒有適用的來源");
        Baseline(req.Lines[0]).Should().Be(3);
        (await System(req.Lines[1], 3)).IsInvalid.Should().BeTrue("甲由系統計算，照原本的 400");

        await SetIntegrationAsync(P.X, P.FromY, false);
        (await TypeAsync(Keeper, req.Id, req.Lines[1], new() { [got] = 1 })).StatusCode.Should().Be(HttpStatusCode.OK);
        Baseline(req.Lines[1]).Should().Be(1);
    }

    /// <summary>VG-35（事件路徑）、VG-38：依看不到的條件建立的列，和管理者觸發時相同。</summary>
    [Theory]
    [InlineData("field")]
    [InlineData("module")]
    public async Task VG35_38_EventCreatesTheSameRows_WhoeverTriggers(string how)
    {
        await SetupAsync(withZ: false);
        await HideAsync(how);
        var (a, b) = (await KindAsync("甲", "建"), await KindAsync("乙", "建"));
        var lineKey = await KeyAsync(P.Job, "來源申請明細");
        async Task<List<int>> RunAsync(string no, HttpClient client)
        {
            var req = await ReqAsync(no, (a, 3), (b, 2), (null, 1), (a, 4));
            (await SetStatusAsync(P.Req, req.Id, "已核准", client)).StatusCode.Should().Be(HttpStatusCode.OK);
            return Rows(P.Job).Select(j => req.Lines.IndexOf(long.Parse(j.Values.GetProperty(lineKey).ToString()))).Where(i => i >= 0).ToList();
        }
        var admin = await RunAsync("R-1", Admin);
        admin.Should().Equal(0, 3);
        (await RunAsync("R-2", Keeper)).Should().Equal(admin);
    }

    [Theory]
    [InlineData("field")]
    [InlineData("via")]
    [InlineData("module")]
    [InlineData("scope")]
    public async Task VG38_MissingValue_IsGeneric_WhenAnyRowCannotBeDisclosed(string how)
    {
        await SetupAsync(withZ: false);
        var (mine, other) = (await KindAsync("甲", null), await KindAsync("甲", null));
        var req = await ReqAsync("R-38", (mine, 1), (other, 2));
        async Task<string> ApproveAsync(HttpClient client) => await VisibilityTestKit.OutcomeAsync(await SetStatusAsync(P.Req, req.Id, "已核准", client));

        var visible = await ApproveAsync(Admin);
        visible.Should().StartWith("409").And.Contain("EventEachValueMissing").And.Contain("無法判斷 R-38 #1、R-38 #2：類型主檔的「方式」沒有設定，請先補上");
        (await ApproveAsync(Keeper)).Should().Be(visible, "看得到的人契約不變");

        // scope：兩列只有一列的類型主檔在範圍外，整組照樣用通用句
        VisibilityTestKit.OwnedBy(App, KeeperUser, mine);
        await HideAsync(how, field: "方式");
        var hidden = await ApproveAsync(Keeper);
        hidden.Should().StartWith("409").And.Contain("EventEachValueMissing").And.Contain(MissingHidden)
            .And.NotContain("R-38").And.NotContain("#").And.NotContain("類型主檔").And.NotContain("方式");
        Rows(P.Job).Should().BeEmpty();
        if (how != "scope") return;
        VisibilityTestKit.OwnedBy(App, KeeperUser, other);
        (await ApproveAsync(Keeper)).Should().Be(visible, "兩筆都在範圍內就說得清楚");
    }

    /// <summary>VG-38：看的是整組條件，不只是缺的那個——前面的條件（類型）看不到，缺的是看得到的「方式」，一樣用通用句。</summary>
    [Fact]
    public async Task VG38_EarlierConditionHidden_IsGenericToo()
    {
        await SetupAsync(withZ: false);
        await HideAsync("field", "類型");
        var req = await ReqAsync("R-39", (await KindAsync("甲", null), 1));
        (await VisibilityTestKit.OutcomeAsync(await SetStatusAsync(P.Req, req.Id, "已核准", Keeper))).Should().Contain(MissingHidden).And.NotContain("方式");
    }

    /// <summary>VG-38：來源單據在操作者看得到的範圍外（標題看不到）時同樣用通用句。</summary>
    [Fact]
    public async Task VG38_SourceTitleHidden_IsGeneric()
    {
        await SetupAsync(withZ: false);
        VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(P.Req, "no"))[2..]), Warehouse);
        var req = await ReqAsync("R-40", (await KindAsync("甲", null), 1));
        (await VisibilityTestKit.OutcomeAsync(await SetStatusAsync(P.Req, req.Id, "已核准", Keeper))).Should().Contain(MissingHidden).And.NotContain("R-40");
    }

    /// <summary>
    /// VG-84：一次手填好幾列，只要有一列操作者判斷不了條件，不論列的順序、也不論另一列有什麼錯，都是同一個通用 409；
    /// 看得到那一列的錯誤（含合計）不會先冒出來。
    /// </summary>
    [Theory]
    [InlineData(true, "甲", 2)]
    [InlineData(false, "甲", 2)]
    [InlineData(true, "乙", -1)]
    [InlineData(false, "乙", -1)]
    public async Task VG84_OneRowCannotBeJudged_IsGeneric_WhateverTheOtherRowIs(bool visibleFirst, string visibleType, decimal typed)
    {
        await SetupAsync(withZ: false);
        var (mine, other) = (await KindAsync(visibleType, "建"), await KindAsync("乙", "建"));
        VisibilityTestKit.OwnedBy(App, KeeperUser, mine);
        await HideAsync("scope");
        var got = await KeyAsync(P.ReqLine, "got");
        var req = await ReqAsync("R-84", visibleFirst ? [(mine, 5), (other, 5)] : [(other, 5), (mine, 5)]);
        var (visible, hidden) = visibleFirst ? (req.Lines[0], req.Lines[1]) : (req.Lines[1], req.Lines[0]);
        async Task<string> Type(params (long Line, decimal Value)[] rows)
        {
            var rec = await RecordAsync(req.Id);
            var versions = rec.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray()
                .ToDictionary(x => x.GetProperty("id").GetInt64(), x => x.GetProperty("rowVersion").GetString());
            return await VisibilityTestKit.OutcomeAsync(await Keeper.PutAsJsonAsync($"{Base}/records/{req.Id}", new
            {
                values = new { }, rowVersion = rec.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [P.ReqLine] = [.. rows.Select(x => (object)new { id = x.Line, rowVersion = versions[x.Line], values = new Dictionary<string, object?> { [got] = x.Value } })]
                }
            }));
        }
        (await Type((visible, typed))).Should().StartWith("400", "對照：看得到的那一列單獨送有自己的錯誤");
        var generic = await Type((hidden, 1));
        generic.Should().StartWith("409").And.Contain(Generic);
        (await Type((visible, typed), (hidden, 1))).Should().Be(generic);
        (await Type((hidden, 1), (visible, typed))).Should().Be(generic);
        Baseline(visible).Should().BeNull();
        Baseline(hidden).Should().BeNull();
    }
}
