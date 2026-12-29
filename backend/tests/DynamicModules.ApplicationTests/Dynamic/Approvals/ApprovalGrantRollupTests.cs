using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.McpService;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.McpService.Tools.Read;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PrintService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.SchemaService.Queries.GetModuleSchema;
using DynamicModules.ApplicationTests.Dynamic.Mcp;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>
/// 簽核臨時讀取期間，這張單上的彙總與引用彙總的公式照常顯示（#171，權限軸設計 §12.6）。
/// buyers（buyer1、buyer2）讀得到單據與附加費用；finance（fin1、fin2）是流程簽核人，預設對兩個模組都沒有權限。
/// </summary>
public class ApprovalGrantRollupTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private readonly TestRequestChannel _channel = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton<IRequestChannel>(_channel);
        services.AddChannelPermissionMasking();
        // #539 修正第二輪：模擬放寬之後簽核結束（預設不啟用，原樣轉呼叫）
        var approvals = services.Last(d => d.ServiceType == typeof(IApprovalInstanceRepository));
        services.Remove(approvals);
        services.Add(new ServiceDescriptor(typeof(IApprovalInstanceRepository), sp => EndingActor.Wrap(
            (IApprovalInstanceRepository)(approvals.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, approvals.ImplementationType!)), _actor),
            approvals.Lifetime));
    }

    private readonly EndingActor.State _actor = new();

    private PurchaseRig _r = null!;
    private long _tax, _taxSum, _buyers, _extraRecord;

    private static readonly PrivilegesDto All = new(true, true, true, true, true, true, false);

    private async Task Rig()
    {
        _r = await BuildPurchase();
        // 金額型彙總：臨時讀取另給的 Pricing 要涵蓋彙總的來源欄位
        _tax = (await MustAdd(_r.Extra, FieldType.Currency, label: "稅額")).Id;
        _taxSum = (await MustAdd(_r.Module, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(_r.ExtraRef, RollupFunction.Sum, _tax, null) }, "追加稅額合計")).Id;
        await SeedFlow(_r, "po-r", _r.Confirmed, 1, Def(null, Stage("fin", Group(FinanceGroup))));
        (await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Confirmed, _r.Partial), Plain(_r.Partial, _r.Received),
            Plain(_r.Confirmed, _r.Cancelled)])).IsSuccess.Should().BeTrue();
        var group = new PermissionGroup { Key = "buyers", NameI18n = Text("buyers") };
        Db.Context.Add(group);
        await Db.Context.SaveForTestsAsync();
        Db.Context.AddRange(new UserGroupMapping { GroupId = group.Id, UserId = "buyer1" }, new UserGroupMapping { GroupId = group.Id, UserId = "buyer2" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        _buyers = group.Id;
        await Permissions(_r.Module);
        await Permissions(_r.Extra);
    }

    private async Task Permissions(string module, PrivilegesDto? finance = null, DataScope financeScope = DataScope.All,
        params FieldPermissionDto[] fields)
    {
        List<GroupPermissionDto> groups = [new(_buyers, All, DataScope.All)];
        if (finance is not null) groups.Add(new GroupPermissionDto(FinanceGroup, finance, financeScope));
        As("admin");
        var res = await Send(new SaveModulePermissionsRequest(module, new ModulePermissionsDto(groups, [], [.. fields], [])));
        res.IsSuccess.Should().BeTrue(Dump(res));
    }

    private async Task<long> AddExtra(long recordId)
    {
        As("buyer1");
        var res = await Send(new CreateRecordRequest(_r.Extra, new Dictionary<string, JsonElement?>
        {
            [$"f_{TitleId(_r.Extra)}"] = JsonSerializer.SerializeToElement("運費"),
            [$"f_{_r.ExtraRef}"] = JsonSerializer.SerializeToElement(recordId),
            [$"f_{_r.ExtraAmount}"] = JsonSerializer.SerializeToElement(500),
            [$"f_{_tax}"] = JsonSerializer.SerializeToElement(25),
        }));
        res.IsCreated.Should().BeTrue(Dump(res));
        return ((DynamicRecordResponse)res.Data!).Id;
    }

    private async Task<(long RecordId, long InstanceId)> Pending()
    {
        As("buyer1");
        var po = await NewPo(_r, qty: 2, price: 300, extra: V((_r.Discount, 100)));
        _extraRecord = await AddExtra(po.Id);
        As("buyer1");
        return (po.Id, (await MustSubmit(po.Id, _r.Confirmed)).InstanceId!.Value);
    }

    private string[] SourceKeys => [$"f_{_r.ExtraSum}", $"f_{_taxSum}", $"f_{_r.Total}", $"f_{_r.NetTotal}"];

    private async Task<DynamicRecordResponse> Get(string user, long id)
    {
        As(user);
        var res = await Send(new GetRecordRequest(id));
        res.IsSuccess.Should().BeTrue(Dump(res));
        return (DynamicRecordResponse)res.Data!;
    }

    private async Task<DynamicRecordResponse> McpGet(string user, long id)
    {
        As(user);
        _channel.Channel = RequestChannel.Mcp;
        try
        {
            using var scope = NewScope();
            var tool = new GetRecordTool(scope.ServiceProvider.GetRequiredService<ISender>());
            var args = JsonSerializer.SerializeToElement(new { recordId = id, includeDetails = false });
            var outcome = await tool.RunAsync(new McpToolCall(args,
                new McpPolicySnapshot(true, [], false, 30, 30, 5, 60, 1000, 100, 300), new LocaleContext("zh-TW", [])), CancellationToken.None);
            outcome.IsError.Should().BeFalse();
            return (DynamicRecordResponse)outcome.Data!;
        }
        finally { _channel.Channel = RequestChannel.Ui; }
    }

    private void ShouldShowRollups(DynamicRecordResponse body)
    {
        body.ApprovalGrant.Should().BeTrue();
        body.Values[$"f_{_r.ExtraSum}"]!.Value.GetDecimal().Should().Be(500);
        body.Values[$"f_{_taxSum}"]!.Value.GetDecimal().Should().Be(25);
        body.Values[$"f_{_r.Total}"]!.Value.GetDecimal().Should().Be(1100);
        body.Values[$"f_{_r.NetTotal}"]!.Value.GetDecimal().Should().Be(1000);
    }

    [Fact]
    public async Task GrantedApprover_NoSourceRead_SeesRollupsAndTotals_OnBothChannels()
    {
        await Rig();
        var (po, _) = await Pending();

        ShouldShowRollups(await Get("fin1", po));
        ShouldShowRollups(await McpGet("fin1", po));

        As("fin1");
        var schema = await Send(new GetModuleSchemaRequest(_r.Module, po));
        schema.IsSuccess.Should().BeTrue(Dump(schema));
        var json = JsonSerializer.Serialize(schema.Data);
        foreach (var key in SourceKeys) json.Should().Contain($"\"{key}\"");
    }

    [Fact]
    public async Task GrantedApprover_SourceModuleItself_StillDenied()
    {
        await Rig();
        await Pending();

        As("fin1");
        var list = await Send(new GetPagedRecordsRequest(_r.Extra, 1, 20, null, [], [], null));
        list.IsForbidden.Should().BeTrue(Dump(list));
        var one = await Send(new GetRecordRequest(_extraRecord));
        one.IsNotFound.Should().BeTrue(Dump(one));
    }

    [Fact]
    public async Task AfterApprovalEnds_RollupsHiddenAgain()
    {
        await Rig();
        var (po, id) = await Pending();
        ShouldShowRollups(await Get("fin1", po));

        As("fin1");
        var task = TasksOf(id).Single(t => t.AssigneeUserId == "fin1");
        var approved = await Send(new ApproveTaskRequest(task.Id, Inst(id).RowVersion, null, null));
        approved.IsSuccess.Should().BeTrue(Dump(approved));

        As("fin1");
        (await Send(new GetRecordRequest(po))).IsSuccess.Should().BeFalse("臨時讀取權隨簽核結束收回");
        // 之後只拿到單據模組的讀取權：讀得到單據，沒有來源讀取權的彙總照舊隱藏
        await Permissions(_r.Module, All);
        foreach (var body in new[] { await Get("fin1", po), await McpGet("fin1", po) })
        {
            body.ApprovalGrant.Should().BeFalse();
            body.Values.Keys.Should().NotContain(SourceKeys);
            body.Values.Should().ContainKey($"f_{_r.LineSum}");
        }
    }

    [Fact]
    public async Task Grant_DoesNotExtendToOtherRecords()
    {
        await Rig();
        // fin1 對單據模組只讀得到自己的記錄：簽核中的那張靠臨時讀取權，自己的另一張靠一般讀取權
        await Permissions(_r.Module, All, DataScope.Own);
        var (po, _) = await Pending();
        As("fin1");
        var own = await NewPo(_r, qty: 1, price: 100);
        await AddExtra(own.Id);

        ShouldShowRollups(await Get("fin1", po));
        foreach (var body in new[] { await Get("fin1", own.Id), await McpGet("fin1", own.Id) })
        {
            body.ApprovalGrant.Should().BeFalse();
            body.Values.Keys.Should().NotContain(SourceKeys);
        }
        As("fin1");
        var list = await Send(new GetPagedRecordsRequest(_r.Module, 1, 20, null, [], [], null));
        list.IsSuccess.Should().BeTrue(Dump(list));
        JsonSerializer.Serialize(list.Data).Should().NotContain($"\"f_{_r.ExtraSum}\"");
    }

    [Fact]
    public async Task Grant_SourceFieldHidden_RollupStillHidden()
    {
        await Rig();
        await Permissions(_r.Extra, fields: new FieldPermissionDto(_r.ExtraAmount, FinanceGroup, FieldAccess.Hidden));
        var (po, _) = await Pending();

        foreach (var body in new[] { await Get("fin1", po), await McpGet("fin1", po) })
        {
            body.Values.Keys.Should().NotContain([$"f_{_r.ExtraSum}", $"f_{_r.Total}", $"f_{_r.NetTotal}"]);
            body.Values.Should().ContainKey($"f_{_taxSum}", "加總對象沒有被隱藏的彙總照常顯示");
        }
    }

    [Fact]
    public async Task Grant_SourceProgramInactive_RollupStillHidden()
    {
        // 通過的只有「沒有讀取權」；來源模組停用照直接讀取的 guard 算讀不到
        await Rig();
        var (po, _) = await Pending();
        var code = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == _r.Extra).ProgramCode;
        (await Db.Context.Set<DynamicProgram>().SingleAsync(p => p.ProgramCode == code)).Active = false;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        (await Get("fin1", po)).Values.Keys.Should().NotContain(SourceKeys);
    }

    [Fact]
    public async Task NotifyAudience_GrantedRecipient_SeesRollups()
    {
        await Rig();
        var (po, id) = await Pending();

        var access = await Audience(po, id, "fin1");

        access.CanReadRecord.Should().BeTrue();
        access.HiddenFieldIds.Should().NotContain([_r.ExtraSum, _taxSum, _r.Total, _r.NetTotal]);
    }

    private async Task<NotifyAccess> Audience(long recordId, long instanceId, string user)
    {
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(_r.Module, includeChildren: true, CancellationToken.None))!;
        var record = (await sp.GetRequiredService<IRecordRepository>().GetAsync(recordId, CancellationToken.None))!;
        return await sp.GetRequiredService<ApprovalNotifyAudience>()
            .ForAsync(module, record, Inst(instanceId), TasksOf(instanceId), user, CancellationToken.None);
    }

    // ───────── 簽核人本來就讀得到這張單（一般讀取路徑）─────────

    /// <summary>讀＋列印＋金額，沒有寫入。</summary>
    private static readonly PrivilegesDto Reader = new(true, false, false, false, true, true, false);

    private async Task<string> SchemaJson(string user, long recordId)
    {
        As(user);
        var res = await Send(new GetModuleSchemaRequest(_r.Module, recordId));
        res.IsSuccess.Should().BeTrue(Dump(res));
        return JsonSerializer.Serialize(res.Data);
    }

    [Fact]
    public async Task ActorWithModuleRead_SeesRollups_OnEveryReadPath()
    {
        await Rig();
        await Permissions(_r.Module, Reader);
        var (po, id) = await Pending();

        foreach (var body in new[] { await Get("fin1", po), await McpGet("fin1", po) })
        {
            body.ApprovalGrant.Should().BeFalse("走一般讀取路徑");
            body.Values[$"f_{_r.ExtraSum}"]!.Value.GetDecimal().Should().Be(500);
            body.Values[$"f_{_taxSum}"]!.Value.GetDecimal().Should().Be(25);
            body.Values[$"f_{_r.Total}"]!.Value.GetDecimal().Should().Be(1100);
            body.Values[$"f_{_r.NetTotal}"]!.Value.GetDecimal().Should().Be(1000);
        }
        var schema = await SchemaJson("fin1", po);
        foreach (var key in SourceKeys) schema.Should().Contain($"\"{key}\"");
        (await Audience(po, id, "fin1")).HiddenFieldIds.Should().NotContain([_r.ExtraSum, _taxSum, _r.Total, _r.NetTotal]);
        As("fin1");
        var list = await Send(new GetPagedRecordsRequest(_r.Extra, 1, 20, null, [], [], null));
        list.IsForbidden.Should().BeTrue(Dump(list));
    }

    [Fact]
    public async Task ActorWithModuleRead_AfterApprovalEnds_Hidden()
    {
        await Rig();
        await Permissions(_r.Module, Reader);
        var (po, id) = await Pending();
        (await Get("fin1", po)).Values.Should().ContainKey($"f_{_r.Total}");

        As("fin1");
        var task = TasksOf(id).Single(t => t.AssigneeUserId == "fin1");
        var approved = await Send(new ApproveTaskRequest(task.Id, Inst(id).RowVersion, null, null));
        approved.IsSuccess.Should().BeTrue(Dump(approved));

        foreach (var body in new[] { await Get("fin1", po), await McpGet("fin1", po) })
            body.Values.Keys.Should().NotContain(SourceKeys);
        var schema = await SchemaJson("fin1", po);
        foreach (var key in SourceKeys) schema.Should().NotContain($"\"{key}\"");
    }

    [Fact]
    public async Task NonActorWithModuleRead_StillHidden()
    {
        await Rig();
        // emp1 讀得到單據模組，但不是簽核人
        var viewers = new PermissionGroup { Key = "viewers", NameI18n = Text("viewers") };
        Db.Context.Add(viewers);
        await Db.Context.SaveForTestsAsync();
        Db.Context.Add(new UserGroupMapping { GroupId = viewers.Id, UserId = "emp1" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        As("admin");
        (await Send(new SaveModulePermissionsRequest(_r.Module, new ModulePermissionsDto(
            [new GroupPermissionDto(_buyers, All, DataScope.All), new GroupPermissionDto(viewers.Id, Reader, DataScope.All)], [], [], []))))
            .IsSuccess.Should().BeTrue();
        var (po, id) = await Pending();

        foreach (var body in new[] { await Get("emp1", po), await McpGet("emp1", po) })
            body.Values.Keys.Should().NotContain(SourceKeys);
        var schema = await SchemaJson("emp1", po);
        foreach (var key in SourceKeys) schema.Should().NotContain($"\"{key}\"");
        (await Audience(po, id, "emp1")).HiddenFieldIds.Should().Contain([_r.ExtraSum, _taxSum, _r.Total, _r.NetTotal]);
    }

    /// <summary>只放寬彙總的來源讀取檢查：這張單自己的欄位權限（金額權限、欄位例外）照舊。</summary>
    [Fact]
    public async Task ActorWithModuleRead_OtherFieldPermissionsUnchanged()
    {
        await Rig();
        var money = (await MustAdd(_r.Module, FieldType.Currency, label: "本體金額")).Id;
        await Permissions(_r.Module, Reader with { Pricing = false }, fields: new FieldPermissionDto(_r.Memo, FinanceGroup, FieldAccess.Hidden));
        As("buyer1");
        var po = await NewPo(_r, qty: 2, price: 300, extra: V((money, 900), (_r.Memo, "內部備註"), (_r.Discount, 100)));
        await AddExtra(po.Id);
        As("buyer1");
        await MustSubmit(po.Id, _r.Confirmed);

        var body = await Get("fin1", po.Id);

        body.Values[$"f_{_r.Total}"]!.Value.GetDecimal().Should().Be(1100);
        body.Values.Keys.Should().NotContain([$"f_{money}", $"f_{_taxSum}", $"f_{_r.Memo}"], "沒有這個模組的金額權限、備註被隱藏");
    }

    /// <summary>有讀取權但這一筆在資料範圍外（走臨時讀取）：指定記錄的表單結構也要帶彙總，畫面才顯示得出來。</summary>
    [Fact]
    public async Task ActorOutOfScope_RecordSchema_IncludesRollups()
    {
        await Rig();
        await Permissions(_r.Module, Reader, DataScope.Own);
        var (po, _) = await Pending();

        var schema = await SchemaJson("fin1", po);

        foreach (var key in SourceKeys) schema.Should().Contain($"\"{key}\"");
    }

    // ───────── 列印 ─────────

    private async Task AddSheet()
    {
        var body = $"<p>追加：{{{{f_{_r.ExtraSum}}}}}</p><p>總額：{{{{f_{_r.Total}}}}}</p>";
        var moduleId = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == _r.Module).Id;
        Db.Context.Add(new PrintTemplate { ModuleId = moduleId, Key = "po-sheet", NameI18n = Text("採購單"), Body = body, Active = true });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Print_OpenActor_PrintsTotals(bool moduleRead)
    {
        await Rig();
        if (moduleRead) await Permissions(_r.Module, Reader);
        await AddSheet();
        var (po, _) = await Pending();

        As("fin1");
        var res = await Send(new PrintRecordRequest(po, "po-sheet", "zh-TW"));

        res.IsSuccess.Should().BeTrue(Dump(res));
        var html = ((PrintedDocument)res.Data!).Html;
        html.Should().Contain("追加：500").And.Contain("總額：1,100");   // 數字彙總有千分位（#531）
    }

    // ───────── 來源是其他表頭的明細模組、經一般參照 ─────────

    /// <summary>工單（表頭）的明細有一個一般參照指回單據；單據上加總那個明細的數量。回傳（彙總欄位、工單的 program 代碼）。</summary>
    private async Task<(long Rollup, string HeaderProgram)> ForeignDetailRollup(long po)
    {
        As("admin");
        await NewModule("po-job");
        (await Send(new ActivateModuleRequest("po-job"))).IsSuccess.Should().BeTrue();
        await NewModule("po-jobline");
        var head = await MustAdd("po-jobline", FieldType.Reference, RefTo("po-job", ReferenceRelation.Detail), "工單");
        var orderRef = await MustAdd("po-jobline", FieldType.Reference, RefTo(_r.Module), "單據");
        var hours = await MustAdd("po-jobline", FieldType.Decimal, new FieldConfig { Scale = 0 }, "工時");
        (await Send(new ActivateModuleRequest("po-jobline"))).IsSuccess.Should().BeTrue();
        var rollup = (await MustAdd(_r.Module, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(orderRef.Id, RollupFunction.Sum, hours.Id, null) }, "工時合計")).Id;
        await Permissions("po-job");
        As("buyer1");
        var line = new DetailRowInput(null, new Dictionary<string, JsonElement?>
        {
            [$"f_{TitleId("po-jobline")}"] = JsonSerializer.SerializeToElement("工序"),
            [$"f_{orderRef.Id}"] = JsonSerializer.SerializeToElement(po), [$"f_{hours.Id}"] = JsonSerializer.SerializeToElement(8)
        }, null);
        var created = await Send(new CreateRecordRequest("po-job",
            new Dictionary<string, JsonElement?> { [$"f_{TitleId("po-job")}"] = JsonSerializer.SerializeToElement("工單一") },
            null, new() { ["po-jobline"] = [line] }));
        created.IsCreated.Should().BeTrue(Dump(created));
        return (rollup, Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == "po-job").ProgramCode);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ForeignDetailSource_ViaRegularRef_FollowsHeaderProgram(bool moduleRead, bool headerActive)
    {
        await Rig();
        if (moduleRead) await Permissions(_r.Module, Reader);
        As("buyer1");
        var po = await NewPo(_r, qty: 2, price: 300);
        var (rollup, headerProgram) = await ForeignDetailRollup(po.Id);
        if (!headerActive)
        {
            (await Db.Context.Set<DynamicProgram>().SingleAsync(p => p.ProgramCode == headerProgram)).Active = false;
            await Db.Context.SaveForTestsAsync();
            Db.Context.ChangeTracker.Clear();
        }
        As("buyer1");
        await MustSubmit(po.Id, _r.Confirmed);

        var body = await Get("fin1", po.Id);

        if (headerActive) body.Values[$"f_{rollup}"]!.Value.GetDecimal().Should().Be(8);
        else body.Values.Should().NotContainKey($"f_{rollup}", "表頭的 program 停用照直接讀取的 guard 算讀不到");
    }
    // ───────── #539 修正第二輪：放寬依據在讀取途中不再成立 ─────────

    /// <summary>IApprovalInstanceRepository 的替身：<see cref="State.Armed"/> 時 IsOpenActorAsync 第一次照常，之後一律回 false（模擬放寬之後簽核結束）。</summary>
    public class EndingActor : System.Reflection.DispatchProxy
    {
        public sealed class State
        {
            public bool Armed;
            public int Calls;
        }

        private IApprovalInstanceRepository _inner = null!;
        private State _state = null!;

        public static IApprovalInstanceRepository Wrap(IApprovalInstanceRepository inner, State state)
        {
            var proxy = Create<IApprovalInstanceRepository, EndingActor>();
            var self = (EndingActor)(object)proxy;
            (self._inner, self._state) = (inner, state);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (_state.Armed && method!.Name == nameof(IApprovalInstanceRepository.IsOpenActorAsync) && ++_state.Calls > 1)
                return Task.FromResult(false);
            try { return method!.Invoke(_inner, args); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }

    /// <summary>
    /// 一般讀取權＋彙總放寬（#171）：放寬之後、輸出之前簽核結束（不再是可動作者），單筆讀取與列印都不能回放寬後的內容（當讀不到），
    /// 依據不再成立時沒有授權輸出那些彙總。
    /// </summary>
    [Fact]
    public async Task ActorWithModuleRead_ApprovalEndsDuringRead_RelaxedContentNotReturned()
    {
        await Rig();
        await Permissions(_r.Module, Reader);
        await AddSheet();
        var (po, _) = await Pending();

        _actor.Armed = true;
        As("fin1");
        var res = await Send(new GetRecordRequest(po));
        _actor.Calls.Should().BeGreaterThan(1, "輸出前要再確認一次放寬依據");
        res.IsNotFound.Should().BeTrue("放寬依據在輸出前已不成立：" + Dump(res));

        (_actor.Armed, _actor.Calls) = (true, 0);
        As("fin1");
        var printed = await Send(new PrintRecordRequest(po, "po-sheet", "zh-TW"));
        printed.IsNotFound.Should().BeTrue("列印同樣不輸出：" + Dump(printed));
        _actor.Armed = false;
    }

    /// <summary>對照：放寬依據到輸出時都成立，照常輸出放寬後的彙總。</summary>
    [Fact]
    public async Task ActorWithModuleRead_ApprovalStillOpen_RelaxedContentReturned()
    {
        await Rig();
        await Permissions(_r.Module, Reader);
        var (po, _) = await Pending();
        (await Get("fin1", po)).Values[$"f_{_r.Total}"]!.Value.GetDecimal().Should().Be(1100);
    }
}
