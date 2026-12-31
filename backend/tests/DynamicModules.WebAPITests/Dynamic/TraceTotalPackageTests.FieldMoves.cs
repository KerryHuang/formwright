using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#575：欄位搬到另一個整合時，預覽與完成都說明舊值不搬、幾筆記錄有舊值、哪些欄位與事件改讀新欄位。</summary>
public partial class TraceTotalPackageTests
{
    private static List<(string Code, int? Count, string? Detail)> Moves(JsonElement list) => list.EnumerateArray()
        .Select(i => (i.GetProperty("code").GetString()!, i.TryGetProperty("count", out var count) ? count.GetInt32() : (int?)null, i.TryGetProperty("detail", out var detail) ? detail.GetString() : null))
        .Where(i => i.Item1 is "fieldMoved" or "fieldsRewired").ToList();

    /// <summary>預覽裡所有項目的搬移說明；要全部掛在新的來源那一項。</summary>
    private static List<(string Code, int? Count, string? Detail)> PreviewMoves(JsonElement preview)
    {
        var found = new List<(string, int?, string?)>();
        foreach (var item in preview.GetProperty("items").EnumerateArray())
            if (item.TryGetProperty("impacts", out var impacts) && Moves(impacts) is { Count: > 0 } mine)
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

    /// <summary>
    /// 只勾其中一邊：看符號套用後實際解析到哪個欄位（審查必修 8）。新的來源一建出同名欄位，引用它的就改讀那個空欄位，原本的來源有沒有一起更新都一樣，
    /// 完成時必須說；只勾原本的來源沒有新欄位可讀，公式原封不動，不能說搬了。
    /// </summary>
    [Theory]
    [InlineData("cSource,dSource", true)]
    [InlineData("dSource", true)]
    [InlineData("cSource", false)]
    public async Task Upgrade_FieldMoved_ReportsWhatTheReadersReallyRead_WhicheverSourceIsPicked_575(string picked, bool moved)
    {
        var hand = await OpenFormulaAsync();
        var old = RegisteredField("cSource", "hand", "extra");
        var before = (Formula("twice"), Formula("thrice"));
        var ids = picked.Split(',').Select(c => $"integration:{c}").ToHashSet();

        var (res, preview) = await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, "1.1.0"), ids.Contains);

