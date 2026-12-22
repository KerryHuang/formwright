using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using E = DynamicModules.WebAPITests.Dynamic.AppTestPackagesEvents;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// fl1 審查 N6：升版的退役欄位檢查在所有套用與整合調和之後、交易提交前判一次。
/// 夥伴關閉、整合暫停（事件停用）時升版：新版把整合改成 block（Held）並退役過帳事件讀的「品名」；調和把事件重新啟用，
/// 最終檢查要看到它而整筆回 400 回滾，不能因為退役檢查當下事件還停用就放行。
/// </summary>
public partial class AppUpgradeIntegrationTests
{
    /// <summary>新版擁有者：格式 39、整合改成夥伴關閉時 block（Held），品名 <c>active: false</c>（退役）。新舊版都不宣告整合檢查（它讀品名會先被整合套用擋下），只留過帳事件讀品名。</summary>
    private static string RetiringShipper(bool keepItem = false)
    {
        var package = JsonNode.Parse(E.ShipperPackage(version: "1.1.0", onPartnerClosed: "block", dropCheck: true))!;
        package["formatVersion"] = 39;
        if (!keepItem)
        {
            var item = package["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray().Single(f => (string?)f!["code"] == "item")!;
            item["active"] = false;
        }
        return package.ToJsonString();
    }

    [Fact]
    public async Task N6_HeldIntegrationReactivatedByReconcile_StillReadsRetiredField_RejectedAndRolledBack()
    {
        await SetupAsync(OldShipper(dropCheck: true));
        (await _admin.PostAsJsonAsync($"{Apps}/{E.Stock}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        Row().Status.Should().Be(IntegrationStatus.Suspended);
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == E.Post).Active).Should().BeFalse("暫停期間事件停用");
        await ImportAsync(RetiringShipper());

        var preview = await PreviewAsync();
        var chosen = new[] { ItemId, "field:t-ship.item" };
        foreach (var id in chosen) Item(preview, id).GetProperty("applicable").GetBoolean().Should().BeTrue(Item(preview, id).ToString());
        var res = await _admin.PostAsJsonAsync($"{Apps}/{Owner}/upgrade", new { token = preview.GetProperty("token").GetString(), items = chosen });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("仍讀取或寫入它");
        Db(db => db.Set<App>().Single(a => a.Key == Owner).PackageVersion).Should().Be("1.0.0", "整筆不套");
        Db(db => db.Set<Field>().Single(f => f.ModuleId == db.Set<Module>().Single(m => m.Key == E.Ship).Id && f.Type == FieldType.Text).Status)
            .Should().Be(FieldStatus.Active, "回滾，品名（單據唯一的文字欄位）照舊啟用");
        Row().Status.Should().Be(IntegrationStatus.Suspended, "回滾，整合照舊暫停");
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == E.Post).Active).Should().BeFalse();
    }

    /// <summary>對照：同一份新版不退役品名時照常套用、整合進入 Held（證明上一案是退役檢查擋下，不是 Held 本身失敗）。</summary>
    [Fact]
    public async Task N6_HeldIntegration_WithoutRetirement_Applies()
    {
        await SetupAsync(OldShipper(dropCheck: true));
        (await _admin.PostAsJsonAsync($"{Apps}/{E.Stock}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        await ImportAsync(RetiringShipper(keepItem: true));

        await ApplyIntegrationAsync();

        Row().Status.Should().Be(IntegrationStatus.Held, Row().Reason);
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == E.Post).Active).Should().BeTrue("Held 重新啟用事件");
    }
}
