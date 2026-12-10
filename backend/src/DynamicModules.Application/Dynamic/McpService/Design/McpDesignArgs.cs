using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.McpService.Design;

// mcp3b 逐項設計寫入工具的參數（mcp3 設計 §7.8）。工具（Validate → invalid_arguments）與外殼的命令用同一份解析，兩邊不會各說各話。
// 未宣告的參數由 SDK 的 schema 忽略（MCP 設計 §8.1）；changes、config 這類巢狀物件只收列出的鍵，多送的鍵是參數錯誤，不靜默略過。

public sealed record UpdateModuleArgs(string ModuleKey, int Version, JsonElement Changes);
public sealed record AddBlockArgs(string ModuleKey, I18nText Label);
public sealed record UpdateBlockArgs(long BlockId, int Version, I18nText? Label, bool? Collapsed, int? Columns);
public sealed record AddFieldArgs(string ModuleKey, long BlockId, FieldType Type, I18nText Label, FieldConfig Config);
public sealed record UpdateFieldArgs(long FieldId, int Version, I18nText? Label, long? BlockId, JsonObject? ConfigPatch);
public sealed record SetFieldStatusArgs(long FieldId, int Version, FieldStatus Status);
public sealed record ReorderFieldsArgs(long BlockId, int Version, List<long> FieldIds);
public sealed record AddOptionArgs(long FieldId, I18nText Label, string? Color);
public sealed record UpdateOptionArgs(long OptionId, int Version, I18nText? Label, bool ColorSent, string? Color, bool? Active);
public sealed record SaveRulesArgs(string ModuleKey, int Version, List<RuleInput> Rules);
public sealed record SaveViewArgs(string ModuleKey, long? ViewId, I18nText? Name, bool? Shared, List<long> Columns, JsonElement? Filter,
    List<ViewSort> Sort, bool IsDefault);
public sealed record SaveReportArgs(long? ReportId, I18nText? Name, ReportDefinition Definition);
public sealed record DeleteFieldArgs(long FieldId, int Version);
public sealed record DeleteModuleArgs(string ModuleKey, int Version);

public static class McpDesignArgs
{
    public const string ModuleVersion = "moduleVersion", Changes = "changes";

    /// <summary>多語標籤單一語系的長度上限（技術限制；實際長度規則仍由設計器 handler 判斷）。</summary>
    private const int LabelMax = 500;

