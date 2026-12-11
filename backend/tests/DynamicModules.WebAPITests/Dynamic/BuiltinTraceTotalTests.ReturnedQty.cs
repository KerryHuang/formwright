using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c3 K-04 的第二用途（s3c 設計 §10.4、§11.2、T-K8 前半）：庫存的出貨明細「已退回量」由同積木包的頂層 traceTotals 計算，
/// 來源是銷貨退回明細（已過帳才計）。原本履約來源只能由整合宣告，同積木包做不到（s2g 列為不做）。
/// </summary>
public partial class BuiltinTraceTotalTests
{
    public sealed class ReturnedQty : BuiltinTraceTotalTests
    {
        [Fact]
        public async Task TK8_ShipmentLineReturnedQty_CountsPostedReturnsOfTheSamePackage()
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            async Task<decimal> ReturnedAsync() =>
                Num((await rig.GetAsync(shipment)).GetProperty("details").GetProperty(rig.Key("shipment-line"))[0], (await rig.F("shipment-line"))["已退回量"]) ?? 0;

            var first = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));
            (await ReturnedAsync()).Should().Be(0m, "草稿退回不計");
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(first)), "sreturn", "已過帳");
            (await ReturnedAsync()).Should().Be(3m);

            // 手動挑選原出貨明細的退回單同樣計入（追溯欄位相同）
            var shipLine = await FirstLineAsync(rig, shipment, "shipment-line");
            var picked = await R.OkAsync(await ReturnByPickAsync(keeper, rig, "sreturn", "客戶", s.Customer, "入庫倉", s.Main, "原出貨明細", shipLine, 2));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(picked)), "sreturn", "已過帳");
            (await ReturnedAsync()).Should().Be(5m);
        }
    }
}
