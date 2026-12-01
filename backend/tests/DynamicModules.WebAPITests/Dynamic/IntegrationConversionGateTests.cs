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
        IntegrationItems.Parse(Row().ItemsJson).ConversionIds[P.Conversion].Should().Be(rebuilt);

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
            row.ItemsJson = (IntegrationItems.Parse(row.ItemsJson) with { ConversionIds = [] }).ToJson();
            return 0;
        });
        Recreate();
        await DisableAsync();
        await GateClosedEvenIfFlagOnAsync();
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

        IntegrationItems.Parse(Row().ItemsJson).Conversions.Should().Equal(P.Conversion);
        ShouldBeUntouched(id, code: second);
        Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Id == id).Definition.Header.Copy).Should().BeEmpty();
    }
}
