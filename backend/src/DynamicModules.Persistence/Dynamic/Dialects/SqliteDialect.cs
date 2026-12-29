namespace DynamicModules.Persistence.Dynamic.Dialects;

public sealed class SqliteDialect : ISqlDialect
{
    public string Paginate(string selectSql, string orderBy) =>
        $"{selectSql} ORDER BY {orderBy} LIMIT @limit OFFSET @offset";

    public string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    public string Bool(bool value) => value ? "1" : "0";

    public string LikeIgnoreCase(string column, string param) => $@"{column} LIKE {param} ESCAPE '\'";

    // SQLite 的 LIKE 預設不分大小寫（ASCII）；instr／substr 是二進位比較
    public string ContainsCaseSensitive(string column, string param) => $"instr({column}, {param}) > 0";

    public string StartsWithCaseSensitive(string column, string param) => $"substr({column}, 1, length({param})) = {param}";

    public string DateBucket(string column, string? bucket)
    {
        // ISO 週：該週的星期四決定年份與週次（週一到週日為一週）；'-3 days' 再 'weekday 4' 一定落在同一週的星期四
        var thursday = $"date({column}, '-3 days', 'weekday 4')";
        return bucket switch
        {
            null or "day" => $"date({column})",
            "week" => $"CASE WHEN {column} IS NULL THEN NULL ELSE strftime('%Y', {thursday}) || '-W' || printf('%02d', (CAST(strftime('%j', {thursday}) AS INTEGER) - 1) / 7 + 1) END",
            "month" => $"strftime('%Y-%m', {column})",
            "quarter" => $"CASE WHEN {column} IS NULL THEN NULL ELSE strftime('%Y', {column}) || '-Q' || ((CAST(strftime('%m', {column}) AS INTEGER) - 1) / 3 + 1) END",
            "year" => $"strftime('%Y', {column})",
            _ => throw new ArgumentException($"未知的分桶：{bucket}", nameof(bucket)),
        };
    }

    public string IndexHint(string index) => $" INDEXED BY {index}";

    public string OrderedJoin() => "CROSS JOIN";

    // 參照欄位存的是數字：轉成文字才能和字串參數比對（PostgreSQL 的 ->> 本來就回文字）
    public string JsonKeyText(string column, string param) => $"CAST(json_extract({column}, ('$.\"' || {param} || '\"')) AS TEXT)";

    // json_type 對缺鍵、根不是物件都回 NULL；空白字串用 trim 去掉 ASCII 空白（空格、\t \n \v \f \r）
    public string JsonKeyEmpty(string column, string param)
    {
        var path = $"('$.\"' || {param} || '\"')";
        var type = $"json_type({column}, {path})";
        return $"({type} IS NULL OR {type} = 'null' "
            + $"OR ({type} = 'text' AND trim(json_extract({column}, {path}), ' ' || char(9, 10, 11, 12, 13)) = '') "
            + $"OR ({type} = 'array' AND json_array_length({column}, {path}) = 0))";
    }

    // json_extract 對數字回 REAL 或 INTEGER；ROUND 收掉浮點尾差（索引本身由 decimal 精確算出）
    public string JsonKeyScaled(string column, string param, int scale)
    {
        var path = $"('$.\"' || {param} || '\"')";
        return $"(CASE WHEN json_type({column}, {path}) IN ('integer', 'real') THEN CAST(ROUND(json_extract({column}, {path}) * {Pow10(scale)}) AS INTEGER) END)";
    }

    public string TextToId(string expression) =>
        $"(CASE WHEN {expression} <> '' AND length({expression}) <= 18 AND {expression} NOT GLOB '*[^0-9]*' THEN CAST({expression} AS INTEGER) END)";

    private static string Pow10(int scale) => "1" + new string('0', scale);
}
