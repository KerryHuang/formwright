using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #550：事件以系統身分刪除它建的記錄（非流水帳沖銷），目標處於唯讀狀態被擋時，訊息依觸發者判斷——
/// 觸發者看得到目標的狀態才回「此狀態的單據不可刪除」，否則（狀態隱藏、沒有讀取權、範圍外）回通用的「此記錄目前不可修改」。整筆回滾。
/// </summary>
public partial class EventLinesTests
{
    public enum SumViewer { Sees, StatusHidden, NoRead, OutOfScope }

    [Theory]
    [InlineData(SumViewer.Sees)]
    [InlineData(SumViewer.StatusHidden)]
    [InlineData(SumViewer.NoRead)]
    [InlineData(SumViewer.OutOfScope)]
    public async Task F550_event_delete_blocked_by_a_read_only_target_names_the_state_only_to_triggers_who_see_it(SumViewer viewer)
    {
        var (s, t) = await Build($"f550d{(int)viewer}");
        var status = await MustAdd(t.Key, FieldType.Enum, label: "狀態");
        var open = ((OptionResponse)(await Send(new AddOptionRequest(status.Id, Text("開啟"), null))).Data!).Id;
        var closed = ((OptionResponse)(await Send(new AddOptionRequest(status.Id, Text("已結案"), null))).Data!).Id;
        (await Send(new SaveWorkflowRequest(t.Key, new WorkflowInput(status.Id, open,
            [new WorkflowState(open), new WorkflowState(closed, true)], [new WorkflowTransition(open, closed, [])])))).IsSuccess.Should().BeTrue();
        await SavePost(s, t);
        await SaveCancel(s, t);
        var doc = await NewDoc(s, t, 5, "A");
        await MoveOk(s, doc, s.DocDone);
        var sumId = Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking()
            .Single(r => r.ModuleId == Db.Context.Set<Module>().Single(m => m.Key == t.Key).Id && !r.DeleteFlag).Id;
        var sum = (DynamicRecordResponse)(await Send(new GetRecordRequest(sumId))).Data!;
        var close = await Send(new UpdateRecordRequest(sumId, new() { [K(status.Id)] = J($"\"{Opt(closed)}\"") }, sum.RowVersion));
        close.IsSuccess.Should().BeTrue(close.Message);

        var editor = new PrivilegesDto(true, true, true, true, false, false, false);
        var reader = new PrivilegesDto(true, false, false, false, false, false, false);
        await GrantModuleAsync(s.Doc, "sales01", editor, DataScope.All);
        if (viewer == SumViewer.Sees) await GrantModuleAsync(t.Key, "sales01", reader, DataScope.All);
        if (viewer == SumViewer.StatusHidden) await GrantModuleAsync(t.Key, "sales01", reader, DataScope.All, status.Id);
        if (viewer == SumViewer.OutOfScope) await GrantModuleAsync(t.Key, "sales01", reader, DataScope.Own);   // 彙整由事件以單據擁有者 admin 建立

        As("sales01");
        Application.Common.ServiceResult res;
        try { res = await Move(s, doc, t.Cancelled); }
        finally { As("admin"); }

        res.IsConflict.Should().BeTrue(res.Message);
        if (viewer == SumViewer.Sees) res.Message.Should().EndWith("此狀態的單據不可刪除");
        else res.Message.Should().EndWith("此記錄目前不可修改").And.NotContain("此狀態");
        Rows(t.Key).Should().HaveCount(1, "沒刪掉，整筆回滾");
    }
}
