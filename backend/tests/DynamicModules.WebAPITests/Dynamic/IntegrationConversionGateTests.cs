using System.Net;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #196：整合轉換閘門依轉換 id 認擁有權（和啟停同一個判準，#194）。客戶刪掉整合轉換後用同代號自建的，
/// 整合沒在運作時照一般轉換規則可用；整合自己的轉換照擋；沒有轉換 id 的舊登記照代號。
/// </summary>
public partial class IntegrationConversionTests
{
    /// <summary>
    /// 暫停與擱置用「直接把夥伴積木包標成關閉」重現：推導狀態改變、模組仍開著，轉換能不能用只剩閘門決定
    /// （真的關閉夥伴時來源模組一起關，那是一般轉換規則）。
    /// </summary>
    [Theory]
    [InlineData("disabled")]
    [InlineData("blocked")]
    [InlineData("suspended")]
    [InlineData("held")]
    public async Task CustomerRecreated_IntegrationNotRunning_Usable_196(string state)
    {
        await SetupAsync(P.OwnerPackage(onPartnerClosed: state == "held" ? "block" : null));
        var s = await NewSourceAsync();
        if (state == "blocked") await CloseAsync(P.Partner);
        var id = Recreate();
        switch (state)
        {
            case "disabled":
                await DisableAsync();
                Row().Status.Should().Be(IntegrationStatus.Disabled);
                break;
            case "blocked":
                await ReopenAsync(P.Partner);
                Row().Status.Should().Be(IntegrationStatus.Blocked, Row().Reason);
                break;
            default:
                Db(db => db.Set<App>().Single(a => a.Key == P.Partner).Status = AppStatus.Closed);
                break;
        }
        ShouldBeUntouched(id);

        var available = await AvailableAsync(_sales, s);
        available.Should().NotBeNull("客戶自建的轉換不受整合狀態閘控");
        available!.Value.GetProperty("allowed").GetBoolean().Should().BeTrue(available.Value.GetRawText());
        var inputs = await _sales.GetAsync($"{Base}/records/{s.Id}/conversions/{P.Conversion}/inputs");
        inputs.StatusCode.Should().Be(HttpStatusCode.OK, await inputs.Content.ReadAsStringAsync());
        await ConvertOkAsync(s, 4);
    }

