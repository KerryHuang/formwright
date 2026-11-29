using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>臨時讀取打開的那一筆與它的明細，畫面讀取的參照欄位顯示對方標題（簽核設計 §10.1，#11）；列印照舊，見 ApprovalGrantPrintTests。</summary>
public class ApprovalGrantReferenceTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private PurchaseRig _r = null!;
    private long _lineVendor, _buyers, _vendorId;

    /// <summary>buyers 有單據模組完整權限；finance（fin1、fin2）對單據與供應商模組都沒有權限。表頭與明細各一個供應商參照。</summary>
    private async Task Rig()
    {
        _r = await BuildPurchase();
        _lineVendor = (await MustAdd(_r.Line, FieldType.Reference, RefTo(_r.Vendor), "明細供應商")).Id;
        await SeedFlow(_r, "po-g", _r.Confirmed, 1, Def(null, Stage("fin", Group(FinanceGroup))));
        (await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Confirmed, _r.Partial), Plain(_r.Partial, _r.Received),
            Plain(_r.Confirmed, _r.Cancelled)])).IsSuccess.Should().BeTrue();
        var buyers = new PermissionGroup { Key = "buyers", NameI18n = Text("buyers") };
        Db.Context.Add(buyers);
        await Db.Context.SaveForTestsAsync();
        _buyers = buyers.Id;
        Db.Context.Add(new UserGroupMapping { GroupId = buyers.Id, UserId = "buyer1" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        As("admin");
        await Grant(_r.Module);
        await RevokeAll(_r.Vendor);
        var res = await Send(new CreateRecordRequest(_r.Vendor, new()
        {
            [$"f_{TitleId(_r.Vendor)}"] = JsonSerializer.SerializeToElement("晨光五金"),
            [$"f_{_r.VendorName}"] = JsonSerializer.SerializeToElement("晨光五金")
        }, null, null));
        res.IsCreated.Should().BeTrue(Dump(res));
        _vendorId = ((DynamicRecordResponse)res.Data!).Id;
    }

    private async Task Grant(string module) =>
        (await Send(new SaveModulePermissionsRequest(module, new ModulePermissionsDto(
            [new GroupPermissionDto(_buyers, new PrivilegesDto(true, true, true, true, true, true, true), DataScope.All)], [], [], []))))
        .IsSuccess.Should().BeTrue();

    private async Task<long> Pending()
    {
        As("admin");
        var line = new DetailRowInput(null, new()
        {
            [$"f_{TitleId(_r.Line)}"] = JsonSerializer.SerializeToElement("明細"),
            [$"f_{_r.LineQty}"] = JsonSerializer.SerializeToElement(1), [$"f_{_r.LinePrice}"] = JsonSerializer.SerializeToElement(100),
            [$"f_{_lineVendor}"] = JsonSerializer.SerializeToElement(_vendorId.ToString())
        }, null);
        var res = await Send(new CreateRecordRequest(_r.Module, new()
        {
            [$"f_{TitleId(_r.Module)}"] = JsonSerializer.SerializeToElement("單據"),
            [$"f_{_r.Supplier}"] = JsonSerializer.SerializeToElement(_vendorId.ToString())
        }, null, new() { [_r.Line] = [line] }));
        res.IsCreated.Should().BeTrue(Dump(res));
        var id = ((DynamicRecordResponse)res.Data!).Id;
        As("buyer1");
        await MustSubmit(id, _r.Confirmed);
        return id;
    }

    private async Task<(ReferenceInfo Header, ReferenceInfo Line)> References(string user, long id)
    {
        As(user);
        var res = await Send(new GetRecordRequest(id));
        res.IsSuccess.Should().BeTrue(Dump(res));
        var body = (DynamicRecordResponse)res.Data!;
        return (body.References![$"f_{_r.Supplier}"], body.Details![_r.Line].Single().References![$"f_{_lineVendor}"]);
    }

    [Fact]
    public async Task Grant_NoReadOnTarget_ShowsTitlesOnRecordAndLines()
    {
        await Rig();
        var id = await Pending();
        var (header, line) = await References("fin1", id);
        header.Should().Be(new ReferenceInfo(_vendorId.ToString(), "晨光五金", ReferenceInfo.Ok));
        line.Should().Be(header);
    }

    [Fact]
    public async Task Grant_TargetTitleFieldHidden_StaysRestricted()
    {
        await Rig();
        var id = await Pending();
        // 權限畫面不讓人把標題欄位設成隱藏；直接寫資料列，確認讀取端仍照欄位權限擋
        Db.Context.Add(new FieldPermission { FieldId = TitleId(_r.Vendor), GroupId = FinanceGroup, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        var (header, line) = await References("fin1", id);
        header.State.Should().Be(ReferenceInfo.Restricted);
        header.Title.Should().BeNull();
        line.State.Should().Be(ReferenceInfo.Restricted);
    }

    [Fact]
    public async Task NormalRead_NoReadOnTarget_StaysRestricted()
    {
        await Rig();
        var id = await Pending();
        var (header, line) = await References("buyer1", id);
        header.State.Should().Be(ReferenceInfo.Restricted);
        line.State.Should().Be(ReferenceInfo.Restricted);
    }

}
