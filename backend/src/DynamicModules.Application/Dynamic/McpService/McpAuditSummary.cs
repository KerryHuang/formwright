using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Text;

namespace DynamicModules.Application.Dynamic.McpService;

/// <summary>
/// 工具呼叫稽核摘要的參數部分（mcp1a 計畫判斷 17）：保留結構與代碼、拿掉欄位值。純函式。
/// <c>filter</c> 條件樹每個節點只留 <c>field</c>、<c>op</c>、<c>fieldRef</c>，<c>value</c> 換成 <c>"…"</c>；<c>keyword</c> 只記長度；
/// 頂層 <c>confirmationCode</c> 拿掉。序列化後超過 <see cref="McpLimits.AuditArgsMax"/> 字時只留參數名稱，仍是合法 JSON；
/// strict 模式另外保留放得下的 <see cref="Kept"/>（目標 id 優先），事後才查得出動了哪一筆（#201）。
/// <para>
/// strict 模式（寫入、高風險、不存在的工具，mcp2a 判斷 15）逐參數去值：<c>values</c> 只留排序後的鍵；<c>details</c> 只留明細模組 key、
/// 每列有無 <c>id</c> 與鍵；<c>title</c>／<c>description</c>／<c>body</c>／<c>comment</c> 只記長度；<c>picks</c> 只留代碼與人數；
/// <c>dueDate</c>／<c>startDate</c> 只記有或清除；<c>notificationIds</c> 保留去重排序的數字（通知 id，事後查得出標了哪幾則；超過整份長度上限時也留著）；id、版本、代碼類參數（<see cref="Kept"/>）只有純量且不超過 <see cref="KeptMax"/> 字才存原值；
/// 其餘的鍵、型別不對的值一律只記型別與長度。
/// </para>
/// <para><c>definition</c>（mcp3c 整份定義）不分模式，只留模組代號、欄位數與規則數（mcp3 設計 §8）。</para>
/// <para>所有鍵名（頂層參數、<c>values</c>、明細模組與 <c>other</c>、<c>picks</c>、條件樹）都截到 <see cref="ClientMax"/> 字：鍵名是 AI 給的，可能夾帶值。</para>
/// </summary>
public static class McpAuditSummary
{
    /// <summary>client 名稱、版本與任務標籤的字數上限（不可信，只為辨識）。</summary>
    public const int ClientMax = 100;
    public const string Elided = "…";

    /// <summary>strict 模式下保留原值的參數（id、版本、代碼、旗標；不是自由文字）。</summary>
    public static readonly IReadOnlySet<string> Kept = new HashSet<string>(StringComparer.Ordinal)
    {
        "idempotencyKey", "recordId", "taskId", "parentTaskId", "instanceId", "assigneeUserId", "rowVersion", "status", "cascade", "to",
        "previewOnly", "moduleKey", "hostKey",
    };

    private const string NotificationIds = "notificationIds";

    /// <summary>截斷時依序優先保留的鍵：先是指得出目標的 id，再是新增類工具定位用的模組代碼與延伸對象。</summary>
    private static readonly string[] KeptFirst = ["recordId", "taskId", "parentTaskId", "instanceId", "moduleKey", "hostKey"];

    /// <summary>保留原值的字數上限（技術限制）：超過只記型別與長度。</summary>
    public const int KeptMax = 100;

