using System.Net;
using System.Net.Http.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>內建積木包的整合卸除（s2e 設計 §4.15；驗收 T-S24）：刪除銷售時，生產與庫存的 fromSales 一起卸除，已上線的庫存整合也適用。</summary>
public class SalesUninstallTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly R _sales;
    private readonly HttpClient _admin;

    public SalesUninstallTests()
    {
        _sales = new R(_app);
        _admin = _sales.Admin;
    }

    public void Dispose() => _app.Dispose();

    private T Db<T>(Func<DynamicDbContext, T> body)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private AppIntegration Row(string appKey) => Db(db =>
    {
        var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == appKey).Id;
        return db.Set<AppIntegration>().AsNoTracking().Single(x => x.AppId == appId && x.Code == "fromSales");
    });

    private async Task OpenAllAsync()
    {
        await _sales.OpenAsync("sales");
        await InventoryRig.OpenAsync(_admin, purchase: false);
        await _sales.OpenAsync("production");
        Row("production").Status.Should().Be(IntegrationStatus.Active);
        Row("inventory").Status.Should().Be(IntegrationStatus.Active);
    }

    private async Task<HttpResponseMessage> DeleteSalesAsync()
    {
        (await _admin.PostAsJsonAsync($"{Apps}/sales/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        var check = await JsonOf(await _admin.GetAsync($"{Apps}/sales/delete-check"));
        return await _admin.DeleteAsync($"{Apps}/sales?purged={check.GetProperty("purgedTotal").GetInt32()}");
    }

    private bool ConversionExists() => Db(db => db.Set<Conversion>().Any(c => c.Key == "inv-order-to-shipment"));

    [Fact]
    public async Task DeleteSales_UninstallsBothFromSales_ReopenReinstalls()   // T-S24 前半
    {
        await OpenAllAsync();
        var res = await DeleteSalesAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        foreach (var app in new[] { "production", "inventory" })
            (Row(app).Installed, Row(app).Status).Should().Be((false, IntegrationStatus.Waiting), app);
        (await _sales.KeysAsync("prod-workorder")).Keys.Should().NotContain("來源訂單").And.NotContain("來源訂單明細");
        (await _sales.KeysAsync("inv-shipment")).Keys.Should().NotContain("來源訂單");
        (await _sales.KeysAsync("inv-shipment-line")).Keys.Should().NotContain("來源明細");
        ConversionExists().Should().BeFalse();

        // 刪除不刪開啟時建的群組（可能已有成員）：重開時把「銷售查詢」對應回原群組
        var viewer = Db(db => db.Set<PermissionGroup>().AsNoTracking().Where(g => g.Key.StartsWith(PermissionGroup.GeneratedKeyPrefix)).ToList())
            .Single(g => g.NameI18n.Values.GetValueOrDefault("zh-TW") == "銷售查詢").Key;
        await _sales.OpenAsync("sales", ("sales", "sales"), ("manager", "sales-manager"), ("viewer", viewer));
        Row("production").Status.Should().Be(IntegrationStatus.Active);
        Row("inventory").Status.Should().Be(IntegrationStatus.Active);
        (await _sales.KeysAsync("prod-workorder")).Keys.Should().Contain(["來源訂單", "來源訂單明細"]);
        (await _sales.KeysAsync("inv-shipment")).Keys.Should().Contain("來源訂單");
        ConversionExists().Should().BeTrue();
    }

    [Fact]
    public async Task DeleteSales_ShipmentFromOrderOnSoftDeleted_IntegrationHistory409()   // T-S24 後半
    {
        await OpenAllAsync();
        var fromOrder = (await _sales.KeysAsync("inv-shipment"))["來源訂單"];
        Db(db =>
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == "inv-shipment").Id;
            db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Add(new DynamicModules.Domain.Entities.Dynamic.Record
            {
                ModuleId = moduleId, Title = "SH-X", OwnerUserId = "admin", ValuesJson = $"{{\"{fromOrder}\":\"1\"}}",
                RowVersion = Guid.NewGuid().ToString(), CreatedUserId = "admin", CreatedTime = new DateTime(2030, 1, 1), DeleteFlag = true
            });
            return 0;
        });

        var res = await DeleteSalesAsync();
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("integrationHistory").And.Contain("欄位「來源訂單」有 1 筆值");
        Row("inventory").Installed.Should().BeTrue();
        Row("production").Installed.Should().BeTrue();
        ConversionExists().Should().BeTrue();
    }
}
