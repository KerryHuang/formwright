using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Application.Dynamic.TaskViewService;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Tasks;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 任務看板的示範資料（看板設計 §4）：業務與倉管人員的個人任務，給主管範圍（部屬的任務）示範。全部虛構。
/// 每個任務都由負責人自己建立（不產生「指派給你」通知）；到期日相對 plan.Today，建立與後續變更都在昨天上班時間內。
/// 「整理樣品櫃」建立後清空負責人，留下「未指派、建立者是部屬」的情況；「確認標準軸承庫存」掛在庫存的倉庫記錄（主倉）上，
/// 業務主管讀不到那個模組，示範「相關記錄（無權限查看）」。
/// 業務主管另建兩個看板：「業務部負載」（依負責人、不分享）與「業務部任務」（依狀態、分享給業務部），以及一張存檔甘特圖「業務部時程」（依負責人、分享給業務部）。
/// </summary>
public sealed class TaskBoardScenario : IDemoScenario
{
    public string Key => "task-board";
    public int Seed => 20261114;

    /// <summary>InventoryScenario 的倉庫清單裡「主倉」的位置。品項主檔不開任務，所以掛在倉庫上。</summary>
    private const int MainWarehouse = 0;

    /// <param name="DaysFromToday">到期日相對今天的天數；null 表示無到期日。WeekEnd 表示本週最後一天。</param>
    private sealed record Spec(string Owner, string Title, int? DaysFromToday, string End, bool WeekEnd = false);

    private static readonly Spec[] Personal =
    [
        new("sales01", "整理嵐岳精密報價比較", -2, "inProgress"),
        new("sales01", "回覆恆川機械樣品問題", 0, "todo"),
        new("sales01", "準備週會業績摘要", null, "todo", WeekEnd: true),
        new("sales01", "更新客戶聯絡人資料", 12, "todo"),
        new("sales01", "整理名片", null, "todo"),
        new("sales01", "寄送曜陽電子型錄", -3, "done"),
        new("sales02", "確認岳峰精機交期", -1, "todo"),
        new("sales02", "季度目標草稿", null, "inProgress"),
        new("sales03", "整理展場報名資料", 0, "todo"),
        new("keeper01", "盤點備品倉", 1, "todo"),
    ];

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var weekEnd = TaskDates.WeekEnd(today, PolicyCatalog.WeekStartOf(PolicyCatalog.CalendarWeekStart.Factory));
        var yesterday = today.AddDays(-1);
        var clock = yesterday.ToDateTime(new TimeOnly(8, 30));
        DateTime Next() => clock = clock.AddMinutes(15);   // 昨天上班時間內依序排開（約 20 步，不會跨到今天）

        foreach (var spec in Personal)
        {
            var due = spec.WeekEnd ? weekEnd : spec.DaysFromToday is { } d ? today.AddDays(d) : (DateOnly?)null;
            var task = new Holder();
            plan.Run(Next(), spec.Owner, $"任務 {spec.Title} 建立", async (ctx, ct) =>
            {
                var r = await ctx.Sender.Send(new CreateTaskRequest(new TaskInput(spec.Title, null, spec.Owner, due)), ct);
                if (r.IsCreated) task.Id = ((TaskDetailResponse)r.Data!).Id;
                return r;
            });
            if (spec.End != "todo")
                plan.Run(Next(), spec.Owner, $"任務 {spec.Title} 改成 {spec.End}", (ctx, ct) =>
                    ctx.Sender.Send(new UpdateTaskRequest(task.Id, JsonSerializer.SerializeToElement(new { status = spec.End })), ct));
        }

        // 建立者是部屬、沒有負責人：建立並指派給自己，再清空負責人（未指派不通知）
        var cabinet = new Holder();
        plan.Run(Next(), "sales02", "任務 整理樣品櫃 建立", async (ctx, ct) =>
        {
            var r = await ctx.Sender.Send(new CreateTaskRequest(new TaskInput("整理樣品櫃", null, "sales02", today.AddDays(5))), ct);
            if (r.IsCreated) cabinet.Id = ((TaskDetailResponse)r.Data!).Id;
            return r;
        });
        plan.Run(Next(), "sales02", "任務 整理樣品櫃 清空負責人", (ctx, ct) =>
            ctx.Sender.Send(new UpdateTaskRequest(cabinet.Id, JsonSerializer.SerializeToElement(new { assigneeUserId = (string?)null })), ct));

