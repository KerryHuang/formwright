namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>這次要抓哪一份資料：Pick 是政策 dataFeed.pick 的值（previousClose、current），Today 是營運時區的今天。</summary>
public sealed record DataFeedFetch(string Pick, DateOnly Today);

/// <summary>
/// 外部資料來源的來源外掛（tx1a §7.1，同 IReferenceProvider 的登錄方式）：回傳一批列，每列是「來源欄位名 → 文字值」
/// （數字用不變文化的十進位、日期 yyyy-MM-dd）。抓取或解析失敗一律丟例外，由執行器整批不寫入。
/// </summary>
public interface IDataFeedProvider
{
    string Key { get; }

    /// <summary>來源報價所用的本位幣代碼（例：臺灣銀行只提供新台幣）；與本位幣無關的來源是 null。</summary>
    string? QuoteBase { get; }

    Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> FetchAsync(DataFeedFetch fetch, CancellationToken ct);
}

/// <summary>
/// 來源清單（技術清單，可寫死）：代號與輸出欄位。套件驗證器是靜態的，靠這份清單檢查 feeds[].provider 與 map 的來源欄位；
/// 實際的外掛由 DI 登錄（<see cref="DataFeedProviderRegistry"/>），兩邊一致由測試守住。
/// </summary>
public static class DataFeedProviderCatalog
{
    /// <summary>臺灣銀行牌告匯率：幣別代碼、匯率種類代碼（spot-buy、spot-sell、mid）、日期、匯率（每 1 單位外幣折合新台幣）。</summary>
    public const string BotFx = "bot-fx";

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Outputs { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        [BotFx] = ["currency", "rateType", "date", "rate"],
    };

    /// <summary>只提供某一種本位幣報價的來源（與外掛的 <see cref="IDataFeedProvider.QuoteBase"/> 一致，測試守住）：宣告這種來源時 feeds[].base 必填。</summary>
    public static IReadOnlyDictionary<string, string> QuoteBases { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [BotFx] = "TWD",
    };
}

/// <summary>來源回應不是資料（例如網站回了機器人驗證的 HTML 頁）：執行器記 DataFeedNotData，整批不寫。</summary>
public sealed class DataFeedNotDataException(string detail) : Exception(detail);

public sealed class DataFeedProviderRegistry(IEnumerable<IDataFeedProvider> providers)
{
    private readonly IReadOnlyList<IDataFeedProvider> _all = providers.ToList();

    public IReadOnlyList<IDataFeedProvider> All => _all;

    public IDataFeedProvider? Get(string key) => _all.FirstOrDefault(p => p.Key == key);
}
