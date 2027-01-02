using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Visibility;

/// <summary>
/// 替別人組通知時用（#618）：每位收件人一個關卡，判斷和他自己開畫面時同一套（<see cref="DynamicAccessGuard"/>、<see cref="RecordGate"/>），
/// 只把目前使用者換成收件人；不受觸發者的系統身分與通道（MCP 的「不提供給 AI」）影響。
/// 權限輸入依模組整批載入、彙總來源與 program 共用，查詢次數不隨收件人數成長。每次通知開一份，不跨通知沿用。
/// </summary>
public sealed class RecipientGates(
    IModuleRepository modules, IRecordRepository records, IPermissionRepository permissions, IProgramRepository programs, IAppRepository apps,
    FieldLocks locks, FieldTypeRegistry registry, PlanCatalog plans, PlanReadMask planMask, GrantEpoch epoch)
{
    /// <returns>收件人代號 → 他的關卡與守衛。</returns>
    public Func<string, (IRecordGate Gate, IDynamicAccessGuard Guard)> Open(IReadOnlyCollection<string> userIds)
    {
        var inputs = new BatchedPermissions(permissions, userIds);
        var active = new CachedPrograms(programs);
        var sources = new RollupSourceMasks(inputs, modules, active, registry, plans, epoch);
        return userId =>
        {
            var user = new Recipient(userId);
            var guard = new DynamicAccessGuard(user, active, inputs, new SystemIdentity(), locks, sources, modules, records, apps, planMask, epoch);
            return (new RecordGate(modules, records, guard, ReaderContext.Of(user)), guard);
        };
    }

    private sealed record Recipient(string UserId) : ICurrentUser;

    /// <summary>第一次問某個模組就把全部收件人的輸入一次載好；名單以外的人讀不到（fail closed）。</summary>
    private sealed class BatchedPermissions(IPermissionRepository inner, IReadOnlyCollection<string> userIds) : IPermissionRepository
    {
        private readonly Dictionary<long, IReadOnlyDictionary<string, PermissionInputs?>> _byModule = [];

        public async Task<PermissionInputs?> LoadInputsAsync(string userId, Module module, CancellationToken ct)
        {
            if (!_byModule.TryGetValue(module.Id, out var all)) _byModule[module.Id] = all = await inner.LoadInputsBatchAsync(userIds, module, ct);
            // 通知是給人在畫面上看的：觸發者走 AI 通道時帶上的遮罩不算在收件人頭上
            return all.GetValueOrDefault(userId) is { } inputs ? inputs with { AiMasked = false } : null;
        }

        public Task<PermissionInputs?> LoadProgramInputsAsync(string userId, string programCode, CancellationToken ct) => inner.LoadProgramInputsAsync(userId, programCode, ct);
        public Task<List<PermissionGroup>> ListGroupsAsync(CancellationToken ct) => inner.ListGroupsAsync(ct);
        public Task<List<UserGroupMapping>> ListMembershipsAsync(CancellationToken ct) => inner.ListMembershipsAsync(ct);
        public Task<List<AppUser>> ListUsersAsync(CancellationToken ct) => inner.ListUsersAsync(ct);
        public Task<AppUser?> GetUserAsync(string userId, CancellationToken ct) => inner.GetUserAsync(userId, ct);
        public Task<ModulePermissionRows> LoadModuleRowsAsync(Module module, CancellationToken ct) => inner.LoadModuleRowsAsync(module, ct);
        public Task<SystemPrivilegeRows> LoadSystemPrivilegeRowsAsync(CancellationToken ct) => inner.LoadSystemPrivilegeRowsAsync(ct);
        public Task ReplaceModuleRowsAsync(Module module, ModulePermissionRows rows, CancellationToken ct) => throw ReadOnly();
        public Task ReplaceSystemRowsAsync(long? groupId, string? userId, IReadOnlyList<ProgramPrivilege> desired, CancellationToken ct) => throw ReadOnly();
        private static NotSupportedException ReadOnly() => new("收件人的權限只讀");
    }

    private sealed class CachedPrograms(IProgramRepository inner) : IProgramRepository
    {
        private readonly Dictionary<string, bool> _active = new(StringComparer.Ordinal);

        public async Task<bool> IsActiveAsync(string programCode, CancellationToken ct) =>
            _active.TryGetValue(programCode, out var hit) ? hit : _active[programCode] = await inner.IsActiveAsync(programCode, ct);

        public Task<DynamicProgram?> GetAsync(string programCode, CancellationToken ct) => throw new NotSupportedException("收件人的權限只讀");
        public Task<string> NextModuleProgramCodeAsync(CancellationToken ct) => throw new NotSupportedException("收件人的權限只讀");
        public void Add(DynamicProgram p) => throw new NotSupportedException("收件人的權限只讀");
    }
}

/// <summary>多位讀者以 id 查同一批記錄（<see cref="RecipientGates"/>）：同一批 id、資料範圍相同的共用一次查詢，欄位可見性各看各的。每次通知開一份。</summary>
internal sealed class SharedRows
{
    private readonly List<(ModuleView View, IReadOnlySet<long> Ids, IReadOnlyDictionary<long, VisibleRecord> Rows)> _read = [];

    /// <summary>範圍內的記錄，含已刪除的（<see cref="IModuleView.ByIdsWithDeletedAsync"/>）。</summary>
    public async Task<IReadOnlyDictionary<long, VisibleRecord>> ByIdsAsync(IModuleView view, IReadOnlySet<long> ids, CancellationToken ct)
    {
        var mine = (ModuleView)view;
        if (_read.FirstOrDefault(r => r.Ids.SetEquals(ids) && r.View.Covers(mine)) is { View: not null } hit) return hit.Rows.ToDictionary(kv => kv.Key, kv => kv.Value.As(view));
        var rows = await view.ByIdsWithDeletedAsync(ids, ct);
        _read.Add((mine, ids, rows));
        return rows;
    }
}
