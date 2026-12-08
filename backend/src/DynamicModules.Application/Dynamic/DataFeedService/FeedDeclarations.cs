using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>feeds[].map 一筆的解讀：Value 是來源欄位名（省略時等於目標欄位代號）、Lookup 與 Multiply 是欄位參照。</summary>
public sealed record FeedMapping(string Value, string? Lookup, string? Multiply)
{
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal) { "value", "lookup", "multiply" };

    /// <summary>字串＝來源欄位名；物件只收 value、lookup、multiply 三個字串鍵。形狀不對回 null（驗證器報錯，執行期當成宣告損壞）。</summary>
    public static FeedMapping? Parse(string target, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) return element.GetString() is { Length: > 0 } s ? new FeedMapping(s, null, null) : null;
        if (element.ValueKind != JsonValueKind.Object) return null;
        string? value = target, lookup = null, multiply = null;
        foreach (var p in element.EnumerateObject())
        {
            if (!Keys.Contains(p.Name) || p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() is not { Length: > 0 } text) return null;
            switch (p.Name)
            {
                case "value": value = text; break;
                case "lookup": lookup = text; break;
                default: multiply = text; break;
            }
        }
        return new FeedMapping(value, lookup, multiply);
    }
}

/// <summary>「模組.欄位」或「套件 id/模組.欄位」；套件 id 有寫時必須是宣告它的套件自己。</summary>
public sealed record FeedFieldRef(string Module, string Field)
{
    public string Qualified => $"{Module}.{Field}";

    public static FeedFieldRef? Parse(string text, string ownAppId)
    {
        var slash = text.IndexOf('/');
        if (slash >= 0)
        {
            if (text[..slash] != ownAppId) return null;
            text = text[(slash + 1)..];
        }
        var dot = text.IndexOf('.');
        return dot <= 0 || dot == text.Length - 1 || text.IndexOf('.', dot + 1) >= 0 ? null : new FeedFieldRef(text[..dot], text[(dot + 1)..]);
    }
}

/// <summary>App.FeedsJson 的讀寫（同 IntegrationDeclarations）。</summary>
public static class FeedDeclarations
{
    public static List<AppFeed> Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<AppFeed>>(json, AppJson.StrictOptions) ?? [];

    public static string? ToJson(IReadOnlyCollection<AppFeed>? feeds) =>
        feeds is not { Count: > 0 } ? null : JsonSerializer.Serialize(feeds, AppJson.StrictOptions);
}
