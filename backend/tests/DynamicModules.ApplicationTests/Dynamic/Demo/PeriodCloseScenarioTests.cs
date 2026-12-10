using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;
using MediatR;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的庫存月結（s3b2，s3b 設計 §14）：產生的最後由庫存主管把庫存月結鎖到今天往前兩個月的月底（今天 2026-11-05 → 2026-09-30），歷程「Demo 初始鎖定」；
/// 那個月 15 日有過帳的進貨、出貨、盤點調整單；上個月 15 日留一張草稿進貨單。成功路徑、被擋、鎖前檢查、解鎖各一個測試。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class PeriodCloseScenarioTests(DemoGeneratedFixture fx)
{
    private const string Receipt = "inv-receipt", Code = "stockClose";
    private static readonly DateOnly LockedThrough = new(2026, 9, 30), LockedDay = new(2026, 9, 15), LastMonthDay = new(2026, 10, 15);

    private static T Data<T>(ServiceResult r) where T : class
    {
        r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => $"{e.Key}:{string.Join(",", e.Value)}")));
        return (T)r.Data!;
    }

    private static async Task<T> As<T>(DemoTestHost host, string user, IRequest<ServiceResult> request) where T : class
    {
        using var _ = ActingScope.Begin(user);
        return Data<T>(await host.Send(request));
    }

    private static async Task<ServiceResult> Try(DemoTestHost host, string user, IRequest<ServiceResult> request)
    {
        using var _ = ActingScope.Begin(user);
        return await host.Send(request);
    }

    private static PeriodLockGroupDto Group(PeriodLockListResponse list) => list.Groups.Single(g => g.Code == Code);

    /// <summary>備註含 <paramref name="remark"/> 的單據。</summary>
    private static async Task<DynamicRecordResponse> DocAsync(DemoGeneratedFixture fx, string module, string remark)
    {
        var key = await fx.Key(module, "備註");
        return (await fx.Records(module)).Single(r => DemoGeneratedFixture.Text(r, key) == remark);
    }

    [Fact]
    public async Task InitialLock_IsEndOfTwoMonthsAgo_WithDemoReasonInHistory()
    {
        fx.Generated();
        DemoPeriodLocks.InitialThrough(DemoTestHost.Today).Should().Be(LockedThrough);

        var group = Group(await As<PeriodLockListResponse>(fx.Host, "ops01", new ListPeriodLocksRequest()));
        group.LockedThrough.Should().Be(LockedThrough);
        group.CanLock.Should().BeTrue("庫存主管（ops01）可鎖定");
        group.CanUnlock.Should().BeTrue("庫存主管可解鎖");

        var history = (await As<PeriodLockHistoryPage>(fx.Host, "ops01", new GetPeriodLockHistoryRequest(Code, 1, 20))).Items;
        var only = history.Should().ContainSingle().Subject;
        (only.Action, only.From, only.To, only.Reason, only.UserId).Should().Be(("lock", null, LockedThrough, "Demo 初始鎖定", "ops01"));
    }

    /// <summary>鎖定的月份（今天往前兩個月）有過帳的進貨、出貨、盤點調整單，讓「已鎖定」看得到。</summary>
    [Fact]
    public async Task LockedMonth_HasPostedReceiptShipmentAdjust_LastMonthHasDraftReceipt()
    {
        fx.Generated();
        foreach (var (module, remark, dateLabel, posted) in new[]
                 {
                     (Receipt, InventoryScenario.PeriodCloseReceiptRemark, "進貨日期", "已過帳"),
                     ("inv-shipment", InventoryScenario.PeriodCloseShipmentRemark, "出貨日期", "已出貨"),
                     ("inv-adjust", InventoryScenario.PeriodCloseAdjustRemark, "調整日期", "已過帳")
                 })
        {
            var doc = await DocAsync(fx, module, remark);
            DemoGeneratedFixture.Text(doc, await fx.Key(module, dateLabel)).Should().Be(LockedDay.ToString("yyyy-MM-dd"), module);
            DemoGeneratedFixture.Text(doc, await fx.Key(module, "狀態")).Should().Be(await fx.Opt(module, "狀態", posted), module);
        }

        var draft = await DocAsync(fx, Receipt, InventoryScenario.PeriodCloseDraftRemark);
        DemoGeneratedFixture.Text(draft, await fx.Key(Receipt, "進貨日期")).Should().Be(LastMonthDay.ToString("yyyy-MM-dd"));
        DemoGeneratedFixture.Text(draft, await fx.Key(Receipt, "狀態")).Should().Be(await fx.Opt(Receipt, "狀態", "草稿"));
    }

    /// <summary>被擋：倉管看得到鎖定提示；改鎖定月份的進貨單、在鎖定月份新增進貨單都被擋（API 層）。</summary>
    [Fact]
    public async Task Keeper_SeesLock_AndWritesIntoLockedMonthAreRejected()
    {
        fx.Generated();
        await using var host = await DemoSnapshot.CreateHostAsync();
        var doc = await DocAsync(fx, Receipt, InventoryScenario.PeriodCloseReceiptRemark);

        var read = await As<DynamicRecordResponse>(host, "keeper01", new GetRecordRequest(doc.Id));
        read.PeriodLock.Should().NotBeNull().And.Match<PeriodLockRecordDto>(p => p.Code == Code && p.LockedThrough == LockedThrough);

        var remark = await fx.Key(Receipt, "備註");
        var edit = await Try(host, "keeper01", new UpdateRecordRequest(doc.Id,
            new() { [remark] = JsonSerializer.SerializeToElement("改備註") }, read.RowVersion));
        edit.IsSuccess.Should().BeFalse();
        edit.IsConflict.Should().BeTrue("鎖定期間的單據改不了：409");
        edit.Message.Should().Contain("庫存月結");
    }

    /// <summary>鎖前檢查：庫存主管鎖到上個月底，被上個月留的草稿進貨單擋下，鎖定日不變。</summary>
    [Fact]
    public async Task Manager_LockThroughLastMonthEnd_BlockedByDraftReceipt()
    {
        fx.Generated();
        await using var host = await DemoSnapshot.CreateHostAsync();
        var lastMonthEnd = new DateOnly(2026, 10, 31);

        var preview = await As<PeriodLockPreviewResponse>(host, "ops01", new PreviewPeriodLockRequest(Code, lastMonthEnd));
        preview.Blocked.Should().BeTrue();
        preview.Members.Single(m => m.Module == "inv-receipt").Open.Should().BeGreaterThanOrEqualTo(1, "上個月留的草稿進貨單");

        var group = Group(await As<PeriodLockListResponse>(host, "ops01", new ListPeriodLocksRequest()));
        var blocked = await Try(host, "ops01", new SetPeriodLockThroughRequest(Code, lastMonthEnd, null, group.RowVersion));
        blocked.IsConflict.Should().BeTrue(blocked.Message);
        blocked.Code.Should().Be("periodLockOpenRecords");

        Group(await As<PeriodLockListResponse>(host, "ops01", new ListPeriodLocksRequest())).LockedThrough.Should().Be(LockedThrough, "被擋，鎖定日不變");
    }

    /// <summary>解鎖：系統管理員填原因解鎖到再前一個月底；歷程多一筆 unlock，鎖定月份的單據不再顯示鎖定。</summary>
    [Fact]
    public async Task Admin_Unlocks_ToMonthBefore_WithReason_HistoryKept_DocNoLongerLocked()
    {
        fx.Generated();
        await using var host = await DemoSnapshot.CreateHostAsync();
        var doc = await DocAsync(fx, Receipt, InventoryScenario.PeriodCloseReceiptRemark);
        var group = Group(await As<PeriodLockListResponse>(host, "admin", new ListPeriodLocksRequest()));
        var through = new DateOnly(2026, 8, 31);

        var noReason = await Try(host, "admin", new SetPeriodLockThroughRequest(Code, through, null, group.RowVersion));
        noReason.IsInvalid.Should().BeTrue("解鎖要填原因");

        await As<object>(host, "admin", new SetPeriodLockThroughRequest(Code, through, "補登九月進貨", group.RowVersion));
        Group(await As<PeriodLockListResponse>(host, "admin", new ListPeriodLocksRequest())).LockedThrough.Should().Be(through);
        var history = (await As<PeriodLockHistoryPage>(host, "admin", new GetPeriodLockHistoryRequest(Code, 1, 20))).Items;
        history.Select(h => (h.Action, h.From, h.To, h.Reason)).Should().Equal(
            ("unlock", LockedThrough, through, "補登九月進貨"), ("lock", null, LockedThrough, "Demo 初始鎖定"));

        (await As<DynamicRecordResponse>(host, "keeper01", new GetRecordRequest(doc.Id))).PeriodLock.Should().BeNull("解鎖後這張單據不再顯示鎖定");
    }
}
