using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.TestSupport;
using DynamicModules.WebAPI.DataFeeds;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 外部資料來源（s2ha，tx1a §7、§8.8、§11.2）：T-CY14 寫入與不覆蓋人工、T-CY15 失敗與通知、T-CY16 政策。
/// 來源 bot-fx 以假的 HTTP handler 回 CSV（不連外）；用測試積木包 test-fx（幣別、匯率種類、匯率），內建 currency 套件是 txh 段的事。
/// 營運時間固定在 2026-12-05 10:30，previousClose 抓到的是 12/04。
/// </summary>
[Trait("Category", "Postgres")]
public class DataFeedTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Feeds = Base + "/ops/data-feeds";
    private const string FeedKey = FeedTestPackages.AppId + "." + FeedTestPackages.FeedKey;
    private readonly FakeFeedHandler _handler = new();
    private readonly TestApp _app;
    private readonly HttpClient _admin;
    private readonly HttpClient _sales;

    public DataFeedTests()
    {
        _app = new TestApp
        {
            ExtraServices = s => s.AddHttpClient(BotFxProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _handler),
        };
        _app.Clock.Fixed = new DateTime(2026, 12, 5, 10, 30, 0);
        _admin = _app.AsUser();
        _sales = _app.AsUser("sales01");
    }

    public void Dispose() => _app.Dispose();

    /// <summary>假的牌告來源：回 <see cref="Csv"/>，或 <see cref="Fail"/> 為 true 時回 500。記下被請求的網址。</summary>
    private sealed class FakeFeedHandler : HttpMessageHandler
    {
        public string Csv { get; set; } = "";
        public bool Fail { get; set; }
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(Fail
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Csv, Encoding.UTF8, "text/csv") });
        }
    }

    /// <summary>臺灣銀行 CSV 的形狀：第 1 欄幣別、第 4 欄即期買入、第 14 欄即期賣出，其餘補 0。</summary>
    private static string Csv(params (string Ccy, decimal Buy, decimal Sell)[] rows)
    {
        var sb = new StringBuilder("﻿幣別,匯率,現金,即期,遠期10天,遠期30天,遠期60天,遠期90天,遠期120天,遠期150天,遠期180天,匯率,現金,即期,遠期10天\n");
        foreach (var (ccy, buy, sell) in rows)
        {
            var cells = Enumerable.Repeat("0", 15).ToArray();
            cells[0] = ccy; cells[1] = "本行買入"; cells[3] = buy.ToString(System.Globalization.CultureInfo.InvariantCulture);
            cells[11] = "本行賣出"; cells[13] = sell.ToString(System.Globalization.CultureInfo.InvariantCulture);
            sb.Append(string.Join(',', cells)).Append('\n');
        }
        return sb.ToString();
    }

    private Dictionary<string, Dictionary<string, string>> _keys = new();
    private readonly Dictionary<string, long> _ccy = new(), _rtype = new();

    private async Task Open()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(FeedTestPackages.App(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{FeedTestPackages.AppId}/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        foreach (var m in new[] { FeedTestPackages.Currency, FeedTestPackages.RateType, FeedTestPackages.Rate }) _keys[m] = await Keys(m);
        foreach (var (code, isBase) in new[] { ("TWD", true), ("USD", false), ("JPY", false) })
            _ccy[code] = await Create(FeedTestPackages.Currency, new() { ["code"] = code, ["isBase"] = isBase, ["rateUnit"] = 1, ["active"] = true });
        foreach (var code in new[] { "spot-buy", "spot-sell", "mid" })
            _rtype[code] = await Create(FeedTestPackages.RateType, new() { ["code"] = code });
        _handler.Csv = Csv(("USD", 31.80m, 31.90m));
    }

    private async Task<Dictionary<string, string>> Keys(string module) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);

    private async Task<long> Create(string module, Dictionary<string, object?> byLabel)
    {
        var values = byLabel.ToDictionary(kv => _keys[module][kv.Key], kv => kv.Value);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>匯率表全部記錄：(幣別代碼, 種類代碼, 日期) → (匯率, 修改者)。</summary>
    private async Task<Dictionary<(string, string, string), (decimal Rate, string By)>> Rates()
    {
        var k = _keys[FeedTestPackages.Rate];
        var ccy = _ccy.ToDictionary(kv => kv.Value, kv => kv.Key);
        var rtype = _rtype.ToDictionary(kv => kv.Value, kv => kv.Key);
        var list = await JsonOf(await _admin.GetAsync($"{Base}/modules/{FeedTestPackages.Rate}/records/paged?currentPage=1&pagesSize=200"));
        var result = new Dictionary<(string, string, string), (decimal, string)>();
        foreach (var r in list.GetProperty("items").EnumerateArray())
        {
            var full = await JsonOf(await _admin.GetAsync($"{Base}/records/{r.GetProperty("id").GetInt64()}"));
            var v = full.GetProperty("values");
            result[(ccy[RefId(v.GetProperty(k["currency"]))], rtype[RefId(v.GetProperty(k["rateType"]))], v.GetProperty(k["date"]).GetString()!)] =
                (v.GetProperty(k["rate"]).GetDecimal(), full.GetProperty("modifiedUserId").GetString()!);
        }
        return result;
    }

    private static long RefId(JsonElement v) => v.ValueKind == JsonValueKind.Number ? v.GetInt64()
        : v.ValueKind == JsonValueKind.Object ? v.GetProperty("id").GetInt64() : long.Parse(v.GetString()!);

    private async Task<JsonElement> RunNow(HttpClient? client = null)
    {
        var res = await (client ?? _admin).PostAsync($"{Feeds}/{FeedKey}/run", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<JsonElement> Listed(HttpClient? client = null) =>
        (await JsonOf(await (client ?? _admin).GetAsync(Feeds))).EnumerateArray().Single(f => f.GetProperty("key").GetString() == FeedKey);

    private async Task<List<JsonElement>> FeedNotices(string? user) =>
        (await JsonOf(await (user is null ? _admin : _app.AsUser(user)).GetAsync($"{Base}/notifications?take=50"))).GetProperty("items").EnumerateArray()
            .Where(n => n.GetProperty("kind").GetString() == "dataFeedFailed").ToList();

    private async Task Policy(string code, object value) =>
        (await _admin.PutAsJsonAsync($"{Base}/modules/{FeedTestPackages.Rate}/policies/{code}", new { value })).EnsureSuccessStatusCode();

    /// <summary>匯率模組只給 sales 讀取權（沒有編輯權）。</summary>
    private async Task GrantSalesRead()
    {
        var salesId = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{FeedTestPackages.Rate}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope = "all" } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private int _ticks;

    /// <summary>以真的排程器跑一輪 datafeeds（租約照常）；每輪往後推一小時，間隔不會擋住下一輪。</summary>
    private async Task Tick()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddHours(++_ticks));
        var runner = SchedulerTestKit.Runner(_app, clock, [_app.Services.GetServices<IScheduledJob>().Single(j => j.Key == "datafeeds")]);
        await runner.EnsureJobsAsync(CancellationToken.None);
        await runner.TickAsync(CancellationToken.None);
    }

    // ---- T-CY14 寫入與不覆蓋人工 ----

    [Fact]
    public async Task TCY14_WritesSpotAndMid_KeepsManualRow_UpdatesOwnRowsNextTime()
    {
        await Open();
        await Create(FeedTestPackages.Rate, new() { ["currency"] = _ccy["USD"], ["rateType"] = _rtype["spot-buy"], ["date"] = "2026-12-04", ["rate"] = 31.70m });

        var first = await RunNow();
        first.GetProperty("result").GetString().Should().Be("succeeded");
        first.GetProperty("written").GetInt32().Should().Be(2);
        first.GetProperty("skipped").GetInt32().Should().Be(1);
        first.GetProperty("skipReasons")[0].GetString().Should().Be("「USD／spot-buy／2026-12-04」是人工輸入或改過的，不覆蓋");
        _handler.Urls.Should().ContainSingle().Which.Should().Be(BotFxProvider.BaseUrl + "2026-12-04");

        var rates = await Rates();
        rates[("USD", "spot-buy", "2026-12-04")].Rate.Should().Be(31.70m);
        rates[("USD", "spot-buy", "2026-12-04")].By.Should().NotStartWith("feed:");
        rates[("USD", "spot-sell", "2026-12-04")].Rate.Should().Be(31.90m);
        rates[("USD", "mid", "2026-12-04")].Rate.Should().Be(31.85m);   // （31.80＋31.90）÷ 2，來源的值，不拿人工那筆算
        rates[("USD", "mid", "2026-12-04")].By.Should().StartWith("feed:");

        // 第二次：自動寫的兩筆更新成新值，人工那筆不動；沒變的不算寫入
        _handler.Csv = Csv(("USD", 31.80m, 31.96m));
        var second = await RunNow();
        second.GetProperty("written").GetInt32().Should().Be(2);
        rates = await Rates();
        rates[("USD", "spot-sell", "2026-12-04")].Rate.Should().Be(31.96m);
        rates[("USD", "mid", "2026-12-04")].Rate.Should().Be(31.88m);
        rates[("USD", "spot-buy", "2026-12-04")].Rate.Should().Be(31.70m);
        rates.Should().HaveCount(3);
        (await RunNow()).GetProperty("written").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task UnknownCurrency_IsSkippedWithReason_OthersWritten()
    {
        await Open();
        _handler.Csv = Csv(("USD", 31.80m, 31.90m), ("GBP", 40m, 41m));
        var run = await RunNow();
        run.GetProperty("written").GetInt32().Should().Be(3);
        run.GetProperty("skipReasons").EnumerateArray().Select(r => r.GetString()).Should().Contain("ccy找不到「GBP」，略過").And.HaveCount(3);
    }

    [Fact]
    public async Task RowRejectedByRecordRules_IsSkipped_NotWholeBatch()
    {
        await Open();
        // 匯率欄位位數 6：來源回 7 位小數的即期買入，照欄位驗證（ScaleExceeded）擋下，只略過那一列
        _handler.Csv = Csv(("USD", 31.8000001m, 31.9m));
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("succeeded");
        run.GetProperty("written").GetInt32().Should().Be(2);
        run.GetProperty("skipReasons")[0].GetString().Should().StartWith("「USD／spot-buy／2026-12-04」寫入被擋：");
    }

    // ---- T-CY15 失敗與通知 ----

    [Fact]
    public async Task TCY15_FetchFails_NothingWritten_EditorsNotified_ReadersNot()
    {
        await Open();
        await GrantSalesRead();
        _handler.Fail = true;
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("failed");
        run.GetProperty("error").GetString().Should().StartWith("抓取或解析失敗，未寫入：");
        run.GetProperty("consecutiveFailures").GetInt32().Should().Be(1);
        (await Rates()).Should().BeEmpty();

        var notices = await FeedNotices(null);
        notices.Should().ContainSingle();
        notices[0].GetProperty("title").GetString().Should().Be("rate的自動更新已連續失敗 1 次");
        notices[0].GetProperty("link").GetString().Should().Be("/system/data-feeds");
        notices[0].GetProperty("lines")[0].GetString().Should().StartWith("抓取或解析失敗");
        (await FeedNotices("sales01")).Should().BeEmpty();

        // 讀者看得到清單但不能立即執行
        (await Listed(_sales)).GetProperty("canRun").GetBoolean().Should().BeFalse();
        (await _sales.PostAsync($"{Feeds}/{FeedKey}/run", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Listed()).GetProperty("canRun").GetBoolean().Should().BeTrue();

        // 第二次失敗不重複通知（達到政策次數時通知一次）；成功後歸零
        await RunNow();
        (await FeedNotices(null)).Should().ContainSingle();
        _handler.Fail = false;
        (await RunNow()).GetProperty("consecutiveFailures").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task TCY15_BaseNotTwd_NotWritten_Notified()
    {
        await Open();
        var k = _keys[FeedTestPackages.Currency];
        foreach (var (code, isBase) in new[] { ("TWD", false), ("USD", true) })
        {
            var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{_ccy[code]}"));
            (await _admin.PutAsJsonAsync($"{Base}/records/{_ccy[code]}", new
            {
                rowVersion = current.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?> { [k["isBase"]] = isBase }
            })).EnsureSuccessStatusCode();
        }
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("failed");
        run.GetProperty("error").GetString().Should().Be("來源只提供TWD匯率，本位幣是USD，未寫入");
        (await Rates()).Should().BeEmpty();
        (await FeedNotices(null)).Should().ContainSingle();
    }

    [Fact]
    public async Task TCY15_AppClosed_Skipped_NotAFailure_NoNotice()
    {
        await Open();
        await Policy("dataFeed.enabled", true);
        (await _admin.PostAsJsonAsync($"{Apps}/{FeedTestPackages.AppId}/close", new { cascade = false })).EnsureSuccessStatusCode();
        // 關閉的模組不能寫：「立即執行」不提供（403），排程照常醒來、記略過
        (await _admin.PostAsync($"{Feeds}/{FeedKey}/run", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await Tick();
        var listed = await Listed();
        listed.GetProperty("result").GetString().Should().Be("skipped");
        listed.GetProperty("canRun").GetBoolean().Should().BeFalse();
        listed.GetProperty("consecutiveFailures").GetInt32().Should().Be(0);
        listed.GetProperty("skipReasons")[0].GetString().Should().Be("rate目前關閉，略過");
        _handler.Urls.Should().BeEmpty();
        (await FeedNotices(null)).Should().BeEmpty();
    }

    [Fact]
    public async Task NotifyAfterFailures_Policy_DelaysTheNotice()
    {
        await Open();
        await Policy("dataFeed.notifyAfterFailures", 2);
        _handler.Fail = true;
        await RunNow();
        (await FeedNotices(null)).Should().BeEmpty();
        await RunNow();
        (await FeedNotices(null)).Should().ContainSingle().Which.GetProperty("title").GetString().Should().Contain("2 次");
    }

    // ---- T-CY16 政策 ----

    [Fact]
    public async Task TCY16_Disabled_DoesNotRun_Enabled_RunsOncePerDayAfterRunHour()
    {
        await Open();
        _app.Clock.Fixed = new DateTime(2026, 12, 5, 11, 0, 0);
        await Tick();
        _handler.Urls.Should().BeEmpty("出廠關閉");
        (await Listed()).GetProperty("enabled").GetBoolean().Should().BeFalse();

        await Policy("dataFeed.enabled", true);
        await Policy("dataFeed.runHour", 12);
        await Tick();
        _handler.Urls.Should().BeEmpty("還沒到 12 點");

        _app.Clock.Fixed = new DateTime(2026, 12, 5, 12, 5, 0);
        await Tick();
        _handler.Urls.Should().ContainSingle();
        (await Rates()).Should().HaveCount(3);
        await Tick();
        _handler.Urls.Should().ContainSingle("同一天不重複執行");

        // 隔天再跑一次（previousClose 抓 12/05）
        _app.Clock.Fixed = new DateTime(2026, 12, 6, 12, 5, 0);
        await Tick();
        _handler.Urls.Should().HaveCount(2).And.EndWith(BotFxProvider.BaseUrl + "2026-12-05");
    }

    [Fact]
    public async Task Pick_Current_FetchesToday()
    {
        await Open();
        await Policy("dataFeed.pick", "current");
        await RunNow();
        _handler.Urls.Should().ContainSingle().Which.Should().Be(BotFxProvider.BaseUrl + "day");
        (await Rates()).Keys.Should().OnlyContain(k => k.Item3 == "2026-12-05");
    }

    [Fact]
    public async Task UnknownFeed_404_AndHiddenModule_ListsNothing()
    {
        await Open();
        (await _admin.PostAsync($"{Feeds}/nope.nope/run", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await JsonOf(await _sales.GetAsync(Feeds))).EnumerateArray().Should().BeEmpty();
        (await _sales.PostAsync($"{Feeds}/{FeedKey}/run", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Export_KeepsFeedsAsDeclared()
    {
        await Open();
        var package = await JsonOf(await _admin.GetAsync($"{Apps}/{FeedTestPackages.AppId}/export"));
        package.GetProperty("formatVersion").GetInt32().Should().Be(23);
        var feed = package.GetProperty("feeds").EnumerateArray().Single();
        feed.GetProperty("code").GetString().Should().Be(FeedTestPackages.FeedKey);
        feed.GetProperty("provider").GetString().Should().Be("bot-fx");
        feed.GetProperty("map").GetProperty("rate").GetProperty("multiply").GetString().Should().Be("ccy.rateUnit");
        feed.GetProperty("base").GetProperty("flagged").GetString().Should().Be("ccy.isBase");
    }

    [Fact]
    public void BotFxParse_SkipsZeroQuotes_RejectsBrokenFormat()
    {
        var rows = BotFxProvider.Parse(Csv(("USD", 31.8m, 31.9m), ("JPY", 0m, 0.2m)), new DateOnly(2026, 12, 4));
        rows.Select(r => $"{r["currency"]}/{r["rateType"]}={r["rate"]}").Should().Equal("USD/spot-buy=31.8", "USD/spot-sell=31.9", "USD/mid=31.85", "JPY/spot-sell=0.2");
        rows.Should().OnlyContain(r => r["date"] == "2026-12-04");
        var act = () => BotFxProvider.Parse("幣別\nUSD,1,2\n", new DateOnly(2026, 12, 4));
        act.Should().Throw<FormatException>();
    }
}
