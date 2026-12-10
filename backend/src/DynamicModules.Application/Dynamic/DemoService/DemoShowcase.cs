using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DashboardService.Commands.SaveDashboardLayout;
using DynamicModules.Application.Dynamic.DashboardService.Data;
using DynamicModules.Application.Dynamic.DashboardService.Queries.GetDashboard;
using DynamicModules.Application.Dynamic.DashboardService.Queries.GetDashboards;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateOption;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModule;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Queries.GetModulePermissions;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.RuleService.Queries.GetRules;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Views;
using MediatR;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 情境跑完後補的「開啟之後自己調整」示範：全部是客戶層的設定與個人設定（不改內建積木包），走一般指令，權限檢查照常。
/// 排在情境之後，因為停用選項、改版面這些動作要有既有記錄與儀表板；示範內容見 <c>docs/demo.md</c>。任何一步失敗就回 Failed，由外層回滾。
/// </summary>
public static class DemoShowcase
{
    private const string Admin = "admin", Maint = "maint01";

    /// <summary>個人加權示範：現場人員二另外拿到保養紀錄的金額權限（同群組的現場人員一沒有）。</summary>
    public const string ExtraPrivilegeUser = "floor02";

    /// <summary>停用選項示範：設備報修「故障類別」的這個選項停用，舊報修照常顯示。</summary>
    public const string RetiredRepairCategory = "crack";

    public const string PersonalViewName = "我手上的處理中報修";
    public const string PurchaseBoardName = "採購單依狀態";
    public const string UrgentRuleKey = "repair-urgent-follow", ReviewRuleKey = "repair-downtime-review";
    public const string UrgentTaskTitle = "追蹤急件報修進度", ReviewTaskTitle = "整理停機原因與改善措施";
    public const string SubcategoryLabel = "子類別";

    /// <summary>設備子類別：（所屬類別代號，子類別名稱四語）。類別代號是設備主檔「類別」欄位的選項代號。</summary>
    private static readonly (string Category, I18nText Name)[] Subcategories =
    [
        ("machine", Text("切削加工", "Cutting", "งานตัดเฉือน", "Gia công cắt gọt")),
        ("machine", Text("成形與接合", "Forming and joining", "ขึ้นรูปและเชื่อมต่อ", "Tạo hình và ghép nối")),
        ("machine", Text("公用與包裝", "Utilities and packing", "สาธารณูปโภคและบรรจุ", "Phụ trợ và đóng gói")),
        ("vehicle", Text("廠內搬運", "In-plant handling", "ขนย้ายภายในโรงงาน", "Vận chuyển nội bộ")),
        ("vehicle", Text("配送車輛", "Delivery vehicle", "ยานพาหนะจัดส่ง", "Xe giao hàng")),
        ("instrument", Text("量測儀器", "Measuring instrument", "เครื่องมือวัด", "Dụng cụ đo")),
        ("instrument", Text("檢測設備", "Testing equipment", "อุปกรณ์ทดสอบ", "Thiết bị kiểm tra")),
        ("it", Text("電腦與周邊", "Computers and peripherals", "คอมพิวเตอร์และอุปกรณ์ต่อพ่วง", "Máy tính và ngoại vi")),
        ("it", Text("網路設備", "Network equipment", "อุปกรณ์เครือข่าย", "Thiết bị mạng")),
        ("other", Text("其他設備", "Other equipment", "อุปกรณ์อื่น", "Thiết bị khác"))
    ];

    /// <summary>示範設備的子類別（設備編號 → <see cref="Subcategories"/> 的繁中名稱）。</summary>
    private static readonly Dictionary<string, string> EquipmentSubcategory = new()
    {
        ["EQ-0001"] = "切削加工", ["EQ-0002"] = "切削加工", ["EQ-0003"] = "切削加工", ["EQ-0004"] = "切削加工",
        ["EQ-0005"] = "切削加工", ["EQ-0006"] = "切削加工", ["EQ-0007"] = "成形與接合", ["EQ-0008"] = "成形與接合",
        ["EQ-0009"] = "公用與包裝", ["EQ-0010"] = "量測儀器", ["EQ-0011"] = "公用與包裝", ["EQ-0012"] = "廠內搬運"
    };

