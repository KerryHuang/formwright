using System.Text.Json;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.McpService.Design;
using DynamicModules.Application.Dynamic.McpService.Writes;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.TaskService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>寫入請求 → 稽核目標（mcp2a 判斷 3）：回應是型別物件與冪等回放的 JsonElement 都讀得到 id。</summary>
public class McpWriteTargetsTests
{
    private sealed record Created(long Id, string Title);

    private static readonly JsonElement Replayed = JsonDocument.Parse("""{"id":77,"title":"x"}""").RootElement.Clone();
    private static readonly TaskInput Input = new("t", null, null, null, null);

    // 案例含不可序列化的 request 物件：Theory 參數改用編號，--list-tests 才會逐案展開（CI 切份比對清單數與執行數）
    private static readonly (object Request, object? Data, string Kind, string Id)[] Cases =
    [
        (new CreateRecordRequest("m", []), new Created(11, "a"), McpWriteTargets.Record, "11"),
        (new CreateRecordRequest("m", []), Replayed, McpWriteTargets.Record, "77"),
        (new UpdateRecordRequest(12, [], "rv"), null, McpWriteTargets.Record, "12"),
        (new CreateTaskRequest(Input), new Created(13, "a"), McpWriteTargets.Task, "13"),
        (new CreateRecordTaskRequest(1, Input), Replayed, McpWriteTargets.Task, "77"),
        (new CreateSubtaskRequest(1, Input), new Created(14, "a"), McpWriteTargets.Task, "14"),
        (new UpdateTaskRequest(15, Replayed), null, McpWriteTargets.Task, "15"),
        (new AddTaskCommentRequest(16, "b", []), new Created(99, "c"), McpWriteTargets.Task, "16"),
        (new SubmitApprovalRequest(17, 1, "rv", null, null), null, McpWriteTargets.Record, "17"),
        (new WithdrawApprovalRequest(18, "rv", null), null, McpWriteTargets.ApprovalInstance, "18"),
        // mcp3b（mcp3 設計 §7.1、§7.6）：修改類是參數指的設計物件（迴圈偵測同一份），新增類是新建出來的 id
        (Design("update_field", """{"fieldId":21,"moduleVersion":3}"""), null, "field", "21"),
        (Design("set_field_status", """{"fieldId":21,"moduleVersion":3}"""), null, "field", "21"),
        (Design("save_rules", """{"moduleKey":"m-x","moduleVersion":3}"""), null, "rule", "m-x"),
        (Design("update_module", """{"moduleKey":"m-x","moduleVersion":3}"""), null, "module", "m-x"),
        (Design("reorder_fields", """{"blockId":5,"moduleVersion":3}"""), null, "block", "5"),
        (Design("update_option", """{"optionId":8,"moduleVersion":3}"""), null, "option", "8"),
        (Design("add_field", """{"moduleKey":"m-x","blockId":5}"""), new Created(31, "a"), "field", "31"),
        (Design("add_block", """{"moduleKey":"m-x"}"""), Replayed, "block", "77"),
        (Design("add_option", """{"fieldId":21}"""), new Created(40, "a"), "option", "40"), // R7：記新選項，不記父欄位
        (Design("save_view", """{"moduleKey":"m-x","columns":[1]}"""), new Created(41, "a"), "view", "41"),
        (Design("save_view", """{"moduleKey":"m-x","viewId":9,"columns":[1]}"""), new Created(9, "a"), "view", "9"),
        (Design("save_report", """{"definition":{}}"""), new Created(42, "a"), "report", "42"),
        // mcp3c 整份定義：一個模組時目標是它的代碼（多個時見 DefinitionWithSeveralModules_IdEmpty）
        (Design("create_modules_from_definition", """{"definition":{"modules":[{"code":"eq","key":"m-eq"}]}}"""), null, "module", "m-eq"),
        // mcp3d 刪除：刪欄位是那個欄位、刪模組是那個模組代碼（稽核與確認列同一份）
        (Design("delete_field", """{"fieldId":21,"moduleVersion":3}"""), null, "field", "21"),
        (Design("delete_module", """{"moduleKey":"m-x","moduleVersion":3}"""), null, "module", "m-x"),
    ];

    private static McpDesignChangeRequest Design(string tool, string args) => new(tool, JsonDocument.Parse(args).RootElement.Clone());

    public static TheoryData<int> CaseIndexes() => new(Enumerable.Range(0, Cases.Length));

    [Theory]
    [MemberData(nameof(CaseIndexes))]
    public void Target(int index)
    {
        var (request, data, kind, id) = Cases[index];
        McpWriteTargets.Of(request, data).Should().Be((kind, id));
    }

    /// <summary>mcp3c 整份定義有多個模組、或形狀不對：目標種類是模組、id 留空（逐個模組在子稽核列）。</summary>
    [Theory]
    [InlineData("""{"definition":{"modules":[{"key":"m-a"},{"key":"m-b"}]}}""")]
    [InlineData("""{"definition":"x"}""")]
    public void DefinitionWithSeveralModules_IdEmpty(string args) =>
        McpWriteTargets.Of(Design("create_modules_from_definition", args), null).Should().Be(("module", (string?)null));

    [Fact]
    public void Unknown_Null() => McpWriteTargets.Of(new object(), null).Should().Be(((string?)null, (string?)null));

    [Fact]
    public void IdOf_MissingId_Null() => McpWriteTargets.IdOf(new { name = "x" }).Should().BeNull();

    /// <summary>R7：新增類的成功列記 created、不計入迴圈；檢視與報表帶 id 是修改，照計。</summary>
    [Theory]
    [InlineData("add_block", """{"moduleKey":"m-x"}""", true)]
    [InlineData("add_field", """{"moduleKey":"m-x","blockId":5}""", true)]
    [InlineData("add_option", """{"fieldId":21}""", true)]
    [InlineData("save_view", """{"moduleKey":"m-x","columns":[1]}""", true)]
    [InlineData("save_view", """{"moduleKey":"m-x","viewId":9,"columns":[1]}""", false)]
    [InlineData("save_report", """{"definition":{}}""", true)]
    [InlineData("save_report", """{"reportId":3,"definition":{}}""", false)]
    [InlineData("update_field", """{"fieldId":21}""", false)]
    [InlineData("save_rules", """{"moduleKey":"m-x"}""", false)]
    [InlineData("create_modules_from_definition", """{"definition":{"modules":[]}}""", true)]
    [InlineData("delete_field", """{"fieldId":21,"moduleVersion":3}""", false)]
    [InlineData("delete_module", """{"moduleKey":"m-x","moduleVersion":3}""", false)]
    public void IsDesignCreation(string tool, string args, bool expected) =>
        McpWriteTargets.IsDesignCreation(Design(tool, args)).Should().Be(expected);

    [Fact]
    public void IsDesignCreation_NotDesignRequest_False() => McpWriteTargets.IsDesignCreation(new CreateRecordRequest("m", [])).Should().BeFalse();
}
