using System.Linq.Expressions;
using DynamicModules.Domain.Authorization;
using Dapper;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Dialects;
using DynamicModules.Persistence.Dynamic.Query;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class RecordRepository(DynamicDbContext db, ISqlDialect dialect, IDatabaseErrors errors) : IRecordRepository
{
    public Task<Record?> GetAsync(long id, CancellationToken ct) =>
        db.Set<Record>().FirstOrDefaultAsync(r => r.Id == id && !r.DeleteFlag, ct);

    public async Task<IReadOnlyList<RecordLocation>> LocateAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : await db.Set<Record>().Where(r => ids.Contains(r.Id) && !r.DeleteFlag).Select(r => new RecordLocation(r.Id, r.ModuleId)).ToListAsync(ct);

    public Task<List<Record>> ListAllByModuleAsync(long moduleId, CancellationToken ct) =>
        db.Set<Record>().Where(r => r.ModuleId == moduleId).ToListAsync(ct);

    public IAsyncEnumerable<string> StreamAllValuesAsync(long moduleId, CancellationToken ct) =>
        db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId).Select(r => r.ValuesJson).AsAsyncEnumerable();

    public async Task<IReadOnlyList<RecordValues>> ListLiveValuesAsync(long moduleId, CancellationToken ct) =>
        await db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag).OrderBy(r => r.Id)
            .Select(r => new RecordValues(r.Id, r.ValuesJson)).ToListAsync(ct);

    public async Task<int> CountLiveMissingValueAsync(long moduleId, string fieldKey, CancellationToken ct)
    {
        // 鍵會進 SQLite 的 JSON 路徑字串，含引號或反斜線的不是系統產生的欄位鍵
        if (fieldKey.Contains('"') || fieldKey.Contains('\\')) throw new ArgumentException("欄位鍵含不允許的字元", nameof(fieldKey));
        var sql = $"SELECT COUNT(*) FROM \"Dynamic_Record\" r WHERE r.\"ModuleId\" = @m AND r.\"DeleteFlag\" = {dialect.Bool(false)} AND {dialect.JsonKeyEmpty("r.\"ValuesJson\"", "@k")}";
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(sql, new { m = moduleId, k = fieldKey }, transaction, cancellationToken: ct));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public Task<bool> AnyByModuleAsync(long moduleId, CancellationToken ct) =>
        db.Set<Record>().AnyAsync(r => r.ModuleId == moduleId, ct);

    public Task<int> CountByModuleAsync(long moduleId, CancellationToken ct) =>
        db.Set<Record>().CountAsync(r => r.ModuleId == moduleId && !r.DeleteFlag, ct);

    public Task<Record?> GetByHostAsync(long moduleId, string hostKey, CancellationToken ct) =>
        db.Set<Record>().FirstOrDefaultAsync(r => r.ModuleId == moduleId && r.HostKey == hostKey && !r.DeleteFlag, ct);

    public void Add(Record r) => db.Set<Record>().Add(r);

    public async Task<IReadOnlyList<Record>> ListForReportAsync(
        long moduleId, RecordScope scope, int limit, CancellationToken ct)
    {
        var query = db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag);
        query = query.WhereInScope(db, dialect, scope);
        return await query.OrderBy(r => r.Id).Take(limit).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Record>> ListWhereValuesInAsync(
        long moduleId, IReadOnlyList<FieldValueIn> filters, RecordScope scope, CancellationToken ct)
    {
        if (filters.Any(f => f.Values.Count == 0)) return [];
        var query = (filters.Count > 0 ? WhereValuesIn(filters) : db.Set<Record>()).AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag);
        query = query.WhereInScope(db, dialect, scope);
        return await query.OrderBy(r => r.Id).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Record>> ListByIdsAsync(long moduleId, IReadOnlyCollection<long> ids, CancellationToken ct) =>
        await db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag && ids.Contains(r.Id)).ToListAsync(ct);

    public async Task<IReadOnlySet<long>> ListVisibleIdsAsync(
        long moduleId, IReadOnlyCollection<long> ids, RecordScope scope, CancellationToken ct, bool includeDeleted = false)
    {
        if (ids.Count == 0) return new HashSet<long>();
        var query = db.Set<Record>().Where(r => r.ModuleId == moduleId && (includeDeleted || !r.DeleteFlag) && ids.Contains(r.Id));
        query = query.WhereInScope(db, dialect, scope);
        return (await query.Select(r => r.Id).ToListAsync(ct)).ToHashSet();
    }

    public async Task<IReadOnlyList<Record>> ListInScopeAsync(long moduleId, IReadOnlyCollection<long> ids, RecordScope scope, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var query = db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && ids.Contains(r.Id));
        return await query.WhereInScope(db, dialect, scope).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<RecordStub>> ListExistingAsync(long moduleId, IReadOnlyCollection<long> ids, CancellationToken ct) =>
        await db.Set<Record>().Where(r => r.ModuleId == moduleId && !r.DeleteFlag && ids.Contains(r.Id))
            .Select(r => new RecordStub(r.Id, r.Title, r.OwnerUserId)).ToListAsync(ct);

    public async Task<(IReadOnlyList<RecordStub> items, int total)> QueryLightAsync(
        long moduleId, string? keyword, RecordScope scope, int page, int size, CancellationToken ct,
        IReadOnlyList<FieldValueIn>? filters = null, IReadOnlyCollection<long>? ids = null, IReadOnlyCollection<long>? excludeIds = null)
    {
        if (filters?.Any(f => f.Values.Count == 0) == true || ids is { Count: 0 }) return ([], 0);
        var query = (filters is { Count: > 0 } ? WhereValuesIn(filters) : db.Set<Record>()).Where(r => r.ModuleId == moduleId && !r.DeleteFlag);
        query = query.WhereInScope(db, dialect, scope);
        if (keyword is not null) query = query.Where(r => r.Title.Contains(keyword));
        if (ids is not null) query = query.Where(r => ids.Contains(r.Id));
        if (excludeIds is { Count: > 0 }) query = query.Where(r => !excludeIds.Contains(r.Id));
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(r => r.Title).ThenBy(r => r.Id).Skip((page - 1) * size).Take(size)
            .Select(r => new RecordStub(r.Id, r.Title, r.OwnerUserId)).ToListAsync(ct);
        return (items, total);
    }

    /// <summary>直接比對記錄 JSON（守衛與上層過濾的欄位不一定建了索引）；回傳的查詢可以再接 LINQ 條件。</summary>
    private IQueryable<Record> WhereValuesIn(IReadOnlyList<FieldValueIn> filters)
    {
        var parameters = new List<object>();
        string Add(string value) { parameters.Add(value); return "{" + (parameters.Count - 1) + "}"; }
        var conditions = filters.Select(filter =>
        {
            // 鍵會進 SQLite 的 JSON 路徑字串，含引號或反斜線的不是系統產生的欄位鍵
            if (filter.FieldKey.Contains('"') || filter.FieldKey.Contains('\\')) throw new ArgumentException("欄位鍵含不允許的字元", nameof(filters));
            var key = dialect.JsonKeyText("\"ValuesJson\"", Add(filter.FieldKey));
            var inList = $"{key} IN ({string.Join(", ", filter.Values.Select(Add))})";
            return filter.IncludeMissing ? $"({inList} OR {key} IS NULL)" : inList;
        }).ToList();
        var sql = $"SELECT * FROM \"Dynamic_Record\" WHERE {string.Join(" AND ", conditions)}";
        return db.Set<Record>().FromSqlRaw(sql, [.. parameters]);
    }

    public async Task<(List<Record> items, int total)> QueryAsync(RecordQuery q, CancellationToken ct)
    {
        var (countSql, pageSql, parameters) = DynamicQueryBuilder.Build(q, dialect);
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(countSql, parameters, transaction, db.Database.GetCommandTimeout(), cancellationToken: ct));
            var items = (await connection.QueryAsync<Record>(new CommandDefinition(pageSql, parameters, transaction, db.Database.GetCommandTimeout(), cancellationToken: ct))).ToList();
            return (items, total);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>用屬性而不是建構子：查回 0 列時 SQLite 回報 COUNT 欄位是 BLOB，Dapper 依型別找不到建構子會拋錯（空看板變 500）。</summary>
    private sealed class GroupCountRow
    {
        public string? Key { get; set; }
        public long Count { get; set; }
    }

    public async Task<IReadOnlyList<GroupCount>> GroupCountAsync(RecordQuery q, Field groupBy, CancellationToken ct)
    {
        if (groupBy.Type is not (FieldType.Enum or FieldType.User or FieldType.Reference))
            throw new ArgumentException("看板只能依單選、使用者或參照欄位分組", nameof(groupBy));
        var (sql, parameters) = DynamicQueryBuilder.BuildGroupCount(q, groupBy, dialect);
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var rows = await connection.QueryAsync<GroupCountRow>(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
            return rows.Select(r => new GroupCount(r.Key, checked((int)r.Count))).ToList();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public async Task<RecordSetVersion> VersionAsync(RecordQuery q, CancellationToken ct)
    {
        var (sql, parameters) = DynamicQueryBuilder.BuildVersion(q, dialect);
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var row = await connection.QuerySingleAsync<VersionRow>(new CommandDefinition(sql, parameters, transaction, db.Database.GetCommandTimeout(), cancellationToken: ct));
            return new RecordSetVersion(row.Count, row.IdSum, row.LastModified);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed record VersionRow(long Count, long IdSum, string? LastModified);

    public async Task<(IReadOnlyList<Record> Items, int Total)> QueryByRefAsync(
        long fieldId, string refKey, RecordScope scope, int page, int size, CancellationToken ct)
    {
        var query = db.Set<Record>().AsNoTracking().Where(r => !r.DeleteFlag
            && db.Set<RecordIndex>().Any(x => x.RecordId == r.Id && x.FieldId == fieldId && x.RefKey == refKey));
        query = query.WhereInScope(db, dialect, scope);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(r => r.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return (items, total);
    }

    public async Task<IReadOnlyList<Record>> ListByRefAsync(long fieldId, string refKey, CancellationToken ct) =>
        await db.Set<Record>().Where(r => !r.DeleteFlag
                && db.Set<RecordIndex>().Any(x => x.RecordId == r.Id && x.FieldId == fieldId && x.RefKey == refKey))
            .OrderBy(r => r.Id).ToListAsync(ct);

    public async Task<IReadOnlyList<RecordWithPending>> ListInScopeWithPendingAsync(long moduleId, RecordScope scope, CancellationToken ct)
    {
        var pending = ApprovalInstanceStatus.Pending;
        return await db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag)
            .WhereInScope(db, dialect, scope)
            .Select(r => new RecordWithPending(r.Id, r.ValuesJson,
                db.Set<ApprovalInstance>().Any(i => i.RecordId == r.Id && i.Status == pending)))
            .ToListAsync(ct);
    }

    public async Task<ScopedRows> ListByRefInScopeAsync(long fieldId, string refKey, RecordScope scope, CancellationToken ct)
    {
        var linked = db.Set<Record>().AsNoTracking().Where(r => !r.DeleteFlag
            && db.Set<RecordIndex>().Any(x => x.RecordId == r.Id && x.FieldId == fieldId && x.RefKey == refKey));
        var rows = await ScopedAsync(linked, scope, null, ct);
        return new ScopedRows(rows.Where(r => r.InScope).Select(r => r.Record).ToList(), rows.Any(r => !r.InScope));
    }

    public async Task<ScopedMatches> ListByRefKeysInScopeAsync(long fieldId, IReadOnlyCollection<string> refKeys, RecordScope scope, CancellationToken ct)
    {
        if (refKeys.Count == 0) return new ScopedMatches([], false);
        var (matched, keyOf) = ByRefKeys(fieldId, refKeys);
        var linked = db.Set<Record>().AsNoTracking().Where(r => !r.DeleteFlag && matched.Any(x => x.RecordId == r.Id));
        var rows = await ScopedAsync(linked, scope, keyOf, ct);
        return new ScopedMatches(rows.Where(r => r.InScope).Select(r => new RefMatch(r.Record, r.RefKey!)).ToList(), rows.Any(r => !r.InScope));
    }

    public async Task<IReadOnlyList<RefMatch>> ListByRefKeyMatchesAsync(long fieldId, IReadOnlyCollection<string> refKeys, CancellationToken ct)
    {
        if (refKeys.Count == 0) return [];
        var (matched, keyOf) = ByRefKeys(fieldId, refKeys);
        var linked = db.Set<Record>().Where(r => !r.DeleteFlag && matched.Any(x => x.RecordId == r.Id));
        var rows = await ScopedAsync(linked, RecordScope.All, keyOf, ct);
        return rows.Select(r => new RefMatch(r.Record, r.RefKey!)).ToList();
    }

    /// <summary>命中這些鍵的索引列，與「一筆記錄命中的鍵」運算式。</summary>
    private (IQueryable<RecordIndex> Matched, Expression<Func<Record, string?>> KeyOf) ByRefKeys(long fieldId, IReadOnlyCollection<string> refKeys)
    {
        var keys = refKeys.Distinct().ToList();
        var matched = db.Set<RecordIndex>().Where(x => x.FieldId == fieldId && x.RefKey != null && keys.Contains(x.RefKey));
        return (matched, r => matched.Where(x => x.RecordId == r.Id).OrderBy(x => x.RefKey).Select(x => x.RefKey).FirstOrDefault());
    }

    private async Task<List<ScopedRow>> ScopedAsync(
        IQueryable<Record> linked, RecordScope scope, Expression<Func<Record, string?>>? keyOf, CancellationToken ct)
    {
        // 範圍述詞放進投影：同一次查詢讀出每列在不在範圍內，範圍外的列只拿來回報 AnyOutside（#539 修正第三輪）
        var inScope = scope.IsAll ? _ => true : RecordScopeQuery.Predicate(db, dialect, scope);
        var row = inScope.Parameters[0];
        var bindings = new List<MemberBinding>
        {
            Expression.Bind(typeof(ScopedRow).GetProperty(nameof(ScopedRow.Record))!, row),
            Expression.Bind(typeof(ScopedRow).GetProperty(nameof(ScopedRow.InScope))!, inScope.Body),
        };
        if (keyOf is not null)
            bindings.Add(Expression.Bind(typeof(ScopedRow).GetProperty(nameof(ScopedRow.RefKey))!,
                ReplacingExpressionVisitor.Replace(keyOf.Parameters[0], row, keyOf.Body)));
        var flagged = Expression.Lambda<Func<Record, ScopedRow>>(Expression.MemberInit(Expression.New(typeof(ScopedRow)), bindings), row);
        return await linked.OrderBy(r => r.Id).Select(flagged).ToListAsync(ct);
    }

    private sealed class ScopedRow
    {
        public Record Record { get; init; } = null!;
        public bool InScope { get; init; }
        public string? RefKey { get; init; }
    }

    public async Task<IReadOnlyList<Record>> ListByRefKeysAsync(long fieldId, IReadOnlyCollection<string> refKeys, CancellationToken ct)
    {
        if (refKeys.Count == 0) return [];
        var keys = refKeys.Distinct().ToList();
        return await db.Set<Record>().Where(r => !r.DeleteFlag
                && db.Set<RecordIndex>().Any(x => x.RecordId == r.Id && x.FieldId == fieldId && x.RefKey != null && keys.Contains(x.RefKey)))
            .OrderBy(r => r.Id).ToListAsync(ct);
    }

    public Task<int> CountByRefFieldAsync(long moduleId, long fieldId, CancellationToken ct) =>
        db.Set<Record>().CountAsync(r => r.ModuleId == moduleId && !r.DeleteFlag
            && db.Set<RecordIndex>().Any(x => x.RecordId == r.Id && x.FieldId == fieldId && x.RefKey != null && x.RefKey != ""), ct);

    public async Task<IReadOnlyList<long>> ListDetailRowIdsAsync(long detailFieldId, string parentKey, CancellationToken ct) =>
        await db.Set<RecordIndex>().Where(x => x.FieldId == detailFieldId && x.RefKey == parentKey)
            .Select(x => x.RecordId).Distinct().ToListAsync(ct);

    public async Task RemoveFieldIndexAsync(long recordId, long fieldId, CancellationToken ct)
    {
        await db.Set<RecordIndex>().Where(x => x.RecordId == recordId && x.FieldId == fieldId).ExecuteDeleteAsync(ct);
        Detach(x => x.RecordId == recordId && x.FieldId == fieldId);
    }

    public async Task ReplaceIndexAsync(Record record, IReadOnlyList<RecordIndex> rows, CancellationToken ct)
    {
        if (record.Id == 0)
        {
            record.Index = rows.ToList();
            return;
        }
        await db.Set<RecordIndex>().Where(x => x.RecordId == record.Id).ExecuteDeleteAsync(ct);
        Detach(x => x.RecordId == record.Id);
        foreach (var row in rows) row.RecordId = record.Id;
        db.Set<RecordIndex>().AddRange(rows);
    }

    public async Task ReplaceFieldIndexAsync(long fieldId, IReadOnlyList<RecordIndex> rows, CancellationToken ct)
    {
        await db.Set<RecordIndex>().Where(x => x.FieldId == fieldId).ExecuteDeleteAsync(ct);
        Detach(x => x.FieldId == fieldId);
        db.Set<RecordIndex>().AddRange(rows);
    }

    /// <summary>ExecuteDelete 繞過 change tracker；同一個 context 內已追蹤的舊列要移除，否則重新加入會鍵衝突。</summary>
    private void Detach(Func<RecordIndex, bool> match)
    {
        foreach (var e in db.ChangeTracker.Entries<RecordIndex>().Where(e => match(e.Entity)).ToList())
            e.State = EntityState.Detached;
    }

    public Task<List<Record>> ListBatchByModuleAsync(long moduleId, long afterId, int take, CancellationToken ct, bool withDeletedBatches = false) =>
        db.Set<Record>().Where(r => r.ModuleId == moduleId && (!r.DeleteFlag || withDeletedBatches && r.DeleteBatchId != null) && r.Id > afterId).OrderBy(r => r.Id).Take(take).ToListAsync(ct);

    public async Task ClearFieldIndexAsync(long fieldId, CancellationToken ct)
    {
        await db.Set<RecordIndex>().Where(x => x.FieldId == fieldId).ExecuteDeleteAsync(ct);
        Detach(x => x.FieldId == fieldId);
    }

    public void AddIndexRows(IReadOnlyList<RecordIndex> rows) => db.Set<RecordIndex>().AddRange(rows);

    public void ReleaseTracked(IReadOnlyList<Record> batch)
    {
        var ids = batch.Select(r => r.Id).ToHashSet();
        foreach (var e in db.ChangeTracker.Entries<RecordIndex>().Where(e => ids.Contains(e.Entity.RecordId)).ToList()) e.State = EntityState.Detached;
        foreach (var r in batch) db.Entry(r).State = EntityState.Detached;
    }

    public async Task<bool> NeedsScaledBackfillAsync(long fieldId, int scale, CancellationToken ct)
    {
        if (await db.Set<RecordIndex>().AnyAsync(x => x.FieldId == fieldId && x.NumberValue != null && x.ScaledValue == null, ct)) return true;
        // 逐列比對 ScaledValue 與依 NumberValue 重算的值，全程用 decimal、要求完全相等：
        // 欄位值只有 15 位有效數字，double 轉 decimal 後正好是原值，不會像 double 乘法那樣在大數值上失準而被迫略過。
        // 誤判（多回填一次）無害；漏判會讓舊小數位的 ScaledValue 被加總，所以不設容差、不跳過任何列。
        var factor = 1m;
        for (var i = 0; i < scale; i++) factor *= 10m;
        var rows = db.Set<RecordIndex>().AsNoTracking()
            .Where(x => x.FieldId == fieldId && x.NumberValue != null && x.ScaledValue != null)
            .Select(x => new { x.NumberValue, x.ScaledValue });
        await foreach (var r in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            decimal expected;
            try
            {
                expected = Math.Round((decimal)r.NumberValue!.Value * factor, 0, MidpointRounding.AwayFromZero);
            }
            catch (OverflowException)
            {
                return true;   // 放大後連 decimal 都放不下，索引不可能是依這個小數位算的
            }
            if (expected != r.ScaledValue!.Value) return true;
        }
        return false;
    }

    private sealed record AggregateRow(long Count, long ScaledSum, long MissingScaled);

    public async Task<AggregateResult> AggregateAsync(AggregateQuery query, CancellationToken ct)
    {
        var (sql, parameters) = DynamicQueryBuilder.BuildAggregate(query, dialect);
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var row = await connection.QuerySingleAsync<AggregateRow>(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
            return new AggregateResult(row.Count, row.ScaledSum, row.MissingScaled);
        }
        catch (System.Data.Common.DbException e) when (errors.IsNumericOverflow(e))
        {
            throw new AggregateOverflowException(e);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public async Task<List<BalanceSumRow>> SumBalanceAsync(BalanceSumQuery query, CancellationToken ct)
    {
        var (sql, parameters) = DynamicQueryBuilder.BuildBalanceSum(query, dialect);
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var rows = await connection.QueryAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
            return rows.Cast<IDictionary<string, object?>>().Select(r => new BalanceSumRow(
                query.DimFieldIds.Select((_, k) => r[$"K{k}"] as string).ToList(),
                Convert.ToInt64(r["ScaledSum"], System.Globalization.CultureInfo.InvariantCulture),
                Convert.ToInt64(r["MissingScaled"], System.Globalization.CultureInfo.InvariantCulture))).ToList();
        }
        catch (System.Data.Common.DbException e) when (errors.IsNumericOverflow(e))
        {
            throw new AggregateOverflowException(e);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>日期時間欄位（不含日期欄位）的 Id。</summary>
    private Task<List<long>> DateTimeFieldIdsAsync(CancellationToken ct) =>
        db.Set<Field>().Where(f => f.Type == FieldType.DateTime).Select(f => f.Id).ToListAsync(ct);

    public async Task<(int Count, DateTime? Min, DateTime? Max)> DateTimeIndexOutOfShiftRangeAsync(TimeSpan delta, CancellationToken ct)
    {
        if (delta == TimeSpan.Zero) return (0, null, null);
        var fieldIds = await DateTimeFieldIdsAsync(ct);
        var rows = db.Set<RecordIndex>().Where(i => i.DateValue != null && fieldIds.Contains(i.FieldId));
        // 界線值以 Unspecified 傳入：索引是營運時區的牆上時間（PostgreSQL 的 timestamp）
        var bound = DateTime.SpecifyKind(delta > TimeSpan.Zero ? DateTime.MaxValue - delta : DateTime.MinValue - delta, DateTimeKind.Unspecified);
        var outside = delta > TimeSpan.Zero ? rows.Where(i => i.DateValue > bound) : rows.Where(i => i.DateValue < bound);
        var count = await outside.CountAsync(ct);
        if (count == 0) return (0, null, null);
        return (count, await outside.MinAsync(i => i.DateValue, ct), await outside.MaxAsync(i => i.DateValue, ct));
    }

    /// <summary>EF 的 ExecuteUpdate 加 AddMinutes，不寫 raw SQL；兩種資料庫已由 TimeZoneChangeTests 驗證（含上下限）。</summary>
    public async Task<int> ShiftDateTimeIndexAsync(TimeSpan delta, CancellationToken ct)
    {
        if (delta == TimeSpan.Zero) return 0;
        var minutes = delta.TotalMinutes;
        var fieldIds = await DateTimeFieldIdsAsync(ct);
        return await db.Set<RecordIndex>().Where(i => i.DateValue != null && fieldIds.Contains(i.FieldId)).ExecuteUpdateAsync(s => s.SetProperty(i => i.DateValue, i => i.DateValue!.Value.AddMinutes(minutes)), ct);
    }
}
