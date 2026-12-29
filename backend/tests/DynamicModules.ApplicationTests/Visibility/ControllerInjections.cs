using System.Text.RegularExpressions;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// 從原始碼找出 Controller 拿到的服務型別（vg1 設計 §6 VG-A1）：主要建構子、一般建構子、動作參數的 <c>[FromServices]</c>，
/// 以及直接用 <c>RequestServices</c>。型別只取最外層的簡單名稱。
/// </summary>
internal static class ControllerInjections
{
    public static List<(string Controller, string Type)> Of(string source)
    {
        var found = new List<(string, string)>();
        var classes = Regex.Matches(source, @"\bclass\s+(\w+Controller)\b").ToList();
        for (var i = 0; i < classes.Count; i++)
        {
            var (name, start) = (classes[i].Groups[1].Value, classes[i].Index + classes[i].Length);
            var body = source[start..(i + 1 < classes.Count ? classes[i + 1].Index : source.Length)];
            if (Regex.Match(body, @"^\s*\(") is { Success: true } primary) Add(Parameters(body, primary.Length));
            foreach (Match ctor in Regex.Matches(body, $@"\b(?:public|internal|protected|private)\s+{name}\s*\(")) Add(Parameters(body, ctor.Index + ctor.Length));
            foreach (Match action in Regex.Matches(body, @"\[FromServices[^\]]*\]")) Add([Parameters(body, action.Index)[0]]);
            if (body.Contains("RequestServices")) found.Add((name, "RequestServices"));

            void Add(IEnumerable<string> parameters) => found.AddRange(parameters.Select(p => (name, TypeOf(p))));
        }
        return found;
    }

    /// <summary>從左括號之後（或某個參數的開頭）讀到對應的右括號，依最外層的逗號切開。</summary>
    private static List<string> Parameters(string text, int from)
    {
        var parts = new List<string>();
        var (depth, begin) = (0, from);
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] is '(' or '<' or '[' or '{') depth++;
            else if (depth > 0 && text[i] is ')' or '>' or ']' or '}') depth--;
            else if (depth == 0 && text[i] is ',' or ')')
            {
                if (text[begin..i].Trim() is { Length: > 0 } part) parts.Add(part);
                if (text[i] == ')') return parts;
                begin = i + 1;
            }
        }
        throw new InvalidOperationException("括號沒有對上，掃描壞了");
    }

    private static string TypeOf(string parameter)
    {
        var rest = parameter.TrimStart();
        while (rest.StartsWith('[')) rest = rest[(rest.IndexOf(']') + 1)..].TrimStart();
        return Regex.Match(rest, @"^[\w.]+").Value.Split('.')[^1];
    }
}