    public static async Task<ServiceResult?> ApplyAsync(DemoContext demo, CancellationToken ct)
    {
        if (demo.Maintenance is not { } maintenance || demo.Masters is not { } masters) return null;
        var steps = new (string Step, string User, Func<Task<ServiceResult>> Run)[]
        {
            ("個人加權", Admin, () => GrantPersonalPricing(demo, maintenance, ct)),
            ("個人列表檢視", Maint, () => CreatePersonalView(demo, maintenance, ct)),
            ("個人調整版儀表板", Maint, () => AdjustDashboard(demo, ct)),
            ("設備子類別與下拉連動", Admin, () => AddSubcategory(demo, masters, ct)),
            ("任務規則與手動套用", Admin, () => AddTaskRules(demo, maintenance, ct)),
            ("採購單看板", Admin, () => CreatePurchaseBoard(demo, ct)),
            // 放最後：上面的步驟還要更新報修記錄
            ("停用故障類別選項", Admin, () => RetireOption(demo, maintenance, ct))
        };
        foreach (var (step, user, run) in steps)
        {
            demo.BeginStep?.Invoke();
            using var _ = ActingScope.Begin(user);
            var result = await run();
            if (!result.IsSuccess)
                return ServiceResult.Invalid(new Dictionary<string, string[]>
                {
                    ["demo"] = [$"{step}：{result.Message ?? string.Join("；", result.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}")))}"]
                });
        }
        return null;
    }

    /// <summary>模組權限存檔是整份取代：讀出現值再加一列個人權限。個人權限只能加，和群組權限逐項聯集。</summary>
    private static async Task<ServiceResult> GrantPersonalPricing(DemoContext demo, DemoContext maintenance, CancellationToken ct)
    {
        var key = maintenance.Ids.ModuleKeys["care"];
        var read = await demo.Sender.Send(new GetModulePermissionsRequest(key), ct);
        if (!read.IsSuccess) return read;
        var current = (ModulePermissionsResponse)read.Data!;
        var users = current.Users.Append(new UserPermissionDto(ExtraPrivilegeUser,
            new PrivilegesDto(false, false, false, false, false, Pricing: true, false))).ToList();
        return await demo.Sender.Send(new SaveModulePermissionsRequest(key,
            new ModulePermissionsDto(current.Groups, users, current.Fields, current.Options)), ct);
    }

    private static async Task<ServiceResult> CreatePersonalView(DemoContext demo, DemoContext maintenance, CancellationToken ct)
    {
        long Field(string code) => maintenance.Ids.FieldIds[$"repair.{code}"];
        var filter = JsonSerializer.SerializeToElement(new
        {
            all = new object[]
            {
                new { field = Field("status"), op = "eq", value = $"opt_{maintenance.Ids.OptionIds["repair.working"]}" },
                new { field = Field("handler"), op = "eq", value = Maint }
            }
        });
        return await demo.Sender.Send(new CreateViewRequest(maintenance.Ids.ModuleKeys["repair"],
            Text(PersonalViewName, "My repairs in progress", "งานซ่อมที่ฉันกำลังดำเนินการ", "Yêu cầu sửa chữa tôi đang xử lý"), Shared: false,
            [Field("no"), Field("equipment"), Field("reportDate"), Field("urgent"), Field("description")], filter,
            [new ViewSort(Field("reportDate"), "asc")], IsDefault: false), ct);
    }

    /// <summary>
    /// 共用看板「採購單依狀態」（記錄看板 v1 的 Demo）：草稿 → 已確認要送簽核，採購人員拖到「已確認」欄是灰的並看到要送簽的提示。
    /// 沒開採購時略過。
    /// </summary>
    private static async Task<ServiceResult> CreatePurchaseBoard(DemoContext demo, CancellationToken ct)
    {
        if (demo.Purchase is not { } purchase) return ServiceResult.Success(null);
        long Field(string code) => purchase.Ids.FieldIds[$"po.{code}"];
        var config = new RecordBoardConfig(RecordBoardConfig.CurrentVersion, Field("status"), [Field("supplier"), Field("expectedDate"), Field("total")]);
        return await demo.Sender.Send(new CreateViewRequest(purchase.Ids.ModuleKeys["po"],
            Text(PurchaseBoardName, "Purchase orders by status", "ใบสั่งซื้อตามสถานะ", "Đơn mua hàng theo trạng thái"), Shared: true,
            [], null, [new ViewSort(Field("expectedDate"), "asc")], IsDefault: false,
            ViewDisplay.Board, JsonDocument.Parse(config.Serialize()).RootElement.Clone()), ct);
    }

    /// <summary>保養人員在指派版「設備與保養儀表板」上把狀態環圈和類別表格對調，存成個人調整版（指派版本身不變）。</summary>
    private static async Task<ServiceResult> AdjustDashboard(DemoContext demo, CancellationToken ct)
    {
        var listed = await demo.Sender.Send(new GetDashboardsRequest(), ct);
        if (!listed.IsSuccess) return listed;
        var item = ((DashboardList)listed.Data!).Assigned.FirstOrDefault(d => d.Name.Resolve(I18nText.FallbackLocale) == DemoDashboards.Equipment);
        if (item is null) return ServiceResult.NotFound($"找不到儀表板「{DemoDashboards.Equipment}」");
        var read = await demo.Sender.Send(new GetDashboardRequest(item.Id), ct);
        if (!read.IsSuccess) return read;
        var detail = (DashboardDetail)read.Data!;
        var cards = detail.Layout.Cards.ToList();
        var donut = cards.FindIndex(c => c.Viz == "donut");
        var table = cards.FindIndex(c => c.Viz == "table");
        if (donut < 0 || table < 0) return ServiceResult.Conflict("儀表板上找不到要對調的兩張卡片");
        (cards[donut], cards[table]) = (cards[donut] with { X = cards[table].X, Y = cards[table].Y },
            cards[table] with { X = cards[donut].X, Y = cards[donut].Y });
        return await demo.Sender.Send(new SaveDashboardLayoutRequest(item.Id, null, new DashboardLayout(cards), detail.Version), ct);
    }

    /// <summary>
    /// 客戶在設備主檔加「子類別」下拉，用選項篩選規則依「類別」限制可選項（類別 → 子類別的下拉連動），再替示範設備填值。
    /// </summary>
    private static async Task<ServiceResult> AddSubcategory(DemoContext demo, DemoContext masters, CancellationToken ct)
    {
        const string symbol = "equipment/equipment";
        var moduleKey = masters.Ids.ModuleKeys[symbol];
        var categoryId = masters.Ids.FieldIds[$"{symbol}.category"];
        var module = await ModuleAsync(demo, moduleKey, ct);
        var blockId = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == categoryId).BlockId;
        var added = await demo.Sender.Send(new AddFieldRequest(moduleKey, blockId, FieldType.Enum,
            Text(SubcategoryLabel, "Subcategory", "หมวดหมู่ย่อย", "Phân loại phụ"), new FieldConfig(), Designer: true), ct);
        if (!added.IsSuccess) return added;
        var fieldId = ((FieldResponse)added.Data!).Id;

        var options = new Dictionary<string, (string Category, long Id)>();
        foreach (var (category, name) in Subcategories)
        {
            var option = await demo.Sender.Send(new AddOptionRequest(fieldId, name, null, Designer: true), ct);
            if (!option.IsSuccess) return option;
            options[name.Resolve(I18nText.FallbackLocale)] = (category, ((OptionResponse)option.Data!).Id);
        }

        var read = await demo.Sender.Send(new GetRulesRequest(moduleKey), ct);
        if (!read.IsSuccess) return read;
        var rules = ((IEnumerable<RuleResponse>)read.Data!)
            .Select(r => new RuleInput(r.Kind, r.Condition, r.Targets, r.OptionIds, r.Message, r.Active)).ToList();
        rules.AddRange(options.Values.GroupBy(o => o.Category).Select(g => new RuleInput(RuleKind.OptionFilter,
            JsonSerializer.SerializeToElement(new { field = categoryId, op = "eq", value = $"opt_{masters.Ids.OptionIds[$"{symbol}.{g.Key}"]}" }),
            [$"field:{fieldId}"], [.. g.Select(o => o.Id)], null, true)));
        var saved = await demo.Sender.Send(new SaveRulesRequest(moduleKey, rules), ct);
        if (!saved.IsSuccess) return saved;

        module = await ModuleAsync(demo, moduleKey, ct);
        var fieldKey = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == fieldId).Key;
        var numberKey = masters.Key($"{symbol}.no");
        foreach (var record in await RecordsAsync(demo, moduleKey, ct))
        {
            if (record.Values.GetValueOrDefault(numberKey) is not { ValueKind: JsonValueKind.String } no
                || !EquipmentSubcategory.TryGetValue(no.GetString()!, out var sub)) continue;
            demo.BeginStep?.Invoke();
            var updated = await demo.Sender.Send(new UpdateRecordRequest(record.Id,
                new() { [fieldKey] = JsonSerializer.SerializeToElement($"opt_{options[sub].Id}") }, record.RowVersion), ct);
            if (!updated.IsSuccess) return updated;
        }
        return ServiceResult.Success(null);
    }

    /// <summary>
    /// 補另外兩種任務規則觸發：「變成符合條件時」（急件旗標打開）與「手動套用」（停機檢討）。
    /// 各挑一張處理中或待驗收的報修示範一次，其餘留給走查的人自己套用。
    /// </summary>
    private static async Task<ServiceResult> AddTaskRules(DemoContext demo, DemoContext maintenance, CancellationToken ct)
    {
        var moduleKey = maintenance.Ids.ModuleKeys["repair"];
        long Field(string code) => maintenance.Ids.FieldIds[$"repair.{code}"];
        string Option(string code) => $"opt_{maintenance.Ids.OptionIds[$"repair.{code}"]}";
        var handler = Field("handler");

        var urgent = await demo.Sender.Send(new CreateTaskRuleRequest(moduleKey, new TaskRuleInput(UrgentRuleKey,
            Text("急件報修追蹤", "Urgent repair follow-up", "ติดตามงานซ่อมด่วน", "Theo dõi sửa chữa khẩn"), true, TaskRuleRepeat.Once,
            new TaskRuleTriggerInput("onUpdateMatch", null, null),
            JsonSerializer.SerializeToElement(new { field = Field("urgent"), op = "eq", value = true }),
            [new TaskRuleTaskInput("follow", Text(UrgentTaskTitle, "Follow up the urgent repair", "ติดตามความคืบหน้างานซ่อมด่วน", "Theo dõi tiến độ sửa chữa khẩn"),
                null, handler, null, 0, null)])), ct);
        if (!urgent.IsSuccess) return urgent;
        var review = await demo.Sender.Send(new CreateTaskRuleRequest(moduleKey, new TaskRuleInput(ReviewRuleKey,
            Text("停機檢討", "Downtime review", "ทบทวนการหยุดเครื่อง", "Rà soát dừng máy"), true, TaskRuleRepeat.Once,
            new TaskRuleTriggerInput("manual", null, null),
            JsonSerializer.SerializeToElement(new { field = Field("status"), op = "ne", value = Option("closed") }),
            [new TaskRuleTaskInput("review", Text(ReviewTaskTitle, "Summarize the downtime cause and actions", "สรุปสาเหตุการหยุดเครื่องและแนวทางแก้ไข", "Tổng hợp nguyên nhân dừng máy và biện pháp"),
                null, handler, null, 0, null)])), ct);
        if (!review.IsSuccess) return review;

        string urgentKey = maintenance.Key("repair.urgent"), statusKey = maintenance.Key("repair.status");
        var open = (await RecordsAsync(demo, moduleKey, ct))
            .Where(r => r.Values.GetValueOrDefault(statusKey) is { ValueKind: JsonValueKind.String } s
                && (s.GetString() == Option("working") || s.GetString() == Option("verify")))
            .OrderBy(r => r.Id).ToList();
        var calm = open.FirstOrDefault(r => r.Values.GetValueOrDefault(urgentKey) is not { ValueKind: JsonValueKind.True });
        var other = open.FirstOrDefault(r => r.Id != calm?.Id);
        if (calm is null || other is null) return ServiceResult.Conflict("找不到兩張處理中或待驗收的報修");

        using var _ = ActingScope.Begin(Maint);
        demo.BeginStep?.Invoke();
        var flagged = await demo.Sender.Send(new UpdateRecordRequest(calm.Id,
            new() { [urgentKey] = JsonSerializer.SerializeToElement(true) }, calm.RowVersion), ct);
        if (!flagged.IsSuccess) return flagged;
        demo.BeginStep?.Invoke();
        return await demo.Sender.Send(new ApplyTaskRuleRequest(other.Id, ReviewRuleKey), ct);
    }

    private static async Task<ServiceResult> RetireOption(DemoContext demo, DemoContext maintenance, CancellationToken ct)
    {
        var optionId = maintenance.Ids.OptionIds[$"repair.{RetiredRepairCategory}"];
        var module = await ModuleAsync(demo, maintenance.Ids.ModuleKeys["repair"], ct);
        var option = module.Blocks.SelectMany(b => b.Fields).SelectMany(f => f.Options).Single(o => o.Id == optionId);
        return await demo.Sender.Send(new UpdateOptionRequest(optionId, option.Label, option.Color, Active: false), ct);
    }

    private static async Task<ModuleDetailResponse> ModuleAsync(DemoContext demo, string key, CancellationToken ct) =>
        (ModuleDetailResponse)(await demo.Sender.Send(new GetModuleRequest(key), ct)).Data!;

    private static async Task<IReadOnlyList<DynamicRecordResponse>> RecordsAsync(DemoContext demo, string key, CancellationToken ct) =>
        ((PagedResponse<DynamicRecordResponse>)(await demo.Sender.Send(new GetPagedRecordsRequest(key, 1, 200, null, [], [], null), ct)).Data!).Items;

    private static I18nText Text(string zh, string en, string th, string vi) => DemoText.Of(zh, en, th, vi);
}
