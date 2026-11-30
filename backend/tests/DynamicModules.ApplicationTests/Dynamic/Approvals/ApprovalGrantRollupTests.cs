using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.McpService;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.McpService.Tools.Read;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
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
    }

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

        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var module = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(_r.Module, includeChildren: true, CancellationToken.None))!;
        var record = (await sp.GetRequiredService<IRecordRepository>().GetAsync(po, CancellationToken.None))!;
        var access = await sp.GetRequiredService<ApprovalNotifyAudience>()
            .ForAsync(module, record, Inst(id), TasksOf(id), "fin1", CancellationToken.None);

        access.CanReadRecord.Should().BeTrue();
        access.HiddenFieldIds.Should().NotContain([_r.ExtraSum, _taxSum, _r.Total, _r.NetTotal]);
    }
}
