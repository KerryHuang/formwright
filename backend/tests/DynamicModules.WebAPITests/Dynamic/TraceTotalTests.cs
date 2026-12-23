using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.TraceTotalRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約欄位核心（s2e 設計 §4.4；驗收 T-A6、T-A7、T-A8、T-A9(4)、T-A10 的模組層、T-A14(6)）。夾具見 <see cref="TraceTotalRig"/>：
/// got（可手記，max = qty）由過帳的來源明細計入；done（不能手記，min = got）由作業計入。
/// </summary>
[Trait("Category", "Postgres")]
public class TraceTotalTests : IClassFixture<TestApp>
{
    private readonly TraceTotalRig _rig;

    public TraceTotalTests(TestApp app) => _rig = new TraceTotalRig(app);

    private static Dictionary<string, object?> V(string key, object? value) => new() { [key] = value };

    [Fact]
    public async Task Recalc_HeaderPostVoidDelete_FollowsSourceState()   // T-A6(1)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        var ship = await _rig.ShipOkAsync(r, r.Draft, (t.Lines[0], 4));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got) ?? 0).Should().Be(0);   // 草稿不計入

        await OkAsync(await _rig.SetAsync(ship, V(r.ShipStatus, $"opt_{r.Posted}")));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(4);

        await OkAsync(await _rig.SetAsync(ship, V(r.ShipStatus, $"opt_{r.Void}")));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(0);

