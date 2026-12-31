using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4 審查 R9（D-52）：夥伴流程沒有某個來源狀態時，安裝、升級預覽、調和用同一套正規化；夥伴補回狀態後，調和把它帶回事件。
/// </summary>
public partial class BuiltinReservationTests
{
    private async Task<string?> ConflictOfFromSalesAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var apps = scope.ServiceProvider.GetRequiredService<IAppRepository>();
        var reconciler = scope.ServiceProvider.GetRequiredService<IntegrationReconciler>();
        var appList = await apps.ListAsync(default);
        var owner = appList.Single(a => a.Key == "inventory");
        var row = (await apps.ListIntegrationsAsync(default)).Single(r => r.AppId == owner.Id && r.Code == "fromSales");
        return await reconciler.ConflictAsync(owner, row, IntegrationDeclarations.TryFind(owner, "fromSales").Decl!, appList, default);
    }

    private async Task<List<long>> ReserveFromStatesAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/events/{ReserveEvent}"))).GetProperty("definition").GetProperty("trigger")
            .GetProperty("fromStates").EnumerateArray().Select(x => x.GetInt64()).ToList();

    [Trait("Category", "Postgres")]
    public sealed class Fit : BuiltinReservationTests
    {
        [Fact]
        public async Task R9_PartnerFlowWithoutChanging_PreviewNoConflict_StateBackThenReconcileRestoresIt()
        {
            await _sales.OpenAsync("sales");
            var changing = long.Parse((await _sales.OptionAsync(R.Order, "狀態", "變更中")).Replace("opt_", ""));
            var original = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{R.Order}/workflow")).Content.ReadAsStringAsync())!.AsObject();
            JsonObject FlowBody(bool withChanging) => new()
            {
                ["statusFieldId"] = original["statusFieldId"]!.DeepClone(), ["initialOptionId"] = original["initialOptionId"]!.DeepClone(),
                ["states"] = new JsonArray(original["states"]!.AsArray().Where(s => withChanging || s!["optionId"]!.GetValue<long>() != changing).Select(s => s!.DeepClone()).ToArray()),
                ["transitions"] = new JsonArray(original["transitions"]!.AsArray()
                    .Where(t => withChanging || (t!["from"]!.GetValue<long>() != changing && t["to"]!.GetValue<long>() != changing)).Select(t => t!.DeepClone()).ToArray())
            };
            var narrowed = await _admin.PutAsJsonAsync($"{Base}/modules/{R.Order}/workflow", FlowBody(false));
            narrowed.StatusCode.Should().Be(HttpStatusCode.OK, await Body(narrowed));

            _rig = await InventoryRig.OpenAsync(_admin, purchase: false);
            _sales.IntegrationStatusOf("inventory", "fromSales").Should().Be(IntegrationStatus.Active);
            (await ReserveFromStatesAsync()).Should().NotContain(changing, "安裝時略過流程沒有的狀態");
            (await ConflictOfFromSalesAsync()).Should().BeNull("升級預覽要用同一套正規化，不能判事件衝突");

            var restored = await _admin.PutAsJsonAsync($"{Base}/modules/{R.Order}/workflow", FlowBody(true));
            restored.StatusCode.Should().Be(HttpStatusCode.OK, await Body(restored));
            var retry = await _admin.PostAsync($"{Apps}/inventory/integrations/fromSales/retry", null);
            retry.StatusCode.Should().Be(HttpStatusCode.OK, await Body(retry));
            _sales.IntegrationStatusOf("inventory", "fromSales").Should().Be(IntegrationStatus.Active);
            (await ReserveFromStatesAsync()).Should().Contain(changing, "夥伴補回狀態，調和帶回");
            (await ConflictOfFromSalesAsync()).Should().BeNull();
        }

        /// <summary>複審 N2：流程一直都有這些狀態，客戶手動縮小 fromStates 不是安裝略過，仍是衝突；retry 不能把它加回去。</summary>
        [Fact]
        public async Task N2_CustomerNarrowedFromStates_StillConflict_RetryDoesNotAddBack()
        {
            await _sales.OpenAsync("sales");
            _rig = await InventoryRig.OpenAsync(_admin, purchase: false);
            var changing = long.Parse((await _sales.OptionAsync(R.Order, "狀態", "變更中")).Replace("opt_", ""));
            var declared = await ReserveFromStatesAsync();
            declared.Should().Contain(changing).And.HaveCountGreaterThan(1, "反例要流程本來就有兩個以上的來源狀態");
            (await ConflictOfFromSalesAsync()).Should().BeNull();

            var ev = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/events/{ReserveEvent}")).Content.ReadAsStringAsync())!.AsObject();
            ev["definition"]!["trigger"]!["fromStates"] = new JsonArray(declared.Where(s => s != changing).Select(s => JsonValue.Create(s)).ToArray<JsonNode?>());
            var put = await _admin.PutAsJsonAsync($"{Base}/events/{ReserveEvent}", ev);
            put.StatusCode.Should().Be(HttpStatusCode.OK, await Body(put));
            (await ReserveFromStatesAsync()).Should().NotContain(changing);

            (await ConflictOfFromSalesAsync()).Should().NotBeNull("客戶手動縮小的觸發條件要走衝突處理");
            await _admin.PostAsync($"{Apps}/inventory/integrations/fromSales/retry", null);
            (await ReserveFromStatesAsync()).Should().NotContain(changing, "retry 不能靜默擴大客戶縮小的觸發條件");
        }
    }
}
