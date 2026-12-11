using System.Globalization;
using System.Text.Json;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Domain.Formulas;

/// <summary>公式求值：一律用 decimal；任一運算元沒有值、除以零、溢位都回 null。</summary>
public static class FormulaEvaluator
{
    private const int DefaultScale = 2;
    private const decimal MaxDays = 3_000_000m;
    /// <summary>ROUND 位數上限（同欄位小數上限 6，技術限制）。</summary>
    private const int MaxRoundDigits = 6;
    /// <summary>WORKHOURS 結果的小數位數（HRM 設計 §6.3、T-08）。</summary>
    private const int WorkHoursDigits = 2;

    /// <param name="scale">數字結果的小數位數；呼叫端傳欄位的 Config.Scale，null 用預設 2。日期結果不進位。</param>
    public static JsonElement? Evaluate(
        FormulaNode node, Module module, IReadOnlyDictionary<string, JsonElement?> values, DateOnly today,
        int? scale = null) =>
        EvaluateWithIssue(node, module, values, FormulaEnv.Plain(today), scale).Value;

    public static JsonElement? Evaluate(
        FormulaNode node, Module module, IReadOnlyDictionary<string, JsonElement?> values, FormulaEnv env, int? scale) =>
        EvaluateWithIssue(node, module, values, env, scale).Value;

