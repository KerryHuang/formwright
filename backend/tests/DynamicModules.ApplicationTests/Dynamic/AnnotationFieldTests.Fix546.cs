using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#546：唯讀狀態的單據擋下明細與刪除時，狀態欄位看不到的人只收到通用的「不可修改」，不揭露單據處於鎖定類狀態。</summary>
public partial class AnnotationFieldTests
{
    /// <summary>
    /// #546：同一張唯讀（結案、沒有事實）的單，送明細一律 400：看得到狀態的人收到「此狀態的單據不可修改明細」，
    /// 狀態欄位隱藏的人收到「此記錄目前不可修改」，回應不含狀態名稱或「此狀態」；明細與版本都不變。
    /// </summary>
    [Fact]
    public async Task F546_detail_rejection_names_the_state_only_to_readers_who_see_it()
    {
        var r = await BuildAsync("f546d", withEvent: false);
        await NewModule("f546d-line");
        await MustAdd("f546d-line", FieldType.Reference, RefTo(r.Doc, ReferenceRelation.Detail), "表頭");
        (await Send(new ActivateModuleRequest("f546d-line"))).IsSuccess.Should().BeTrue();
        var lineTitle = (await Detail("f546d-line")).TitleFieldId!.Value;
        var doc = await UnbookedAsync(r, r.Closed);
        await GrantAsync(r, "sales01", Editor, r.Status);
        await GrantAsync(r, "sales02", Editor);
        var details = new Dictionary<string, List<DetailRowInput>> { ["f546d-line"] = [new DetailRowInput(null, Vals((lineTitle, "\"新列\"")), null)] };
        var lines = CountOf("f546d-line");

        var blind = await AsUser("sales01", () => Run(new UpdateRecordRequest(doc.Id, Vals(), doc.RowVersion, details)));
        var seen = await AsUser("sales02", () => Run(new UpdateRecordRequest(doc.Id, Vals(), doc.RowVersion, details)));

        blind.IsInvalid.Should().BeTrue(Errors(blind));
        Err(blind, RecordValueProcessor.RecordErrorKey).Should().Be("此記錄目前不可修改");
        Errors(blind).Should().NotContain("狀態").And.NotContain("結案");
        seen.IsInvalid.Should().BeTrue(Errors(seen));
        Err(seen, RecordValueProcessor.RecordErrorKey).Should().Be("此狀態的單據不可修改明細");
        CountOf("f546d-line").Should().Be(lines);
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
    }

    /// <summary>#546 同類：唯讀狀態的單刪除一律 409；看得到狀態的人收到「此狀態的單據不可刪除」，狀態欄位隱藏的人收到通用的「此記錄目前不可修改」。</summary>
    [Fact]
    public async Task F546_delete_rejection_names_the_state_only_to_readers_who_see_it()
    {
        var r = await BuildAsync("f546x", withEvent: false);
        var doc = await UnbookedAsync(r, r.Closed);
        await GrantAsync(r, "sales01", Editor, r.Status);
        await GrantAsync(r, "sales02", Editor);

        var blind = await AsUser("sales01", () => Run(new DeleteRecordRequest(doc.Id, doc.RowVersion)));
        var seen = await AsUser("sales02", () => Run(new DeleteRecordRequest(doc.Id, doc.RowVersion)));

        blind.IsConflict.Should().BeTrue(Errors(blind));
        blind.MessageKey.Should().Be(MessageText.RecordReadOnly);
        blind.Message.Should().NotContain("狀態");
        seen.IsConflict.Should().BeTrue(Errors(seen));
        seen.MessageKey.Should().Be(MessageText.WorkflowLockedDelete);
        Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(x => x.Id == doc.Id).DeleteFlag.Should().BeFalse("沒刪掉");
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
    }
}
