using System.Globalization;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Formulas;

public sealed record FormulaParseResult(
    FormulaNode? Node, FormulaValueType Type, IReadOnlySet<long> FieldRefs, string? Error)
{
    /// <summary>以 <c>{$parent.id}</c> 引用的表頭欄位 Id（s3c K-03）；解析失敗或沒有引用時是空集合。</summary>
    public IReadOnlySet<long> ParentRefs { get; init; } = new HashSet<long>();
}

/// <summary>公式遞迴下降 parser；純函式，只看啟用中的欄位。Error 不含前綴。</summary>
public static class FormulaParser
{
    private const int MaxLength = 1000;
    private const int MaxDepth = 20;

    private sealed class ParseException(string message) : Exception(message);

    private enum Tk { Number, Field, ParentField, Ident, Op, LParen, RParen, Comma, String, End }

    private readonly record struct Token(Tk Kind, string Text);

    /// <param name="parent">
    /// module 是明細模組時的表頭模組：公式可以用 <c>{$parent.id}</c> 引用它的數字與日期欄位（s3c K-03）；null 時出現這種引用是錯誤。
    /// </param>
    public static FormulaParseResult Parse(string? expression, Module module, Module? parent = null)
    {
        var refs = new HashSet<long>();
        var parentRefs = new HashSet<long>();
        try
        {
            if (string.IsNullOrWhiteSpace(expression)) throw new ParseException("運算式是空的");
            if (expression.Length > MaxLength) throw new ParseException("運算式太長");
            var p = new Parser(Tokenize(expression), module, refs, parent: parent, parentRefs: parentRefs);
            var (node, type) = p.ParseAll();
            return new FormulaParseResult(node, type, refs, null) { ParentRefs = parentRefs };
        }
        catch (ParseException e)
        {
            return new FormulaParseResult(null, FormulaValueType.Number, new HashSet<long>(), e.Message);
        }
    }

