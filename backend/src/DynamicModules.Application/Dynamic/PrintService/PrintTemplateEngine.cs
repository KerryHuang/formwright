using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DynamicModules.Application.Dynamic.PrintService;

/// <summary>
/// 範本裡用到的佔位符。Header：表頭欄位鍵；Loops：明細（或子表）模組鍵 → 迴圈內用到的欄位鍵；Error：迴圈結構錯誤的說明。
/// Parents：子表迴圈（第二層，s2g5 C-05）的模組鍵 → 外層明細迴圈的模組鍵；第一層的迴圈不在裡面。
/// </summary>
public sealed record PrintPlaceholders(HashSet<string> Header, Dictionary<string, HashSet<string>> Loops, string? Error)
{
    public Dictionary<string, string> Parents { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>一列的值，與這一列底下的子表列（只有明細列有；子表列回空）。</summary>
public sealed record PrintRow(Func<string, string?> Value, Func<string, IReadOnlyList<PrintRow>> Children);

/// <summary>
/// 範本語法：<c>{{f_12}}</c> 取欄位值；<c>{{_title}}</c>、<c>{{_printedAt}}</c>、<c>{{_siteName}}</c>、<c>{{_logo}}</c> 是系統值（Logo 見 <see cref="PlaceTrusted"/>）；
/// <c>{{#each 明細模組鍵}}…{{/each}}</c> 對每一列重複一次，迴圈內 <c>{{_index}}</c> 是從 1 開始的列號（所在那一層的列號）。
/// 明細迴圈裡可以再放一層子表迴圈（<c>{{#each 子表模組鍵}}</c>，s2g5 C-05），最多兩層。
/// 值一律 HTML 跳脫；範本文字只被掃描一次，值的內容不會再被當成佔位符。找不到的佔位符輸出空字串，不丟例外。
/// </summary>
public static partial class PrintTemplateEngine
{
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}")]
    private static partial Regex Slot();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    public const string LoopMarkerInTagMessage = "迴圈標記 {{#each}}、{{/each}} 不能放在標籤或屬性裡";

    /// <summary>
    /// 已淨化的範本裡，迴圈標記是否落在標籤內（含屬性值）。迴圈展開是純文字取代，標記若跨過標籤邊界，
    /// 展開後會把前後兩段拼成原本不存在的標籤或屬性，繞過先淨化再展開的順序。
    /// 淨化後的標籤一定良構，屬性值裡的 &lt; &gt; 都已跳脫，所以 &lt;…&gt; 之間就是整個標籤。
    /// </summary>
    public static bool HasLoopMarkerInsideTag(string sanitizedBody) =>
        Tag().Matches(sanitizedBody).Any(m => m.Value.Contains("{{#each", StringComparison.Ordinal) || m.Value.Contains("{{/each", StringComparison.Ordinal));

    /// <summary>
    /// 把記號換成引擎自己產生的 HTML（目前只有 <c>{{_logo}}</c> 的 img，階段 5 設計 D-14）。用在<b>最後一次淨化之後</b>：
    /// 淨化器仍然完全不放行 img，範本裡自寫的 img 一律出不來；記號是每次列印隨機產生的，範本與欄位值猜不到。
    /// 落在標籤（屬性）裡的記號直接拿掉，不展開成標籤。
    /// </summary>
    public static string PlaceTrusted(string sanitizedHtml, string marker, string trustedHtml)
    {
        var output = new StringBuilder();
        var last = 0;
        foreach (Match tag in Tag().Matches(sanitizedHtml))
        {
            output.Append(sanitizedHtml[last..tag.Index].Replace(marker, trustedHtml, StringComparison.Ordinal));
            output.Append(tag.Value.Replace(marker, "", StringComparison.Ordinal));
            last = tag.Index + tag.Length;
        }
        return output.Append(sanitizedHtml[last..].Replace(marker, trustedHtml, StringComparison.Ordinal)).ToString();
    }

    [GeneratedRegex(@"\{\{#each\s+([A-Za-z0-9_-]+)\s*\}\}|\{\{(/each)\}\}|\{\{\s*([A-Za-z0-9_]+)\s*\}\}")]
    private static partial Regex Token();

    public static string Render(
        string body, Func<string, string?> header, Func<string, IReadOnlyList<Func<string, string?>>> rowsOf) =>
        RenderRows(body, header, key => rowsOf(key).Select(v => new PrintRow(v, _ => [])).ToList());

    /// <summary>可巢狀的版本：rowsOf 給第一層迴圈的列，每一列的 Children 給它底下第二層迴圈的列。</summary>
    public static string RenderRows(string body, Func<string, string?> header, Func<string, IReadOnlyList<PrintRow>> rowsOf)
    {
        var output = new StringBuilder();
        Emit(Parse(body), header, null, rowsOf, output);
        return output.ToString();
    }

    private abstract record Node;
    private sealed record TextNode(string Text) : Node;
    private sealed record LoopNode(string Key, List<Node> Body) : Node;

    [GeneratedRegex(@"\{\{#each\s+([A-Za-z0-9_-]+)\s*\}\}|\{\{/each\}\}")]
    private static partial Regex LoopToken();

    /// <summary>拆成文字與迴圈；結構錯（沒有對應的結尾、多出的結尾）存檔時由 <see cref="Placeholders"/> 擋下，這裡盡量展開不丟例外。</summary>
    private static List<Node> Parse(string body)
    {
        var root = new List<Node>();
        var stack = new Stack<List<Node>>();
        stack.Push(root);
        var last = 0;
        foreach (Match m in LoopToken().Matches(body))
        {
            if (m.Index > last) stack.Peek().Add(new TextNode(body[last..m.Index]));
            last = m.Index + m.Length;
            if (m.Groups[1].Success)
            {
                var loop = new LoopNode(m.Groups[1].Value, []);
                stack.Peek().Add(loop);
                stack.Push(loop.Body);
            }
            else if (stack.Count > 1) stack.Pop();
        }
        if (last < body.Length) stack.Peek().Add(new TextNode(body[last..]));
        return root;
    }

    private static void Emit(List<Node> nodes, Func<string, string?> lookup, int? index, Func<string, IReadOnlyList<PrintRow>> rowsOf, StringBuilder output)
    {
        foreach (var node in nodes)
        {
            if (node is TextNode text) { output.Append(Fill(text.Text, lookup, index)); continue; }
            var loop = (LoopNode)node;
            var rows = rowsOf(loop.Key);
            for (var i = 0; i < rows.Count; i++) Emit(loop.Body, rows[i].Value, i + 1, rows[i].Children, output);
        }
    }

    private static string Fill(string template, Func<string, string?> lookup, int? index) =>
        Slot().Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (key == "_index" && index is { } n) return n.ToString();
            return Encode(lookup(key));
        });

    private static string Encode(string? value) =>
        string.IsNullOrEmpty(value) ? "" : WebUtility.HtmlEncode(value).Replace("\r\n", "<br>").Replace("\n", "<br>").Replace("\r", "<br>");

    public static PrintPlaceholders Placeholders(string body)
    {
        var header = new HashSet<string>(StringComparer.Ordinal);
        var loops = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        var open = new Stack<string>();
        string? error = null;
        foreach (Match m in Token().Matches(body))
        {
            if (m.Groups[1].Success)
            {
                var key = m.Groups[1].Value;
                if (open.Count >= 2) { error ??= "迴圈最多兩層（明細，與明細底下的子表）"; continue; }
                if (open.TryPeek(out var outer))
                {
                    if (key == outer || parents.TryGetValue(key, out var other) && other != outer || !parents.ContainsKey(key) && loops.ContainsKey(key))
                        error ??= $"迴圈 {key} 不能同時出現在不同層";
                    parents[key] = outer;
                }
                else if (parents.ContainsKey(key)) error ??= $"迴圈 {key} 不能同時出現在不同層";
                loops.TryAdd(key, new HashSet<string>(StringComparer.Ordinal));
                open.Push(key);
            }
            else if (m.Groups[2].Success)
            {
                if (open.Count == 0) error ??= "{{/each}} 沒有對應的 {{#each}}";
                else open.Pop();
            }
            else
            {
                var key = m.Groups[3].Value;
                if (key.StartsWith('_')) continue;
                (open.TryPeek(out var current) ? loops[current] : header).Add(key);
            }
        }
        if (open.Count > 0) error ??= "{{#each}} 缺少結尾的 {{/each}}";
        return new PrintPlaceholders(header, loops, error) { Parents = parents };
    }
}
