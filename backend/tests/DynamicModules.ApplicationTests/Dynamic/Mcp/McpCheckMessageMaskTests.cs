using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.McpService.Writes;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>
/// 檢查規則訊息的 <c>{value}</c>、<c>{limit}</c> 在 MCP 通道不洩漏「不提供給 AI」的欄位（票 #87，MCP 設計 §5.5）：
/// 彙總用到的欄位（加總對象、條件、組鍵）被遮時 <c>{value}</c> 顯示「…」；上限來源欄位（本筆或經參照的記錄）被遮時 <c>{limit}</c> 顯示「…」。
/// 畫面通道不併入「不提供給 AI」，照舊顯示數字；群組隱藏的欄位兩個通道都遮（票 #85）。情境沿用 <see cref="CheckRuntimeTests"/> 的庫存與請假。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpCheckMessageMaskTests : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    private readonly TestRequestChannel _channel = new();
    private readonly CountingPermissions.State _perm = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton<IRequestChannel>(_channel);
        services.AddChannelPermissionMasking();
        // 最外層再包一層：計次（快取）與模擬「某模組讀不到權限輸入」（fail closed）
        var last = services.Last(d => d.ServiceType == typeof(IPermissionRepository));
        services.Remove(last);
        services.Add(new ServiceDescriptor(typeof(IPermissionRepository),
            sp => new CountingPermissions((IPermissionRepository)last.ImplementationFactory!(sp), _perm), last.Lifetime));
        // 複審 H1：模擬上限讀到之後來源記錄被並行刪除（同一筆第二次起讀不到）
        var records = services.Last(d => d.ServiceType == typeof(IRecordRepository));
        services.Remove(records);
        services.Add(new ServiceDescriptor(typeof(IRecordRepository), sp => VanishingRecords.Wrap(
            (IRecordRepository)(records.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, records.ImplementationType!)), _vanish),
            records.Lifetime));
    }

    private readonly VanishingRecords.State _vanish = new();

    /// <summary>
    /// IRecordRepository 的替身：<see cref="State.Ids"/> 內的記錄，GetAsync 與 ListInScopeAsync 第一次照常、第二次起讀不到
    /// （#539 修正第一輪起來源判斷改以帶範圍的 ListInScopeAsync 重讀）；其餘方法原樣轉呼叫。
    /// </summary>
    public class VanishingRecords : System.Reflection.DispatchProxy
    {
        public sealed class State
        {
            public readonly HashSet<long> Ids = [];
            public readonly Dictionary<long, int> Reads = [];
        }

        private IRecordRepository _inner = null!;
        private State _state = null!;

        public static IRecordRepository Wrap(IRecordRepository inner, State state)
        {
            var proxy = Create<IRecordRepository, VanishingRecords>();
            var self = (VanishingRecords)(object)proxy;
            self._inner = inner;
            self._state = state;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IRecordRepository.GetAsync) && args is [long id, _] && _state.Ids.Contains(id))
            {
                var n = _state.Reads[id] = _state.Reads.GetValueOrDefault(id) + 1;
                if (n > 1) return Task.FromResult<DynamicModules.Domain.Entities.Dynamic.Record?>(null);
            }
            if (method.Name == nameof(IRecordRepository.ListInScopeAsync) && args is [_, IReadOnlyCollection<long> ids, _, _]
                && ids.FirstOrDefault(_state.Ids.Contains) is var hit and > 0)
            {
                var n = _state.Reads[hit] = _state.Reads.GetValueOrDefault(hit) + 1;
                if (n > 1)
                    return ((Task<IReadOnlyList<DynamicModules.Domain.Entities.Dynamic.Record>>)method.Invoke(_inner, args)!)
                        .ContinueWith(t => (IReadOnlyList<DynamicModules.Domain.Entities.Dynamic.Record>)t.Result.Where(r => !_state.Ids.Contains(r.Id)).ToList(),
                            TaskScheduler.Default);
            }
            try { return method.Invoke(_inner, args); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class CountingPermissions(IPermissionRepository inner, CountingPermissions.State state) : IPermissionRepository
    {
        public sealed class State
        {
            public int Loads;
            public readonly HashSet<string> Unreadable = [];
        }

        public async Task<PermissionInputs?> LoadInputsAsync(string userId, Module module, CancellationToken ct)
        {
            Interlocked.Increment(ref state.Loads);
            return state.Unreadable.Contains(module.Key) ? null : await inner.LoadInputsAsync(userId, module, ct);
        }

        public Task<PermissionInputs?> LoadProgramInputsAsync(string userId, string programCode, CancellationToken ct) =>
            inner.LoadProgramInputsAsync(userId, programCode, ct);
        public Task<List<PermissionGroup>> ListGroupsAsync(CancellationToken ct) => inner.ListGroupsAsync(ct);
        public Task<List<UserGroupMapping>> ListMembershipsAsync(CancellationToken ct) => inner.ListMembershipsAsync(ct);
        public Task<List<AppUser>> ListUsersAsync(CancellationToken ct) => inner.ListUsersAsync(ct);
        public Task<AppUser?> GetUserAsync(string userId, CancellationToken ct) => inner.GetUserAsync(userId, ct);
        public Task<ModulePermissionRows> LoadModuleRowsAsync(Module module, CancellationToken ct) => inner.LoadModuleRowsAsync(module, ct);
        public Task ReplaceModuleRowsAsync(Module module, ModulePermissionRows rows, CancellationToken ct) => inner.ReplaceModuleRowsAsync(module, rows, ct);
        public Task<SystemPrivilegeRows> LoadSystemPrivilegeRowsAsync(CancellationToken ct) => inner.LoadSystemPrivilegeRowsAsync(ct);
        public Task ReplaceSystemRowsAsync(long? groupId, string? userId, IReadOnlyList<ProgramPrivilege> desired, CancellationToken ct) =>
            inner.ReplaceSystemRowsAsync(groupId, userId, desired, ct);
    }

    private static Dictionary<string, JsonElement?> Vals(params (long Field, string Json)[] v) =>
        v.ToDictionary(x => K(x.Field), x => (JsonElement?)J(x.Json));

    /// <summary>MCP 通道照寫入工具的做法先上膛（<see cref="McpWriteScope"/>），再送正式的記錄寫入請求。</summary>
    private async Task<ServiceResult> Run(RequestChannel channel, IRequest<ServiceResult> request)
    {
        _channel.Channel = channel;
        try
        {
            ServiceResult result;
            if (channel == RequestChannel.Mcp)
            {
                using var scope = NewScope();
                scope.ServiceProvider.GetRequiredService<IOperationContext>().ClientKey = "k-" + Guid.NewGuid().ToString("N");
                scope.ServiceProvider.GetRequiredService<McpWriteScope>().Arm(1, new McpWriteAudit("mcp.updateRecord", "test", "h", null));
                result = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(request);
            }
            else result = await Send(request);
            if (!result.IsSuccess) Db.Context.ChangeTracker.Clear();
            return result;
        }
        finally { _channel.Channel = RequestChannel.Ui; }
    }

    private async Task<DynamicRecordResponse> MustCreate(string module, Dictionary<string, JsonElement?> values)
    {
        var r = await Run(RequestChannel.Ui, new CreateRecordRequest(module, values));
        r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        return (DynamicRecordResponse)r.Data!;
    }

    private static string Violation(ServiceResult r)
    {
        r.IsInvalid.Should().BeTrue(r.Message);
        return r.Errors[RecordValueProcessor.RecordErrorKey][0];
    }

    private async Task Exclude(params long[] fieldIds)
    {
        foreach (var f in await Db.Context.Set<Field>().Where(f => fieldIds.Contains(f.Id)).ToListAsync()) f.ExcludeFromAi = true;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    // ---- 庫存：加總對象 ----

    /// <summary>w1 進 10、w2 進 20 出 12；把 w2 那筆改到 w1，A／w1 的加總變 -2，違反「不小於 0」。</summary>
    private async Task<(Stock S, Func<RequestChannel, Task<ServiceResult>> MoveToW1)> StockRig(string p, Func<Stock, long[]> exclude)
    {
        var s = await BuildStock(p);
        var def = new CheckDefinition([s.MoveItem, s.MoveWhere], "sum", s.MoveQty, null,
            new CheckAssert("gte", new CheckLimit(0, null, null)), Text("目前 {value}，下限 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput(p + "-min", Text("min"), s.Move, true, def)))).IsCreated.Should().BeTrue();
        await MustCreate(s.Move, Vals((s.MoveTitle, "\"in\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"), (s.MoveWhere, "\"w1\"")));
        await MustCreate(s.Move, Vals((s.MoveTitle, "\"in2\""), (s.MoveItem, "\"A\""), (s.MoveQty, "20"), (s.MoveWhere, "\"w2\"")));
        var outgoing = await MustCreate(s.Move, Vals((s.MoveTitle, "\"out\""), (s.MoveItem, "\"A\""), (s.MoveQty, "-12"), (s.MoveWhere, "\"w2\"")));
        await Exclude(exclude(s));
        return (s, ch => Run(ch, new UpdateRecordRequest(outgoing.Id, Vals((s.MoveWhere, "\"w1\"")), outgoing.RowVersion)));
    }

    [Fact]
    public async Task Mcp_SumFieldExcluded_ValueElided()
    {
        var (_, moveToW1) = await StockRig("mcm1", s => [s.MoveQty]);
        Violation(await moveToW1(RequestChannel.Mcp)).Should().Be("目前 …，下限 0");
    }

    [Fact]
    public async Task Ui_SumFieldExcluded_StillShowsNumbers()
    {
        var (_, moveToW1) = await StockRig("mcm2", s => [s.MoveQty]);
        Violation(await moveToW1(RequestChannel.Ui)).Should().Be("目前 -2，下限 0");
    }

    [Fact]
    public async Task Mcp_UnrelatedFieldExcluded_ShowsNumbers()
    {
        var (_, moveToW1) = await StockRig("mcm3", s => [s.MoveSource]);
        Violation(await moveToW1(RequestChannel.Mcp)).Should().Be("目前 -2，下限 0");
    }

    [Fact]
    public async Task Mcp_GroupKeyExcluded_ValueElided()
    {
        // 組鍵被遮：AI 看不到「品項」，同組的加總等於透露同品項記錄的資訊
        var (s, _) = await StockRig("mcm4", s => [s.MoveItem]);
        var r = await Run(RequestChannel.Mcp, new CreateRecordRequest(s.Move, Vals((s.MoveTitle, "\"x\""), (s.MoveQty, "-1"), (s.MoveWhere, "\"w9\""))));
        // 品項被遮、AI 送不進去，組鍵是「沒有值」；單獨一筆 -1 就違規
        Violation(r).Should().Be("目前 …，下限 0");
    }

    [Fact]
    public async Task Mcp_ConditionFieldExcluded_ValueElided()
    {
        // 條件只算倉庫 w1，「倉庫」被遮：AI 把 w1 出庫那筆的數量從 -5 改成 -12，加總 -2
        var s = await BuildStock("mcm5");
        var def = new CheckDefinition([s.MoveItem], "sum", s.MoveQty, J($$"""{"all":[{"field":{{s.MoveWhere}},"op":"eq","value":"w1"}]}"""),
            new CheckAssert("gte", new CheckLimit(0, null, null)), Text("目前 {value}，下限 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput("mcm5-min", Text("min"), s.Move, true, def)))).IsCreated.Should().BeTrue();
        await MustCreate(s.Move, Vals((s.MoveTitle, "\"in\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"), (s.MoveWhere, "\"w1\"")));
        var outgoing = await MustCreate(s.Move, Vals((s.MoveTitle, "\"out\""), (s.MoveItem, "\"A\""), (s.MoveQty, "-5"), (s.MoveWhere, "\"w1\"")));
        await Exclude(s.MoveWhere);
        var r = await Run(RequestChannel.Mcp, new UpdateRecordRequest(outgoing.Id, Vals((s.MoveQty, "-12")), outgoing.RowVersion));
        Violation(r).Should().Be("目前 …，下限 0");
    }

    [Fact]
    public async Task Mcp_OwnLimitFieldExcluded_LimitElided()
    {
        // 上限讀自本筆的「下限」欄位（被遮）；加總對象沒被遮，{value} 照給
        var s = await BuildStock("mcm6");
        var floor = (await MustAdd(s.Move, FieldType.Decimal, label: "下限")).Id;
        var def = new CheckDefinition([s.MoveItem], "sum", s.MoveQty, null,
            new CheckAssert("gte", new CheckLimit(null, floor, null)), Text("目前 {value}，下限 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput("mcm6-min", Text("min"), s.Move, true, def)))).IsCreated.Should().BeTrue();
        var row = await MustCreate(s.Move, Vals((s.MoveTitle, "\"in\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"), (floor, "0")));
        await Exclude(floor);
        var r = await Run(RequestChannel.Mcp, new UpdateRecordRequest(row.Id, Vals((s.MoveQty, "-3")), row.RowVersion));
        Violation(r).Should().Be("目前 -3，下限 …");
    }

    // ---- 請假：上限經參照 ----

    /// <summary>額度 5；a（3 天）已核准、b（3 天）草稿。核准 b 會變 6 天超過額度。</summary>
    private async Task<(Leave L, DynamicRecordResponse B)> LeaveRig(string p, Func<Leave, long[]> exclude)
    {
        var l = await BuildLeave(p);
        var def = new CheckDefinition([l.ReqBalance], "sum", l.ReqDays,
            J($$"""{"all":[{"field":{{l.ReqStatus}},"op":"eq","value":"opt_{{l.ReqApproved}}"}]}"""),
            new CheckAssert("lte", new CheckLimit(null, l.BalLimit, l.ReqBalance)), Text("已核准 {value} 天，額度 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput(p + "-cap", Text("cap"), l.Req, true, def)))).IsCreated.Should().BeTrue();
        var balance = await MustCreate(l.Balance, Vals((l.BalName, "\"b1\""), (l.BalLimit, "5")));
        var title = (await Detail(l.Req)).TitleFieldId!.Value;
        var a = await MustCreate(l.Req, Vals((title, "\"a\""), (l.ReqBalance, balance.Id.ToString()), (l.ReqDays, "3")));
        (await Approve(RequestChannel.Ui, l, a)).IsSuccess.Should().BeTrue();
        var b = await MustCreate(l.Req, Vals((title, "\"b\""), (l.ReqBalance, balance.Id.ToString()), (l.ReqDays, "3")));
        await Exclude(exclude(l));
        return (l, b);
    }

    private Task<ServiceResult> Approve(RequestChannel channel, Leave l, DynamicRecordResponse req) =>
        Run(channel, new UpdateRecordRequest(req.Id, Vals((l.ReqStatus, $"\"opt_{l.ReqApproved}\"")), req.RowVersion));

    [Fact]
    public async Task Mcp_LimitFieldOnReferencedRecordExcluded_LimitElided()
    {
        var (l, b) = await LeaveRig("mcl1", l => [l.BalLimit]);
        Violation(await Approve(RequestChannel.Mcp, l, b)).Should().Be("已核准 6 天，額度 …");
    }

    [Fact]
    public async Task Ui_LimitFieldOnReferencedRecordExcluded_StillShowsNumbers()
    {
        var (l, b) = await LeaveRig("mcl2", l => [l.BalLimit]);
        Violation(await Approve(RequestChannel.Ui, l, b)).Should().Be("已核准 6 天，額度 5");
    }

    /// <summary>
    /// 複審 H1：上限已讀到（額度 2），揭露判斷時被參照的額度記錄已被並行刪除——找不到來源就遮罩上限（fail closed），不能當成可讀。
    /// 對照組：記錄還在時畫面通道照常顯示 2。
    /// </summary>
    [Fact]
    public async Task Ui_LimitSourceVanishedAfterRead_LimitElided()
    {
        var (l, b) = await LeaveRig("mcl9", _ => []);
        var stored = RecordValueProcessor.Parse((await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().SingleAsync(r => r.Id == b.Id)).ValuesJson)[$"f_{l.ReqBalance}"]!.Value;
        var balanceId = stored.ValueKind == JsonValueKind.Number ? stored.GetInt64() : long.Parse(stored.GetString()!);
        // 直接求值只算已落庫的記錄（a 已核准 3 天），把額度調成 2 讓它違規
        var balanceRow = await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().SingleAsync(r => r.Id == balanceId);
        (await Run(RequestChannel.Ui, new UpdateRecordRequest(balanceId, Vals((l.BalLimit, "2")), balanceRow.RowVersion))).IsSuccess.Should().BeTrue();
        var values = Vals((l.ReqBalance, balanceId.ToString()), (l.ReqDays, "3"), (l.ReqStatus, $"\"opt_{l.ReqApproved}\""));
        (await EvaluateAsAdmin(l.Req, "mcl9-cap", values, b.Id)).Should().Be("已核准 3 天，額度 2");

        _vanish.Ids.Add(balanceId);
        try
        {
            (await EvaluateAsAdmin(l.Req, "mcl9-cap", values, b.Id)).Should().Be("已核准 3 天，額度 …");
            _vanish.Reads[balanceId].Should().BeGreaterThan(1, "第一次讀取取得上限，之後的來源判斷讀不到");
        }
        finally { _vanish.Ids.Clear(); _vanish.Reads.Clear(); }
    }

    private async Task<string?> EvaluateAsAdmin(string moduleKey, string checkKey, Dictionary<string, JsonElement?> values, long recordId)
    {
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(moduleKey, true, default))!;
        var check = (await sp.GetRequiredService<ICheckRepository>().ListActiveByModuleAsync(module.Id, default)).Single(c => c.Key == checkKey);
        var evaluator = sp.GetRequiredService<CheckEvaluator>();
        var (prepared, failure) = await evaluator.PrepareAsync(module, check, default);
        failure.Should().BeNull();
        return (await evaluator.EvaluateAsync(prepared!, evaluator.GroupOf(prepared!, values, recordId)!, default)).Violation;
    }

    [Fact]
    public async Task Mcp_ReferenceFieldExcluded_LimitElided()
    {
        // 參照欄位（餘額）本身被遮：AI 不知道是哪一筆餘額，額度也不給；它同時是組鍵，{value} 一併遮
        var (l, b) = await LeaveRig("mcl3", l => [l.ReqBalance]);
        Violation(await Approve(RequestChannel.Mcp, l, b)).Should().Be("已核准 … 天，額度 …");
    }

    [Fact]
    public async Task Mcp_ReferencedModuleUnreadable_LimitElided()
    {
        // 被參照模組（餘額）讀不到權限輸入：fail closed，額度不給；本模組照常，{value} 照給
        var (l, b) = await LeaveRig("mcl4", _ => []);
        _perm.Unreadable.Add(l.Balance);
        try
        {
            Violation(await Approve(RequestChannel.Mcp, l, b)).Should().Be("已核准 6 天，額度 …");
        }
        finally { _perm.Unreadable.Clear(); }
    }

    [Fact]
    public async Task Mcp_ConditionOnFormulaOverExcludedField_ValueElided()
    {
        // 條件引用公式「權重×1」，公式依賴被遮的「權重」：公式連帶被遮，{value} 不給
        var s = await BuildStock("mcm7");
        var weight = (await MustAdd(s.Move, FieldType.Decimal, label: "權重")).Id;
        var formula = (await MustAdd(s.Move, FieldType.Formula,
            new FieldConfig { Formula = $"{{{weight}}}*1", ResultType = "number", IsFilterable = true }, "權重副本")).Id;
        var def = new CheckDefinition([s.MoveItem], "sum", s.MoveQty, J($$"""{"all":[{"field":{{formula}},"op":"gte","value":0}]}"""),
            new CheckAssert("gte", new CheckLimit(0, null, null)), Text("目前 {value}，下限 {limit}"));
        var created = await Send(new CreateCheckRequest(new CheckInput("mcm7-min", Text("min"), s.Move, true, def)));
        created.IsCreated.Should().BeTrue(string.Join(";", created.Errors.Select(e => e.Key + e.Value[0])));
        var row = await MustCreate(s.Move, Vals((s.MoveTitle, "\"in\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"), (weight, "1")));
        await Exclude(weight);
        var r = await Run(RequestChannel.Mcp, new UpdateRecordRequest(row.Id, Vals((s.MoveQty, "-3")), row.RowVersion));
        Violation(r).Should().Be("目前 …，下限 0");
    }

    [Fact]
    public async Task Mcp_SumFieldHiddenByGroup_ValueElided()
    {
        // 不是「不提供給 AI」而是群組欄位例外隱藏：sales01 看不到數量，AI 代他寫時 {value} 也不給
        var (s, moveToW1) = await StockRig("mcm8", _ => []);
        var sales = await Db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == "sales");
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = sales.Id, ProgramCode = (await Detail(s.Move)).ProgramCode, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true
        });
        Db.Context.Set<FieldPermission>().Add(new FieldPermission { GroupId = sales.Id, FieldId = s.MoveQty, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        As("sales01");
        try
        {
            Violation(await moveToW1(RequestChannel.Mcp)).Should().Be("目前 …，下限 0");
        }
        finally { As("admin"); }
    }

    // ---- #85：畫面通道也遮群組隱藏的欄位（「不提供給 AI」只在 MCP 併入，見上面 Ui_*Excluded_StillShowsNumbers） ----

    /// <summary>授權 sales 群組使用模組，並把指定欄位設成群組隱藏。</summary>
    private async Task HideForSales(string moduleKey, params long[] hiddenFields)
    {
        var sales = await Db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == "sales");
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = sales.Id, ProgramCode = (await Detail(moduleKey)).ProgramCode, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true
        });
        foreach (var f in hiddenFields)
            Db.Context.Set<FieldPermission>().Add(new FieldPermission { GroupId = sales.Id, FieldId = f, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Ui_SumFieldHiddenByGroup_ValueElided()
    {
        var (s, moveToW1) = await StockRig("mcu1", _ => []);
        await HideForSales(s.Move, s.MoveQty);
        As("sales01");
        try
        {
            Violation(await moveToW1(RequestChannel.Ui)).Should().Be("目前 …，下限 0");
        }
        finally { As("admin"); }
    }

    [Fact]
    public async Task Ui_SystemAdmin_SumFieldHiddenByGroup_ShowsNumbers()
    {
        // 系統管理員也在 sales 群組裡：畫面通道對他不套群組欄位例外，照給數字
        var (s, moveToW1) = await StockRig("mcu2", _ => []);
        await HideForSales(s.Move, s.MoveQty);
        var sales = await Db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == "sales");
        Db.Context.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = sales.Id, UserId = "admin" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        Violation(await moveToW1(RequestChannel.Ui)).Should().Be("目前 -2，下限 0");
    }

    [Fact]
    public async Task Ui_OwnLimitFieldHiddenByGroup_LimitElided()
    {
        var s = await BuildStock("mcu3");
        var floor = (await MustAdd(s.Move, FieldType.Decimal, label: "下限")).Id;
        var def = new CheckDefinition([s.MoveItem], "sum", s.MoveQty, null,
            new CheckAssert("gte", new CheckLimit(null, floor, null)), Text("目前 {value}，下限 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput("mcu3-min", Text("min"), s.Move, true, def)))).IsCreated.Should().BeTrue();
        var row = await MustCreate(s.Move, Vals((s.MoveTitle, "\"in\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"), (floor, "0")));
        await HideForSales(s.Move, floor);
        As("sales01");
        try
        {
            var r = await Run(RequestChannel.Ui, new UpdateRecordRequest(row.Id, Vals((s.MoveQty, "-3")), row.RowVersion));
            Violation(r).Should().Be("目前 -3，下限 …");
        }
        finally { As("admin"); }
    }

    /// <summary>
    /// 檢查的加總對象只能是整數、小數、金額（彙總不行）、組鍵也不接受彙總，所以改用「條件引用彙總」：
    /// 庫存異動上有彙總「批量合計」（批次模組經參照加總批量）；sales 看不到批次的「批量」，彙總連帶被遮，{value} 也要遮。
    /// </summary>
    private async Task<(Stock S, long Rollup, string Lot, long LotQty)> RollupConditionRig(string p, bool hideSource)
    {
        var s = await BuildStock(p);
        var lot = await NewModule($"{p}-lot");
        var lotRef = (await MustAdd(lot, FieldType.Reference, RefTo(s.Move), "異動")).Id;
        var lotQty = (await MustAdd(lot, FieldType.Integer, label: "批量")).Id;
        (await Send(new ActivateModuleRequest(lot))).IsSuccess.Should().BeTrue();
        var rollup = (await MustAdd(s.Move, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(lotRef, RollupFunction.Sum, lotQty, null), IsFilterable = true }, "批量合計")).Id;
        var def = new CheckDefinition([s.MoveItem], "count", null, J($$"""{"all":[{"field":{{rollup}},"op":"gte","value":0}]}"""),
            new CheckAssert("gte", new CheckLimit(100, null, null)), Text("共 {value} 筆，下限 {limit}"));
        var check = await Send(new CreateCheckRequest(new CheckInput(p + "-min", Text("min"), s.Move, true, def)));
        check.IsCreated.Should().BeTrue(check.Message + string.Join(";", check.Errors.Select(e => e.Key + e.Value[0])));
        await HideForSales(s.Move);
        await HideForSales(lot, hideSource ? [lotQty] : []);
        return (s, rollup, lot, lotQty);
    }

    [Theory]
    [InlineData(RequestChannel.Ui, false, "共 0 筆，下限 100")]
    [InlineData(RequestChannel.Ui, true, "共 … 筆，下限 100")]
    [InlineData(RequestChannel.Mcp, false, "共 0 筆，下限 100")]
    [InlineData(RequestChannel.Mcp, true, "共 … 筆，下限 100")]
    public async Task ConditionOnRollupWithHiddenSource_ValueElided(RequestChannel channel, bool hideSource, string expected)
    {
        var p = $"mcr{(channel == RequestChannel.Ui ? "u" : "m")}{(hideSource ? 1 : 0)}";
        var (s, rollup, _, _) = await RollupConditionRig(p, hideSource);
        (await EvaluateAsSales(s.Move, p + "-min", Vals((s.MoveItem, "\"Z\""), (rollup, "0")), channel)).Should().Be(expected);
    }

    // ---- 試跑（scan）：回應的 Value／Limit 數字欄位與訊息同一套遮罩，且不論訊息樣板有沒有 {value}／{limit} ----

    /// <summary>A 品項已有一筆數量 10，檢查「加總不小於下限」：常數下限 100，或本筆「下限」欄位 100。訊息不含數字佔位。sales 群組是設計者（讀）。</summary>
    private async Task<(Stock S, long Floor)> ScanRig(string p, bool ownLimit, bool withFloor, params Func<Stock, long, long>[] hide)
    {
        var s = await BuildStock(p);
        var floor = (await MustAdd(s.Move, FieldType.Decimal, label: "下限")).Id;
        var def = new CheckDefinition([s.MoveItem], "sum", s.MoveQty, null,
            new CheckAssert("gte", ownLimit ? new CheckLimit(null, floor, null) : new CheckLimit(100, null, null)), Text("庫存不足"));
        // 先有資料再建檢查：新增檢查不回頭擋既有資料，試跑才找得到違規
        var values = Vals((s.MoveTitle, "\"in\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"));
        if (withFloor) values[K(floor)] = J("100");
        await MustCreate(s.Move, values);
        (await Send(new CreateCheckRequest(new CheckInput(p + "-min", Text("min"), s.Move, true, def)))).IsCreated.Should().BeTrue();
        await HideForSales(s.Move, hide.Select(h => h(s, floor)).ToArray());
        var sales = await Db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == "sales");
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = sales.Id, ProgramCode = SystemProgramCodes.Designer, CanRead = true });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        return (s, floor);
    }

    private async Task<CheckViolation> ScanAsSales(RequestChannel channel, string checkKey)
    {
        _channel.Channel = channel;
        As("sales01");
        try
        {
            using var scope = NewScope();
            var r = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ScanCheckRequest(checkKey));
            r.IsSuccess.Should().BeTrue(r.Message);
            return ((CheckScanResponse)r.Data!).Violations.Should().ContainSingle().Subject;
        }
        finally
        {
            As("admin");
            _channel.Channel = RequestChannel.Ui;
        }
    }

    [Theory]
    [InlineData(RequestChannel.Ui, false)]
    [InlineData(RequestChannel.Ui, true)]
    [InlineData(RequestChannel.Mcp, false)]
    [InlineData(RequestChannel.Mcp, true)]
    public async Task Scan_SumFieldHiddenByGroup_ValueNull(RequestChannel channel, bool hidden)
    {
        var p = $"mcs{(channel == RequestChannel.Ui ? "u" : "m")}{(hidden ? 1 : 0)}";
        await ScanRig(p, ownLimit: false, withFloor: true, hidden ? [(s, _) => s.MoveQty] : []);
        var v = await ScanAsSales(channel, p + "-min");
        v.Value.Should().Be(hidden ? null : 10m);
        v.Limit.Should().Be(100m, "常數下限是檢查定義本身，不遮");
        v.Message.Should().Be("庫存不足");
    }

    [Theory]
    [InlineData(RequestChannel.Ui)]
    [InlineData(RequestChannel.Mcp)]
    public async Task Scan_OwnLimitFieldHiddenByGroup_LimitNull(RequestChannel channel)
    {
        var p = channel == RequestChannel.Ui ? "mcsl1" : "mcsl2";
        await ScanRig(p, ownLimit: true, withFloor: true, (_, floor) => floor);
        var v = await ScanAsSales(channel, p + "-min");
        v.Value.Should().Be(10m);
        v.Limit.Should().BeNull();
    }

    [Theory]
    [InlineData(RequestChannel.Ui)]
    [InlineData(RequestChannel.Mcp)]
    public async Task Scan_NoLimit_SumFieldHidden_ValueNull(RequestChannel channel)
    {
        // 上限讀本筆「下限」但這筆沒填：走「找不到上限」分支，數字照樣要遮
        var p = channel == RequestChannel.Ui ? "mcsn1" : "mcsn2";
        await ScanRig(p, ownLimit: true, withFloor: false, (s, _) => s.MoveQty);
        var v = await ScanAsSales(channel, p + "-min");
        v.Message.Should().Be($"{CheckEvaluator.NoLimit}（庫存不足）");
        v.Value.Should().BeNull();
        v.Limit.Should().BeNull();
    }

    [Fact]
    public async Task SameEvaluator_ScanAndWritePrepared_Interleaved_Independent()
    {
        // 同一個 evaluator 先後建「試跑」（maskNumbers）與「寫入」兩份 Prepared 交錯求值：試跑的數字被遮，寫入路徑的訊息與遮罩判斷不受影響
        var (s, _) = await ScanRig("mcsx", ownLimit: false, withFloor: true, (s, _) => s.MoveQty);
        _channel.Channel = RequestChannel.Ui;
        As("sales01");
        try
        {
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(s.Move, true, default))!;
            var check = (await sp.GetRequiredService<ICheckRepository>().ListActiveByModuleAsync(module.Id, default)).Single();
            var evaluator = sp.GetRequiredService<CheckEvaluator>();
            var scan = (await evaluator.PrepareAsync(module, check, default, maskNumbers: true)).Prepared!;
            var write = (await evaluator.PrepareAsync(module, check, default)).Prepared!;
            var values = Vals((s.MoveItem, "\"A\""));
            foreach (var p in new[] { scan, write, scan, write })
            {
                var outcome = await evaluator.EvaluateAsync(p, evaluator.GroupOf(p, values)!, default);
                outcome.Violation.Should().Be("庫存不足");
                outcome.Value.Should().Be(10m);
                outcome.ValueHidden.Should().Be(ReferenceEquals(p, scan), "只有試跑不論樣板都判斷遮罩");
                outcome.LimitHidden.Should().BeFalse("常數下限不遮");
            }
        }
        finally { As("admin"); }
    }

    /// <summary>#83：同一個 request（同一個 scoped RollupSourceMasks）重複算同一模組的彙總遮罩，來源模組的權限輸入只載一次，結果不變。</summary>
    [Theory]
    [InlineData(RequestChannel.Ui)]
    [InlineData(RequestChannel.Mcp)]
    public async Task RollupSourceMasks_SameRequest_LoadsSourceInputsOnce(RequestChannel channel)
    {
        var p = channel == RequestChannel.Ui ? "mcc1" : "mcc2";
        var (s, rollup, _, _) = await RollupConditionRig(p, hideSource: true);
        _channel.Channel = channel;
        As("sales01");
        try
        {
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(s.Move, true, default))!;
            var inputs = (await sp.GetRequiredService<IPermissionRepository>().LoadInputsAsync("sales01", module, default))!;
            var masks = sp.GetRequiredService<RollupSourceMasks>();

            var before = _perm.Loads;
            var (ok1, first) = await masks.LoadAsync(module, inputs, "sales01", default);
            var afterFirst = _perm.Loads;
            var (ok2, second) = await masks.LoadAsync(module, inputs, "sales01", default);

            afterFirst.Should().Be(before + 1, "第一次要真的讀來源模組（批次）的權限輸入");
            _perm.Loads.Should().Be(afterFirst, "同一 request 第二次不再讀");
            (ok1, ok2).Should().Be((true, true));
            PermissionResolver.Resolve(module, inputs, null, first).HiddenFieldIds.Should().Contain(rollup);
            PermissionResolver.Resolve(module, inputs, null, second).HiddenFieldIds.Should().Contain(rollup);
        }
        finally
        {
            As("admin");
            _channel.Channel = RequestChannel.Ui;
        }
    }

    // ---- #83 審查建議：RollupSourceMasks 實例快取的隔離 ----

    /// <summary>在同一個 scope 拿 RollupSourceMasks，回傳「某使用者看這個模組時彙總是否被遮」的函式。</summary>
    private sealed class MaskProbe(IServiceScope scope, Module module)
    {
        public RollupSourceMasks Masks { get; } = scope.ServiceProvider.GetRequiredService<RollupSourceMasks>();

        public async Task<(bool Ok, IReadOnlySet<long>? Hidden)> HiddenAsync(string userId, bool aiMasked = false, RollupSourceBatch? batch = null)
        {
            var inputs = (await scope.ServiceProvider.GetRequiredService<IPermissionRepository>().LoadInputsAsync(userId, module, default))!
                with { AiMasked = aiMasked };
            var (ok, mask) = await Masks.LoadAsync(module, inputs, userId, default, batch);
            return (ok, ok ? PermissionResolver.Resolve(module, inputs, null, mask).HiddenFieldIds : null);
        }
    }

    private async Task<T> InScope<T>(string moduleKey, Func<MaskProbe, IServiceScope, Task<T>> body)
    {
        using var scope = NewScope();
        var module = (await scope.ServiceProvider.GetRequiredService<IModuleRepository>().GetByKeyAsync(moduleKey, true, default))!;
        return await body(new MaskProbe(scope, module), scope);
    }

    [Fact]
    public async Task RollupSourceMasks_VisibleUserThenHiddenUser_HiddenStillMasked()
    {
        // manager01 不在 sales 群組，看得到批量；sales01 看不到
        var (s, rollup, lot, _) = await RollupConditionRig("mci1", hideSource: true);
        // manager01 要有來源模組讀取權，否則不論欄位例外都隱藏（#156）
        Db.Context.Add(new UserProgramPrivilege { UserId = "manager01", ProgramCode = (await Detail(lot)).ProgramCode, CanRead = true });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        await InScope(s.Move, async (probe, _) =>
        {
            (await probe.HiddenAsync("manager01")).Hidden.Should().NotContain(rollup);
            (await probe.HiddenAsync("sales01")).Hidden.Should().Contain(rollup);
            (await probe.HiddenAsync("manager01")).Hidden.Should().NotContain(rollup);
            return 0;
        });
    }

    [Fact]
    public async Task RollupSourceMasks_AiMaskedToggles_EachCorrect()
    {
        // 批量設成不提供給 AI、沒有群組隱藏：AiMasked=false 看得到，true 看不到；同一實例來回切換
        var (s, rollup, _, lotQty) = await RollupConditionRig("mci2", hideSource: false);
        await Exclude(lotQty);
        await InScope(s.Move, async (probe, _) =>
        {
            (await probe.HiddenAsync("sales01", aiMasked: false)).Hidden.Should().NotContain(rollup);
            (await probe.HiddenAsync("sales01", aiMasked: true)).Hidden.Should().Contain(rollup);
            (await probe.HiddenAsync("sales01", aiMasked: false)).Hidden.Should().NotContain(rollup);
            (await probe.HiddenAsync("sales01", aiMasked: true)).Hidden.Should().Contain(rollup);
            return 0;
        });
    }

    [Fact]
    public async Task RollupSourceMasks_UnreadableSource_RepeatedStillNotOk()
    {
        var (s, _, lot, _) = await RollupConditionRig("mci3", hideSource: false);
        _perm.Unreadable.Add(lot);
        try
        {
            await InScope(s.Move, async (probe, _) =>
            {
                (await probe.HiddenAsync("sales01")).Ok.Should().BeFalse();
                (await probe.HiddenAsync("sales01")).Ok.Should().BeFalse("快取到的 null 仍要 fail closed");
                (await probe.HiddenAsync("sales01", aiMasked: true)).Ok.Should().BeFalse();
                return 0;
            });
        }
        finally { _perm.Unreadable.Clear(); }
    }

    [Fact]
    public async Task RollupSourceMasks_BatchPreferredOverInstanceCache()
    {
        // 先不帶 batch 算一次（實例快取記下「批量被隱藏」），再拿掉隱藏規則、重新預載 batch：帶 batch 時用 batch 的新資料
        var (s, rollup, _, lotQty) = await RollupConditionRig("mci4", hideSource: true);
        await InScope(s.Move, async (probe, scope) =>
        {
            (await probe.HiddenAsync("sales01")).Hidden.Should().Contain(rollup);
            var ctx = Db.Context;
            ctx.Set<FieldPermission>().RemoveRange(await ctx.Set<FieldPermission>().Where(f => f.FieldId == lotQty).ToListAsync());
            await ctx.SaveForTestsAsync();
            ctx.ChangeTracker.Clear();
            var module = (await scope.ServiceProvider.GetRequiredService<IModuleRepository>().GetByKeyAsync(s.Move, true, default))!;
            var batch = await probe.Masks.PrepareAsync(module, ["sales01"], default);
            (await probe.HiddenAsync("sales01", batch: batch)).Hidden.Should().NotContain(rollup);
            return 0;
        });
    }

    [Fact]
    public async Task RollupSourceMasks_DetailAndPlainRollupsFromSameSource_SameAsFreshInstance()
    {
        // 明細表頭有兩個彙總都加總明細金額：一個經明細參照（Pricing 取表頭）、一個經一般參照（Pricing 取明細模組自己，sales 沒有）。
        // 兩條路徑的來源權限輸入快取鍵相同、解析方式不同；同一實例交錯算（含其他使用者、AiMasked），結果要和每次全新實例一樣。
        var o = await OrderRig("mci5", pricing: true);
        var plainRef = (await MustAdd(o.Line, FieldType.Reference, RefTo(o.Head), "一般表頭")).Id;
        var viaPlain = (await MustAdd(o.Head, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(plainRef, RollupFunction.Sum, o.Price, null) }, "一般合計")).Id;
        var viaDetail = (await MustAdd(o.Head, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(o.HeadRef, RollupFunction.Sum, o.Price, null) }, "明細合計")).Id;
        var rollups = new[] { viaPlain, viaDetail };
        async Task<long[]> Fresh(string user, bool ai) =>
            await InScope(o.Head, async (probe, _) => (await probe.HiddenAsync(user, ai)).Hidden!.Intersect(rollups).Order().ToArray());

        var expected = new Dictionary<(string, bool), long[]>();
        foreach (var user in new[] { "sales01", "manager01" })
            foreach (var ai in new[] { false, true })
                expected[(user, ai)] = await Fresh(user, ai);
        expected[("sales01", false)].Should().Contain(viaPlain, "一般參照的來源用明細模組自己的權限，sales 沒有明細的金額權限");

        await InScope(o.Head, async (probe, _) =>
        {
            foreach (var (user, ai) in new[] { ("sales01", false), ("manager01", true), ("sales01", true), ("manager01", false), ("sales01", false) })
                (await probe.HiddenAsync(user, ai)).Hidden!.Intersect(rollups).Order().Should().Equal(expected[(user, ai)], $"{user} AiMasked={ai}");
            return 0;
        });
    }

    /// <summary>
    /// #157：同一個來源模組經兩條路徑各算各的隱藏欄位，不互相併。sales 有表頭的金額權限、沒有明細模組自己的：
    /// 經一般參照看不到金額，一般合計與條件引用金額的筆數彙總被遮；經明細參照（Pricing 取表頭）看得到金額，
    /// 明細合計與條件以 fieldRef 引用金額的筆數彙總照常顯示。畫面（false）與 MCP（true）通道相同；
    /// 用 <see cref="RollupSourceMasks.PrepareAsync"/> 預載的 batch 結果也一樣。
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RollupSourceMasks_PlainPathHidesAmount_DetailPathRollupStillVisible(bool aiMasked, bool batched)
    {
        var o = await OrderRig($"mcp157{(aiMasked ? "m" : "u")}{(batched ? "b" : "")}", pricing: true);
        var plainRef = (await MustAdd(o.Line, FieldType.Reference, RefTo(o.Head), "一般表頭")).Id;
        var viaPlain = (await MustAdd(o.Head, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(plainRef, RollupFunction.Sum, o.Price, null) }, "一般合計")).Id;
        var viaDetail = (await MustAdd(o.Head, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(o.HeadRef, RollupFunction.Sum, o.Price, null) }, "明細合計")).Id;
        // 條件左值引用金額、走一般參照；條件以 fieldRef 引用金額、走明細參照
        var countPlain = (await MustAdd(o.Head, FieldType.Rollup, new FieldConfig
        {
            Rollup = new RollupConfig(plainRef, RollupFunction.Count, null, J($$"""{"field":{{o.Price}},"op":"gt","value":0}"""))
        }, "一般高價筆數")).Id;
        var countDetail = (await MustAdd(o.Head, FieldType.Rollup, new FieldConfig
        {
            Rollup = new RollupConfig(o.HeadRef, RollupFunction.Count, null,
                J($$$"""{"field":{{{o.Qty}}},"op":"lte","value":{"fieldRef":{{{o.Price}}}}}"""))
        }, "明細數量不超過金額筆數")).Id;

        await InScope(o.Head, async (probe, scope) =>
        {
            RollupSourceBatch? batch = null;
            if (batched)
            {
                var module = (await scope.ServiceProvider.GetRequiredService<IModuleRepository>().GetByKeyAsync(o.Head, true, default))!;
                batch = await probe.Masks.PrepareAsync(module, ["sales01"], default);
            }
            var (ok, hidden) = await probe.HiddenAsync("sales01", aiMasked, batch);
            ok.Should().BeTrue();
            hidden.Should().Contain(viaPlain, "一般參照的來源用明細模組自己的權限，sales 沒有明細的金額權限");
            hidden.Should().NotContain(viaDetail, "明細參照的 Pricing 取表頭，sales 看得到金額，不被另一條路徑連帶遮掉");
            hidden.Should().Contain(countPlain, "條件左值是金額，一般參照路徑看不到");
            hidden.Should().NotContain(countDetail, "條件以 fieldRef 引用金額，明細參照路徑看得到");
            return 0;
        });
    }

    // ---- 明細模組：權限輸入用表頭（動作軸、Pricing），欄位例外用明細 ----

    private sealed record Order(string Head, string Line, long LineTitle, long HeadRef, long Qty, long Price, long SalesGroupId, long OrderId);

    /// <summary>訂單（表頭）＋明細（數量、金額）；明細已有兩列金額 60、90，之後才建「同一張訂單金額合計不超過 100」的檢查。sales 群組只被授權表頭。</summary>
    private async Task<Order> OrderRig(string p, bool pricing)
    {
        var head = await NewModule($"{p}-order");
        var line = await NewModule($"{p}-line");
        var headRef = (await MustAdd(line, FieldType.Reference, RefTo(head, ReferenceRelation.Detail) with { IsFilterable = true }, "表頭")).Id;
        var qty = (await MustAdd(line, FieldType.Integer, new FieldConfig { IsFilterable = true }, "數量")).Id;
        var price = (await MustAdd(line, FieldType.Currency, new FieldConfig { IsFilterable = true }, "金額")).Id;
        (await Send(new ActivateModuleRequest(line))).IsSuccess.Should().BeTrue();
        (await Send(new ActivateModuleRequest(head))).IsSuccess.Should().BeTrue();

        var sales = await Db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == "sales");
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = sales.Id, ProgramCode = (await Detail(head)).ProgramCode,
            CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanAmt = pricing
        });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        var headTitle = (await Detail(head)).TitleFieldId!.Value;
        var lineTitle = (await Detail(line)).TitleFieldId!.Value;
        var created = await Run(RequestChannel.Ui, new CreateRecordRequest(head, Vals((headTitle, "\"o\"")), Details: new()
        {
            [line] = [new DetailRowInput(null, Vals((lineTitle, "\"a\""), (qty, "1"), (price, "60")), null),
                      new DetailRowInput(null, Vals((lineTitle, "\"b\""), (qty, "1"), (price, "90")), null)]
        }));
        created.IsCreated.Should().BeTrue(created.Message + string.Join(";", created.Errors.Select(e => e.Key + e.Value[0])));
        var orderId = ((DynamicRecordResponse)created.Data!).Id;

        var def = new CheckDefinition([headRef], "sum", price, null,
            new CheckAssert("lte", new CheckLimit(100, null, null)), Text("合計 {value}，上限 {limit}"));
        var check = await Send(new CreateCheckRequest(new CheckInput(p + "-cap", Text("cap"), line, true, def)));
        check.IsCreated.Should().BeTrue(string.Join(";", check.Errors.Select(e => e.Key + e.Value[0])));
        return new Order(head, line, lineTitle, headRef, qty, price, sales.Id, orderId);
    }

    /// <summary>sales01 經 MCP 在訂單加一列只有數量的明細（金額不動）：合計仍是 150，違規。</summary>
    private async Task<ServiceResult> AddLineAsSales(Order o)
    {
        var rowVersion = (await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().SingleAsync(r => r.Id == o.OrderId)).RowVersion;
        As("sales01");
        try
        {
            return await Run(RequestChannel.Mcp, new UpdateRecordRequest(o.OrderId, [], rowVersion!, new()
            {
                [o.Line] = [new DetailRowInput(null, Vals((o.LineTitle, "\"c\""), (o.Qty, "1")), null)]
            }));
        }
        finally { As("admin"); }
    }

    [Fact]
    public async Task Mcp_DetailCheck_PricingOnHeader_ShowsNumbers()
    {
        // 明細模組自己的程式代碼沒有授權；Pricing 來自表頭，sales01 在畫面上看得到明細金額，AI 也照給
        var o = await OrderRig("mco1", pricing: true);
        Violation(await AddLineAsSales(o)).Should().Be("合計 150，上限 100");
    }

    [Fact]
    public async Task Mcp_DetailCheck_NoPricingOnHeader_ValueElided()
    {
        var o = await OrderRig("mco2", pricing: false);
        Violation(await AddLineAsSales(o)).Should().Be("合計 …，上限 100");
    }

    /// <summary>#89 審查 S2：Pricing 只看表頭。明細自己的程式代碼有 CanAmt、表頭沒有時仍要遮（不得「兩邊任一有就給」）。</summary>
    [Fact]
    public async Task Mcp_DetailCheck_PricingOnlyOnDetail_ValueElided()
    {
        var o = await OrderRig("mco5", pricing: false);
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = o.SalesGroupId, ProgramCode = (await Detail(o.Line)).ProgramCode,
            CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanAmt = true
        });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        Violation(await AddLineAsSales(o)).Should().Be("合計 …，上限 100");
    }

    [Fact]
    public async Task Mcp_DetailCheck_AmountHiddenByDetailGroupRule_ValueElided()
    {
        // 表頭給了 Pricing，但明細模組的群組欄位例外把金額設成隱藏：欄位例外取明細，仍要遮
        var o = await OrderRig("mco3", pricing: true);
        Db.Context.Set<FieldPermission>().Add(new FieldPermission { GroupId = o.SalesGroupId, FieldId = o.Price, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        Violation(await AddLineAsSales(o)).Should().Be("合計 …，上限 100");
    }

    [Fact]
    public async Task Mcp_DetailCheck_AmountExcludedFromAi_ValueElided()
    {
        var o = await OrderRig("mco4", pricing: true);
        await Exclude(o.Price);
        Violation(await AddLineAsSales(o)).Should().Be("合計 …，上限 100");
    }

    [Fact]
    public async Task Mcp_DetailCheck_RestrictedAmountWithoutGrant_ValueElided()
    {
        // 限定可見的金額：sales 群組不在可見列裡就看不到（欄位例外取明細），即使表頭給了 Pricing
        var o = await OrderRig("mco6", pricing: true);
        await RestrictPrice(o, grant: false);
        Violation(await AddLineAsSales(o)).Should().Be("合計 …，上限 100");
    }

    [Fact]
    public async Task Mcp_DetailCheck_RestrictedAmountGranted_ShowsNumbers()
    {
        var o = await OrderRig("mco7", pricing: true);
        await RestrictPrice(o, grant: true);
        Violation(await AddLineAsSales(o)).Should().Be("合計 150，上限 100");
    }

    private async Task RestrictPrice(Order o, bool grant)
    {
        var price = await Db.Context.Set<Field>().SingleAsync(f => f.Id == o.Price);
        price.VisibilityRestricted = true;
        if (grant) Db.Context.Set<FieldGrant>().Add(new FieldGrant { SourceKind = GrantSource.Manual, FieldId = o.Price, GroupId = o.SalesGroupId });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    /// <summary>直接呼叫 evaluator（預設 MCP 通道、sales01）：端到端時讀不到表頭權限會先被 guard 擋下，到不了檢查。</summary>
    /// <param name="recordId">組的來源記錄（複審 G1：讀自本筆的 {limit} 要讀得到它才給）；null＝來源不明，{limit}、{f:} 一律不給。</param>
    private async Task<string?> EvaluateAsSales(string moduleKey, string checkKey, Dictionary<string, JsonElement?> values,
        RequestChannel channel = RequestChannel.Mcp, long? recordId = null)
    {
        _channel.Channel = channel;
        As("sales01");
        try
        {
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(moduleKey, true, default))!;
            var check = (await sp.GetRequiredService<ICheckRepository>().ListActiveByModuleAsync(module.Id, default)).Single(c => c.Key == checkKey);
            var evaluator = sp.GetRequiredService<CheckEvaluator>();
            var (prepared, failure) = await evaluator.PrepareAsync(module, check, default);
            failure.Should().BeNull();
            var group = evaluator.GroupOf(prepared!, values, recordId)!;
            return (await evaluator.EvaluateAsync(prepared!, group, default)).Violation;
        }
        finally
        {
            As("admin");
            _channel.Channel = RequestChannel.Ui;
        }
    }

    [Fact]
    public async Task Mcp_DetailCheck_HeaderUnreadable_AllElided()
    {
        // 表頭讀不到權限輸入：明細的遮罩無從判斷，{value} 與（讀自本筆的）{limit} 都不給（fail closed）
        var o = await OrderRig("mco8", pricing: true);
        var def = new CheckDefinition([o.HeadRef], "sum", o.Price, null,
            new CheckAssert("lte", new CheckLimit(null, o.Qty, null)), Text("合計 {value}，上限 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput("mco8-own", Text("own"), o.Line, true, def)))).IsCreated.Should().BeTrue();
        var values = Vals((o.HeadRef, o.OrderId.ToString()), (o.Qty, "100"));
        long lineId;
        using (var scope = NewScope())
            lineId = (await scope.ServiceProvider.GetRequiredService<IRecordRepository>().ListByRefAsync(o.HeadRef, o.OrderId.ToString(), default))[0].Id;
        (await EvaluateAsSales(o.Line, "mco8-own", values, recordId: lineId)).Should().Be("合計 150，上限 100", "對照組：讀得到權限時照給");
        (await EvaluateAsSales(o.Line, "mco8-own", values)).Should().Be("合計 150，上限 …", "來源記錄不明時讀自本筆的上限不給（複審 G1）");
        _perm.Unreadable.Add(o.Head);
        try
        {
            (await EvaluateAsSales(o.Line, "mco8-own", values, recordId: lineId)).Should().Be("合計 …，上限 …");
        }
        finally { _perm.Unreadable.Clear(); }
    }

    /// <summary>
    /// 設計器不讓參照欄位指向明細模組（<c>FieldRules.IsValidRefTargetAsync</c>）；直接改資料模擬舊資料或匯入留下的參照，
    /// 驗證檢查訊息遮罩這道防線在目標是明細模組時仍用表頭的權限判斷。
    /// </summary>
    private async Task RetargetTo(long fieldId, string moduleKey)
    {
        var field = await Db.Context.Set<Field>().SingleAsync(f => f.Id == fieldId);
        field.Config = field.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, moduleKey) };
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    /// <summary>報價模組經參照讀明細列的金額當上限：被參照的是明細模組，Pricing 要看它的表頭。</summary>
    private async Task<(string Quote, long QuoteLine, long QuoteAmount, DynamicRecordResponse Row)> QuoteRig(string p, Order o)
    {
        var quote = await NewModule($"{p}-quote");
        var placeholder = await NewModule($"{p}-ph");
        var quoteLine = (await MustAdd(quote, FieldType.Reference, RefTo(placeholder) with { IsFilterable = true }, "明細列")).Id;
        await RetargetTo(quoteLine, o.Line);
        var amount = (await MustAdd(quote, FieldType.Integer, new FieldConfig { IsFilterable = true }, "報價")).Id;
        (await Send(new ActivateModuleRequest(quote))).IsSuccess.Should().BeTrue();
        var def = new CheckDefinition([quoteLine], "sum", amount, null,
            new CheckAssert("lte", new CheckLimit(null, o.Price, quoteLine)), Text("報價 {value}，上限 {limit}"));
        var check = await Send(new CreateCheckRequest(new CheckInput(p + "-qcap", Text("cap"), quote, true, def)));
        check.IsCreated.Should().BeTrue(check.Message + string.Join(";", check.Errors.Select(e => e.Key + e.Value[0])));
        var lineModuleId = (await Db.Context.Set<Module>().AsNoTracking().SingleAsync(m => m.Key == o.Line)).Id;
        // 第一列明細的金額是 60
        var lineId = (await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking()
            .Where(r => r.ModuleId == lineModuleId).OrderBy(r => r.Id).FirstAsync()).Id;
        var row = await MustCreate(quote, Vals(((await Detail(quote)).TitleFieldId!.Value, "\"q\""), (quoteLine, lineId.ToString()), (amount, "10")));
        return (quote, quoteLine, amount, row);
    }

    [Theory]
    [InlineData(true, "報價 70，上限 60")]
    [InlineData(false, "報價 70，上限 …")]
    public async Task Mcp_LimitViaReferenceToDetailModule_UsesHeaderPricing(bool pricing, string expected)
    {
        var o = await OrderRig(pricing ? "mcq1" : "mcq2", pricing);
        var q = await QuoteRig(pricing ? "mcq1" : "mcq2", o);
        var quoteProgram = (await Detail(q.Quote)).ProgramCode;
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = o.SalesGroupId, ProgramCode = quoteProgram, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true
        });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        As("sales01");
        try
        {
            var r = await Run(RequestChannel.Mcp, new UpdateRecordRequest(q.Row.Id, Vals((q.QuoteAmount, "70")), q.Row.RowVersion));
            Violation(r).Should().Be(expected);
        }
        finally { As("admin"); }
    }

    /// <summary>
    /// #96：讀明細時有加總對象或條件的彙總欄位一律隱藏（AuthorizeDetailAsync 不給來源遮罩）。檢查條件用到這種彙總時，
    /// 訊息不得露得比讀取時多：即使來源欄位本身看得到，{value} 也要遮。
    /// </summary>
    [Fact]
    public async Task Mcp_DetailCheck_ConditionOnDetailRollup_ValueElidedLikeRead()
    {
        var o = await OrderRig("mco9", pricing: true);
        var lot = await NewModule("mco9-lot");
        var placeholder = await NewModule("mco9-ph");
        var lotRef = (await MustAdd(lot, FieldType.Reference, RefTo(placeholder), "明細列")).Id;
        await RetargetTo(lotRef, o.Line);
        var lotQty = (await MustAdd(lot, FieldType.Integer, label: "批量")).Id;
        (await Send(new ActivateModuleRequest(lot))).IsSuccess.Should().BeTrue();
        var rollup = (await MustAdd(o.Line, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(lotRef, RollupFunction.Sum, lotQty, null), IsFilterable = true }, "批量合計")).Id;
        var def = new CheckDefinition([o.HeadRef], "count", null, J($$"""{"all":[{"field":{{rollup}},"op":"gte","value":0}]}"""),
            new CheckAssert("gte", new CheckLimit(100, null, null)), Text("共 {value} 列，下限 {limit}"));
        var check = await Send(new CreateCheckRequest(new CheckInput("mco9-min", Text("min"), o.Line, true, def)));
        check.IsCreated.Should().BeTrue(string.Join(";", check.Errors.Select(e => e.Key + e.Value[0])));

        // 讀取規則對照：sales01 經 MCP 讀明細時看不到這個彙總
        _channel.Channel = RequestChannel.Mcp;
        As("sales01");
        try
        {
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var moduleRepo = sp.GetRequiredService<IModuleRepository>();
            var head = (await moduleRepo.GetByKeyAsync(o.Head, false, default))!;
            var line = (await moduleRepo.GetByKeyAsync(o.Line, true, default))!;
            var read = await sp.GetRequiredService<IDynamicAccessGuard>().AuthorizeDetailAsync(head, line, PermissionAction.Read, default);
            read.Permissions!.HiddenFieldIds.Should().Contain(rollup);
        }
        finally
        {
            As("admin");
            _channel.Channel = RequestChannel.Ui;
        }

        // 陽性對照：同一套資料、條件改用一般欄位（數量）的 count 檢查照給數字，證明上面是因為彙總才被遮
        var plainDef = new CheckDefinition([o.HeadRef], "count", null, J($$"""{"all":[{"field":{{o.Qty}},"op":"gte","value":0}]}"""),
            new CheckAssert("gte", new CheckLimit(100, null, null)), Text("共 {value} 列，下限 {limit}"));
        var plain = await Send(new CreateCheckRequest(new CheckInput("mco9-plain", Text("plain"), o.Line, true, plainDef)));
        plain.IsCreated.Should().BeTrue(plain.Message + string.Join(";", plain.Errors.Select(e => e.Key + e.Value[0])));
        (await EvaluateAsSales(o.Line, "mco9-plain", Vals((o.HeadRef, "999999999"), (o.Qty, "0")))).Should().Be("共 0 列，下限 100");

        (await EvaluateAsSales(o.Line, "mco9-min", Vals((o.HeadRef, "999999999"), (rollup, "0")))).Should().Be("共 … 列，下限 100");
    }

    /// <summary>#96：Prepared 帶可變的遮罩快取，不能是 record（快取會參與相等比較、<c>with</c> 會連快取一起複製）。</summary>
    [Fact]
    public void Prepared_IsNotRecord()
    {
        typeof(CheckEvaluator.Prepared).Should().NotImplement<IEquatable<CheckEvaluator.Prepared>>();
    }

    // ---- 快取：同一次求值（同一個 Prepared）內，各違規組共用一次遮罩判斷 ----

    [Fact]
    public async Task Mcp_ManyViolatingGroups_HiddenSourcesComputedOnce()
    {
        var s = await BuildStock("mcm9");
        var def = new CheckDefinition([s.MoveItem], "sum", s.MoveQty, null,
            new CheckAssert("gte", new CheckLimit(100, null, null)), Text("目前 {value}，下限 {limit}"));
        (await Send(new CreateCheckRequest(new CheckInput("mcm9-min", Text("min"), s.Move, true, def)))).IsCreated.Should().BeTrue();

        _channel.Channel = RequestChannel.Mcp;
        try
        {
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(s.Move, true, default))!;
            var check = (await sp.GetRequiredService<ICheckRepository>().ListActiveByModuleAsync(module.Id, default)).Single();
            var evaluator = sp.GetRequiredService<CheckEvaluator>();
            var (prepared, failure) = await evaluator.PrepareAsync(module, check, default);
            failure.Should().BeNull();

            var before = _perm.Loads;
            var loads = new List<int>();
            foreach (var item in new[] { "A", "B", "C" })
            {
                var group = evaluator.GroupOf(prepared!, Vals((s.MoveItem, $"\"{item}\"")))!;
                (await evaluator.EvaluateAsync(prepared!, group, default)).Violation.Should().Be("目前 0，下限 100");
                loads.Add(_perm.Loads);
            }
            loads[0].Should().BeGreaterThan(before, "第一組要真的讀過權限（#89 審查 S1）");
            loads[1].Should().Be(loads[0]);
            loads[2].Should().Be(loads[0]);
        }
        finally { _channel.Channel = RequestChannel.Ui; }
    }
}
