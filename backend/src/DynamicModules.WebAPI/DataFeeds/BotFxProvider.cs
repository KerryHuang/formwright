using System.Globalization;
using DynamicModules.Application.Dynamic.DataFeedService;

namespace DynamicModules.WebAPI.DataFeeds;

/// <summary>
/// 臺灣銀行牌告匯率（tx1a §7.1、§7.2）：讀公開的 CSV 下載檔。每列第 1 欄幣別代碼、第 4 欄本行即期買入、第 14 欄本行即期賣出
/// （第 2、12 欄是「本行買入／本行賣出」字樣，中間是現金與遠期）。每個幣別輸出即期買入、即期賣出與中價＝（買入＋賣出）÷ 2 三列，
/// 匯率種類代碼 spot-buy、spot-sell、mid；買入或賣出是 0（沒有掛牌）的那一種不輸出，兩者缺一就沒有中價。
/// previousClose：從昨天往前找（最多 <see cref="LookBackDays"/> 天）第一個有資料的日期，記在那一天；current：抓當下的牌告，記在今天。
/// 網址與欄位位置依網站公開格式；網站改版時解析失敗，由執行器整批不寫入並通知。
/// </summary>
public sealed class BotFxProvider(IHttpClientFactory http) : IDataFeedProvider
{
    public const string HttpClientName = "datafeeds.bot-fx";
    public const string BaseUrl = "https://rate.bot.com.tw/xrt/flcsv/0/";
    public const int LookBackDays = 10;
    private const int CurrencyColumn = 0, SpotBuyColumn = 3, SpotSellColumn = 13;

    public string Key => DataFeedProviderCatalog.BotFx;

    public string? QuoteBase => "TWD";

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> FetchAsync(DataFeedFetch fetch, CancellationToken ct)
    {
        var client = http.CreateClient(HttpClientName);
        if (fetch.Pick == "current") return Parse(await client.GetStringAsync(BaseUrl + "day", ct), fetch.Today);
        for (var i = 1; i <= LookBackDays; i++)
        {
            var date = fetch.Today.AddDays(-i);
            var rows = Parse(await client.GetStringAsync(BaseUrl + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ct), date);
            if (rows.Count > 0) return rows;
        }
        throw new InvalidOperationException($"{LookBackDays} 天內沒有牌告資料");
    }

    /// <summary>解析一份 CSV；第一列是標題。格式不對（欄數不足、數字讀不出來）丟例外，不回部分結果。</summary>
    public static List<IReadOnlyDictionary<string, string>> Parse(string csv, DateOnly date)
    {
        var lines = csv.TrimStart('﻿').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<IReadOnlyDictionary<string, string>>();
        var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(',').Select(c => c.Trim().Trim('"').Trim()).ToArray();
            if (cells.Length <= SpotSellColumn) throw new FormatException($"牌告格式不對：只有 {cells.Length} 欄");
            var currency = cells[CurrencyColumn];
            if (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)) throw new FormatException($"牌告格式不對：幣別「{currency}」");
            var buy = Number(cells[SpotBuyColumn]);
            var sell = Number(cells[SpotSellColumn]);
            if (buy > 0) result.Add(Row(currency, "spot-buy", day, buy));
            if (sell > 0) result.Add(Row(currency, "spot-sell", day, sell));
            if (buy > 0 && sell > 0) result.Add(Row(currency, "mid", day, Math.Round((buy + sell) / 2, 6, MidpointRounding.AwayFromZero)));
        }
        return result;
    }

    private static decimal Number(string text) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d >= 0
            ? d : throw new FormatException($"牌告格式不對：數字「{text}」");

    private static Dictionary<string, string> Row(string currency, string rateType, string date, decimal rate) => new(StringComparer.Ordinal)
    {
        ["currency"] = currency, ["rateType"] = rateType, ["date"] = date, ["rate"] = rate.ToString(CultureInfo.InvariantCulture),
    };
}