    [Fact]
    public async Task IntegrationRecreatedByRetry_NewIdStillGated_196()
    {
        // 整合轉換被刪、管理員 retry 補建：登記換成新 id，仍是整合的，整合停用時照擋
        await SetupAsync();
        var original = StoredConversion().Id;
        Db(db => db.Set<Conversion>().Remove(db.Set<Conversion>().Single(c => c.Id == original)));
        var res = await _admin.PostAsync($"{Apps}/{P.Owner}/integrations/{P.Integration}/retry", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var rebuilt = StoredConversion().Id;
        rebuilt.Should().NotBe(original);
        IntegrationItems.TryParse(Row().ItemsJson)!.ConversionIds[P.Conversion].Should().Be(rebuilt);

        await DisableAsync();
        await GateClosedEvenIfFlagOnAsync();
    }

    [Fact]
    public async Task LegacyItemsWithoutConversionIds_GatedByCode_196()
    {
        // 舊登記沒有轉換 id 可比：同代號就當整合的，整合停用時照擋
        await SetupAsync();
        Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(x => x.Code == P.Integration);
            row.ItemsJson = (IntegrationItems.TryParse(row.ItemsJson)! with { ConversionIds = [] }).ToJson();
            return 0;
        });
        Recreate();
        await DisableAsync();
        await GateClosedEvenIfFlagOnAsync();
    }

    /// <summary>
    /// #578 必修 4：登記的轉換 id 指到另一個還在的轉換，不是「客戶刪掉後自建」（那時登記的那個已經不在，上面的 #196）。
    /// 整合停用時不能把它當客戶自建的放行；兩個轉換都不改。
    /// </summary>
    [Fact]
    public async Task RegisteredConversionIdPointsAtAnotherOne_Rejected_578()
    {
        await SetupAsync();
        var s = await NewSourceAsync();
        var original = StoredConversion();
        var other = new Conversion
        {
            Key = "zz-other", NameI18n = original.NameI18n, SourceModuleId = original.SourceModuleId, TargetModuleId = original.TargetModuleId,
            Active = true, Definition = original.Definition
        };
        Db(db => db.Set<Conversion>().Add(other));
        await DisableAsync();
        Db(db =>
        {
            db.Set<Conversion>().Single(c => c.Key == P.Conversion).Active = true;   // 只剩閘門決定
            var row = db.Set<AppIntegration>().Single(x => x.Code == P.Integration);
            row.ItemsJson = (IntegrationItems.TryParse(row.ItemsJson)! with { ConversionIds = new() { [P.Conversion] = other.Id } }).ToJson();
            return 0;
        });

        var res = await ConvertAsync(_admin, s, 1);

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("讀不出來");
        TargetCount().Should().Be(0);
        ShouldBeUntouched(original.Id);
        ShouldBeUntouched(other.Id, code: "zz-other");
    }

    /// <summary>#578：整合的登記或宣告讀不出來時，它的轉換一律不能用：轉換與轉換輸入 409 說明原因、可轉清單不列，不會因為認不出歸屬而放行。</summary>
    [Theory]
    [InlineData("items", "{ broken")]
    [InlineData("items", "")]
    [InlineData("items", """{ "conversions": [ null ] }""")]
    [InlineData("items", """{ "conversions": null, "conversionIds": { "existing": 123 } }""")]
    [InlineData("items", """{ "fields": [], "events": [], "checks": [], "conversions": [] }""")]
    [InlineData("items", "{}")]
    [InlineData("decl", "[]")]
    [InlineData("decl", "[ broken")]
    [InlineData("decl", "[ null ]")]
    [InlineData("decl", null)]
    public async Task UnreadableRegistration_ConversionRejected_578(string what, string? json)
    {
        await SetupAsync();
        var s = await NewSourceAsync();
        Db(db =>
        {
            if (what == "items") db.Set<AppIntegration>().Single(x => x.Code == P.Integration).ItemsJson = json!;
            else db.Set<App>().Single(a => a.Key == P.Owner).IntegrationsJson = json;
            return 0;
        });

        foreach (var res in new[] { await ConvertAsync(_admin, s, 1), await _admin.GetAsync($"{Base}/records/{s.Id}/conversions/{P.Conversion}/inputs") })
        {
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("讀不出來");
        }
        (await AvailableAsync(_admin, s)).Should().BeNull();
        TargetCount().Should().Be(0);
    }

    /// <summary>#578 必修 5：沒有權限的人拿到和平常一字不差的拒絕，看不到積木包名稱與整合代號；記錄存不存在都一樣。</summary>
    [Theory]
    [InlineData("items", "{ broken")]
    [InlineData("decl", "[ broken")]
    public async Task UnreadableRegistration_NotDisclosedBeforeAuthorization_578(string what, string json)
    {
        await SetupAsync();
        var s = await NewSourceAsync();
        // 業務看得到來源、不能新增目標；倉管連來源都看不到
        Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == P.TDoc).ProgramCode;
            foreach (var p in db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code)) p.CanAdd = false;
            return 0;
        });
        async Task<List<(HttpStatusCode Status, string Body)>> AskAsync()
        {
            var answers = new List<(HttpStatusCode, string)>();
            foreach (var (client, source) in new[] { (_keeper, s), (_sales, s), (_sales, s with { Id = 999_999_999 }), (_admin, s with { Id = 999_999_999 }) })
                foreach (var res in new[] { await ConvertAsync(client, source, 1), await client.GetAsync($"{Base}/records/{source.Id}/conversions/{P.Conversion}/inputs") })
                    answers.Add((res.StatusCode, await res.Content.ReadAsStringAsync()));
            return answers;
        }
        var usual = await AskAsync();
        usual.Select(a => a.Status).Should().OnlyContain(x => x == HttpStatusCode.NotFound || x == HttpStatusCode.Forbidden);

        Db(db =>
        {
            if (what == "items") db.Set<AppIntegration>().Single(x => x.Code == P.Integration).ItemsJson = json;
            else db.Set<App>().Single(a => a.Key == P.Owner).IntegrationsJson = json;
            return 0;
        });

        (await AskAsync()).Should().Equal(usual);
        // 有權的人才看得到原因
        var told = await ConvertAsync(_admin, s, 1);
        told.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await told.Content.ReadAsStringAsync()).Should().Contain("讀不出來");
    }

    [Fact]
    public async Task CustomerRecreatedDifferentDefinition_UpgradeRetiresCode_Applicable_196()
    {
        // 唯讀比對不拿客戶的轉換定義判整合衝突：新版拿掉這個代號時照常可更新，客戶的轉換不動
        const string second = "t-p-to-doc2";
        await SetupAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson()}, {P.ConversionJson(code: second)} ]"));
        var id = Recreate(second);
        Db(db =>
        {
            var c = db.Set<Conversion>().Single(x => x.Id == id);
            c.Definition = c.Definition with { Header = c.Definition.Header with { Copy = [] } };
            return 0;
        });
        await UpgradeOwnerAsync(P.OwnerPackage(version: "1.1.0"));

        IntegrationItems.TryParse(Row().ItemsJson)!.Conversions.Should().Equal(P.Conversion);
        ShouldBeUntouched(id, code: second);
        Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Id == id).Definition.Header.Copy).Should().BeEmpty();
    }
}