    /// <summary>
    /// 公式以文字常值寫到的班別代號（日曆函數的班別參數）。這些函數的其他參數都不收文字，所以最後一個參數是文字常值（可加括號）就是班別代號；
    /// 存檔時由呼叫端確認代號存在、刪班別前據此找引用。只看 token、不需要模組，停用欄位與事件公式也能掃；
    /// 運算式連 token 都切不出來時回 null（呼叫端自己決定保守做法）。
    /// </summary>
    public static IReadOnlySet<string>? ScheduleCodes(string? expression)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(expression)) return codes;
        List<Token> tokens;
        try { tokens = Tokenize(expression); }
        catch (ParseException) { return null; }
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind != Tk.Ident || tokens[i + 1].Kind != Tk.LParen || !CalendarReaders.Contains(tokens[i].Text.ToUpperInvariant())) continue;
            var last = new List<Token>();
            var depth = 1;
            for (var j = i + 2; j < tokens.Count && depth > 0; j++)
            {
                var t = tokens[j];
                if (t.Kind == Tk.LParen) depth++;
                else if (t.Kind == Tk.RParen) depth--;
                if (depth == 1 && t.Kind == Tk.Comma) last.Clear();
                else if (depth > 0) last.Add(t);
            }
            if (last.Where(t => t.Kind is not (Tk.LParen or Tk.RParen)).ToList() is [{ Kind: Tk.String } code]) codes.Add(code.Text);
        }
        return codes;
    }

    /// <summary>運算式是否呼叫讀日曆的函數（呼叫端據此決定要不要載入日曆快照）；只看識別字，不解析。</summary>
    public static bool UsesCalendar(string? expression)
    {
        if (string.IsNullOrEmpty(expression)) return false;
        try
        {
            var tokens = Tokenize(expression);
            return tokens.Where((t, i) => t.Kind == Tk.Ident && i + 1 < tokens.Count && tokens[i + 1].Kind == Tk.LParen)
                .Any(t => CalendarReaders.Contains(t.Text.ToUpperInvariant()));
        }
        catch (ParseException) { return false; }
    }

    private static readonly HashSet<string> CalendarReaders =
        ["WORKDAYS", "WORKHOURS", "ISWORKDAY", "DAYKIND", "SHIFTSTART", "SHIFTEND", "SHIFTHOURS"];

    /// <summary>
    /// 列結構報表的公式（s3b4 設計 §8.2、D-18）：{列代號} 引用其他列，只收四則、括號、ROUND（位數是整數常數）與 IF，
    /// 不收 TODAY、DATEDIFF、DATEADD。<paramref name="lines"/> 是列代號對應到的序號，結果的 FieldRefs 與 FieldRefNode.FieldId 都是這個序號。
    /// </summary>
    public static FormulaParseResult ParseStatement(string? expression, IReadOnlyDictionary<string, long> lines)
    {
        var refs = new HashSet<long>();
        try
        {
            if (string.IsNullOrWhiteSpace(expression)) throw new ParseException("運算式是空的");
            if (expression.Length > MaxLength) throw new ParseException("運算式太長");
            var p = new Parser(Tokenize(expression, true), null, refs, lines);
            var (node, type) = p.ParseAll();
            return new FormulaParseResult(node, type, refs, null);
        }
        catch (ParseException e)
        {
            return new FormulaParseResult(null, FormulaValueType.Number, new HashSet<long>(), e.Message);
        }
    }

    private static List<Token> Tokenize(string s, bool lineCodes = false)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c is >= '0' and <= '9')
            {
                var start = i;
                while (i < s.Length && s[i] is >= '0' and <= '9') i++;
                if (i < s.Length && s[i] == '.')
                {
                    i++;
                    if (i >= s.Length || s[i] is < '0' or > '9') throw new ParseException("語法錯誤");
                    while (i < s.Length && s[i] is >= '0' and <= '9') i++;
                }
                tokens.Add(new Token(Tk.Number, s[start..i]));
            }
            else if (c == '{')
            {
                var end = s.IndexOf('}', i);
                if (end < 0) throw new ParseException("語法錯誤");
                var inner = s[(i + 1)..end];
                if (!lineCodes && FormulaReferences.ParentIdOf(inner) is { } parentId)
                {
                    tokens.Add(new Token(Tk.ParentField, parentId.ToString(CultureInfo.InvariantCulture)));
                    i = end + 1;
                    continue;
                }
                if (inner.Length == 0 || !inner.All(ch => lineCodes ? char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' : char.IsAsciiDigit(ch)))
                    throw new ParseException("語法錯誤");
                tokens.Add(new Token(Tk.Field, inner));
                i = end + 1;
            }
            else if (char.IsAsciiLetter(c))
            {
                var start = i;
                while (i < s.Length && char.IsAsciiLetterOrDigit(s[i])) i++;
                tokens.Add(new Token(Tk.Ident, s[start..i]));
            }
            else if (c is '+' or '-' or '*' or '/' or '=')
            {
                tokens.Add(new Token(Tk.Op, c.ToString())); i++;
            }
            else if (c is '<' or '>')
            {
                if (i + 1 < s.Length && (s[i + 1] == '=' || (c == '<' && s[i + 1] == '>')))
                {
                    tokens.Add(new Token(Tk.Op, s.Substring(i, 2))); i += 2;
                }
                else { tokens.Add(new Token(Tk.Op, c.ToString())); i++; }
            }
            else if (c == '"')
            {
                // 文字常值（班別代號、DAYKIND 的比較值）：不支援跳脫，沒有收尾的引號是語法錯誤
                var end = s.IndexOf('"', i + 1);
                if (end < 0) throw new ParseException("語法錯誤");
                tokens.Add(new Token(Tk.String, s[(i + 1)..end]));
                i = end + 1;
            }
            else if (c == '(') { tokens.Add(new Token(Tk.LParen, "(")); i++; }
            else if (c == ')') { tokens.Add(new Token(Tk.RParen, ")")); i++; }
            else if (c == ',') { tokens.Add(new Token(Tk.Comma, ",")); i++; }
            else throw new ParseException("語法錯誤");
        }
        tokens.Add(new Token(Tk.End, ""));
        return tokens;
    }

    private sealed class Parser(
        List<Token> tokens, Module? module, HashSet<long> refs, IReadOnlyDictionary<string, long>? lines = null,
        Module? parent = null, HashSet<long>? parentRefs = null)
    {
        private static readonly HashSet<string> CompareOps = ["=", "<>", "<", "<=", ">", ">="];

        private int _pos;
        private int _depth;

        private Token Cur => tokens[_pos];

        public (FormulaNode, FormulaValueType) ParseAll()
        {
            var result = ParseComparison();
            if (Cur.Kind != Tk.End) throw Syntax();
            RequireScalar(result);
            if (result.Type == FormulaValueType.DateTime)
                throw new ParseException("日期時間不能當公式結果，請用 MINUTESBETWEEN 或 WORKHOURS 換成數字");
            return (result.Node, result.Type);
        }

        private static ParseException Syntax() => new("語法錯誤");

        private bool IsOp(params string[] ops) => Cur.Kind == Tk.Op && ops.Contains(Cur.Text);

        private void Expect(Tk kind)
        {
            if (Cur.Kind != kind) throw Syntax();
            _pos++;
        }

        private void Enter()
        {
            if (++_depth > MaxDepth) throw new ParseException("運算式太複雜");
        }

        private (FormulaNode Node, FormulaValueType Type) ParseComparison()
        {
            Enter();
            var left = ParseAdditive();
            if (Cur.Kind == Tk.Op && CompareOps.Contains(Cur.Text))
            {
                var op = Cur.Text;
                _pos++;
                var right = ParseAdditive();
                RequireNotBoolean(left);
                RequireNotBoolean(right);
                if (left.Type == FormulaValueType.Text || right.Type == FormulaValueType.Text)
                {
                    if (op is not ("=" or "<>")) throw new ParseException("文字只能比較等於或不等於");
                }
                else
                {
                    RequireScalar(left);
                    RequireScalar(right);
                }
                if (left.Type != right.Type) throw new ParseException("比較的兩邊型別必須相同");
                left = (new CompareNode(op, left.Node, right.Node), FormulaValueType.Boolean);
            }
            _depth--;
            return left;
        }

        private (FormulaNode Node, FormulaValueType Type) ParseAdditive()
        {
            var left = ParseTerm();
            while (IsOp("+", "-"))
            {
                var op = Cur.Text[0];
                _pos++;
                left = Arithmetic(op, left, ParseTerm());
            }
            return left;
        }

        private (FormulaNode Node, FormulaValueType Type) ParseTerm()
        {
            var left = ParseUnary();
            while (IsOp("*", "/"))
            {
                var op = Cur.Text[0];
                _pos++;
                left = Arithmetic(op, left, ParseUnary());
            }
            return left;
        }

        private static (FormulaNode, FormulaValueType) Arithmetic(
            char op, (FormulaNode Node, FormulaValueType Type) l, (FormulaNode Node, FormulaValueType Type) r)
        {
            RequireScalar(l);
            RequireScalar(r);
            if (l.Type == FormulaValueType.Date || r.Type == FormulaValueType.Date)
                throw new ParseException("日期不能直接加減，請用 DATEADD");
            if (l.Type == FormulaValueType.DateTime || r.Type == FormulaValueType.DateTime)
                throw new ParseException("日期時間不能直接加減，請用 ADDMINUTES");
            return (new BinaryNode(op, l.Node, r.Node), FormulaValueType.Number);
        }

        private (FormulaNode Node, FormulaValueType Type) ParseUnary()
        {
            if (!IsOp("-")) return ParsePrimary();
            Enter();
            _pos++;
            var operand = ParseUnary();
            _depth--;
            RequireScalar(operand);
            if (operand.Type == FormulaValueType.Date) throw new ParseException("日期不能直接加減，請用 DATEADD");
            if (operand.Type == FormulaValueType.DateTime) throw new ParseException("日期時間不能直接加減，請用 ADDMINUTES");
            return (new NegateNode(operand.Node), FormulaValueType.Number);
        }

        private (FormulaNode Node, FormulaValueType Type) ParsePrimary()
        {
            var t = Cur;
            switch (t.Kind)
            {
                case Tk.Number:
                    _pos++;
                    if (!decimal.TryParse(t.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var n))
                        throw Syntax();
                    return (new NumberNode(n), FormulaValueType.Number);
                case Tk.Field:
                    _pos++;
                    return FieldRef(t.Text);
                case Tk.ParentField:
                    _pos++;
                    return ParentRef(t.Text);
                case Tk.String:
                    _pos++;
                    return (new TextNode(t.Text), FormulaValueType.Text);
                case Tk.LParen:
                    _pos++;
                    var inner = ParseComparison();
                    Expect(Tk.RParen);
                    return inner;
                case Tk.Ident:
                    _pos++;
                    return ParseCall(t.Text.ToUpperInvariant());
                default:
                    throw Syntax();
            }
        }

        private (FormulaNode, FormulaValueType) FieldRef(string text)
        {
            if (lines is not null)
            {
                if (!lines.TryGetValue(text, out var lineIndex)) throw new ParseException($"引用了不存在的列 {text}");
                refs.Add(lineIndex);
                return (new FieldRefNode(lineIndex), FormulaValueType.Number);
            }
            var mod = module!;
            if (!long.TryParse(text, out var id)) throw Syntax();
            var field = mod.Blocks.SelectMany(b => b.Fields)
                .FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active)
                ?? throw new ParseException($"欄位 {id} 不存在或未啟用");
            var type = FormulaFieldTypes.ValueTypeOf(field)
                ?? throw new ParseException($"欄位 {id} 的型別不能用在公式");
            refs.Add(id);
            return (new FieldRefNode(id), type);
        }

        /// <summary>
        /// 表頭欄位（s3c K-03）：只收數字與日期（含結果是數字或日期的公式與彙總），布林、日期時間、班別參照不收；
        /// 是否形成循環由呼叫端（設計器）判斷。
        /// </summary>
        private (FormulaNode, FormulaValueType) ParentRef(string text)
        {
            if (parent is null || parentRefs is null) throw new ParseException("只有明細模組的公式能引用表頭欄位");
            var id = long.Parse(text, CultureInfo.InvariantCulture);
            var field = parent.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active)
                ?? throw new ParseException($"表頭欄位 {id} 不存在或未啟用");
            var type = FormulaFieldTypes.ValueTypeOf(field) is { } t && t is FormulaValueType.Number or FormulaValueType.Date
                ? t : throw new ParseException($"表頭欄位 {id} 的型別不能用在明細公式");
            parentRefs.Add(id);
            return (new ParentRefNode(id), type);
        }

        private bool IsIntegerField(long id) =>
            module?.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == id && f.Type == FieldType.Integer) == true;

        private bool IsParentIntegerField(long id) =>
            parent?.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == id && f.Type == FieldType.Integer) == true;

        private (FormulaNode, FormulaValueType) ParseCall(string name)
        {
            if (name is not ("ROUND" or "ROUNDUP" or "ROUNDDOWN" or "IF" or "DATEDIFF" or "DATEADD" or "TODAY")
                && !CalendarArity.ContainsKey(name)
                || (lines is not null && name is not ("ROUND" or "IF")))
                throw new ParseException($"不支援的函式 {name}");
            Expect(Tk.LParen);
            var args = new List<(FormulaNode Node, FormulaValueType Type)>();
            if (Cur.Kind != Tk.RParen)
            {
                args.Add(ParseComparison());
                while (Cur.Kind == Tk.Comma) { _pos++; args.Add(ParseComparison()); }
            }
            Expect(Tk.RParen);

            if (CalendarArity.TryGetValue(name, out var arity))
            {
                if (args.Count < arity.Min || args.Count > arity.Max) throw new ParseException($"{name} 的參數數量不正確");
                return ParseCalendarCall(name, args);
            }

            var expected = name switch { "IF" => 3, "TODAY" => 0, _ => 2 };
            if (args.Count != expected) throw new ParseException($"{name} 的參數數量不正確");

            switch (name)
            {
                case "TODAY":
                    return (new TodayNode(), FormulaValueType.Date);
                case "ROUND" or "ROUNDUP" or "ROUNDDOWN":
                    RequireNumber(args[0], name);
                    var digits = args[1].Node switch
                    {
                        NumberNode { Value: var d } when d == decimal.Truncate(d) && d >= 0 && d <= 6 => args[1].Node,
                        NumberNode => throw new ParseException($"{name} 的位數必須是 0 到 6 的整數"),
                        FieldRefNode r when IsIntegerField(r.FieldId) => args[1].Node,
                        // 明細公式取到表頭的位數（s3c4：發票明細的未稅金額依表頭幣別位數取位）
                        ParentRefNode p when IsParentIntegerField(p.FieldId) => args[1].Node,
                        _ => throw new ParseException($"{name} 的位數必須是 0 到 6 的整數或整數欄位"),
                    };
                    var mode = name switch { "ROUNDUP" => RoundMode.Up, "ROUNDDOWN" => RoundMode.Down, _ => RoundMode.Nearest };
                    return (new RoundNode(args[0].Node, digits, mode), FormulaValueType.Number);
                case "DATEDIFF":
                    RequireDate(args[0], name);
                    RequireDate(args[1], name);
                    return (new DateDiffNode(args[0].Node, args[1].Node), FormulaValueType.Number);
                case "DATEADD":
                    RequireDate(args[0], name);
                    RequireNumber(args[1], name);
                    return (new DateAddNode(args[0].Node, args[1].Node), FormulaValueType.Date);
                default: // IF
                    if (args[0].Type != FormulaValueType.Boolean)
                        throw new ParseException("IF 的第一個參數必須是比較或布林欄位");
                    RequireScalar(args[1]);
                    RequireScalar(args[2]);
                    if (args[1].Type != args[2].Type) throw new ParseException("IF 兩個結果的型別必須相同");
                    return (new IfNode(args[0].Node, args[1].Node, args[2].Node), args[1].Type);
            }
        }

        /// <summary>日曆與日期函數的參數個數（HRM 設計 §6.3）；班別參數一律在最後、可省略。</summary>
        private static readonly Dictionary<string, (int Min, int Max)> CalendarArity = new()
        {
            ["WORKDAYS"] = (2, 3), ["WORKHOURS"] = (2, 3), ["ISWORKDAY"] = (1, 2), ["DAYKIND"] = (1, 2),
            ["SHIFTSTART"] = (1, 2), ["SHIFTEND"] = (1, 2), ["SHIFTHOURS"] = (0, 1),
            ["MINUTESBETWEEN"] = (2, 2), ["MONTHSBETWEEN"] = (2, 2), ["ADDMONTHS"] = (2, 2), ["ADDMINUTES"] = (2, 2),
            ["EOMONTH"] = (2, 2),
            ["YEAR"] = (1, 1), ["MONTH"] = (1, 1), ["CEILING"] = (2, 2),
        };

        private static (FormulaNode, FormulaValueType) ParseCalendarCall(string name, List<(FormulaNode Node, FormulaValueType Type)> args)
        {
            // 有班別參數的函數：參數數量到上限時最後一個是班別
            var scheduled = name is "WORKDAYS" or "WORKHOURS" or "ISWORKDAY" or "DAYKIND" or "SHIFTSTART" or "SHIFTEND" or "SHIFTHOURS";
            if (scheduled && args.Count == CalendarArity[name].Max) RequireSchedule(args[^1], name);
            var plain = scheduled && args.Count == CalendarArity[name].Max ? args.Count - 1 : args.Count;
            for (var i = 0; i < plain; i++)
            {
                var kind = (name, i) switch
                {
                    ("WORKHOURS" or "MINUTESBETWEEN", _) or ("ADDMINUTES", 0) => FormulaValueType.DateTime,
                    ("ADDMONTHS" or "EOMONTH", 0) => FormulaValueType.Date,
                    ("CEILING", _) or ("ADDMONTHS" or "ADDMINUTES" or "EOMONTH", 1) => FormulaValueType.Number,
                    _ => (FormulaValueType?)null,   // 日期或日期時間都收（取日期部分）
                };
                if (kind == FormulaValueType.DateTime) RequireDateTime(args[i], name);
                else if (kind == FormulaValueType.Date) RequireDate(args[i], name);
                else if (kind == FormulaValueType.Number) RequireNumber(args[i], name);
                else RequireDateLike(args[i], name);
            }
            var node = new CallNode(name, args.Select(a => a.Node).ToList());
            return (node, name switch
            {
                "ISWORKDAY" => FormulaValueType.Boolean,
                "DAYKIND" => FormulaValueType.Text,
                "SHIFTSTART" or "SHIFTEND" or "ADDMINUTES" => FormulaValueType.DateTime,
                "ADDMONTHS" or "EOMONTH" => FormulaValueType.Date,
                _ => FormulaValueType.Number,
            });
        }

        /// <summary>班別參數：文字常值（班別代號）或指向班別的參照欄位。</summary>
        private static void RequireSchedule((FormulaNode Node, FormulaValueType Type) x, string fn)
        {
            if (x.Type == FormulaValueType.Schedule || x is { Type: FormulaValueType.Text, Node: TextNode }) return;
            throw new ParseException($"{fn} 的班別必須是班別代號或指向班別的參照欄位");
        }

        /// <summary>能當運算元與結果的值：布林、文字、班別參照都不行。</summary>
        private static void RequireScalar((FormulaNode Node, FormulaValueType Type) x)
        {
            RequireNotBoolean(x);
            if (x.Type == FormulaValueType.Text) throw new ParseException("文字只能用在 IF 條件的比較");
            if (x.Type == FormulaValueType.Schedule) throw new ParseException("班別參照欄位只能當日曆函數的班別參數");
        }

        private static void RequireDateTime((FormulaNode Node, FormulaValueType Type) x, string fn)
        {
            RequireScalar(x);
            if (x.Type != FormulaValueType.DateTime) throw new ParseException($"{fn} 的參數必須是日期時間");
        }

        private static void RequireDateLike((FormulaNode Node, FormulaValueType Type) x, string fn)
        {
            RequireScalar(x);
            if (x.Type is not (FormulaValueType.Date or FormulaValueType.DateTime)) throw new ParseException($"{fn} 的參數必須是日期");
        }

        /// <summary>布林只能是 IF 的條件：比較的結果，或直接引用布林欄位（s2e §4.11）。</summary>
        private static void RequireNotBoolean((FormulaNode Node, FormulaValueType Type) x)
        {
            if (x.Type != FormulaValueType.Boolean) return;
            if (x.Node is FieldRefNode r) throw new ParseException($"布林欄位 {r.FieldId} 只能當 IF 的條件");
            throw new ParseException("比較只能用在 IF 裡");
        }

        private static void RequireNumber((FormulaNode Node, FormulaValueType Type) x, string fn)
        {
            RequireScalar(x);
            if (x.Type != FormulaValueType.Number) throw new ParseException($"{fn} 的參數必須是數字");
        }

        private static void RequireDate((FormulaNode Node, FormulaValueType Type) x, string fn)
        {
            RequireScalar(x);
            if (x.Type != FormulaValueType.Date) throw new ParseException($"{fn} 的參數必須是日期");
        }
    }
}

/// <summary>欄位在公式裡的值型別；null 表示不能引用。</summary>
internal static class FormulaFieldTypes
{
    public static FormulaValueType? ValueTypeOf(Field f) => f.Type switch
    {
        FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent => FormulaValueType.Number,
        FieldType.Date => FormulaValueType.Date,
        FieldType.DateTime => FormulaValueType.DateTime,   // 只能當日曆函數與分鐘差的參數（HRM 設計 §6.3）
        FieldType.Reference when f.Config.RefTarget is { Kind: ReferenceTarget.EntityKind, Key: WorkCalendarRefs.ScheduleEntityKey }
            => FormulaValueType.Schedule,
        FieldType.Boolean => FormulaValueType.Boolean,   // 只能當 IF 的條件（s2e §4.11），解析時檢查位置
        FieldType.Formula or FieldType.Rollup => f.Config.ResultType switch
        {
            "number" or "currency" => FormulaValueType.Number,
            "date" => FormulaValueType.Date,
            _ => null,
        },
        _ => null,
    };
}
