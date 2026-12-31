namespace DynamicModules.Persistence.Dynamic.Dialects;

/// <summary>
/// PostgreSQL 方言（PostgreSQL provider 設計 §5.5）。字串欄位在 PostgreSQL 一律 <c>COLLATE "C"</c>（§5.4），
/// 所以 <c>strpos</c>／<c>left</c> 的區分大小寫比較、<c>ILIKE</c> 只對 ASCII 不分大小寫，結果都與 SQLite 相同。
/// </summary>
public sealed class PostgresDialect : ISqlDialect
{
    public string Paginate(string selectSql, string orderBy) =>
        $"{selectSql} ORDER BY {orderBy} LIMIT @limit OFFSET @offset";

    // standard_conforming_strings 開啟時（預設）ESCAPE '\' 合法，跳脫規則與 SQLite 相同
    public string EscapeLike(string value) =>
        value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    public string Bool(bool value) => value ? "TRUE" : "FALSE";

    public string LikeIgnoreCase(string column, string param) => $@"{column} ILIKE {param} ESCAPE '\'";

    public string ContainsCaseSensitive(string column, string param) => $"strpos({column}, {param}) > 0";

    public string StartsWithCaseSensitive(string column, string param) => $"left({column}, length({param})) = {param}";

    /// <summary>
    /// 與 SQLite 版逐字相同的分桶字串（等價測試把關）：ISO 週用 <c>IYYY</c>／<c>IW</c>（週一開始、該週星期四所在的年），
    /// 週次固定兩位數；雙引號內是字面文字。欄位為 NULL 時 <c>to_char</c> 回 NULL。
    /// </summary>
    public string DateBucket(string column, string? bucket) => bucket switch
    {
        null or "day" => $"to_char({column}, 'YYYY-MM-DD')",
        "week" => $"to_char({column}, 'IYYY-\"W\"IW')",
        "month" => $"to_char({column}, 'YYYY-MM')",
        "quarter" => $"to_char({column}, 'YYYY-\"Q\"Q')",
        "year" => $"to_char({column}, 'YYYY')",
        _ => throw new ArgumentException($"未知的分桶：{bucket}", nameof(bucket)),
    };

    public string IndexHint(string index) => "";

    public string OrderedJoin() => "JOIN";

    public string JsonKeyText(string column, string param) => $"(({column})::json ->> CAST({param} AS text))";

    // ValuesJson 在 PostgreSQL 是 text。用 json（不是 jsonb，不重排、解析較輕），子查詢讓每列只解析一次；根不是物件時 -> 回 NULL。
    // btrim 去掉與 SQLite 版相同的 ASCII 空白。已知限制：值裡有 \u0000 或孤立代理字元跳脫時 PostgreSQL 的 json 與 jsonb 都會丟錯（System.Text.Json 不會）；
    // 正常寫入路徑寫不進這種值。
    public string JsonKeyEmpty(string column, string param) =>
        $"(SELECT v IS NULL OR json_typeof(v) = 'null' "
        + $"OR (json_typeof(v) = 'string' AND btrim(v #>> '{{}}', E' \t\n\v\f\r') = '') "
        + $"OR (json_typeof(v) = 'array' AND json_array_length(v) = 0) "
        + $"FROM (SELECT ({column})::json -> CAST({param} AS text) AS v) x)";

    // numeric 全程精確；CASE 先看型別，不是數字的值不會進轉型。超出 BIGINT 是 NULL（索引也放不下），不讓轉型拋例外
    public string JsonKeyScaled(string column, string param, int scale) =>
        $"(SELECT CASE WHEN n BETWEEN {long.MinValue} AND {long.MaxValue} THEN CAST(n AS BIGINT) END "
        + $"FROM (SELECT CASE WHEN json_typeof(({column})::json -> CAST({param} AS text)) = 'number' "
        + $"THEN ROUND((({column})::json ->> CAST({param} AS text))::numeric * 1{new string('0', scale)}) END AS n) x)";

    // 19 位的純數字長度相同，文字大小就是數值大小；COLLATE "C" 讓比較不受資料庫定序影響
    public string TextToId(string expression) =>
        $"(CASE WHEN {expression} ~ '^[0-9]{{1,18}}$' OR ({expression} ~ '^[0-9]{{19}}$' AND {expression} COLLATE \"C\" <= '{long.MaxValue}') "
        + $"THEN CAST({expression} AS BIGINT) END)";
}