        var other = await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 3));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(3);
        var rv = Rv(await _rig.GetAsync(other));
        await OkAsync(await _rig.Admin.DeleteAsync($"{ApiTestKit.Base}/records/{other}?rowVersion={rv}"));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(0);
    }

    [Fact]
    public async Task Recalc_RetargetAndQtyInOneRequest_BothRowsCorrect()   // T-A6(2)(3)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10, 10);
        var ship = await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 4));
        var lineId = (await _rig.GetAsync(ship)).GetProperty("details").GetProperty(r.ShipLine)[0].GetProperty("id").GetInt64();
        await OkAsync(await _rig.SetLinesAsync(ship, r.ShipLine, (lineId, new Dictionary<string, object?> { [r.ShipTrace] = t.Lines[1], [r.ShipQty] = 5 })));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(0);
        (await _rig.SavedAsync(r, t.Id, t.Lines[1], r.Got)).Should().Be(5);
    }

    [Fact]
    public async Task Recalc_SavedValueWrong_JudgedFromSourcesAndFixed()   // T-A6(5)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 4));
        _rig.Db(db =>
        {
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == t.Lines[0]);
            row.ValuesJson = row.ValuesJson.Replace($"\"{r.Got}\":4", $"\"{r.Got}\":9");
        });
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(9);
        // 存的 9 不參與判斷：再出 6（合計 10）不超過上限，寫回後被修正
        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 6));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(10);
    }

    [Fact]
    public async Task Manual_NoneField_Rejected()   // T-A7(1)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        var body = await StatusBodyAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Done, 3))), HttpStatusCode.BadRequest);
        body.Should().Contain("由系統依下游單據計算");
    }

    [Fact]
    public async Task Manual_Baseline_RecordedAndBelowSourcesRejected()   // T-A7(2)(5)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 6))));
        _rig.Baseline(t.Lines[0], r.GotId).Should().Be(6);
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(6);

        // 原值送回（位數不同）不算輸入
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], new Dictionary<string, object?> { [r.Got] = 6.000m, [r.Qty] = 10 })));

        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 2));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(8);
        var body = await StatusBodyAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 1))), HttpStatusCode.BadRequest);
        body.Should().Contain("不能小於下游單據已記的 2");
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 3))));
        _rig.Baseline(t.Lines[0], r.GotId).Should().Be(1);
    }

    private static List<string> ManualOf(JsonElement record, TraceTotalRig.Rig r) =>
        record.GetProperty("details").GetProperty(r.TgtLine)[0].GetProperty("manualTraceFields").EnumerateArray().Select(x => x.GetString()!).ToList();

    [Fact]
    public async Task Manual_HeaderReadOnlyOrFieldNotEditable_InputNotRecorded()   // T-A7(6)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        ManualOf(await _rig.GetAsync(t.Id), r).Should().Equal(r.Got);
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtStatus, $"opt_{r.Closed}")));
        // 表頭在唯讀狀態：明細整個不能送（既有的 WorkflowLockedDetails，設計 §4.4 依實作改寫），基準量不變、沒有可人工改的格子
        (await StatusBodyAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 6))), HttpStatusCode.BadRequest))
            .Should().Contain("此狀態的單據不可修改明細");
        _rig.Baseline(t.Lines[0], r.GotId).Should().BeNull();
        ManualOf(await _rig.GetAsync(t.Id), r).Should().BeEmpty();

        // 欄位對操作者不可編輯（受限欄位，一般業務看不到）：輸入照唯讀規則忽略、不報錯
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtStatus, $"opt_{r.Open}")));
        _rig.Db(db => db.Set<Field>().Single(x => x.Id == r.GotId).VisibilityRestricted = true);
        var sales = _rig.App.AsUser("sales01");
        ManualOf(await JsonOf(await sales.GetAsync($"{Base}/records/{t.Id}")), r).Should().BeEmpty();
        await OkAsync(await _rig.SetLinesAsAsync(sales, t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 6))));
        _rig.Baseline(t.Lines[0], r.GotId).Should().BeNull();
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got) ?? 0).Should().Be(0);
    }

    [Fact]
    public async Task StateSource_WithoutWorkflow_AddingOneRejected()   // T-A9(2)：來源模組原本沒有狀態機時新增
    {
        var r = await _rig.SetupAsync();
        var status = await AddField(_rig.Admin, r.Job, "enum");
        async Task<long> Option(string label) => (await JsonOf(await _rig.Admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
            new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        var a = await Option("進行");
        var b = await Option("作廢");
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{r.Job}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = a,
            states = new object[] { new { optionId = a }, new { optionId = b, readOnly = true, cancelled = true } },
            transitions = new object[] { new { from = a, to = b, groupIds = Array.Empty<long>() } }
        });
        (await StatusBodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("履約計算引用");
    }

    [Fact]
    public async Task DeleteSourceModule_BlockedByTraceTotalSource()   // §4.4 依賴保護：模組層（比照欄位層的 TraceTotalSource）
    {
        var r = await _rig.SetupAsync();
        await OkAsync(await _rig.Admin.PostAsync($"{Base}/modules/{r.Job}/deactivate", null));
        var check = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{r.Job}/delete-check"));
        check.GetProperty("canDelete").GetBoolean().Should().BeFalse();
        var kinds = check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).ToList();
        kinds.Should().Contain("traceTotalSource", check.ToString());
        (await _rig.Admin.DeleteAsync($"{Base}/modules/{r.Job}?purged=0")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        _rig.Query(db => db.Set<TraceTotalSource>().Count(s => s.Id == r.S2)).Should().Be(1);
    }

    [Fact]
    public async Task Max_IncreaseOverQtyOrQtyBelowValue_Conflict()   // T-A8(1)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 10));
        var res = await _rig.ShipAsync(r, r.Posted, (t.Lines[0], 1));
        (await ConversionQuantityRig.ConflictAsync(res, null)).Should().Be("超過上限：T 第 1 列的欄位會是 11，上限 10");

        var t2 = await _rig.TargetAsync(r, 10);
        await OkAsync(await _rig.SetLinesAsync(t2.Id, r.TgtLine, (t2.Lines[0], V(r.Got, 6))));
        (await ConversionQuantityRig.ConflictAsync(await _rig.SetLinesAsync(t2.Id, r.TgtLine, (t2.Lines[0], V(r.Qty, 5))), null))
            .Should().Be("超過上限：T 第 1 列的欄位會是 6，上限 5");
        await OkAsync(await _rig.SetLinesAsync(t2.Id, r.TgtLine, (t2.Lines[0], V(r.Qty, 6))));
    }

    [Fact]
    public async Task Min_OnlyCrossingBlocks()   // T-A8(3)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 20);
        var job = (await ApiTestKit.JsonOf(await _rig.JobAsync(r, t.Lines[0], 10))).GetProperty("id").GetInt64();
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Done)).Should().Be(10);
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 10))));
        // 寫入前 10 ≥ 10、寫入後 0 < 10 → 擋
        (await ConversionQuantityRig.ConflictAsync(await _rig.SetAsync(job, V(r.JobAmount, 0)), null))
            .Should().Be("低於下限：T 第 1 列的欄位會是 0，不能低於欄位 10");
        // 下限增加到超過 F：放行
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 15))));
        // 已低於下限再減少、增加但仍低於：放行
        await OkAsync(await _rig.SetAsync(job, V(r.JobAmount, 9)));
        await OkAsync(await _rig.SetAsync(job, V(r.JobAmount, 12)));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Done)).Should().Be(12);
    }

    [Fact]
    public async Task Bound_MessageHiddenWhenFieldNotVisible()   // T-A8(4)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 10));
        _rig.Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == r.GotId);
            f.VisibilityRestricted = true;
        });
        var res = await _rig.ShipAsync(r, r.Posted, (t.Lines[0], 1));
        // 管理員看得到全部欄位：仍是完整訊息；一般業務群組看不到受限欄位 → 無權版本
        var sales = _rig.App.AsUser("sales01");
        var draft = await _rig.ShipOkAsync(r, r.Draft, (t.Lines[0], 1));
        var res2 = await _rig.SetAsync(draft, V(r.ShipStatus, $"opt_{r.Posted}"), sales);
        (await ConversionQuantityRig.ConflictAsync(res2, null)).Should().Be("超過來源單據明細的上下限（你無權檢視該單據）");
        (await ConversionQuantityRig.ConflictAsync(res, null)).Should().Be("超過上限：T 第 1 列的欄位會是 11，上限 10");   // 審查 M5：管理員分支斷言全文
    }

    [Fact]
    public async Task Bound_MessageHidden_TitleHiddenOrHeaderUnreadable()   // T-A8(4) 標題不可見、表頭不可讀（審查 M5）
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 10));
        var sales = _rig.App.AsUser("sales01");
        async Task<string> PostAsSalesAsync()
        {
            var draft = await _rig.ShipOkAsync(r, r.Draft, (t.Lines[0], 1));
            return await ConversionQuantityRig.ConflictAsync(await _rig.SetAsync(draft, V(r.ShipStatus, $"opt_{r.Posted}"), sales), null);
        }
        const string hidden = "超過來源單據明細的上下限（你無權檢視該單據）";

        _rig.Db(db => db.Set<Field>().Single(f => f.Key == r.TgtTitle).VisibilityRestricted = true);
        (await PostAsSalesAsync()).Should().Be(hidden);

        _rig.Db(db =>
        {
            db.Set<Field>().Single(f => f.Key == r.TgtTitle).VisibilityRestricted = false;
            var code = db.Set<Module>().Single(m => m.Key == r.Tgt).ProgramCode;
            db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code
                && db.Set<PermissionGroup>().Any(g => g.Id == p.GroupId && g.Key != "mis")));
        });
        (await PostAsSalesAsync()).Should().Be(hidden);
    }

    [Fact]
    public async Task Dependency_BrokenSource_ConflictsOnlyTouchingWrites()   // T-A9(4)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        _rig.Db(db => db.Set<TraceTotalSource>().Single(s => s.Id == r.S1).SumFieldId = 999999);
        (await ConversionQuantityRig.ConflictAsync(await _rig.ShipAsync(r, r.Posted, (t.Lines[0], 1)), null))
            .Should().StartWith("履約計算的設定已失效");
        // 沒碰到任何來源或目標的寫入照常
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtTitle, "T2")));
    }

    [Fact]
    public async Task TargetClosed_ChecksButDoesNotWriteBack_RecomputeRestores()   // T-A10（模組層）
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        var first = await _rig.ShipOkAsync(r, r.Draft, (t.Lines[0], 10));
        var second = await _rig.ShipOkAsync(r, r.Draft, (t.Lines[0], 1));
        _rig.Db(db => db.Set<Module>().Single(m => m.Id == r.TgtLineModuleId).Status = ModuleStatus.Closed);
        await OkAsync(await _rig.SetAsync(first, V(r.ShipStatus, $"opt_{r.Posted}")));
        (await ConversionQuantityRig.ConflictAsync(await _rig.SetAsync(second, V(r.ShipStatus, $"opt_{r.Posted}")), null)).Should().StartWith("超過上限");
        _rig.Db(db => db.Set<Module>().Single(m => m.Id == r.TgtLineModuleId).Status = ModuleStatus.Active);
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got) ?? 0).Should().Be(0);   // 關閉期間沒寫回

        using (var scope = _rig.App.Services.CreateScope())
        {
            var recompute = scope.ServiceProvider.GetRequiredService<DynamicModules.Application.Dynamic.TraceService.TraceTotalRecompute>();
            (await recompute.RecomputeModulesAsync([r.TgtLineModuleId], CancellationToken.None)).Should().BeNull();
        }
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(10);
    }

    [Fact]
    public async Task SoftDeletedRow_KeepsBaseline()   // T-A14(6)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10, 5);
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[1], V(r.Got, 2))));
        await OkAsync(await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[1], null)));
        _rig.Baseline(t.Lines[1], r.GotId).Should().Be(2);
    }
    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    [Fact]
    public async Task Designer_AddFieldWithTraceTotal_Rejected()   // 審查 M3：設計器新增欄位也不能帶 traceTotal（§4.4、D-F3）
    {
        var r = await _rig.SetupAsync();
        var blockId = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{r.TgtLine}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{r.TgtLine}/fields", new
        {
            blockId, type = "decimal", label = Zh("已交量"),
            config = new { scale = 3, readOnly = true, traceTotal = new { manual = "none", maxFieldId = r.QtyId, accepts = new[] { new { app = "test-src", integration = "x" } } } }
        });
        (await StatusBodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("履約計算由積木包定義");
    }

    [Fact]
    public async Task NonDesigner_AddFieldWithTraceTotal_FieldLevelChecks()   // 審查 M3：樣板／套件路徑建欄時驗 traceTotal 欄位層規則
    {
        var r = await _rig.SetupAsync();
        async Task<long> BlockOf(string module) =>
            (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var lineBlock = await BlockOf(r.TgtLine);
        async Task<DynamicModules.Application.Common.ServiceResult> AddAsync(string module, long block, FieldType type, FieldConfig config)
        {
            using var scope = _rig.App.Services.CreateScope();
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin("admin");
            return await scope.ServiceProvider.GetRequiredService<MediatR.ISender>().Send(
                new DynamicModules.Application.Dynamic.FieldService.Commands.AddField.AddFieldRequest(
                    module, block, type, new I18nText(Zh("已交量")), config));
        }
        TraceTotalConfig Tt(long? max = null, long? min = null, string manual = TraceTotalConfig.None, List<TraceTotalAccept>? accepts = null) =>
            new(manual, max, min, accepts ?? [new("test-src", "x")]);
        var ok = new FieldConfig { Scale = 3, ReadOnly = true, TraceTotal = Tt(max: r.QtyId) };

        (await AddAsync(r.TgtLine, lineBlock, FieldType.Decimal, ok)).IsCreated.Should().BeTrue();
        var bad = new (string Why, string Module, long Block, FieldType Type, FieldConfig Config)[]
        {
            ("max 解析不了（0）", r.TgtLine, lineBlock, FieldType.Decimal, ok with { TraceTotal = Tt(max: 0) }),
            ("min 不是同模組欄位", r.TgtLine, lineBlock, FieldType.Decimal, ok with { TraceTotal = Tt(min: r.ShipQtyId) }),
            ("不是唯讀", r.TgtLine, lineBlock, FieldType.Decimal, ok with { ReadOnly = false }),
            ("不是小數", r.TgtLine, lineBlock, FieldType.Integer, ok with { Scale = null }),
            ("manual 不合法", r.TgtLine, lineBlock, FieldType.Decimal, ok with { TraceTotal = Tt(manual: "free") }),
        };
        foreach (var (why, module, block, type, config) in bad)
        {
            var res = await AddAsync(module, block, type, config);
            res.IsSuccess.Should().BeFalse(why);
            res.Errors.Keys.Should().Contain(k => k.StartsWith("Config.TraceTotal", StringComparison.Ordinal) || k == "Config.ReadOnly", why);
        }
        // s3c3 K-04：履約欄位可以在表頭模組、accepts 可空（只接受同積木包的頂層 traceTotals；套件層驗證要求有對應來源）
        (await AddAsync(r.Tgt, await BlockOf(r.Tgt), FieldType.Decimal, ok with { TraceTotal = Tt(accepts: []) })).IsCreated.Should().BeTrue();
    }
    [Fact]
    public async Task Event_FromTraceTotalField_Rejected()   // 審查 M4：事件 from 不能讀履約欄位（§4.4「其他」）
    {
        var r = await _rig.SetupAsync();
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Zh("事件"), sourceModuleKey = r.Tgt, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[]
                {
                    new { code = "mk", kind = "create", targetModuleKey = r.Job, each = r.TgtLine, set = new object[] { new { to = r.JobAmountId, from = new { side = "line", fieldId = r.GotId } } } }
                }
            }
        });
        var body = await JsonOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.GetRawText());
        body.GetRawText().Should().Contain("definition.effects[0].set[0].from.fieldId").And.Contain("是履約欄位");
    }
    [Fact]
    public async Task Event_FormulaReadsTraceTotalField_Rejected()   // #204：事件 formula 讀履約欄位也要拒絕（EventValidator 的 formula 分支）
    {
        var r = await _rig.SetupAsync();
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Zh("事件"), sourceModuleKey = r.Tgt, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[]
                {
                    new { code = "mk", kind = "create", targetModuleKey = r.Job, each = r.TgtLine, set = new object[] { new { to = r.JobAmountId, formula = new { side = "line", expr = $"{{{r.GotId}}} * 1" } } } }
                }
            }
        });
        var body = await JsonOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.GetRawText());
        body.GetRawText().Should().Contain("definition.effects[0].set[0].formula").And.Contain("是履約欄位");
    }

    [Fact]
    public async Task Event_FromTraceTotalField_EnglishLocale_MessageInEnglish()   // #203：事件驗證訊息走四語鍵
    {
        var r = await _rig.SetupAsync();
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/events")
        {
            Content = JsonContent.Create(new
            {
                key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Zh("事件"), sourceModuleKey = r.Tgt, active = true,
                definition = new
                {
                    trigger = new { on = "update" },
                    effects = new[]
                    {
                        new { code = "mk", kind = "create", targetModuleKey = r.Job, each = r.TgtLine, set = new object[] { new { to = r.JobAmountId, from = new { side = "line", fieldId = r.GotId } } } }
                    }
                }
            })
        };
        req.Headers.Add("X-Locale", "en-US");
        var body = await StatusBodyAsync(await _rig.Admin.SendAsync(req), HttpStatusCode.BadRequest);
        body.Should().Contain("is a fulfillment field").And.NotContain("是履約欄位");
    }

    [Fact]
    public async Task FieldRules_TraceTotalAndLinePick_EnglishLocale_MessagesInEnglish()   // #203：欄位層驗證訊息走四語鍵
    {
        var r = await _rig.SetupAsync();
        var blockId = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{r.TgtLine}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        async Task<DynamicModules.Application.Common.ServiceResult> AddAsync(FieldType type, FieldConfig config)
        {
            using var scope = _rig.App.Services.CreateScope();
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin("admin");
            return await scope.ServiceProvider.GetRequiredService<MediatR.ISender>().Send(
                new DynamicModules.Application.Dynamic.FieldService.Commands.AddField.AddFieldRequest(
                    r.TgtLine, blockId, type, new I18nText(Zh("欄")), config));
        }
        var tt = new TraceTotalConfig(TraceTotalConfig.None, r.QtyId, null, [new("test-src", "x")]);
        var notReadOnly = await AddAsync(FieldType.Decimal, new FieldConfig { Scale = 3, ReadOnly = false, TraceTotal = tt });
        notReadOnly.Errors["Config.TraceTotal"].Should().Contain("履約欄位必須唯讀");
        notReadOnly.ErrorsIn("en-US")["Config.TraceTotal"].Should().ContainSingle().Which.Should().Be("A fulfillment field must be read-only");

        var pick = await AddAsync(FieldType.Reference, new FieldConfig
        {
            RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Tgt), Relation = ReferenceRelation.LineTrace, LinePick = new LinePickConfig(null, null),
        });
        pick.IsSuccess.Should().BeFalse();
        pick.ErrorsIn("en-US").Values.SelectMany(v => v).Should().Contain(m => m.StartsWith("A pickable line trace must point to a detail module"), string.Join("|", pick.ErrorsIn("en-US").Values.SelectMany(v => v)));
    }
    [Fact]
    public async Task SumRollupWithCondition_RelabelAllowed()   // 審查建議 1：帶條件的彙總當 sum 時，只改標籤不該被「位數與計算設定」擋
    {
        var r = await _rig.SetupAsync();
        var tgtLine = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{r.TgtLine}"));
        var parentRef = tgtLine.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("config").TryGetProperty("relation", out var rel) && rel.GetString() == "detail").GetProperty("id").GetInt64();
        var config = new { rollup = new { sourceFieldId = parentRef, function = "sum", aggregateFieldId = r.QtyId,
            condition = new { all = new object[] { new { field = r.QtyId, op = "gt", value = 0 } } } } };
        var rollup = await AddField(_rig.Admin, r.Tgt, "rollup", config);
        _rig.Db(db => db.Set<TraceTotalSource>().Single(s => s.Id == r.S2).SumFieldId = rollup.Id);

        var saved = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{r.Tgt}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("id").GetInt64() == rollup.Id).GetProperty("config");
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{rollup.Id}", new { type = "rollup", label = Zh("改名"), config = saved, blockId = rollup.BlockId });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }
    [Fact]
    public async Task Recompute_OneModuleBroken_OthersStillFixed_ReasonReturned()   // 審查建議 2：不因一個失效就中途停下、只做部分寫回
    {
        var a = await _rig.SetupAsync();
        var b = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(b, 10);
        await _rig.ShipOkAsync(b, b.Posted, (t.Lines[0], 4));
        _rig.Db(db =>
        {
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == t.Lines[0]);
            row.ValuesJson = row.ValuesJson.Replace($"\"{b.Got}\":4", $"\"{b.Got}\":9");
            db.Set<TraceTotalSource>().Single(s => s.Id == a.S1).SumFieldId = 999999;
        });
        using var scope = _rig.App.Services.CreateScope();
        var recompute = scope.ServiceProvider.GetRequiredService<DynamicModules.Application.Dynamic.TraceService.TraceTotalRecompute>();
        (await recompute.RecomputeModulesAsync([a.TgtLineModuleId, b.TgtLineModuleId], CancellationToken.None)).Should().NotBeNull();
        (await _rig.SavedAsync(b, t.Id, t.Lines[0], b.Got)).Should().Be(4);
    }

    [Fact]
    public async Task Dependency_TargetFieldGone_OnlyTouchingWritesConflict()   // 審查建議 3：目標欄位失效時，沒碰到的寫入照常
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        _rig.Db(db => db.Set<TraceTotalSource>().Single(s => s.Id == r.S1).TargetFieldId = 999999);
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtTitle, "T2")));
        (await ConversionQuantityRig.ConflictAsync(await _rig.ShipAsync(r, r.Posted, (t.Lines[0], 1)), null)).Should().StartWith("履約計算的設定已失效");
    }

    [Fact]
    public async Task Dependency_BrokenReason_NamesTheField()   // 審查建議 7：失效原因寫欄位名稱，不夾英文內部 Id
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        _rig.Db(db =>
        {
            var sum = db.Set<Field>().Single(f => f.Id == r.ShipQtyId);
            sum.LabelI18n = new I18nText([KeyValuePair.Create("zh-TW", "出貨數量")]);
            sum.Status = FieldStatus.Inactive;
        });
        var message = await ConversionQuantityRig.ConflictAsync(await _rig.ShipAsync(r, r.Posted, (t.Lines[0], 1)), null);
        message.Should().Contain("出貨數量").And.NotContain("field");
    }
    [Fact]
    public async Task ManualTraceFields_RuleReadOnlyRow_Excluded()   // 審查建議 4：列被規則唯讀時不開放人工格子（§4.4「讀取」）
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10, 3);
        (await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{r.TgtLine}/rules", new
        {
            rules = new object[] { new { kind = "readOnly", targets = new[] { $"field:{r.GotId}" }, active = true, condition = new { field = r.QtyId, op = "gt", value = 5 } } }
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var lines = (await _rig.GetAsync(t.Id)).GetProperty("details").GetProperty(r.TgtLine).EnumerateArray()
            .ToDictionary(l => l.GetProperty("id").GetInt64(), l => l.GetProperty("manualTraceFields").EnumerateArray().Select(x => x.GetString()).ToList());
        lines[t.Lines[0]].Should().BeEmpty();
        lines[t.Lines[1]].Should().Equal(r.Got);
    }
    [Fact]
    public async Task Recalc_SameIdempotencyKey_NotCountedTwice()   // T-A6(6)（審查 M5，替既有實作補測）
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        async Task<HttpResponseMessage> SendAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{r.Job}/records")
            {
                Content = JsonContent.Create(new { values = new Dictionary<string, object> { [r.JobTitle] = "J", [r.JobTrace] = t.Lines[0], [r.JobAmount] = 3 } })
            };
            req.Headers.Add("Idempotency-Key", "tt-job-once-1");
            return await _rig.Admin.SendAsync(req);
        }
        (await SendAsync()).StatusCode.Should().Be(HttpStatusCode.Created);
        var replay = await SendAsync();
        replay.StatusCode.Should().Be(HttpStatusCode.Created);
        replay.Headers.GetValues("Idempotent-Replay").Should().Equal("true");
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Done)).Should().Be(3);
        _rig.Query(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(x => x.ModuleId == db.Set<Module>().Single(m => m.Key == r.Job).Id)).Should().Be(1);
    }

    [Fact]
    public async Task Recalc_WriteBackDoesNotTriggerEvents()   // T-A6(7) 寫回不觸發事件（審查 M5，替既有實作補測）
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        var ev = await _rig.Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Zh("表頭異動就建作業"), sourceModuleKey = r.Tgt, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[] { new { code = "mk", kind = "create", targetModuleKey = r.Job, set = new object[] { new { to = r.JobAmountId, @const = 1 }, new { to = long.Parse(r.JobTitle[2..]), @const = "J" } } } }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        int Jobs() => _rig.Query(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(x => x.ModuleId == db.Set<Module>().Single(m => m.Key == r.Job).Id));
        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 4));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(4);
        Jobs().Should().Be(0);
        // 對照：真的改表頭會觸發，證明事件有效
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtTitle, "T2")));
        Jobs().Should().Be(1);
    }

    [Fact]
    public async Task Recalc_TargetHeaderFrozenByFacts_WriteBackStillApplies()   // T-A6(7) 目標表頭有事實時寫回不被事實後盾擋（審查 M5，#204）
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        var ev = await _rig.Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Zh("表頭異動就建作業"), sourceModuleKey = r.Tgt, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[] { new { code = "mk", kind = "create", targetModuleKey = r.Job, set = new object[] { new { to = r.JobAmountId, @const = 1 }, new { to = long.Parse(r.JobTitle[2..]), @const = "J" } } } }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtTitle, "T2")));   // 事件觸發，目標表頭成為事實來源
        (await _rig.GetAsync(t.Id)).GetProperty("frozenByEffects").GetBoolean().Should().BeTrue("前置：目標表頭已有事件事實");
        (await _rig.SetAsync(t.Id, V(r.TgtTitle, "T3"))).StatusCode.Should().Be(HttpStatusCode.Conflict, "對照：一般編輯被事實後盾擋，證明鎖真的有效");

        await _rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 4));
        (await _rig.SavedAsync(r, t.Id, t.Lines[0], r.Got)).Should().Be(4, "系統寫回不被事實後盾擋");
    }

    /// <summary>
    /// fl1 第四次複審 M6：已記帳的表頭沒有可補欄位、也沒有任何轉移，只剩明細的履約手記可改：編輯等級是 limited（前端照開編輯與儲存），手記照常存；
    /// 同一張改成唯讀狀態、或唯一可手記的列被規則唯讀時是 none，手記也存不進去（狀態碼照既有行為：唯讀狀態 400、規則唯讀的格子忽略輸入）。
    /// </summary>
    [Theory]
    [InlineData("open", "limited")]
    [InlineData("readOnlyState", "none")]
    [InlineData("ruleReadOnly", "none")]
    public async Task EditAccess_PostedHeaderWithOnlyManualTrace_CountsTheTraceCells(string variant, string expected)
    {
        var r = await _rig.SetupAsync();
        var t = await _rig.TargetAsync(r, 10);
        var ev = await _rig.Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Zh("表頭異動就建作業"), sourceModuleKey = r.Tgt, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[] { new { code = "mk", kind = "create", targetModuleKey = r.Job, set = new object[] { new { to = r.JobAmountId, @const = 1 }, new { to = long.Parse(r.JobTitle[2..]), @const = "J" } } } }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        await OkAsync(await _rig.SetAsync(t.Id, V(r.TgtTitle, "T2")));
        // 拿掉所有轉移；唯讀狀態的變體把目前的「開立」設成唯讀
        await OkAsync(await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{r.Tgt}/workflow", new
        {
            statusFieldId = long.Parse(r.TgtStatus[2..]), initialOptionId = r.Open,
            states = new object[] { new { optionId = r.Open, readOnly = variant == "readOnlyState" }, new { optionId = r.Closed, readOnly = true } },
            transitions = Array.Empty<object>()
        }));
        if (variant == "ruleReadOnly")
            await OkAsync(await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{r.TgtLine}/rules", new
            {
                rules = new object[] { new { kind = "readOnly", targets = new[] { $"field:{r.GotId}" }, active = true, condition = new { field = r.QtyId, op = "gt", value = 5 } } }
            }));

        var record = await _rig.GetAsync(t.Id);
        record.GetProperty("frozenByEffects").GetBoolean().Should().BeTrue("前置：已記帳");
        record.GetProperty("editAccess").GetString().Should().Be(expected);

        var write = await _rig.SetLinesAsync(t.Id, r.TgtLine, (t.Lines[0], V(r.Got, 2)));
        if (expected == "limited")
        {
            await OkAsync(write);
            _rig.Baseline(t.Lines[0], r.GotId).Should().Be(2);
        }
        else _rig.Baseline(t.Lines[0], r.GotId).Should().NotBe(2, "編輯等級 none 時手記也存不進去（唯讀狀態回 400，規則唯讀的格子照既有行為忽略輸入）");
    }
}