    public static JsonNode Args(JsonElement args, bool strict = false)
    {
        if (args.ValueKind != JsonValueKind.Object) return new JsonObject { ["invalid"] = args.ValueKind.ToString() };
        var o = new JsonObject();
        foreach (var p in args.EnumerateObject())
        {
            if (p.Name == McpArguments.ConfirmationCodeKey) continue;
            // 鍵名是 AI 給的字串（可能夾帶值），一律截到 ClientMax（mcp2a 審查建議 3）
            o[Cut(p.Name)!] = p.Name switch
            {
                "filter" => Filter(p.Value),
                "keyword" => new JsonObject { ["length"] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()!.Length : 0 },
                // 整份定義（mcp3c，mcp3 設計 §8）：唯讀的預覽也一樣，只記模組代號、各模組欄位數與規則數，不留名稱與標籤
                "definition" => Definition(p.Value),
                _ when !strict => JsonNode.Parse(p.Value.GetRawText()),
                "values" => Keys(p.Value),
                "details" => Details(p.Value),
                "title" or "description" or "body" or "comment" => p.Value.ValueKind == JsonValueKind.String
                    ? new JsonObject { ["length"] = p.Value.GetString()!.Length } : TypeOnly(p.Value),
                "picks" => Picks(p.Value),
                NotificationIds => Ids(p.Value),
                "dueDate" or "startDate" => p.Value.ValueKind switch
                {
                    JsonValueKind.Null => "clear",
                    JsonValueKind.String => "set",
                    _ => TypeOnly(p.Value),
                },
                _ when Kept.Contains(p.Name) && IsShortScalar(p.Value) => JsonNode.Parse(p.Value.GetRawText()),
                _ => TypeOnly(p.Value),
            };
        }
        return o.ToJsonString().Length <= McpLimits.AuditArgsMax ? o : Truncated(o, strict);
    }

    /// <summary>
    /// 超過長度上限時的形式：<c>truncated</c>，strict 模式再逐一放進放得下的保留鍵（<see cref="KeptFirst"/> 在前；值照未截斷時的樣子），
    /// 最後參數名稱清單放得下才附。AI 多帶參數或正常的大量明細都會走到這裡，目標 id 不能跟著消失（#201）。
    /// </summary>
    private static JsonObject Truncated(JsonObject o, bool strict)
    {
        var result = new JsonObject { ["truncated"] = true };
        if (strict)
        {
            foreach (var name in KeptFirst.Concat(Kept.Except(KeptFirst).Order(StringComparer.Ordinal)))
                if (o.TryGetPropertyValue(name, out var v)) AddIfFits(result, name, v?.DeepClone());
        }
        AddIfFits(result, "keys", new JsonArray([.. o.Select(kv => (JsonNode?)kv.Key)]));
        // 通知 id 是這次動到哪些資料的唯一紀錄（多則時目標 id 是空的）：項數有上限（見 Ids），放不下也照樣保留
        if (strict && o[NotificationIds] is JsonArray ids) result[NotificationIds] = ids.DeepClone();
        return result;
    }

    /// <summary>加進去之後整份仍在長度上限內才留下。</summary>
    private static void AddIfFits(JsonObject o, string name, JsonNode? value)
    {
        o[name] = value;
        if (o.ToJsonString().Length > McpLimits.AuditArgsMax) o.Remove(name);
    }

    private static bool IsShortScalar(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!.Length <= KeptMax,
        JsonValueKind.Number => v.GetRawText().Length <= KeptMax,
        JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
        _ => false,
    };

