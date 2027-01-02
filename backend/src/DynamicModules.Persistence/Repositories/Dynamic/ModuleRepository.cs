using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class ModuleRepository(DynamicDbContext db) : IModuleRepository
{
    // 定義快取（#264）：只活在這個 repository（DI scope）與目前這一個交易裡。交易中的讀取本來就一致（見 WithChildren 的說明），
    // 交易外一律不快取；換交易、或定義版次前進（任何定義寫入、savepoint 回滾）就整個丟掉。
    private (Guid Transaction, long Stamp) _cachedAt;
    // 追蹤中的完整模組。ChangeTracker.Clear() 之後實體脫離追蹤，一律重查，不把脫離追蹤的實體交給呼叫端。
    private readonly Dictionary<long, Module> _full = [];
    // 全部模組含區塊與欄位（AsNoTracking），給下面幾個唯讀查詢共用：呼叫端拿到的實體是共用的，不可修改。
    private List<Module>? _all;

    private bool Cacheable()
    {
        if (db.Database.CurrentTransaction is not { } tx)
        {
            Forget();
            return false;
        }
        var now = (tx.TransactionId, db.DefinitionStamp);
        if (now != _cachedAt)
        {
            Forget();
            _cachedAt = now;
        }
        return true;
    }

    private void Forget()
    {
        _full.Clear();
        _all = null;
        _cachedAt = default;
    }

    private async Task<Module?> FullAsync(Func<Module, bool> match, Func<IQueryable<Module>, Task<Module?>> query)
    {
        var cacheable = Cacheable();
        if (cacheable && _full.Values.FirstOrDefault(match) is { } hit && db.Entry(hit).State != EntityState.Detached) return hit;
        var module = await query(WithChildren());
        if (cacheable && module is not null) _full[module.Id] = module;
        return module;
    }

    private async Task<List<Module>> AllAsync(CancellationToken ct)
    {
        var cacheable = Cacheable();
        if (cacheable && _all is not null) return _all;
        var modules = await db.Set<Module>().AsNoTracking().Include(m => m.Blocks).ThenInclude(b => b.Fields)
            .OrderBy(m => m.Id).ToListAsync(ct);
        if (cacheable) _all = modules;
        return modules;
    }

    public void RemoveWorkflow(Workflow w) => db.Set<Workflow>().Remove(w);

    public Task<List<Workflow>> ListWorkflowsTrackedAsync(CancellationToken ct) => db.Set<Workflow>().OrderBy(w => w.Id).ToListAsync(ct);

    public Task<Module?> GetByKeyAsync(string key, bool includeChildren, CancellationToken ct) => includeChildren
        ? FullAsync(m => m.Key == key, q => q.FirstOrDefaultAsync(m => m.Key == key, ct))
        : db.Set<Module>().FirstOrDefaultAsync(m => m.Key == key, ct);

    public Task<Module?> GetByIdAsync(long id, bool includeChildren, CancellationToken ct) => includeChildren
        ? FullAsync(m => m.Id == id, q => q.FirstOrDefaultAsync(m => m.Id == id, ct))
        : db.Set<Module>().FirstOrDefaultAsync(m => m.Id == id, ct);

    public async Task<IReadOnlyList<Module>> GetByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var cacheable = Cacheable();
        var found = new List<Module>();
        var missing = new List<long>();
        foreach (var id in ids.Distinct())
            if (cacheable && _full.TryGetValue(id, out var hit) && db.Entry(hit).State != EntityState.Detached) found.Add(hit);
            else missing.Add(id);
        if (missing.Count == 0) return found;
        var loaded = await WithChildren().Where(m => missing.Contains(m.Id)).ToListAsync(ct);
        if (cacheable)
            foreach (var module in loaded) _full[module.Id] = module;
        found.AddRange(loaded);
        return found;
    }

    // 區塊→欄位→選項與規則是兩條平行的集合，單條 JOIN 會得到「選項列數 × 規則數」的笛卡兒積，模組變大時急遽放大，所以能拆就拆成多條查詢。
    // 但拆開後幾條 SQL 之間不是同一個快照：只在「目前 DbContext 已在交易中」才拆，其餘維持單條查詢（#254 審查必修）。
    // 交易中的讀取是一致的：EF 自己開的交易（EfTransactionManager／PostgresTransactionManager）一開始就持有全庫寫入鎖
    // （SQLite 的 BEGIN IMMEDIATE＋WriteGate；PostgreSQL 的 pg_advisory_xact_lock，見 PostgresWriteLockInterceptor），
    // 其他寫入者無法在這段期間提交欄位修改；報表唯讀快照用 UseTransaction 接進來、不取鎖，但本身是快照隔離
    // （PostgreSQL RepeatableRead、SQLite 讀取交易），讀取同樣一致。不在交易中（例如 GET）沒有這兩種保證，不能拆。
    private IQueryable<Module> WithChildren()
    {
        var query = db.Set<Module>().Include(m => m.Blocks).ThenInclude(b => b.Fields).ThenInclude(f => f.Options)
            .Include(m => m.Rules.OrderBy(r => r.Sequence)).Include(m => m.Workflow);
        return db.Database.CurrentTransaction is not null ? query.AsSplitQuery() : query;
    }

    public Task<Module?> GetByBlockIdAsync(long blockId, CancellationToken ct) =>
        WithChildren().FirstOrDefaultAsync(m => m.Blocks.Any(b => b.Id == blockId), ct);

    public Task<Module?> GetByFieldIdAsync(long fieldId, CancellationToken ct) =>
        WithChildren().FirstOrDefaultAsync(m => m.Blocks.Any(b => b.Fields.Any(f => f.Id == fieldId)), ct);

    public Task<Module?> ReadByKeyAsync(string key, CancellationToken ct) =>
        WithChildren().AsNoTracking().FirstOrDefaultAsync(m => m.Key == key, ct);

    public Task<Module?> ReadByFieldIdAsync(long fieldId, CancellationToken ct) =>
        WithChildren().AsNoTracking().FirstOrDefaultAsync(m => m.Blocks.Any(b => b.Fields.Any(f => f.Id == fieldId)), ct);

    public Task<Module?> GetByOptionIdAsync(long optionId, CancellationToken ct) =>
        WithChildren().FirstOrDefaultAsync(
            m => m.Blocks.Any(b => b.Fields.Any(f => f.Options.Any(o => o.Id == optionId))), ct);

    public async Task<HashSet<string>> ListUserIdsAsync(CancellationToken ct) =>
        (await db.Set<AppUser>().AsNoTracking().Select(u => u.UserId).ToListAsync(ct)).ToHashSet();

    public Task<bool> KeyExistsAsync(string key, CancellationToken ct) =>
        db.Set<Module>().AnyAsync(m => m.Key == key, ct);

    public Task<bool> HostEntityExistsAsync(string hostEntityKey, CancellationToken ct) =>
        db.Set<Module>().AnyAsync(m => m.HostEntityKey == hostEntityKey, ct);

    public Task<IReadOnlyList<(Module Source, Field Field)>> ListIncomingReferenceFieldsAsync(string targetModuleKey, CancellationToken ct) =>
        ListIncomingReferenceFieldsAsync(new HashSet<string>(StringComparer.Ordinal) { targetModuleKey }, ct);

    public async Task<IReadOnlyList<(Module Source, Field Field)>> ListIncomingReferenceFieldsAsync(IReadOnlySet<string> targetModuleKeys, CancellationToken ct)
    {
        var modules = await AllAsync(ct);
        return modules
            .SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (Source: m, Field: f)))
            .Where(x => x.Field is { Type: FieldType.Reference, Status: FieldStatus.Active }
                        && x.Field.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } t && targetModuleKeys.Contains(t.Key))
            .OrderBy(x => x.Field.Id).ToList();
    }

    public async Task<IReadOnlyList<(Module Source, Field Field)>> ListEntityReferenceFieldsAsync(string entityKey, CancellationToken ct)
    {
        var modules = await AllAsync(ct);
        return modules
            .SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (Source: m, Field: f)))
            .Where(x => x.Field.Type == FieldType.Reference
                        && x.Field.Config.RefTarget is { Kind: ReferenceTarget.EntityKind } t && t.Key == entityKey)
            .OrderBy(x => x.Field.Id).ToList();
    }

    public async Task<bool> IsReferencedAsync(string targetModuleKey, CancellationToken ct)
    {
        var fields = await db.Set<Field>().AsNoTracking().Where(f => f.Type == FieldType.Reference).ToListAsync(ct);
        return fields.Any(f => f.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } t && t.Key == targetModuleKey);
    }

    public async Task<IReadOnlyList<(Module Child, Field ParentField)>> ListDetailModulesAsync(string parentKey, CancellationToken ct) =>
        (await ListIncomingReferenceFieldsAsync(parentKey, ct))
        .Where(x => x.Field.Config.Relation == ReferenceRelation.Detail)
        .Select(x => (x.Source, x.Field)).ToList();

    public async Task<IReadOnlyDictionary<string, string>> ListDetailParentKeysAsync(CancellationToken ct)
    {
        var modules = await AllAsync(ct);
        return modules.Select(m => (m.Key, Parent: ModuleRelations.ParentKeyOf(m)))
            .Where(x => x.Parent is not null).ToDictionary(x => x.Key, x => x.Parent!);
    }

    public async Task<IReadOnlyList<(Module Parent, Field Rollup, Field Source)>> ListRollupsBySourceModuleAsync(
        long sourceModuleId, CancellationToken ct)
    {
        // 快取沒有全部模組時先只看彙總欄位（pf1 §8）：只載入有彙總以本模組欄位為來源的模組與本模組（開啟、設計器多半一個都沒有，直接回空），
        // 不必整份載入；結果的計算與整份載入相同
        List<Module> modules;
        if (Cacheable() && _all is not null) modules = _all;
        else
        {
            var parents = await RollupParentsAsync(sourceModuleId, ct);
            if (parents.Count == 0) return [];
            modules = await db.Set<Module>().AsNoTracking().Include(m => m.Blocks).ThenInclude(b => b.Fields)
                .Where(m => m.Id == sourceModuleId || parents.Contains(m.Id)).OrderBy(m => m.Id).ToListAsync(ct);
        }
        var sourceFields = modules.Where(m => m.Id == sourceModuleId)
            .SelectMany(m => m.Blocks.SelectMany(b => b.Fields)).ToDictionary(f => f.Id);
        return modules
            .SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (Parent: m, Rollup: f)))
            .Where(x => x.Rollup is { Type: FieldType.Rollup, Status: FieldStatus.Active, Config.Rollup: not null }
                        && sourceFields.ContainsKey(x.Rollup.Config.Rollup!.SourceFieldId))
            .OrderBy(x => x.Rollup.Id)
            .Select(x => (x.Parent, x.Rollup, sourceFields[x.Rollup.Config.Rollup!.SourceFieldId])).ToList();
    }

    /// <summary>有啟用中的彙總欄位以這個模組（經區塊）的欄位為來源的模組 Id（經區塊）；條件同 <see cref="ListRollupsBySourceModuleAsync"/>。</summary>
    private async Task<List<long>> RollupParentsAsync(long sourceModuleId, CancellationToken ct)
    {
        var rollups = (await db.Set<Block>().AsNoTracking().SelectMany(b => b.Fields, (b, f) => new { b.ModuleId, f.Type, f.Status, f.Config })
                .Where(x => x.Type == FieldType.Rollup && x.Status == FieldStatus.Active).Select(x => new { x.ModuleId, x.Config }).ToListAsync(ct))
            .Where(x => x.Config.Rollup is not null).Select(x => (x.ModuleId, Source: x.Config.Rollup!.SourceFieldId)).ToList();
        if (rollups.Count == 0) return [];
        var sources = rollups.Select(x => x.Source).Distinct().ToList();
        var inSource = (await db.Set<Block>().AsNoTracking().Where(b => b.ModuleId == sourceModuleId)
            .SelectMany(b => b.Fields).Where(f => sources.Contains(f.Id)).Select(f => f.Id).ToListAsync(ct)).ToHashSet();
        return rollups.Where(x => inSource.Contains(x.Source)).Select(x => x.ModuleId).Distinct().ToList();
    }

    public void Add(Module m) => db.Set<Module>().Add(m);

    public void Remove(Module m) => db.Set<Module>().Remove(m);

    public Task<List<Module>> ListAsync(CancellationToken ct) =>
        db.Set<Module>().AsNoTracking().OrderBy(m => m.Id).ToListAsync(ct);

    public Task<List<Module>> ListReadableAsync(CancellationToken ct) =>
        db.Set<Module>().AsNoTracking().Include(m => m.Blocks).ThenInclude(b => b.Fields)
            .Where(m => m.Status == ModuleStatus.Active || m.Status == ModuleStatus.Closed).OrderBy(m => m.Id).ToListAsync(ct);

    // 回傳清單的複本：呼叫端增刪清單不影響快取
    public async Task<List<Module>> ListWithFieldsAsync(CancellationToken ct) => [.. await AllAsync(ct)];
}
