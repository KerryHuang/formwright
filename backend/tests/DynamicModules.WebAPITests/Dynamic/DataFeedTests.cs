using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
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

    /// <summary>
    /// 假的牌告來源：回 <see cref="Csv"/>；<see cref="Fail"/> 回 500、<see cref="Html"/> 回 200 的機器人驗證頁、<see cref="Timeout"/> 丟 HttpClient 逾時的例外；
    /// <see cref="Gate"/> 有設時等它放行才回應（測並行）。記下被請求的網址。
    /// </summary>
    private sealed class FakeFeedHandler : HttpMessageHandler
    {
        public string Csv { get; set; } = "";
        public bool Fail { get; set; }
        public bool Html { get; set; }
        public bool Timeout { get; set; }
        public TaskCompletionSource? Gate { get; set; }
        public List<string> Urls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Urls) Urls.Add(request.RequestUri!.ToString());
            if (Gate is { } gate) await gate.Task;
            if (Timeout) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException());
            if (Html)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<!DOCTYPE html><html><head><title>Challenge Validation</title></head><body></body></html>", Encoding.UTF8, "text/html"),
                };
            return Fail
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Csv, Encoding.UTF8, "text/csv") };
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
        // 即期買入 16 位有效數字：照欄位驗證（DigitsExceeded）擋下，只略過那一列（中價也跟著超過）；即期賣出照寫
        _handler.Csv = Csv(("USD", 1234567890123456m, 31.9m));
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("succeeded");
        run.GetProperty("written").GetInt32().Should().Be(1);
        run.GetProperty("skipReasons")[0].GetString().Should().StartWith("「USD／spot-buy／2026-12-04」寫入被擋：");
    }

    /// <summary>
    /// VG-48（vg1 §5.1）：略過原因在讀取時依讀者分級。系統管理員看完整原因；全範圍而且看得到全部用到欄位的人只看到哪一列；
    /// 有一個欄位看不到、讀不到查找的模組、或範圍受限時只有通用句。存著的原因不變，所以舊資料一樣。
    /// </summary>
    [Fact]
    public async Task VG48_SkipReasons_AreGradedByTheReader()
    {
        const string generic = "有資料沒有寫入，你的權限看不到細節";
        await Open();
        _handler.Csv = Csv(("USD", 1234567890123456m, 31.9m));
        await RunNow();
        async Task<List<string>> ReasonsAsync(HttpClient? client) =>
            (await Listed(client)).GetProperty("skipReasons").EnumerateArray().Select(r => r.GetString()!).ToList();
        var full = await ReasonsAsync(null);
        full.Should().NotBeEmpty();
        full[0].Should().StartWith("「USD／spot-buy／2026-12-04」寫入被擋：");

        await GrantSalesRead();
        (await ReasonsAsync(_sales)).Should().Equal([generic], "讀不到查找的模組（幣別、匯率種類）");

        foreach (var m in new[] { FeedTestPackages.Currency, FeedTestPackages.RateType }) await GrantSalesReadAsync(m);
        var graded = await ReasonsAsync(_sales);
        graded.Should().HaveCount(full.Count);
        graded[0].Should().Be("「USD／spot-buy／2026-12-04」沒有寫入");
        string.Concat(graded).Should().NotContain("寫入被擋");

        var rate = long.Parse(_keys[FeedTestPackages.Rate]["rate"][2..]);
        await GrantSalesReadAsync(FeedTestPackages.Rate, hidden: rate);
        (await ReasonsAsync(_sales)).Should().Equal(generic);
        await GrantSalesReadAsync(FeedTestPackages.Rate);
        await GrantSalesReadAsync(FeedTestPackages.Currency, hidden: long.Parse(_keys[FeedTestPackages.Currency]["rateUnit"][2..]));
        (await ReasonsAsync(_sales)).Should().Equal([generic], "換算用的欄位看不到");
        await GrantSalesReadAsync(FeedTestPackages.Currency);
        await GrantSalesReadAsync(FeedTestPackages.Rate, scope: "own");
        (await ReasonsAsync(_sales)).Should().Equal([generic], "範圍受限");
        (await ReasonsAsync(null)).Should().Equal(full, "系統管理員不受影響");
    }

    private async Task GrantSalesReadAsync(string module, string scope = "all", long? hidden = null)
    {
        var salesId = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(), fields = hidden is null ? Array.Empty<object>() : [new { fieldId = hidden, groupId = salesId, access = "hidden" }], options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    // ---- gr1 P1-01：狀態的可修改群組也管自動更新 ----

    /// <summary>
    /// 匯率模組加上狀態流程，起始狀態「開放」只有 sales-manager 能改。自動更新的身分（feed:…）不是使用者、解析不到權限輸入，
    /// 新增照常（新增不看狀態清單），之後的修改一律拒絕（fail closed），原因寫進執行結果的略過原因。
    /// </summary>
    private async Task LockRatesByState()
    {
        var status = await AddField(_admin, FeedTestPackages.Rate, "enum");
        async Task<long> Option(string label) =>
            (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
                new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        var open = await Option("開放");
        var done = await Option("結束");
        var manager = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales-manager").GetProperty("id").GetInt64();
        var saved = await _admin.PutAsJsonAsync($"{Base}/modules/{FeedTestPackages.Rate}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = open,
            states = new object[] { new { optionId = open, editGroupIds = new[] { manager } }, new { optionId = done } },
            transitions = new[] { new { from = open, to = done, groupIds = Array.Empty<long>() } }
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
    }

    private const string StateLockedReason = "「USD／spot-sell／2026-12-04」寫入被擋：這筆記錄目前的狀態只有指定的群組能修改，自動更新不會改它";

    [Fact]
    public async Task GR1_ManualRun_DoesNotUpdateRecordsInAStateWithEditGroups()
    {
        await Open();
        await LockRatesByState();
        (await RunNow()).GetProperty("written").GetInt32().Should().Be(3, "新增不受狀態清單限制");

        _handler.Csv = Csv(("USD", 31.80m, 31.96m));
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("succeeded");
        run.GetProperty("written").GetInt32().Should().Be(0);
        run.GetProperty("skipReasons").EnumerateArray().Select(r => r.GetString()).Should().Contain(StateLockedReason);
        (await Rates())[("USD", "spot-sell", "2026-12-04")].Rate.Should().Be(31.90m);
    }

    [Fact]
    public async Task GR1_ScheduledRun_DoesNotUpdateRecordsInAStateWithEditGroups()
    {
        await Open();
        await LockRatesByState();
        (await RunNow()).GetProperty("written").GetInt32().Should().Be(3);

        _handler.Csv = Csv(("USD", 31.80m, 31.96m));
        await Policy("dataFeed.enabled", true);
        await Policy("dataFeed.runHour", 10);
        await Tick();
        _handler.Urls.Should().HaveCount(2, "排程那一輪有跑");
        var listed = await Listed();
        listed.GetProperty("written").GetInt32().Should().Be(0);
        listed.GetProperty("skipReasons").EnumerateArray().Select(r => r.GetString()).Should().Contain(StateLockedReason);
        (await Rates())[("USD", "spot-sell", "2026-12-04")].Rate.Should().Be(31.90m);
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

        // 門檻 1：之後每次失敗都再通知（門檻的倍數，不會整段錯過）；成功後歸零
        await RunNow();
        (await FeedNotices(null)).Should().HaveCount(2);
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
        await RunNow();
        (await FeedNotices(null)).Should().ContainSingle("第 3 次不是門檻的倍數");
        await RunNow();
        (await FeedNotices(null)).Should().HaveCount(2).And.Contain(n => n.GetProperty("title").GetString()!.Contains("4 次"));
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, 5, true)]
    [InlineData(3, 2, false)]
    [InlineData(3, 3, true)]
    [InlineData(3, 4, false)]
    [InlineData(3, 6, true)]
    [InlineData(0, 3, false)]
    public void ShouldNotify_AtThresholdAndEachMultiple(int threshold, int failures, bool expected) =>
        Application.Dynamic.DataFeedService.DataFeedRunner.ShouldNotify(failures, threshold).Should().Be(expected);

    // ---- 審查修正：逾時、非資料回應、本位幣未宣告、並行、乘數 ----

    [Fact]
    public async Task Timeout_IsAFailure_Counted_Notified_AndTheDayIsMarked()
    {
        await Open();
        await Policy("dataFeed.enabled", true);
        _handler.Timeout = true;
        await Tick();
        var listed = await Listed();
        listed.GetProperty("result").GetString().Should().Be("failed");
        listed.GetProperty("error").GetString().Should().StartWith("抓取或解析失敗，未寫入：");
        listed.GetProperty("consecutiveFailures").GetInt32().Should().Be(1);
        (await FeedNotices(null)).Should().ContainSingle();
        var fetched = _handler.Urls.Count;
        await Tick();
        _handler.Urls.Should().HaveCount(fetched, "逾時也算今天跑過，不在同一天反覆打外部網站");
    }

    [Fact]
    public async Task HtmlChallengePage_IsNotData_Fails_NothingWritten()
    {
        await Open();
        _handler.Html = true;
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("failed");
        run.GetProperty("error").GetString().Should().Be("來源網站回傳的不是匯率資料（可能被網站的機器人驗證擋下），未寫入");
        _handler.Urls.Should().ContainSingle("驗證頁不往前找別的日期");
        (await Rates()).Should().BeEmpty();
        (await FeedNotices(null)).Should().ContainSingle();
    }

    [Fact]
    public async Task CsvBodyStartingWithMarkup_IsNotData_EvenWithCsvContentType()
    {
        await Open();
        _handler.Csv = "<html><body>Challenge Validation</body></html>";
        (await RunNow()).GetProperty("error").GetString().Should().StartWith("來源網站回傳的不是匯率資料");
    }

    [Fact]
    public async Task BaseNotDeclared_ForAQuoteBaseSource_FailsClosed()
    {
        await Open();
        // 驗證器擋住了沒寫 base 的套件，這裡直接改存下的宣告，模擬舊資料或手改資料庫
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>();
            var app = db.Set<DynamicModules.Domain.Entities.Dynamic.App>().Single(a => a.Key == FeedTestPackages.AppId);
            var feeds = System.Text.Json.Nodes.JsonNode.Parse(app.FeedsJson!)!.AsArray();
            feeds[0]!.AsObject().Remove("base");
            app.FeedsJson = feeds.ToJsonString();
            await db.SaveChangesAsync();
        }
        var run = await RunNow();
        run.GetProperty("result").GetString().Should().Be("failed");
        run.GetProperty("error").GetString().Should().Be("來源只提供TWD匯率，但積木包沒有宣告本位幣在哪裡，未寫入");
        _handler.Urls.Should().BeEmpty();
        (await Rates()).Should().BeEmpty();
    }

    [Fact]
    public async Task ConcurrentRuns_AreSerialized_SecondGets409_NoDuplicateRecords()
    {
        await Open();
        _handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _admin.PostAsync($"{Feeds}/{FeedKey}/run", null);
        await SchedulerTestKit.Until(() => { lock (_handler.Urls) return _handler.Urls.Count == 1; });

        var second = await _admin.PostAsync($"{Feeds}/{FeedKey}/run", null);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await second.Content.ReadAsStringAsync()).Should().Contain("正在執行中");
        await Policy("dataFeed.enabled", true);
        await Tick();   // 排程同樣讓開：不抓、不記今天已跑
        lock (_handler.Urls) _handler.Urls.Should().HaveCount(1);

        _handler.Gate.SetResult();
        (await first).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Rates()).Should().HaveCount(3);
        await Tick();   // 鎖放掉之後排程照常跑，key 相同只更新、不重複新增
        (await Rates()).Should().HaveCount(3);
        _handler.Urls.Should().HaveCount(2);
    }

    [Fact]
    public async Task RateUnitZero_IsSkipped_NotWrittenAsZero_AndMultipliedRateIsRoundedToTheFieldScale()
    {
        await Open();
        var k = _keys[FeedTestPackages.Currency];
        async Task SetUnit(string code, int unit)
        {
            var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{_ccy[code]}"));
            (await _admin.PutAsJsonAsync($"{Base}/records/{_ccy[code]}", new
            {
                rowVersion = current.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?> { [k["rateUnit"]] = unit }
            })).EnsureSuccessStatusCode();
        }
        await SetUnit("USD", 0);
        var run = await RunNow();
        run.GetProperty("written").GetInt32().Should().Be(0);
        run.GetProperty("skipReasons").EnumerateArray().Should().HaveCount(3)
            .And.OnlyContain(r => r.GetString()!.Contains("rateUnit沒有值"));

        // 3 × 31.8000001 ＝ 95.4000003（7 位）→ 依欄位位數 6 四捨五入成 95.4，不被位數擋下
        await SetUnit("USD", 3);
        _handler.Csv = Csv(("USD", 31.8000001m, 31.9m));
        run = await RunNow();
        run.GetProperty("written").GetInt32().Should().Be(3);
        (await Rates())[("USD", "spot-buy", "2026-12-04")].Rate.Should().Be(95.4m);
    }

    [Fact]
    public async Task DeletingTheApp_RemovesItsRunState()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(FeedTestPackages.App(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync($"{Apps}/packages/{FeedTestPackages.AppId}/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        await Policy("dataFeed.enabled", true);
        (await _admin.PostAsJsonAsync($"{Apps}/{FeedTestPackages.AppId}/close", new { cascade = false })).EnsureSuccessStatusCode();
        await Tick();
        async Task<int> Rows()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>()
                .Set<DynamicModules.Domain.Entities.Dynamic.DataFeedRun>().Count(r => r.FeedKey == FeedKey);
        }
        (await Rows()).Should().Be(1);
        var deleted = await _admin.DeleteAsync($"{Apps}/{FeedTestPackages.AppId}?purged=0");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
        (await Rows()).Should().Be(0);
    }

    [Fact]
    public void ProviderQuoteBase_MatchesTheCatalog()
    {
        var registry = _app.Services.GetRequiredService<Application.Dynamic.DataFeedService.DataFeedProviderRegistry>();
        foreach (var p in registry.All)
        {
            Application.Dynamic.DataFeedService.DataFeedProviderCatalog.Outputs.Should().ContainKey(p.Key);
            Application.Dynamic.DataFeedService.DataFeedProviderCatalog.QuoteBases.GetValueOrDefault(p.Key).Should().Be(p.QuoteBase);
        }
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

    /// <summary>txh 審查建議 3：清單頁的「修改者」欄看模組設定（schema 的 feedTarget），只有來源寫入的模組有，不看當頁資料。</summary>
    [Fact]
    public async Task Schema_FeedTarget_OnlyOnTheModuleTheFeedWrites()
    {
        await Open();
        async Task<bool> FeedTarget(string module) =>
            (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}/schema"))).TryGetProperty("feedTarget", out var v) && v.GetBoolean();
        (await FeedTarget(FeedTestPackages.Rate)).Should().BeTrue("匯率表由來源寫入，尚未執行過也一樣");
        (await FeedTarget(FeedTestPackages.Currency)).Should().BeFalse();
        (await FeedTarget(FeedTestPackages.RateType)).Should().BeFalse();
    }

    [Fact]
    public async Task Export_KeepsFeedsAsDeclared()
    {
        await Open();
        var package = await JsonOf(await _admin.GetAsync($"{Apps}/{FeedTestPackages.AppId}/export"));
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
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
