using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#81：歷程記下寫入的來源管道（沿用稽核的 AuditChannel），讀取時回傳 channel；權限過濾照舊。</summary>
[Trait("Category", "Postgres")]
public class RecordHistoryChannelTests : DesignerTestBase
{
    private static Dictionary<string, JsonElement?> Vals(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => (JsonElement?)JsonSerializer.SerializeToElement(p.Value));

    private static DynamicRecordResponse Ok(ServiceResult r)
    {
        (r.IsSuccess || r.IsCreated).Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        return (DynamicRecordResponse)r.Data!;
    }

    private Task<string> RowVersion(long id) =>
        Db.Context.Set<Record>().AsNoTracking().Where(r => r.Id == id).Select(r => r.RowVersion).SingleAsync();

    private Task<List<RecordHistory>> Rows(long recordId) =>
        Db.Context.Set<RecordHistory>().AsNoTracking().Where(h => h.RecordId == recordId).OrderBy(h => h.Id).ToListAsync();

    private async Task<List<RecordHistoryResponse>> Read(long id)
    {
        var r = await Send(new GetRecordHistoryRequest(id, 1, 20, "zh-TW"));
        r.IsSuccess.Should().BeTrue(r.Message);
        return [.. ((PagedResponse<RecordHistoryResponse>)r.Data!).Items];
    }

    private async Task<(string Title, FieldResponse Note)> Memo()
    {
        await NewModule("memo");
        var note = await MustAdd("memo", FieldType.Text, label: "備註");
        (await Send(new ActivateModuleRequest("memo"))).IsSuccess.Should().BeTrue();
        return ($"f_{(await Detail("memo")).TitleFieldId}", note);
    }

    [Fact]
    public async Task ScreenWrites_RecordUi()
    {
        var (title, note) = await Memo();
        var rec = Ok(await Send(new CreateRecordRequest("memo", Vals((title, "a"), (note.Key, "x")))));
        Ok(await Send(new UpdateRecordRequest(rec.Id, Vals((note.Key, "y")), await RowVersion(rec.Id))));

        (await Rows(rec.Id)).Select(h => h.Channel).Should().Equal(AuditChannel.Ui, AuditChannel.Ui);
        (await Read(rec.Id)).Select(h => h.Channel).Should().Equal(AuditChannel.Ui, AuditChannel.Ui);
    }

    [Fact]
    public async Task McpOrigin_CreateUpdateDelete_RecordMcp()
    {
        var (title, note) = await Memo();
        var screen = Ok(await Send(new CreateRecordRequest("memo", Vals((title, "畫面")))));
        DynamicRecordResponse ai;
        using (AuditOrigin.Begin(AuditChannel.Mcp, tokenId: 7, AuditActorKind.User))
        {
            ai = Ok(await Send(new CreateRecordRequest("memo", Vals((title, "AI")))));
            Ok(await Send(new UpdateRecordRequest(screen.Id, Vals((note.Key, "AI 補的")), await RowVersion(screen.Id))));
            (await Send(new DeleteRecordRequest(ai.Id, await RowVersion(ai.Id)))).IsSuccess.Should().BeTrue();
        }
        Ok(await Send(new UpdateRecordRequest(screen.Id, Vals((note.Key, "人改回")), await RowVersion(screen.Id))));

        (await Rows(ai.Id)).Select(h => (h.Operation, h.Channel)).Should().Equal(
            (RecordHistoryOperation.Create, AuditChannel.Mcp), (RecordHistoryOperation.Delete, AuditChannel.Mcp));
        (await Rows(screen.Id)).Select(h => h.Channel).Should().Equal(AuditChannel.Ui, AuditChannel.Mcp, AuditChannel.Ui);
        // 歷程仍記在本人名下（D7）
        (await Rows(screen.Id)).Should().OnlyContain(h => h.ChangedUserId == "admin");
        (await Read(screen.Id)).Select(h => h.Channel).Should().Equal(AuditChannel.Ui, AuditChannel.Mcp, AuditChannel.Ui); // 新的在前
    }

    [Fact]
    public async Task LegacyRow_WithoutChannel_ReadsNull()
    {
        var (title, note) = await Memo();
        var rec = Ok(await Send(new CreateRecordRequest("memo", Vals((title, "a")))));
        // 模擬功能上線前寫入、沒有來源的列
        Db.Context.Add(new RecordHistory
        {
            RecordId = rec.Id, FieldId = note.Id, Operation = RecordHistoryOperation.Update, NewValue = "\"舊\"",
            ChangedUserId = "admin", ChangedTime = new DateTime(2026, 11, 1, 9, 0, 0), Channel = null
        });
        await Db.Context.SaveForTestsAsync();

        var items = await Read(rec.Id);

        items.Single(h => h.Operation == "update").Channel.Should().BeNull();
        items.Single(h => h.Operation == "create").Channel.Should().Be(AuditChannel.Ui);
    }

    [Fact]
    public async Task McpWrite_HiddenFieldStillOmitted()
    {
        var (title, note) = await Memo();
        var m = await Detail("memo");
        var sales = (await Db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == "sales")).Id;
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = sales, ProgramCode = m.ProgramCode, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true
        });
        Db.Context.Set<FieldPermission>().Add(new FieldPermission { FieldId = note.Id, GroupId = sales, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();
        var rec = Ok(await Send(new CreateRecordRequest("memo", Vals((title, "a"), (note.Key, "x")))));
        using (AuditOrigin.Begin(AuditChannel.Mcp, tokenId: 7, AuditActorKind.User))
            Ok(await Send(new UpdateRecordRequest(rec.Id, Vals((title, "b"), (note.Key, "y")), await RowVersion(rec.Id))));

        As("sales01");
        var items = await Read(rec.Id);

        items.Select(i => (i.Operation, i.FieldKey, i.Channel)).Should().Equal(("update", title, (AuditChannel?)AuditChannel.Mcp), ("create", (string?)null, (AuditChannel?)AuditChannel.Ui));
    }
}
