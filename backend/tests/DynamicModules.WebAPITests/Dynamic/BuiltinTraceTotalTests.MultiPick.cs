using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c3 K-07 的第二用途（s3c 設計 §10、T-K10）：銷貨退回明細挑原出貨明細改成一次多選，挑選條件比對本單客戶（match），
/// 選入時帶出貨數量當預設退回量（defaults）。後端對手動送入的不符來源回 400。
/// </summary>
public partial class BuiltinTraceTotalTests
{
    public sealed class MultiPick : BuiltinTraceTotalTests
    {
        private async Task<JsonElement> LineOptionsAsync(InventoryRig rig, long? customer)
        {
            var pickKey = (await rig.F("sreturn-line"))["原出貨明細"];
            var customerKey = (await rig.F("sreturn"))["客戶"];
            var query = customer is { } c ? $"?match.{customerKey}={c}" : "";
            var res = await _app.AsUser(Keeper).GetAsync($"{Base}/fields/{pickKey["f_".Length..]}/line-options{query}");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return await JsonOf(res);
        }

        [Fact]
        public async Task TK10_MultiPick_MatchesReturnCustomer_DefaultsQty_MismatchRejected()
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var (_, _, first) = await ShippedOrderAsync(s, 3);
            var (_, _, second) = await ShippedOrderAsync(s, 2);
            var other = s with { Customer = await rig.CustomerAsync("海岸貿易") };
            var (_, _, foreign) = await ShippedOrderAsync(other, 1);
            var firstLine = await FirstLineAsync(rig, first, "shipment-line");
            var secondLine = await FirstLineAsync(rig, second, "shipment-line");
            var foreignLine = await FirstLineAsync(rig, foreign, "shipment-line");

            // 挑選清單：只列本單客戶的出貨明細；沒帶本單客戶時沒有候選（fail closed）
            var options = await LineOptionsAsync(rig, s.Customer);
            var ids = options.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("id").GetString()!)).ToList();
            ids.Should().BeEquivalentTo([firstLine, secondLine]);
            ids.Should().NotContain(foreignLine);
            (await LineOptionsAsync(rig, null)).GetProperty("total").GetInt32().Should().Be(0);

            // 選入時的預設值：出貨數量帶到退回數量
            var qtyKey = (await rig.F("sreturn-line"))["數量"];
            var item = options.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == firstLine.ToString());
            item.GetProperty("defaults").GetProperty(qtyKey).GetDecimal().Should().Be(3m);

            // schema 告訴前端可多選、match 帶表頭客戶
            var schema = await JsonOf(await keeper.GetAsync($"{Base}/modules/{rig.Key("sreturn")}/schema"));
            static IEnumerable<JsonElement> Picks(JsonElement e) => e.ValueKind switch
            {
                JsonValueKind.Object => e.EnumerateObject().SelectMany(p => p.Name == "pick" && p.Value.ValueKind == JsonValueKind.Object ? [p.Value] : Picks(p.Value)),
                JsonValueKind.Array => e.EnumerateArray().SelectMany(Picks),
                _ => [],
            };
            var pick = Picks(schema).Single();
            pick.GetProperty("multiple").GetBoolean().Should().BeTrue();
            pick.GetProperty("match")[0].GetProperty("field").GetString().Should().Be((await rig.F("sreturn"))["客戶"]);
            pick.GetProperty("match")[0].GetProperty("scope").GetString().Should().Be("header");

            // 一次帶入兩列 → 201
            var h = await rig.F("sreturn");
            var l = await rig.F("sreturn-line");
            var created = await keeper.PostAsJsonAsync($"{Base}/modules/{rig.Key("sreturn")}/records", new
            {
                values = new Dictionary<string, object> { [h["客戶"]] = s.Customer, [h["入庫倉"]] = s.Main },
                details = new Dictionary<string, object[]>
                {
                    [rig.Key("sreturn-line")] =
                    [
                        new { values = new Dictionary<string, object> { [l["原出貨明細"]] = firstLine, [l["數量"]] = 1 } },
                        new { values = new Dictionary<string, object> { [l["原出貨明細"]] = secondLine, [l["數量"]] = 1 } },
                    ]
                }
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(created));

            // 手動送入別的客戶的出貨明細 → 400（寫入驗證同一個判斷）
            var mismatch = await ReturnByPickAsync(keeper, rig, "sreturn", "客戶", s.Customer, "入庫倉", s.Main, "原出貨明細", foreignLine, 1);
            mismatch.StatusCode.Should().Be(HttpStatusCode.BadRequest, await BodyOf(mismatch));
        }
    }
}