    /// <summary>設定、規則、檢視排序、報表定義的讀取設定：同 controller 的列舉轉換，屬性名稱區分大小寫、未知屬性拒絕（不靜默略過）。</summary>
    public static readonly JsonSerializerOptions Strict = new(McpResultFormatter.Json)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
    };

    private static readonly string[] FieldStatuses = ["active", "inactive"];

    /// <summary>
    /// <c>changes.name</c> 照公開 schema（<c>LabelSchema</c>）收字串或語系物件，這裡先轉成語系物件（字串是繁中），
    /// 既有 PATCH 解析只收物件（codex 審查 R8）；其他鍵原樣交給 <c>ModulePatchParser</c>。
    /// </summary>
    public static UpdateModuleArgs? UpdateModule(McpArgs a)
    {
        var key = ModuleKey(a);
        var version = Version(a);
        var changes = a.Object(Changes);
        if (changes is null && !a.Errors.ContainsKey(Changes)) a.Fail(Changes);
        if (changes is { } c && c.TryGetProperty("name", out _))
        {
            var inner = McpArgs.Of(c);
            if (Label(inner, "name", required: true) is { } name && !inner.HasErrors)
            {
                var node = JsonNode.Parse(c.GetRawText())!.AsObject();
                node["name"] = new JsonObject(name.Values.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value))));
                changes = JsonSerializer.SerializeToElement(node);
            }
            else a.Fail(Changes + ".name");
        }
        return a.HasErrors ? null : new UpdateModuleArgs(key!, version!.Value, changes!.Value);
    }

    public static AddBlockArgs? AddBlock(McpArgs a)
    {
        var key = ModuleKey(a);
        var label = Label(a, "label", required: true);
        return a.HasErrors ? null : new AddBlockArgs(key!, label!);
    }

    public static UpdateBlockArgs? UpdateBlock(McpArgs a)
    {
        var id = a.Long("blockId", required: true);
        var version = Version(a);
        var c = ChangesOf(a, ["label", "collapsed", "columns"]);
        I18nText? label = null;
        bool? collapsed = null;
        int? columns = null;
        if (c is not null)
        {
            label = Label(c, "label", required: false);
            collapsed = c.Bool("collapsed");
            columns = c.Int("columns", 1, 12);
            CopyErrors(c, a);
        }
        return a.HasErrors ? null : new UpdateBlockArgs(id!.Value, version!.Value, label, collapsed, columns);
    }

    public static AddFieldArgs? AddField(McpArgs a)
    {
        var key = ModuleKey(a);
        var blockId = a.Long("blockId", required: true);
        var type = Read<FieldType>(a, "type", required: true);
        var label = Label(a, "label", required: true);
        var config = a.Element("config") is { } raw ? Read<FieldConfig>(a, "config", raw) : new FieldConfig();
        return a.HasErrors ? null : new AddFieldArgs(key!, blockId!.Value, type, label!, config!);
    }

    public static UpdateFieldArgs? UpdateField(McpArgs a)
    {
        var id = a.Long("fieldId", required: true);
        var version = Version(a);
        var c = ChangesOf(a, ["label", "blockId", "config"]);
        I18nText? label = null;
        long? blockId = null;
        JsonObject? patch = null;
        if (c is not null)
        {
            label = Label(c, "label", required: false);
            blockId = c.Long("blockId");
            if (c.Element("config") is { } raw)
            {
                if (raw.ValueKind == JsonValueKind.Object) patch = JsonNode.Parse(raw.GetRawText())!.AsObject();
                else c.Fail("config");
            }
            CopyErrors(c, a);
        }
        return a.HasErrors ? null : new UpdateFieldArgs(id!.Value, version!.Value, label, blockId, patch);
    }

    public static SetFieldStatusArgs? SetFieldStatus(McpArgs a)
    {
        var id = a.Long("fieldId", required: true);
        var version = Version(a);
        var status = a.String("status", required: true);
        if (status is not null && !FieldStatuses.Contains(status, StringComparer.Ordinal)) a.Fail("status");
        return a.HasErrors ? null : new SetFieldStatusArgs(id!.Value, version!.Value, status == "active" ? FieldStatus.Active : FieldStatus.Inactive);
    }

    /// <summary><c>delete_field</c>（mcp3d，§7.8）：欄位 id 與 <c>moduleVersion</c>。</summary>
    public static DeleteFieldArgs? DeleteField(McpArgs a)
    {
        var id = a.Long("fieldId", required: true);
        var version = Version(a);
        return a.HasErrors ? null : new DeleteFieldArgs(id!.Value, version!.Value);
    }

    /// <summary><c>delete_module</c>（mcp3d，§7.8）：模組代碼與 <c>moduleVersion</c>。</summary>
    public static DeleteModuleArgs? DeleteModule(McpArgs a)
    {
        var key = ModuleKey(a);
        var version = Version(a);
        return a.HasErrors ? null : new DeleteModuleArgs(key!, version!.Value);
    }

    public static ReorderFieldsArgs? ReorderFields(McpArgs a)
    {
        var id = a.Long("blockId", required: true);
        var version = Version(a);
        var ids = Ids(a, "fieldIds", required: true);
        return a.HasErrors ? null : new ReorderFieldsArgs(id!.Value, version!.Value, ids!);
    }

    public static AddOptionArgs? AddOption(McpArgs a)
    {
        var id = a.Long("fieldId", required: true);
        var label = Label(a, "label", required: true);
        var color = a.String("color", maxLength: 50);
        return a.HasErrors ? null : new AddOptionArgs(id!.Value, label!, color);
    }

    public static UpdateOptionArgs? UpdateOption(McpArgs a)
    {
        var id = a.Long("optionId", required: true);
        var version = Version(a);
        var c = ChangesOf(a, ["label", "color", "active"]);
        I18nText? label = null;
        var colorSent = false;
        string? color = null;
        bool? active = null;
        if (c is not null)
        {
            label = Label(c, "label", required: false);
            // color 帶 null 代表清除顏色
            colorSent = c.Has("color");
            color = c.String("color", maxLength: 50);
            active = c.Bool("active");
            CopyErrors(c, a);
        }
        return a.HasErrors ? null : new UpdateOptionArgs(id!.Value, version!.Value, label, colorSent, color, active);
    }

    public static SaveRulesArgs? SaveRules(McpArgs a)
    {
        var key = ModuleKey(a);
        var version = Version(a);
        var rules = a.Element("rules") is { ValueKind: JsonValueKind.Array } raw ? Read<List<RuleInput>>(a, "rules", raw) : Missing<List<RuleInput>>(a, "rules");
        if (rules is not null && rules.Any(r => r is null)) a.Fail("rules");
        return a.HasErrors ? null : new SaveRulesArgs(key!, version!.Value, rules!);
    }

    public static SaveViewArgs? SaveView(McpArgs a)
    {
        var key = ModuleKey(a);
        var viewId = a.Long("viewId");
        var name = Label(a, "name", required: viewId is null);
        var shared = a.Bool("shared");
        var columns = Ids(a, "columns", required: true);
        var filter = a.Object("filter");
        var sort = a.Element("sort") is { } raw ? Read<List<ViewSort>>(a, "sort", raw) : [];
        if (sort is not null && sort.Any(s => s is null)) a.Fail("sort");
        var isDefault = a.Bool("isDefault") ?? false;
        return a.HasErrors ? null : new SaveViewArgs(key!, viewId, name, shared, columns!, filter, sort!, isDefault);
    }

    public static SaveReportArgs? SaveReport(McpArgs a)
    {
        var reportId = a.Long("reportId");
        var name = Label(a, "name", required: false);
        var definition = a.Element("definition") is { ValueKind: JsonValueKind.Object } raw
            ? Read<ReportDefinition>(a, "definition", raw) : Missing<ReportDefinition>(a, "definition");
        return a.HasErrors ? null : new SaveReportArgs(reportId, name, definition!);
    }

    /// <summary>
    /// 多語文字（標籤、名稱）：字串存成繁中（同設計器的 <c>I18nTextOrStringJsonConverter</c>）；物件是「語系 → 文字」，值都要是字串。
    /// 其他形狀、空字串、超過長度記參數錯誤。
    /// </summary>
    public static I18nText? Label(McpArgs a, string name, bool required)
    {
        if (a.Element(name) is not { } e)
        {
            if (required) a.Fail(name);
            return null;
        }
        if (e.ValueKind == JsonValueKind.String)
        {
            var s = e.GetString()!;
            if (s.Length is 0 or > LabelMax) a.Fail(name);
            return new I18nText([KeyValuePair.Create(I18nText.FallbackLocale, s)]);
        }
        if (e.ValueKind != JsonValueKind.Object || !e.EnumerateObject().Any()
            || e.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String || p.Value.GetString()!.Length > LabelMax))
        {
            a.Fail(name);
            return null;
        }
        return new I18nText(e.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, p.Value.GetString()!)));
    }

    /// <summary>修改既有的多語文字：送來的語系覆蓋，沒送的語系保留（AI 只給繁中時不會洗掉別的語系）。</summary>
    public static I18nText Merge(I18nText current, I18nText? change)
    {
        if (change is null) return current;
        var values = current.Values.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        foreach (var (locale, text) in change.Values) values[locale] = text;
        return new I18nText(values);
    }

    /// <summary>
    /// JSON merge patch（RFC 7386）：<paramref name="patch"/> 的物件鍵逐層合併到 <paramref name="current"/>，值是 null 代表刪除該鍵，其他值取代。
    /// </summary>
    public static JsonNode? MergePatch(JsonNode? current, JsonNode? patch)
    {
        if (patch is not JsonObject p) return patch?.DeepClone();
        var result = current is JsonObject c ? c.DeepClone().AsObject() : new JsonObject();
        foreach (var (key, value) in p)
        {
            if (value is null) result.Remove(key);
            else result[key] = MergePatch(result[key], value);
        }
        return result;
    }

    private static string? ModuleKey(McpArgs a) => a.String("moduleKey", required: true, maxLength: Module.KeyMaxLength);

    private static int? Version(McpArgs a) => a.Int(ModuleVersion, 0, int.MaxValue, required: true);

    /// <summary><c>changes</c> 物件：只收 <paramref name="allowed"/> 列出的鍵，其他鍵記 <c>changes.&lt;鍵&gt;</c> 錯誤；沒帶記 <c>changes</c> 錯誤。</summary>
    private static McpArgs? ChangesOf(McpArgs a, string[] allowed)
    {
        if (a.Object(Changes) is not { } changes)
        {
            if (!a.Errors.ContainsKey(Changes)) a.Fail(Changes);
            return null;
        }
        foreach (var p in changes.EnumerateObject())
            if (!allowed.Contains(p.Name, StringComparer.Ordinal)) a.Fail($"{Changes}.{p.Name}");
        return McpArgs.Of(changes);
    }

    private static void CopyErrors(McpArgs from, McpArgs to)
    {
        foreach (var key in from.Errors.Keys) to.Fail($"{Changes}.{key}");
    }

    /// <summary>正整數 id 陣列；不是陣列、有非正整數記錯誤。</summary>
    private static List<long>? Ids(McpArgs a, string name, bool required)
    {
        var raw = a.Array(name);
        if (raw is null)
        {
            if (required && !a.Errors.ContainsKey(name)) a.Fail(name);
            return null;
        }
        if (raw.Any(e => e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var n) || n < 1))
        {
            a.Fail(name);
            return null;
        }
        return raw.Select(e => e.GetInt64()).ToList();
    }

    private static T? Missing<T>(McpArgs a, string name)
    {
        a.Fail(name);
        return default;
    }

    private static T? Read<T>(McpArgs a, string name, bool required)
    {
        if (a.Element(name) is { } raw) return Read<T>(a, name, raw);
        if (required) a.Fail(name);
        return default;
    }

    /// <summary>以 <see cref="Strict"/> 讀成 <typeparamref name="T"/>；形狀不符、未知屬性、列舉值不認得都記參數錯誤（不回預設值）。</summary>
    public static T? Read<T>(McpArgs a, string name, JsonElement raw)
    {
        try
        {
            var value = raw.Deserialize<T>(Strict);
            if (value is null) a.Fail(name);
            return value;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            a.Fail(name);
            return default;
        }
    }
}
