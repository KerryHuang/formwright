using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #194：整合暫停、擱置、恢復、升級拿掉項目時只啟停整合自己的轉換（登記的轉換 id）；客戶刪掉整合轉換後
/// 用同代號自建的（id 不同）開關不動。沒有 conversionIds 的舊登記照代號啟停。
/// </summary>
public partial class IntegrationConversionTests
{
    /// <summary>刪掉 <paramref name="code"/> 的轉換，再以相同代號與定義建一筆（直接寫資料庫，只為重現「代號相同、id 不同」）；回新 id。</summary>
    private long Recreate(string code = P.Conversion, bool active = true)
    {
        var original = Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Key == code));
        Db(db =>
        {
            db.Set<Conversion>().Remove(db.Set<Conversion>().Single(c => c.Id == original.Id));
            return 0;
        });
        var copy = new Conversion
        {
            Key = code, NameI18n = original.NameI18n, SourceModuleId = original.SourceModuleId,
            TargetModuleId = original.TargetModuleId, Active = active, Definition = original.Definition
        };
        Db(db => db.Set<Conversion>().Add(copy));
        copy.Id.Should().NotBe(original.Id);
        return copy.Id;
    }

    private async Task DisableAsync()
    {
        var res = await _admin.PutAsJsonAsync($"{Apps}/{P.Owner}/integrations/{P.Integration}", new { enabled = false });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private void ShouldBeUntouched(long id, bool active = true, string code = P.Conversion)
    {
        var stored = Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Key == code));
        stored.Id.Should().Be(id);
        stored.Active.Should().Be(active, "客戶自建的同代號轉換不屬於整合，開關不能動");
    }

    private IntegrationSuspendedItems? SuspendedActive() => IntegrationItems.TryParse(Row().ItemsJson)!.SuspendedActive;

    [Fact]
    public async Task CustomerRecreated_PartnerClosed_NotDisabled_194()
    {
        await SetupAsync();
        var id = Recreate();
        await CloseAsync(P.Partner);

        Row().Status.Should().Be(IntegrationStatus.Suspended);
        ShouldBeUntouched(id);
        SuspendedActive()!.Conversions.Should().BeEmpty("不是整合停用的，不記進暫停紀錄");
    }

    [Fact]
    public async Task CustomerRecreated_IntegrationDisabled_NotDisabled_194()
    {
        await SetupAsync();
        var id = Recreate();
        await DisableAsync();

        Row().Status.Should().Be(IntegrationStatus.Disabled);
        ShouldBeUntouched(id);
        SuspendedActive()!.Conversions.Should().BeEmpty();
    }

    [Fact]
    public async Task CustomerRecreated_Held_NotDisabled_194()
    {
        await SetupAsync(P.OwnerPackage(onPartnerClosed: "block"));
        var id = Recreate();
        await CloseAsync(P.Partner);

        Row().Status.Should().Be(IntegrationStatus.Held, Row().Reason);
        ShouldBeUntouched(id);
        (SuspendedActive()?.Conversions ?? []).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomerRecreatedWhileSuspended_PartnerReopened_FlagKept_194(bool active)
    {
        await SetupAsync();
        await CloseAsync(P.Partner);
        SuspendedActive()!.Conversions.Should().Equal(P.Conversion);
        var id = Recreate(active: active);
        await ReopenAsync(P.Partner);

        // 代號被客戶占用：整合判 Blocked 並停用自己的項目，客戶的轉換不在其中
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Blocked, row.Reason);
        row.Reason.Should().Contain(P.Conversion);
        ShouldBeUntouched(id, active);

        // 已經 Blocked 的整合再調和（再關夥伴）一樣不動
        await CloseAsync(P.Partner);
        ShouldBeUntouched(id, active);
    }

    [Fact]
    public async Task CustomerRecreated_RetryWhileSuspended_NotRecorded_194()
    {
        // 管理員修復（retry）時暫停紀錄照宣告重寫，同樣不記客戶的轉換
        await SetupAsync();
        await CloseAsync(P.Partner);
        var id = Recreate();
        var res = await _admin.PostAsync($"{Apps}/{P.Owner}/integrations/{P.Integration}/retry", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        Row().Status.Should().Be(IntegrationStatus.Suspended, Row().Reason);
        ShouldBeUntouched(id);
        SuspendedActive()!.Conversions.Should().BeEmpty();
    }

    [Fact]
    public async Task CustomerRecreated_UpgradeRetiresCode_NotDisabled_194()
    {
        const string second = "t-p-to-doc2";
        await SetupAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson()}, {P.ConversionJson(code: second)} ]"));
        var id = Recreate(second);
        var item = await UpgradeOwnerAsync(P.OwnerPackage(version: "1.1.0"));

        Impacts(item).Should().NotContainKey("integrationItemsRetired", "客戶的轉換不會被停用，預覽不能說會");
        IntegrationItems.TryParse(Row().ItemsJson)!.Conversions.Should().Equal(P.Conversion);
        ShouldBeUntouched(id, code: second);
    }

    [Fact]
    public async Task LegacyItemsWithoutConversionIdsKey_TogglesByCode_194()
    {
        // 舊登記的 JSON 連 conversionIds 這個鍵都沒有（不是空字典）
        await SetupAsync();
        Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(x => x.Code == P.Integration);
            var json = JsonNode.Parse(row.ItemsJson!)!.AsObject();
            json.Remove("conversionIds").Should().BeTrue(row.ItemsJson);
            row.ItemsJson = json.ToJsonString();
            return 0;
        });
        await CloseAsync(P.Partner);
        StoredConversion().Active.Should().BeFalse();
        SuspendedActive()!.Conversions.Should().Equal(P.Conversion);

        await ReopenAsync(P.Partner);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        StoredConversion().Active.Should().BeTrue();
    }

    [Fact]
    public async Task ItemsMissingOneConversionId_ThatCodeTogglesByCode_194()
    {
        // 字典只缺其中一個代號：缺的照代號啟停，有 id 的照 id 認
        const string second = "t-p-to-doc2";
        await SetupAsync(P.OwnerPackage(conversions: $"[ {P.ConversionJson()}, {P.ConversionJson(code: second)} ]"));
        Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(x => x.Code == P.Integration);
            var items = IntegrationItems.TryParse(row.ItemsJson)!;
            items.ConversionIds.Remove(P.Conversion).Should().BeTrue();
            items.ConversionIds.Should().ContainKey(second);
            row.ItemsJson = items.ToJson();
            return 0;
        });
        var legacy = Recreate();   // 沒有 id 可比：同代號就是整合的
        var foreign = Recreate(second);
        await CloseAsync(P.Partner);

        Db(db => db.Set<Conversion>().AsNoTracking().Single(c => c.Id == legacy).Active).Should().BeFalse();
        ShouldBeUntouched(foreign, code: second);
        SuspendedActive()!.Conversions.Should().Equal(P.Conversion);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("block")]
    public async Task LegacyItemsWithoutConversionIds_TogglesByCode_194(string? onPartnerClosed)
    {
        // #179 之前的登記沒有 conversionIds：照舊依代號啟停
        await SetupAsync(P.OwnerPackage(onPartnerClosed: onPartnerClosed));
        Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(x => x.Code == P.Integration);
            row.ItemsJson = (IntegrationItems.TryParse(row.ItemsJson)! with { ConversionIds = [] }).ToJson();
            return 0;
        });
        await CloseAsync(P.Partner);
        StoredConversion().Active.Should().BeFalse();
        SuspendedActive()!.Conversions.Should().Equal(P.Conversion);

        await ReopenAsync(P.Partner);
        var reopened = Row();
        reopened.Status.Should().Be(IntegrationStatus.Active, reopened.Reason);
        StoredConversion().Active.Should().BeTrue();
    }
}