        var shown = PreviewMoves(preview);
        shown.Select(m => m.Code).Should().Equal("fieldMoved", "fieldsRewired");
        (await DoneMovesAsync(res)).Should().Equal(moved ? shown : []);
        Value(hand, old).Should().Be(5, "舊值留在原欄位");
        if (moved)
        {
            RegisteredField("dSource", "hand", "extra").Should().NotBe(old);
            (Formula("twice"), Formula("thrice")).Should().Be((NewFormula("twice", 2), NewFormula("thrice", 3)));
            Value(hand, RegisteredField(Referrer, "hand", "twice")).Should().BeNull("新欄位是空的");
        }
        else
        {
            (Formula("twice"), Formula("thrice")).Should().Be(before);
            Value(hand, RegisteredField(Referrer, "hand", "twice")).Should().Be(10, "還是讀舊欄位");
        }
    }

    /// <summary>新版才有的整合（審查必修 9）：內建的套用後預設啟用，引用方當場改接，預覽就要列；匯入的要管理員啟用才會換，這次不說。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upgrade_FieldMoved_ToABrandNewIntegration_ListedWhenItWillBeInstalled_575(bool builtIn)
    {
        await ImportOkAsync(P.OwnerPackage());
        var first = JsonNode.Parse(FormulaPartner(moved: false))!;
        var list = first["integrations"]!.AsArray();
        list.Remove(list.Single(i => i!["code"]!.GetValue<string>() == "dSource"));
        await ImportOkAsync(first.ToJsonString());
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        Grant(P.Hand);
        await EnableInAsync(P.Partner, "cSource", Referrer);
        Db(db => db.Set<AppIntegration>().Any(r => r.Code == "dSource")).Should().BeFalse();
        var next = FormulaPartner(moved: true, "1.1.0");
        if (builtIn)
        {
            // 夾具：當成內建的積木包，新版放進這個測試主機的內建目錄
            Db(db => { db.Set<App>().Single(a => a.Key == P.Partner).Source = AppPackageSource.BuiltIn; return 0; });
            ((List<AppPackageData>)_app.Services.GetRequiredService<AppCatalog>().BuiltIns).Add(AppJson.Parse(System.Text.Encoding.UTF8.GetBytes(next)).V2!);
        }

        var (res, preview) = builtIn ? await UpgradeToCandidateAsync(P.Partner) : await UpgradeAppAsync(P.Partner, next);

        var shown = PreviewMoves(preview);
        shown.Select(m => m.Code).Should().Equal(builtIn ? ["fieldMoved", "fieldsRewired"] : []);
        (await DoneMovesAsync(res)).Should().Equal(shown);
        if (!builtIn) return;
        shown[1].Detail.Should().Contain("twice").And.Contain("thrice");
        (Formula("twice"), Formula("thrice")).Should().Be((NewFormula("twice", 2), NewFormula("thrice", 3)));
    }

    /// <summary>引用方同一版把其中一個公式改成不引用它的常數（審查必修 9）：設定有變，但不是改接，預覽與完成都只列還在引用的那一個。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_FormulaThatStopsReferring_IsNotARewire_575()
    {
        await OpenFormulaAsync();

        var (res, preview) = await UpgradeAppAsync(P.Partner, P.Swap(FormulaPartner(moved: true, "1.1.0"), "{extra} * 2", "1 + 1"));

        var shown = PreviewMoves(preview);
        shown.Single(m => m.Code == "fieldsRewired").Detail.Should().Contain("thrice").And.NotContain("twice");
        (await DoneMovesAsync(res)).Should().Equal(shown);
        (Formula("twice"), Formula("thrice")).Should().Be(("1 + 1", NewFormula("thrice", 3)));
    }

    /// <summary>三個來源的夥伴套件：<paramref name="holders"/> 裡的整合宣告 extra。</summary>
    private static string ThreeSources(string version, params string[] holders)
    {
        var root = JsonNode.Parse(FormulaPartner(moved: false, version))!;
        var list = root["integrations"]!.AsArray();
        var source = list.Single(i => (string)i!["code"]! == "cSource")!;
        var extra = source["fields"]![0]!.DeepClone();
        source["fields"]!.AsArray().RemoveAt(0);
        list.Insert(list.IndexOf(list.Single(i => (string)i!["code"]! == Referrer)), JsonNode.Parse(source.ToJsonString().Replace("cSource", "eSource")));
        foreach (var code in holders) list.Single(i => (string)i!["code"]! == code)!["fields"]!.AsArray().Insert(0, extra.DeepClone());
        return root.ToJsonString();
    }

    private async Task OpenThreeAsync(params string[] holders)
    {
        await ImportOkAsync(P.OwnerPackage());
        await ImportOkAsync(ThreeSources("1.0.0", holders));
        await OpenAsync(P.Owner);
        await OpenAsync(P.Partner);
        Grant(P.Hand);
        await EnableInAsync(P.Partner, "cSource", "dSource", "eSource", Referrer);
    }

    /// <summary>兩個整合在新版都宣告同一個欄位（必修 7）：預覽兩項各說一次「勾它會怎樣」，完成只有一筆，寫真正接手的那個，不列沒勾的。</summary>
    [Theory]
    [InlineData("dSource")]
    [InlineData("eSource")]
    [InlineData("dSource,eSource")]
    public async Task Upgrade_FieldMoved_SeveralCandidates_DoneListsOnlyTheOneThatTookOver_575(string picked)
    {
        await OpenThreeAsync("cSource");
        var ids = picked.Split(',').Append("cSource").Select(c => $"integration:{c}").ToHashSet();

        var (res, preview) = await UpgradeAppAsync(P.Partner, ThreeSources("1.1.0", "dSource", "eSource"), ids.Contains);

        foreach (var code in new[] { "dSource", "eSource" })
            Moves(preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == $"integration:{code}").GetProperty("impacts"))
                .Single(m => m.Code == "fieldMoved").Detail.Should().EndWith($"(cSource → {code})");
        var done = await DoneMovesAsync(res);
        var winner = picked.Split(',').MaxBy(c => RegisteredField(c, "hand", "extra"))!;
        done.Select(m => m.Code).Should().Equal("fieldMoved", "fieldsRewired");
        done[0].Detail.Should().EndWith($"(cSource → {winner})");
        Formula("twice").Should().Be($"{{{RegisteredField(winner, "hand", "extra")}}} * 2");
    }

    /// <summary>目前的來源在新版拿掉這個欄位，退回另一個整合原本就有的（必修 7）：沒有新的欄位，但引用方會改讀，預覽與完成都要說。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_CurrentSourceDropsIt_FallsBackToTheOther_575()
    {
        await OpenThreeAsync("cSource", "dSource");
        var (c, d) = (RegisteredField("cSource", "hand", "extra"), RegisteredField("dSource", "hand", "extra"));
        Formula("twice").Should().Be($"{{{d}}} * 2", "同名取最後建立的");

        var (res, preview) = await UpgradeAppAsync(P.Partner, ThreeSources("1.1.0", "cSource"));

        var shown = PreviewMoves(preview);
        shown.Select(m => m.Code).Should().Equal("fieldMoved", "fieldsRewired");
        shown[0].Detail.Should().EndWith("(dSource → cSource)");
        shown[1].Detail.Should().Contain("twice").And.Contain("thrice");
        (await DoneMovesAsync(res)).Should().Equal(shown);
        Formula("twice").Should().Be($"{{{c}}} * 2");
    }

    /// <summary>公式裡的常數剛好等於舊欄位的 id（必修 8）：有引用的照樣列成改讀，只有常數的不列。</summary>
    [Fact]
    public async Task Upgrade_FieldMoved_ConstantEqualToAFieldId_IsNotAReference_575()
    {
        await OpenFormulaAsync();
        var old = RegisteredField("cSource", "hand", "extra");
        var next = P.Swap(P.Swap(FormulaPartner(moved: true, "1.1.0"), "{extra} * 2", $"{{extra}} * {old}"), "{extra} * 3", $"{old} + 1");

        var (res, preview) = await UpgradeAppAsync(P.Partner, next);

        var shown = PreviewMoves(preview);
        shown.Single(m => m.Code == "fieldsRewired").Detail.Should().Contain("twice").And.NotContain("thrice");
        (await DoneMovesAsync(res)).Should().Equal(shown);
        (Formula("twice"), Formula("thrice")).Should().Be(($"{{{RegisteredField("dSource", "hand", "extra")}}} * {old}", $"{old} + 1"));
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
