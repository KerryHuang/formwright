using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p3 K-09：轉換 <c>lines.limit</c>＝always（預設，每次存檔都驗上限）或 onConvert（只在轉換當下限制），不開任何內建積木包（鐵則 4）。
/// 沿用 <see cref="ConversionQuantityRig"/> 自建的來源、目標四個模組。T-P44 (e)、T-P48 (a) 的核心部分；套件案例見 ProductionMaterialTests。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionLimitTests : IClassFixture<TestApp>
{
    private readonly ConversionQuantityRig _rig;

    public ConversionLimitTests(TestApp app) => _rig = new ConversionQuantityRig(app);

    /// <summary>onConvert：轉換當下照樣不能超過剩餘量；轉出後目標改量、來源量變少都不擋。</summary>
    [Fact]
    public async Task K09_OnConvert_limits_only_at_conversion()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, limit: "onConvert");
        var s = await _rig.NewSourceAsync(c, "PO-0901", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 10));

        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 12));
        (await _rig.TargetQtysAsync(c, rc)).Should().Equal(12m);
        await ConversionQuantityRig.OkAsync(await _rig.SetSourceQtyAsync(c, s, 5));
        var line = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{s.Id}/conversions")))[0].GetProperty("lines")[0];
        line.GetProperty("converted").GetDecimal().Should().Be(12m, "如實記錄");
        line.GetProperty("maxQuantity").GetDecimal().Should().Be(0m, "還能轉的量最小 0");

        var again = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert",
            new { lines = new[] { new { sourceLineId = s.LineId, quantity = 1m } } });
        again.StatusCode.Should().Be(HttpStatusCode.BadRequest, "轉換當下照樣受剩餘量限制（T-P44 (c)）");
    }

    /// <summary>T-P48 (a)：同一來源列兩條轉換，always 那條改超過上限 409，onConvert 那條可存；T-P44 (e) 設計器把檢查打開後改量 409。</summary>
    [Fact]
    public async Task T_P48a_two_conversions_on_one_source_each_keep_their_own_timing()
    {
        var c = await _rig.SetupAsync();
        var always = await _rig.DefineAsync(c);
        // 兩條轉換要到不同的目標，已轉量才分得開（同一目標模組、同一追溯欄位的列，兩條轉換都會算到）
        var c2 = await _rig.SecondTargetAsync(c);
        var loose = await _rig.DefineAsync(c2, limit: "onConvert");
        var s = await _rig.NewSourceAsync(c, "PO-0902", 10);
        var a = await _rig.ConvertAsync(s, always, (s.LineId, 4));
        var b = await _rig.ConvertAsync(s, loose, (s.LineId, 4));

        await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, a, 0, 11), null);
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c2, b, 0, 11));

        // T-P44 (e)：設計器把「轉出後改數量也要檢查上限」打開（limit 改回 always）後再改量就擋
        await ConversionQuantityRig.OkAsync(await _rig.SetLimitAsync(c2, loose, "always"));
        await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c2, b, 0, 12), null);
    }

    /// <summary>設計器存檔：未知值 400；沒寫等於 always，讀回不帶鍵（T-P48 (c) 的設計器端）。</summary>
    [Fact]
    public async Task K09_Designer_rejects_unknown_limit_and_omits_default()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var bad = await _rig.SetLimitAsync(c, key, "sometimes");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await bad.Content.ReadAsStringAsync()).Should().Contain("always 或 onConvert");

        await ConversionQuantityRig.OkAsync(await _rig.SetLimitAsync(c, key, "onConvert"));
        var lines = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/conversions/{key}"))).GetProperty("definition").GetProperty("lines");
        lines.GetProperty("limit").GetString().Should().Be("onConvert");
        await ConversionQuantityRig.OkAsync(await _rig.SetLimitAsync(c, key, null));
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/conversions/{key}"))).GetProperty("definition").GetProperty("lines")
            .TryGetProperty("limit", out _).Should().BeFalse("沒寫等於 always，不存鍵");
    }
}
