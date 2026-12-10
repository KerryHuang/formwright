using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Entities.Dynamic;
using Json.Schema;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 匿名回報的組裝（O3 設計 §7.2，白名單寫死）：只放契約 <c>fw.telemetry.v1</c> 列的欄位，任何欄位不合格式就換成安全值或丟掉，
/// 不送正規化訊息、模組代碼、規則、樣本。送出前再用同一份 JSON schema（<c>shared/ops-center/</c>，內嵌）驗一次。
/// </summary>
public static partial class TelemetryPayload
{
    /// <summary>每份最多幾件、body 上限（技術限制，§17）。</summary>
    public const int MaxItems = 20, MaxBytes = 16 * 1024;

    public const string Schema = "fw.telemetry.v1";

    /// <summary>組好的一份回報：原文、件數、最後放進去那件的游標（成功後水位推進到這裡，審查 M2）。</summary>
    public sealed record Built(string Json, int Count, TelemetryCursor Through);

    public sealed record Product(string InstallationId, string? Label, string Version, string Commit, string Database, string Os, bool Container);

    /// <summary>
    /// 從舊到新取事件組成一份；超過 <see cref="MaxBytes"/> 就從最新的一件開始少放，其餘下一輪。沒有可送的事件回 null。
    /// <paramref name="incidents"/> 應已依 <c>LastSeenUtc</c>、<c>Id</c> 由舊到新排好（<c>ListTelemetryCandidatesAsync</c>）。
    /// <paramref name="isProductRoute"/>：路由是不是已登記的產品樣板（<see cref="IProductRouteCatalog"/>），不是就送 null。
    /// </summary>
    public static Built? Build(Product p, IReadOnlyList<OpsIncident> incidents, Func<IncidentSource, string, bool> isProductRoute)
    {
        var items = incidents.Take(MaxItems).Select(i => (Incident: i, Item: Item(i, isProductRoute))).Where(x => x.Item is not null).ToList();
        while (items.Count > 0)
        {
            var json = JsonSerializer.Serialize(new
            {
                schema = Schema,
                installationId = p.InstallationId,
                label = p.Label is "demo" or "dev" or "test" ? p.Label : null,
                product = new { version = VersionOr(p.Version), commit = CommitPattern().IsMatch(p.Commit) ? p.Commit : "unknown" },
                runtime = new { database = p.Database is "postgres" ? "postgres" : "sqlite", os = p.Os, container = p.Container },
                items = items.Select(x => x.Item).ToList(),
            });
            if (System.Text.Encoding.UTF8.GetByteCount(json) <= MaxBytes)
                return new Built(json, items.Count, TelemetryCursor.Of(items[^1].Incident));
            items.RemoveAt(items.Count - 1);
        }
        return null;
    }

    /// <summary>一件事件的回報內容；不是伺服器或前端的產品缺陷回 null（不送）。</summary>
    private static object? Item(OpsIncident i, Func<IncidentSource, string, bool> isProductRoute)
    {
        if (i.Category != IncidentCategory.Defect || i.Source is not (IncidentSource.Server or IncidentSource.Client)) return null;
        if (!FingerprintPattern().IsMatch(i.Fingerprint)) return null;
        var p = IncidentTitles.FromJson(i.TitleParamsJson);
        var name = p is not null && p.TryGetValue(i.Source == IncidentSource.Server ? "exceptionType" : "errorName", out var v) ? v as string : null;
        return new
        {
            fingerprint = i.Fingerprint,
            fingerprintVersion = Math.Clamp(i.FingerprintVersion, 1, 1000),
            source = i.Source == IncidentSource.Server ? "server" : "client",
            exceptionType = name is not null && ExceptionTypePattern().IsMatch(name) ? name : "Error",
            titleKey = i.Source == IncidentSource.Server ? IncidentTitles.ServerError : IncidentTitles.ClientError,
            route = i.Route is { } route && RoutePattern().IsMatch(route) && isProductRoute(i.Source, route) ? route : null,
            frames = Frames(i.Frames, i.Source),
            count = Math.Max(1, i.OccurrenceCount),
            firstSeenHour = Hour(i.FirstSeenUtc),
            lastSeenHour = Hour(i.LastSeenUtc),
            firstVersion = VersionOr(i.FirstVersion),
            lastVersion = VersionOr(i.LastVersion),
        };
    }

    /// <summary>
    /// 事件的呼叫框 JSON；讀不到或不是產品程式碼格式的框丟掉（O3 之前開的事件沒有框，送空陣列）。
    /// 伺服器只收 <c>DynamicModules.</c> 開頭的「命名空間.類別.方法」；前端只收「?@產品打包資產.js」（審查 M1：函式名稱不送）。
    /// </summary>
    private static List<string> Frames(string? json, IncidentSource source)
    {
        if (string.IsNullOrEmpty(json)) return [];
        var pattern = source == IncidentSource.Server ? ServerFramePattern() : ClientFramePattern();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json)?.Where(f => f is { Length: <= 200 } && pattern.IsMatch(f)).Take(3).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>截到整點（UTC），降低用時間對出是誰的可能。</summary>
    private static string Hour(DateTime utc) =>
        new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH':00:00Z'", CultureInfo.InvariantCulture);