    /// <summary>只記型別與長度（字串是字數、陣列是項數、物件是鍵數、其他是原文長度），不留原值。</summary>
    private static JsonObject TypeOnly(JsonElement v) => new()
    {
        ["type"] = v.ValueKind.ToString().ToLowerInvariant(),
        ["length"] = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()!.Length,
            JsonValueKind.Array => v.GetArrayLength(),
            JsonValueKind.Object => v.EnumerateObject().Count(),
            _ => v.GetRawText().Length,
        },
    };

    /// <summary>物件只留排序後的鍵；不是物件只記型別。</summary>
    private static JsonNode Keys(JsonElement v) => v.ValueKind == JsonValueKind.Object
        ? new JsonArray([.. v.EnumerateObject().Select(p => Cut(p.Name)!).Order(StringComparer.Ordinal).Select(n => (JsonNode?)n)])
        : TypeOnly(v);

    /// <summary>明細：模組 key → 每列 <c>{ id: 有無, keys: values 的鍵 }</c>；不是物件、不是陣列、列不是物件都只記型別。</summary>
    private static JsonNode Details(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return TypeOnly(v);
        var o = new JsonObject();
        foreach (var m in v.EnumerateObject())
            o[Cut(m.Name)!] = m.Value.ValueKind != JsonValueKind.Array ? TypeOnly(m.Value)
                : new JsonArray([.. m.Value.EnumerateArray().Select(Row)]);
        return o;

        static JsonNode? Row(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object) return TypeOnly(row);
            var r = new JsonObject { ["id"] = row.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null };
            if (row.TryGetProperty("values", out var values)) r["keys"] = Keys(values);
            var other = row.EnumerateObject().Select(p => p.Name).Where(n => n is not ("id" or "values" or "rowVersion"))
                .Select(n => Cut(n)!).Order(StringComparer.Ordinal).ToList();
            if (other.Count > 0) r["other"] = new JsonArray([.. other.Select(n => (JsonNode?)n)]);
            return r;
        }
    }

    /// <summary>
    /// 整份定義：<c>modules</c> 每項只留 <c>code</c>（短字串才留）、欄位數、規則數；形狀不對的節點只記型別與長度。
    /// </summary>
    private static JsonNode Definition(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("modules", out var modules) || modules.ValueKind != JsonValueKind.Array) return TypeOnly(v);
        return new JsonObject { ["modules"] = new JsonArray([.. modules.EnumerateArray().Select(Module)]) };

        static JsonNode? Module(JsonElement m)
        {
            if (m.ValueKind != JsonValueKind.Object) return TypeOnly(m);
            var o = new JsonObject();
            o["code"] = m.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString()!.Length <= KeptMax
                ? code.GetString() : m.TryGetProperty("code", out var other) ? TypeOnly(other) : null;
            o["fields"] = m.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array
                ? blocks.EnumerateArray().Sum(b => b.ValueKind == JsonValueKind.Object && b.TryGetProperty("fields", out var f)
                    && f.ValueKind == JsonValueKind.Array ? f.GetArrayLength() : 0)
                : 0;
            o["rules"] = m.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array ? rules.GetArrayLength() : 0;
            return o;
        }
    }

    /// <summary>自選關卡：代號 → 人數；不是物件、值不是陣列只記型別。</summary>
    private static JsonNode Picks(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return TypeOnly(v);
        var o = new JsonObject();
        foreach (var p in v.EnumerateObject())
            o[Cut(p.Name)!] = p.Value.ValueKind == JsonValueKind.Array ? p.Value.GetArrayLength() : TypeOnly(p.Value);
        return o;
    }

    /// <summary>
    /// id 陣列：去重排序後的整數，其他元素只記型別與長度。不是陣列、或項數超過工具收的上限（這種呼叫整次被拒絕）只記型別與長度。
    /// </summary>
    private static JsonNode Ids(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > Common.PagedRequest.MaxPagesSize) return TypeOnly(v);
        var ids = new SortedSet<long>();
        var others = new List<JsonNode?>();
        foreach (var e in v.EnumerateArray())
            if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var id)) ids.Add(id);
            else others.Add(TypeOnly(e));
        return new JsonArray([.. ids.Select(id => (JsonNode?)JsonValue.Create(id)), .. others]);
    }

    private static JsonNode? Filter(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return Elided;
        var o = new JsonObject();
        foreach (var p in node.EnumerateObject())
            o[Cut(p.Name)!] = p.Name switch
            {
                "all" or "any" when p.Value.ValueKind == JsonValueKind.Array => new JsonArray([.. p.Value.EnumerateArray().Select(Filter)]),
                "field" or "op" or "fieldRef" => JsonNode.Parse(p.Value.GetRawText()),
                _ => Elided,
            };
        return o;
    }

    public static string? Cut(string? value, int max = ClientMax) => TextCut.Cut(value, max);
}
