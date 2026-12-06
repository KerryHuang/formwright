using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g4b 審查 B1：變更再確認時只改單位（庫存目標量不變），佔用要依新單位重佔，釋放列保留舊單位快照。</summary>
public partial class BuiltinReservationTests
{

    private static long? ReferenceId(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.GetInt64(),
        JsonValueKind.String when long.TryParse(v.GetString(), out var id) => id,
        JsonValueKind.Object when v.TryGetProperty("id", out var id) => id.GetInt64(),
        _ => null,
    };

    [Trait("Category", "Postgres")]
    public sealed class Unit : BuiltinReservationTests
    {
        [Fact]
        public async Task B1_Reconfirm_SameStockQty_UnitChanged_10BoxesTo240Bottles_ReservedAndShortCorrect()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 1000);
            var order = await ConfirmedOrderAsync(10, main);
            (await LineNumAsync(order, "已預留")).Should().Be(10m);
            (await ReservedAsync(main)).Should().Be(240m);

            await EnterChangingOkAsync(order);
            var line = (await LinesOfAsync(order)).Single();
            var current = await _sales.GetAsync(order);
            var ol = await _sales.KeysAsync(R.OrderLine);
            var row = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single();
            var edit = await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
            {
                values = new Dictionary<string, object>(),
                details = new Dictionary<string, object[]>
                {
                    [R.OrderLine] = [new { id = line, values = new Dictionary<string, object> { [ol["單位"]] = _bottle, [ol["數量"]] = 240, [ol["單價"]] = 20 },
                        rowVersion = row.GetProperty("rowVersion").GetString() }]
                },
                rowVersion = current.GetProperty("rowVersion").GetString()
            });
            edit.StatusCode.Should().Be(HttpStatusCode.OK, await Body(edit));
            await ReconfirmOkAsync(order);

            (await ReservedAsync(main)).Should().Be(240m, "庫存目標量不變");
            (await LineNumAsync(order, "已預留")).Should().Be(240m, "依新單位（瓶）重佔");
            (await LineNumAsync(order, "缺量")).Should().Be(0m);

            var f = await _rig.F("reserve");
            var page = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Reserve}/records/paged?currentPage=1&pagesSize=200"));
            var releases = page.GetProperty("items").EnumerateArray().Where(x => Num(x, f[ReserveQty]) < 0).ToList();
            releases.Should().ContainSingle("舊單位的佔用完整釋放一次");
            var released = releases[0].GetProperty("values");
            Num(releases[0], f[ReserveQty]).Should().Be(-240m);
            ReferenceId(released.GetProperty(f["單據單位"])).Should().Be(_box, "釋放列保留舊單位快照");
            released.GetProperty(f["單據數量"]).GetDecimal().Should().Be(-10m);
        }
    }
}