    /// <summary>同 <see cref="Evaluate(FormulaNode, Module, IReadOnlyDictionary{string, JsonElement?}, FormulaEnv, int?)"/>，另回空白的原因（<see cref="FormulaIssues"/>）。</summary>
    public static (JsonElement? Value, string? Issue) EvaluateWithIssue(
        FormulaNode node, Module module, IReadOnlyDictionary<string, JsonElement?> values, FormulaEnv env, int? scale)
    {
        var fields = new Dictionary<long, Field>();
        foreach (var f in module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active))
            fields.TryAdd(f.Id, f);
        var parentFields = new Dictionary<long, Field>();
        foreach (var f in env.Parent?.Module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active) ?? [])
            parentFields.TryAdd(f.Id, f);
        var run = new Run(fields, values, env, parentFields);
        object? result;
        try { result = run.Eval(node); }
        catch (OverflowException) { return (null, null); }
        catch (ArgumentOutOfRangeException) { return (null, null); }

        JsonElement? value = result switch
        {
            decimal d => ToJson(Math.Round(d, Math.Clamp(scale ?? DefaultScale, 0, 28), MidpointRounding.AwayFromZero)),
            DateOnly date => JsonSerializer.SerializeToElement(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            _ => null,
        };
        return (value, value is null ? run.Issue : null);
    }

    private static JsonElement ToJson(decimal d) =>
        JsonDocument.Parse(d.ToString("0.############################", CultureInfo.InvariantCulture)).RootElement.Clone();

    private sealed class Run(
        Dictionary<long, Field> fields, IReadOnlyDictionary<string, JsonElement?> values, FormulaEnv env, Dictionary<long, Field> parentFields)
    {
        public string? Issue { get; private set; }

        public object? Eval(FormulaNode node)
        {
            switch (node)
            {
                case NumberNode n: return n.Value;
                case TextNode t: return t.Value;
                case TodayNode: return env.Today;
                case FieldRefNode r:
                    if (!fields.TryGetValue(r.FieldId, out var rf)) return null;
                    // 布林欄位只會是 IF 的條件；未填（null）視為 false（s2e §4.11）
                    if (rf.Type == FieldType.Boolean)
                        return values.TryGetValue(rf.Key, out var bv) && bv is { ValueKind: JsonValueKind.True };
                    // 履約欄位沒存過值視同 0（同履約回寫，s2g4 D-51）
                    return ReadField(rf, values) ?? (rf.Config.TraceTotal is not null ? 0m : null);
                case ParentRefNode pr:
                    // 表頭欄位（s3c K-03）：沒有表頭在手、或欄位已停用是空白；解析時只收數字與日期
                    if (env.Parent is not { } parent || !parentFields.TryGetValue(pr.FieldId, out var pf)) return null;
                    return ReadField(pf, parent.Values) ?? (pf.Config.TraceTotal is not null ? 0m : null);
                case NegateNode neg: return Eval(neg.Operand) is decimal v ? -v : null;
                case BinaryNode b:
                    if (Eval(b.Left) is not decimal l || Eval(b.Right) is not decimal r2) return null;
                    return b.Op switch
                    {
                        '+' => l + r2,
                        '-' => l - r2,
                        '*' => l * r2,
                        _ => r2 == 0 ? null : (object)(l / r2),
                    };
                case RoundNode rn:
                    if (Eval(rn.Value) is not decimal rv || Eval(rn.Digits) is not decimal rd) return null;
                    return RoundTo(rv, (int)Math.Clamp(decimal.Truncate(rd), 0, MaxRoundDigits), rn.Mode);
                case IfNode i:
                    return Eval(i.Condition) is bool cond ? Eval(cond ? i.Then : i.Else) : null;
                case CompareNode c:
                    var cl = Eval(c.Left);
                    var cr = Eval(c.Right);
                    if (cl is null || cr is null) return null;
                    var cmp = cl switch
                    {
                        decimal dl => dl.CompareTo((decimal)cr),
                        DateOnly dol => dol.CompareTo((DateOnly)cr),
                        DateTime dtl => dtl.CompareTo((DateTime)cr),
                        _ => string.CompareOrdinal((string)cl, (string)cr),
                    };
                    return c.Op switch
                    {
                        "=" => cmp == 0, "<>" => cmp != 0, "<" => cmp < 0,
                        "<=" => cmp <= 0, ">" => cmp > 0, _ => cmp >= 0,
                    };
                case DateDiffNode dd:
                    return Eval(dd.Left) is DateOnly a && Eval(dd.Right) is DateOnly b2 ? (decimal)(a.DayNumber - b2.DayNumber) : null;
                case DateAddNode da:
                    if (Eval(da.Date) is not DateOnly date || Eval(da.Days) is not decimal days || Math.Abs(days) > MaxDays) return null;
                    return date.AddDays((int)decimal.Truncate(days));
                case CallNode call:
                    return Call(call);
                default: return null;
            }
        }

        private object? Call(CallNode call)
        {
            var a = call.Args;
            switch (call.Name)
            {
                case "MINUTESBETWEEN":
                    return Eval(a[0]) is DateTime m1 && Eval(a[1]) is DateTime m2 ? (decimal)(m2 - m1).Ticks / TimeSpan.TicksPerMinute : null;
                case "MONTHSBETWEEN":
                    return DateOf(Eval(a[0])) is { } d1 && DateOf(Eval(a[1])) is { } d2 ? (decimal)Months(d1, d2) : null;
                case "ADDMONTHS":
                    if (Eval(a[0]) is not DateOnly ad || Eval(a[1]) is not decimal an || Math.Abs(an) > MaxDays) return null;
                    return ad.AddMonths((int)decimal.Truncate(an));
                case "EOMONTH":
                    // 月底（s3c K-09）：先加 n 個月（小數取整，同 ADDMONTHS），再落到那個月的最後一天
                    if (Eval(a[0]) is not DateOnly ed || Eval(a[1]) is not decimal en || Math.Abs(en) > MaxDays) return null;
                    var shifted = ed.AddMonths((int)decimal.Truncate(en));
                    return new DateOnly(shifted.Year, shifted.Month, DateTime.DaysInMonth(shifted.Year, shifted.Month));
                case "ADDMINUTES":
                    // 分鐘取整到整數（技術限制，bk 設計 TA-01）
                    if (Eval(a[0]) is not DateTime at || Eval(a[1]) is not decimal mn || Math.Abs(mn) > MaxDays * 1440) return null;
                    return at.AddMinutes((double)decimal.Truncate(mn));
                case "YEAR":
                    return DateOf(Eval(a[0])) is { } y ? (decimal)y.Year : null;
                case "MONTH":
                    return DateOf(Eval(a[0])) is { } mo ? (decimal)mo.Month : null;
                case "CEILING":
                    if (Eval(a[0]) is not decimal x || Eval(a[1]) is not decimal unit || unit <= 0) return null;
                    return decimal.Ceiling(x / unit) * unit;
            }

            // 有班別參數的日曆函數：班別參數在 parser 已確認是最後一個
            var max = call.Name == "SHIFTHOURS" ? 1 : call.Name is "WORKDAYS" or "WORKHOURS" ? 3 : 2;
            var schedule = a.Count == max ? ScheduleOf(a[^1]) : env.Calendar.Default;
            if (schedule is null) return null;
            var cal = env.Calendar;
            switch (call.Name)
            {
                case "SHIFTHOURS":
                    return (decimal)schedule.DailyWork.Ticks / TimeSpan.TicksPerHour;
                case "WORKDAYS":
                    if (DateOf(Eval(a[0])) is not { } w1 || DateOf(Eval(a[1])) is not { } w2) return null;
                    if (cal.Workdays(w1, w2, schedule) is { } n) return (decimal)n;
                    Issue = FormulaIssues.RangeTooLong;
                    return null;
                case "WORKHOURS":
                    if (Eval(a[0]) is not DateTime h1 || Eval(a[1]) is not DateTime h2) return null;
                    if (cal.WorkTime(h1, h2, schedule) is { } span)
                        return Math.Round((decimal)span.Ticks / TimeSpan.TicksPerHour, WorkHoursDigits, MidpointRounding.AwayFromZero);
                    Issue = FormulaIssues.RangeTooLong;
                    return null;
                case "ISWORKDAY":
                    return DateOf(Eval(a[0])) is { } iw ? cal.IsWorkday(iw, schedule) : null;
                case "DAYKIND":
                    return DateOf(Eval(a[0])) is { } dk ? cal.DayKind(dk, schedule) : null;
                case "SHIFTSTART":
                    return DateOf(Eval(a[0])) is { } ss && cal.Shift(ss, schedule) is { } s1 ? s1.Start : null;
                case "SHIFTEND":
                    return DateOf(Eval(a[0])) is { } se && cal.Shift(se, schedule) is { } s2 ? s2.End : null;
                default:
                    return null;
            }
        }

        /// <summary>
        /// 班別參數：文字是班別代號；參照欄位的值是班別 Id，空白（沒值、null、空字串）用公司預設班別（HRM 設計 §6.3）。
        /// 代號或 Id 找不到、值的格式不對回 null（函數結果空白）。
        /// </summary>
        private WorkScheduleSpec? ScheduleOf(FormulaNode node)
        {
            if (node is TextNode t) return env.Calendar.ByCode(t.Value);
            if (node is not FieldRefNode r || !fields.TryGetValue(r.FieldId, out var f)) return null;
            if (!values.TryGetValue(f.Key, out var raw) || raw is not { } v || v.ValueKind == JsonValueKind.Null
                || (v.ValueKind == JsonValueKind.String && v.GetString() is "")) return env.Calendar.Default;
            long? id = v.ValueKind switch
            {
                JsonValueKind.Number when v.TryGetInt64(out var n) => n,
                JsonValueKind.String when long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) => s,
                _ => null,
            };
            return id is { } sid ? env.Calendar.ById(sid) : null;
        }

        private static DateOnly? DateOf(object? v) => v switch
        {
            DateOnly d => d,
            DateTime t => DateOnly.FromDateTime(t),
            _ => null,
        };

        /// <summary>完整月數：最大的 n 使 a 加 n 個月（月底對齊）不晚於 b；b 早於 a 回負數。</summary>
        private static int Months(DateOnly a, DateOnly b)
        {
            if (b < a) return -Months(b, a);
            var n = (b.Year - a.Year) * 12 + b.Month - a.Month;
            if (a.AddMonths(n) > b) n--;
            return n;
        }

        private object? ReadField(Field f, IReadOnlyDictionary<string, JsonElement?> values)
        {
            if (!values.TryGetValue(f.Key, out var raw) || raw is not { } v
                || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;

            if (f.Type == FieldType.DateTime)
                return v.ValueKind == JsonValueKind.String && BusinessClock.TryParseWallClock(v.GetString()!, env.BusinessOffset, out var at)
                    ? at : null;

            var isDate = f.Type == FieldType.Date || (f.Type is FieldType.Formula or FieldType.Rollup && f.Config.ResultType == "date");
            if (isDate)
                return v.ValueKind == JsonValueKind.String
                    && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d : null;

            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDecimal(out var num)) return null;
            return f.Type == FieldType.Percent ? num / 100m : num;
        }
    }

    private static decimal RoundTo(decimal v, int digits, RoundMode mode)
    {
        if (mode == RoundMode.Nearest) return Math.Round(v, digits, MidpointRounding.AwayFromZero);
        var unit = 1m;
        for (var i = 0; i < digits; i++) unit *= 10m;
        var truncated = decimal.Truncate(v * unit) / unit;   // 趨近零
        if (mode == RoundMode.Down || truncated == v) return truncated;
        return truncated + Math.Sign(v) / unit;               // 遠離零
    }
}