        // 掛在庫存倉庫記錄上（業務一在查詢群組裡讀得到、業務主管讀不到）
        if (plan.Records.TryGetValue("inv-warehouse", out var warehouses) && warehouses.Count > MainWarehouse)
        {
            var warehouse = warehouses[MainWarehouse];
            plan.Run(Next(), "sales01", "任務 確認標準軸承庫存 建立", (ctx, ct) =>
                ctx.Sender.Send(new CreateRecordTaskRequest(warehouse.Id,
                    new TaskInput("確認標準軸承庫存", null, "sales01", today.AddDays(2))), ct));
        }

        PlanBoards(plan, Next);
        PlanGantt(plan, Next);
    }

    private static readonly string[] SalesPeople = ["sales01", "sales02", "sales03"];
    private const string SalesDepartment = "業務部";

    /// <summary>業務主管的兩個看板；部門與負責人是示範組織裡的虛構資料。</summary>
    private static void PlanBoards(DemoPlan plan, Func<DateTime> next)
    {
        var board = new Holder();
        plan.Run(next(), "manager01", "看板 業務部負載 建立", (ctx, ct) => ctx.Sender.Send(new CreateTaskViewRequest("board", DemoText.Of("業務部負載", "Sales team workload", "ภาระงานฝ่ายขาย", "Khối lượng công việc phòng Kinh doanh"),
            JsonSerializer.SerializeToElement(new
            {
                version = 1, groupBy = "assignee", scope = "subordinates",
                columns = new { assignees = SalesPeople, autoAppendAssignees = true }
            })), ct));
        plan.Run(next(), "manager01", "看板 業務部任務 建立", async (ctx, ct) =>
        {
            var r = await ctx.Sender.Send(new CreateTaskViewRequest("board", DemoText.Of("業務部任務", "Sales team tasks", "งานของฝ่ายขาย", "Công việc phòng Kinh doanh"),
                JsonSerializer.SerializeToElement(new
                {
                    version = 1, groupBy = "status", scope = "visible",
                    filters = new { assigneeUserIds = SalesPeople }
                })), ct);
            if (r.IsCreated) board.Id = ((TaskViewDetail)r.Data!).Id;
            return r;
        });
        plan.Run(next(), "manager01", "看板 業務部任務 分享給業務部", (ctx, ct) => ShareWithSales(ctx, board, ct));
    }

    private static void PlanGantt(DemoPlan plan, Func<DateTime> next)
    {
        var gantt = new Holder();
        plan.Run(next(), "manager01", "甘特圖 業務部時程 建立", async (ctx, ct) =>
        {
            var r = await ctx.Sender.Send(new CreateTaskViewRequest("gantt", DemoText.Of("業務部時程", "Sales team schedule", "กำหนดการฝ่ายขาย", "Lịch trình phòng Kinh doanh"),
                JsonSerializer.SerializeToElement(new
                {
                    version = 1, groupBy = "assignee", scope = "visible", scale = "week",
                    filters = new { assigneeUserIds = SalesPeople, statuses = new[] { "todo", "inProgress", "done" } }
                })), ct);
            if (r.IsCreated) gantt.Id = ((TaskViewDetail)r.Data!).Id;
            return r;
        });
        plan.Run(next(), "manager01", "甘特圖 業務部時程 分享給業務部", (ctx, ct) => ShareWithSales(ctx, gantt, ct));
    }

    private static async Task<ServiceResult> ShareWithSales(DemoContext ctx, Holder view, CancellationToken ct)
    {
        var targets = (TaskViewShareTargets)(await ctx.Sender.Send(new GetTaskViewShareTargetsRequest(), ct)).Data!;
        var department = targets.Departments.FirstOrDefault(d => d.Name.Resolve("zh-TW") == SalesDepartment);
        if (department is null) return ServiceResult.Invalid(new Dictionary<string, string[]> { ["department"] = [$"找不到部門「{SalesDepartment}」"] });
        return await ctx.Sender.Send(new SetTaskViewSharesRequest(view.Id,
            [new TaskViewShareInput("department", department.Id.ToString(CultureInfo.InvariantCulture))]), ct);
    }

    /// <summary>步驟之間傳遞建立後才知道的任務 Id。</summary>
    private sealed class Holder
    {
        public long Id { get; set; }
    }
}