    private static string VersionOr(string? v) => v is not null && VersionPattern().IsMatch(v) ? v : "unknown";

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex FingerprintPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.]{0,199}\z")]
    private static partial Regex ExceptionTypePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.:{}/-]{1,200}\z")]
    private static partial Regex RoutePattern();

    [GeneratedRegex(@"^DynamicModules(\.[A-Za-z_$<>][A-Za-z0-9_$<>]*)+\z")]
    private static partial Regex ServerFramePattern();

    [GeneratedRegex(@"^\?@[A-Za-z0-9_-][A-Za-z0-9_.-]{0,99}\.m?js\z")]
    private static partial Regex ClientFramePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+-]{0,49}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9]{1,64}\z")]
    private static partial Regex CommitPattern();
}

/// <summary>
/// 契約驗證（O3-AC33）：<c>shared/ops-center/</c> 的 JSON schema 內嵌進 Application，產品送出前與讀回應時都用同一份。
/// 不合格回第一個錯誤的欄位路徑（JSON Pointer；根本身是空字串）。
/// </summary>
public static class OpsCenterSchemas
{
    internal static readonly JsonSchema Telemetry = Load("ops-center/telemetry.v1.schema.json");
    internal static readonly JsonSchema Releases = Load("ops-center/releases.v1.schema.json");
    internal static readonly JsonSchema Push = Load("ops-center/push.v1.schema.json");

    /// <summary>匿名回報原文是否合 <c>fw.telemetry.v1</c>：合格回 null，否則回第一個錯誤的欄位路徑。</summary>
    public static string? TelemetryError(string json) => FirstError(Telemetry, json);

    /// <summary>版本清單原文是否合 <c>fw.releases.v1</c>：合格回 null，否則回第一個錯誤的欄位路徑。</summary>
    public static string? ReleasesError(string json) => FirstError(Releases, json);

    /// <summary>事件快照原文是否合 <c>fw.push.v1</c>（o3c）：合格回 null，否則回第一個錯誤的欄位路徑。</summary>
    public static string? PushError(string json) => FirstError(Push, json);

    /// <summary>
    /// 快照 <c>titleParams</c> 允許的鍵、型別與整數範圍（單一來源是 push schema 本身，不在 C# 另列一份）。
    /// 範圍外的整數不送（review r2：只看型別時，超出範圍的值會讓整份快照本機驗不過、每輪都送不出去）。
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, PushParamRule> PushTitleParams = LoadPushTitleParams();

    /// <summary>一個標題參數的規則：整數才有範圍；字串一律套契約的同一個 pattern。</summary>
    internal sealed record PushParamRule(bool IsInteger, long Minimum, long Maximum);

    /// <summary>推送 body 的上限（UTF-8 位元組；單一來源 <c>shared/ops-center/limits.json</c>，維運中心讀同一份，§5.3、§17）。</summary>
    public static readonly int PushMaxBytes = JsonNode.Parse(Text("ops-center/limits.json"))!["pushMaxBytes"]!.GetValue<int>();

    private static IReadOnlyDictionary<string, PushParamRule> LoadPushTitleParams()
    {
        var node = JsonNode.Parse(Text("ops-center/push.v1.schema.json"))!;
        var props = node["properties"]!["open"]!["items"]!["properties"]!["titleParams"]!["properties"]!.AsObject();
        return props.ToDictionary(p => p.Key, p => p.Value!["type"]!.GetValue<string>() == "integer"
            ? new PushParamRule(true, p.Value!["minimum"]!.GetValue<long>(), p.Value!["maximum"]!.GetValue<long>())
            : new PushParamRule(false, 0, 0), StringComparer.Ordinal);
    }

    /// <summary>
    /// 合格回 null，否則回第一個錯誤的欄位路徑。同一個 schema 物件逐一驗證：JsonSchema.Net 7 的 schema 第一次驗證時才建內部結構，
    /// 並行驗證會漏判（實測：缺必填欄位的快照被判合格）。
    /// </summary>
    internal static string? FirstError(JsonSchema schema, JsonNode? node)
    {
        EvaluationResults result;
        lock (schema) result = schema.Evaluate(node, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid) return null;
        var failed = result.Details.Where(d => d.HasErrors).Select(d => d.InstanceLocation.ToString())
            .OrderByDescending(l => l.Length).FirstOrDefault();
        return failed ?? "";
    }

    /// <summary>原文是不是合法 JSON 且合格；不是 JSON 回 <c>""</c>（根）。</summary>
    internal static string? FirstError(JsonSchema schema, string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return "";
        }
        return FirstError(schema, node);
    }

    private static JsonSchema Load(string name) => JsonSchema.FromText(Text(name));

    private static string Text(string name)
    {
        using var stream = typeof(OpsCenterSchemas).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"找不到內嵌資源 {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
