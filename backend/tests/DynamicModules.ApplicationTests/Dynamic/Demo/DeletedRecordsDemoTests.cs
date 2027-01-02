using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.RecordService.Deleted;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>「已刪除的記錄」的示範（階段 5 設計 §8.7）：一個成功、三個被擋，照 docs/demo.md 的帳號操作。</summary>
public class DeletedRecordsDemoTests
{
    private const string Quote = "sales-quote", Partner = "master-partner", Contact = "master-contact", Shipment = "inv-shipment";

    [Fact]
    public async Task Demo_DeletedQuote_RestoresWithItsThreeLines()
    {
        await using var host = await DemoSnapshot.CreateHostAsync();
        var quote = (await BinAsync(host, "manager01", Quote)).Should().ContainSingle().Subject;
        quote.AlsoDeleted.Should().Be(3);

        (await RestoreAsync(host, "manager01", quote)).IsSuccess.Should().BeTrue();

        (await BinAsync(host, "manager01", Quote)).Should().BeEmpty();
    }

    [Fact]
    public async Task Demo_DeletedContact_NeedsItsCustomerFirst()
    {
        await using var host = await DemoSnapshot.CreateHostAsync();
        var contact = (await BinAsync(host, "admin", Contact)).Should().ContainSingle(b => b.Title == DemoDeletedRecords.Contact).Subject;

        var blocked = await RestoreAsync(host, "admin", contact);
        blocked.IsConflict.Should().BeTrue();
        blocked.Message.Should().Contain(DemoDeletedRecords.Customer);

        var customer = (await BinAsync(host, "admin", Partner)).Single(b => b.Title == DemoDeletedRecords.Customer);
        (await RestoreAsync(host, "admin", customer)).IsSuccess.Should().BeTrue();
        (await RestoreAsync(host, "admin", contact)).IsSuccess.Should().BeTrue("客戶還原後就可以了");
    }

    [Fact]
    public async Task Demo_DuplicateCustomer_IsBlockedByTheTaxIdCheck()
    {
        await using var host = await DemoSnapshot.CreateHostAsync();
        var duplicate = (await BinAsync(host, "admin", Partner)).Single(b => b.Title == DemoDeletedRecords.DuplicateCustomer);

        var blocked = await RestoreAsync(host, "admin", duplicate);

        blocked.IsSuccess.Should().BeFalse();
        blocked.Errors.Values.SelectMany(v => v).Should().ContainSingle().Which.Should().Contain("統一編號已有另一筆資料使用");
    }

    /// <summary>看得到訂單的人知道是哪一張來源已取消；看不到的只收到通用結果，不帶代碼（#637）。</summary>
    [Theory]
    [InlineData("ops01", "^此記錄目前不可修改$", null)]
    [InlineData("admin", "^來源單據「.+」已取消，不能還原$", MessageText.RestoreUpstreamCancelled)]
    public async Task Demo_DeletedShipment_IsBlockedByItsCancelledOrder(string user, string message, string? code)
    {
        await using var host = await DemoSnapshot.CreateHostAsync();
        var shipment = (await BinAsync(host, user, Shipment)).Should().ContainSingle().Subject;

        var blocked = await RestoreAsync(host, user, shipment);

        blocked.IsConflict.Should().BeTrue();
        blocked.Message.Should().MatchRegex(message);
        blocked.Code.Should().Be(code);
    }

    private static async Task<IReadOnlyList<DeletedBatchResponse>> BinAsync(DemoTestHost host, string user, string module)
    {
        using var _ = ActingScope.Begin(user);
        var r = await host.Send(new ListDeletedBatchesRequest { ModuleKey = module, PagesSize = 50 });
        r.IsSuccess.Should().BeTrue();
        return ((PagedResponse<DeletedBatchResponse>)r.Data!).Items;
    }

    private static async Task<ServiceResult> RestoreAsync(DemoTestHost host, string user, DeletedBatchResponse batch)
    {
        using var _ = ActingScope.Begin(user);
        return await host.Send(new RestoreDeletedBatchRequest(batch.Id, batch.RowVersion));
    }
}
