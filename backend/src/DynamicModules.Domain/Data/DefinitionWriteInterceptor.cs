using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DynamicModules.Domain.Data;

/// <summary>
/// 模組定義快取的失效訊號（#264）：這個 context 送出任何可能改到定義表的命令（SaveChanges、ExecuteUpdate、ExecuteDelete、raw SQL），
/// 或回滾到 savepoint，就把 <see cref="DynamicDbContext.DefinitionStamp"/> 往前推。刻意保守、不逐筆精算：
/// 非 LINQ 查詢的命令只要提到定義表名就算寫入。繞過 EF 直接用連線寫定義表不在偵測範圍，產品程式不得那樣寫。
/// </summary>
public sealed class DefinitionWriteInterceptor : DbCommandInterceptor, IDbTransactionInterceptor
{
    public static readonly DefinitionWriteInterceptor Instance = new();

    /// <summary>
    /// 模組含子表查詢涵蓋的表；快取的內容多一種，這裡要跟著加（ModuleDefinitionCacheTests 逐表驗）。
    /// 寫死表名而不向模型查詢：本檔碰得到命令物件，授權寫入清單（PAX23-6）不准這類檔案在執行期取表名。
    /// </summary>
    private static readonly Regex Tables = new(@"\bDynamic_(Module|Block|Field|FieldOption|Rule|Workflow)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static void Observe(DbCommand command, CommandEventData data)
    {
        if (data.CommandSource == CommandSource.LinqQuery || data.Context is not DynamicDbContext db) return;
        if (Tables.IsMatch(command.CommandText)) db.InvalidateDefinitions();
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Observe(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Observe(command, eventData);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Observe(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Observe(command, eventData);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Observe(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Observe(command, eventData);
        return ValueTask.FromResult(result);
    }

    public void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData) =>
        (eventData.Context as DynamicDbContext)?.InvalidateDefinitions();

    public Task RolledBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        RolledBackToSavepoint(transaction, eventData);
        return Task.CompletedTask;
    }
}
