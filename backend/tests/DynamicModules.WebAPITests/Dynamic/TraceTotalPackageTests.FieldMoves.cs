using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#575：欄位搬到另一個整合時，預覽與完成都說明舊值不搬、幾筆記錄有舊值、哪些欄位與事件改讀新欄位。</summary>
public partial class TraceTotalPackageTests
{
    private static List<(string Code, int? Count, string? Detail)> Moves(JsonElement list) => list.EnumerateArray()
        .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("count").ValueKind == JsonValueKind.Number ? i.GetProperty("count").GetInt32() : (int?)null, i.GetProperty("detail").GetString()))
        .Where(i => i.Item1 is "fieldMoved" or "fieldsRewired").ToList();

    /// <summary>預覽裡所有項目的搬移說明；要全部掛在新的來源那一項。</summary>
    private static List<(string Code, int? Count, string? Detail)> PreviewMoves(JsonElement preview)
    {
        var found = new List<(string, int?, string?)>();
        foreach (var item in preview.GetProperty("items").EnumerateArray())
            if (item.GetProperty("impacts") is { ValueKind: JsonValueKind.Array } impacts && Moves(impacts) is { Count: > 0 } mine)
            {
                item.GetProperty("id").GetString().Should().Be("integration:dSource");
                found.AddRange(mine);
            }
        return found;
    }

    private static async Task<List<(string Code, int? Count, string? Detail)>> DoneMovesAsync(HttpResponseMessage res)
    {
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        return Moves((await JsonOf(res)).GetProperty("fieldMoves"));
    }

    /// <summary>舊值留在原欄位；新欄位是空的，改接的公式照空值重算；補填新欄位後照新值算。預覽與完成說的是同一件事。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_ExplainsBeforeAndAfter_OldValuesStay_575()
    {
        var hand = await OpenFormulaAsync();
        var f = await FieldsByLabel(_admin, P.Hand);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{P.Hand}/records", new { values = new Dictionary<string, object> { [f["no"]] = "H-2" } })).EnsureSuccessStatusCode();
        var old = RegisteredField("cSource", "hand", "extra");
        var (twice, thrice) = (RegisteredField(Referrer, "hand", "twice"), RegisteredField(Referrer, "hand", "thrice"));
        Value(hand, twice).Should().Be(10);

        var (res, preview) = await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"));

        var shown = PreviewMoves(preview);
        shown.Select(m => m.Code).Should().Equal("fieldMoved", "fieldsRewired");
        shown[0].Count.Should().Be(1, "兩張單只有一張有舊值");
        shown[0].Detail.Should().Contain("extra").And.Contain("cSource → dSource");
        shown[1].Detail.Should().Contain("公式引用方 · twice").And.Contain("公式引用方 · thrice");
        (await DoneMovesAsync(res)).Should().Equal(shown);

        var now = RegisteredField("dSource", "hand", "extra");
        now.Should().NotBe(old);
        Value(hand, old).Should().Be(5, "舊值留在原欄位");
        Value(hand, now).Should().BeNull("舊值不搬");
        Value(hand, twice).Should().BeNull("新欄位是空的");
        Value(hand, thrice).Should().BeNull("新欄位是空的");

        var put = await _admin.PutAsJsonAsync($"{Base}/records/{hand}", new { values = new Dictionary<string, object> { [f["no"]] = "H-1", [$"f_{now}"] = 7 }, rowVersion = RecordRow(hand).RowVersion });
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());
        Value(hand, twice).Should().Be(14);
        Value(hand, thrice).Should().Be(21);
    }

    private decimal? Value(long record, long field) =>
        JsonDocument.Parse(RecordRow(record).Values).RootElement.TryGetProperty($"f_{field}", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    /// <summary>客戶改過的公式不會改接：預覽與完成都不能說它會改讀新欄位。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_CustomizedFormulaNotListedAsRewired_575()
    {
        await OpenFormulaAsync();
        var (old, id) = (RegisteredField("cSource", "hand", "extra"), RegisteredField(Referrer, "hand", "twice"));
        Db(db =>
        {
            var field = db.Set<Field>().Single(x => x.Id == id);
            field.Config = field.Config with { Formula = $"{{{old}}} * 20" };
            return 0;
        });

        var (res, preview) = await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"));

        var shown = PreviewMoves(preview);
        shown.Single(m => m.Code == "fieldsRewired").Detail.Should().Contain("thrice").And.NotContain("twice");
        (await DoneMovesAsync(res)).Should().Equal(shown);
    }

    /// <summary>改接失敗：完成時照樣說舊值沒搬，但不說已經改讀新欄位。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_RewireFailed_NotReportedAsRewired_575()
    {
        await OpenFormulaAsync();
        LockThrice();

        var (res, preview) = await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"));

        PreviewMoves(preview).Should().HaveCount(2);
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked);
        (await DoneMovesAsync(res)).Select(m => m.Code).Should().Equal("fieldMoved");
    }

    /// <summary>沒勾原本的整合：欄位還在原處，完成時不說搬了。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_OldSourceNotPicked_NothingReported_575()
    {
        await OpenFormulaAsync();
        var (res, preview) = await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"), id => id == "integration:dSource");
        PreviewMoves(preview).Should().NotBeEmpty();
        (await DoneMovesAsync(res)).Should().BeEmpty();
    }

    /// <summary>別的應用程式的事件引用這個欄位，也要列出來；沒有搬欄位的升級什麼都不列。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_OtherAppsEventListed_575()
    {
        await OpenWatchAsync();
        var (still, before) = await UpgradeAppAsync(P.Partner, WatchedPartner("1.0.1", moved: false));
        PreviewMoves(before).Should().BeEmpty();
        if (still.IsSuccessStatusCode) (await DoneMovesAsync(still)).Should().BeEmpty();

        var (res, preview) = await UpgradeAppAsync(P.Partner, WatchedPartner("1.1.0", moved: true));

        var shown = PreviewMoves(preview);
        shown[0].Count.Should().Be(0);
        shown.Single(m => m.Code == "fieldsRewired").Detail.Should().Be("交付後建委託 · 交付建委託");
        (await DoneMovesAsync(res)).Should().Equal(shown);
    }
}
