using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>收集送出的查詢文字，給「查詢次數不隨筆數增加」的測試（#613、#639）；須在 host 啟動前加進 <see cref="TestApp.Interceptors"/>。</summary>
internal sealed class SqlReads : DbCommandInterceptor
{
    public List<string> Sql { get; } = [];

    private void Seen(DbCommand command) { lock (Sql) Sql.Add(command.CommandText); }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    { Seen(command); return result; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    { Seen(command); return ValueTask.FromResult(result); }

    /// <summary>依主表分組的次數，失敗時看得出是哪張表在長。</summary>
    public string Summary() => string.Join("\n", Sql.GroupBy(s => Regex.Match(s, "FROM \"(\\w+)\"").Groups[1].Value)
        .OrderByDescending(g => g.Count()).Select(g => $"{g.Count(),4} {g.Key}"));
}
