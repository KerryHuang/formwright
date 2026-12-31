using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>跨記錄檢查的漏洞回歸（第一輪實作審查 b）：舊索引的小數位、本筆上限被改、組鍵碰撞、大小寫、可篩選、fieldRef 誤判。</summary>
public class CheckHardeningTests : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    private static Dictionary<string, JsonElement?> Vals(params (long Field, string Json)[] v) =>
        v.ToDictionary(x => K(x.Field), x => (JsonElement?)J(x.Json));

    private async Task<ServiceResult> Run(IRequest<ServiceResult> request)
    {
        var result = await Send(request);
        if (!result.IsSuccess) Db.Context.ChangeTracker.Clear();
        return result;
    }

    private async Task<DynamicRecordResponse> MustCreate(string module, Dictionary<string, JsonElement?> values)
    {
        var r = await Run(new CreateRecordRequest(module, values));
        r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        return (DynamicRecordResponse)r.Data!;
    }

    private Dictionary<string, JsonElement?> Move(Stock s, string item, string qty, string wh = "w1") =>
        Vals((s.MoveTitle, "\"t\""), (s.MoveItem, J(JsonSerializer.Serialize(item)).GetRawText()), (s.MoveQty, qty), (s.MoveWhere, J(JsonSerializer.Serialize(wh)).GetRawText()));

    private static CheckDefinition SumGte0(List<long> groupBy, long sumField, JsonElement? where = null, CheckLimit? limit = null, string op = "gte") =>
        new(groupBy, "sum", sumField, where, new CheckAssert(op, limit ?? new CheckLimit(0, null, null)), new I18nText([KeyValuePair.Create("zh-TW", "不足")]));

    private async Task<ServiceResult> SaveCheck(Stock s, string key, CheckDefinition def) =>
        await Send(new CreateCheckRequest(new CheckInput(key, Text(key), s.Move, true, def)));

    [Fact]
    public async Task Rebuilding_a_check_after_changing_the_scale_backfills_the_stale_index()
    {
        var s = await BuildStock("chs");
        await MustCreate(s.Move, Move(s, "A", "1"));   // Scale 2：索引的 ScaledValue 是 100
        (await SaveCheck(s, "chs-min", SumGte0([s.MoveItem], s.MoveQty))).IsCreated.Should().BeTrue();
        (await Send(new DeleteCheckRequest("chs-min"))).IsSuccess.Should().BeTrue();

        var qty = (await Detail(s.Move)).Blocks.SelectMany(b => b.Fields).Single(f => f.Id == s.MoveQty);
        (await Update(qty, qty.Config with { Scale = 1 })).IsSuccess.Should().BeTrue();
        (await SaveCheck(s, "chs-min", SumGte0([s.MoveItem], s.MoveQty))).IsCreated.Should().BeTrue();   // 重建要回填

        // 真值 1 − 2 = −1；舊索引沒回填會算成 (100 − 20) / 10 = 8 而放行
        (await Run(new CreateRecordRequest(s.Move, Move(s, "A", "-2")))).IsInvalid.Should().BeTrue();
    }

    [Fact]
    public async Task A_stale_index_with_a_huge_scaled_value_is_still_detected_and_backfilled()
    {
        var s = await BuildStock("chb");
        var qty = (await Detail(s.Move)).Blocks.SelectMany(b => b.Fields).Single(f => f.Id == s.MoveQty);
        (await Update(qty, qty.Config with { Scale = 6 })).IsSuccess.Should().BeTrue();
        await MustCreate(s.Move, Move(s, "A", "10000000000"));   // Scale 6：ScaledValue 是 1e16，超過 double 能精確表示的範圍
        (await SaveCheck(s, "chb-min", SumGte0([s.MoveItem], s.MoveQty))).IsCreated.Should().BeTrue();
        (await Send(new DeleteCheckRequest("chb-min"))).IsSuccess.Should().BeTrue();

        qty = (await Detail(s.Move)).Blocks.SelectMany(b => b.Fields).Single(f => f.Id == s.MoveQty);
        (await Update(qty, qty.Config with { Scale = 5 })).IsSuccess.Should().BeTrue();
        (await SaveCheck(s, "chb-min", SumGte0([s.MoveItem], s.MoveQty))).IsCreated.Should().BeTrue();   // 重建要回填

        // 真值 1e10 − 2e10 = −1e10；舊索引沒回填會算成 (1e16 − 2e15) / 1e5 = +8e10 而放行
        (await Run(new CreateRecordRequest(s.Move, Move(s, "A", "-20000000000")))).IsInvalid.Should().BeTrue();
    }

    [Fact]
    public async Task A_limit_read_from_the_written_record_uses_its_new_value()
    {
        var s = await BuildStock("chl");
        var limit = await MustAdd(s.Move, FieldType.Decimal, new FieldConfig { IsFilterable = true }, "上限");
        (await SaveCheck(s, "chl-max", SumGte0([], s.MoveQty, limit: new CheckLimit(null, limit.Id, null), op: "lte"))).IsCreated.Should().BeTrue();
        var rec = await MustCreate(s.Move, Vals((s.MoveTitle, "\"t\""), (s.MoveQty, "10"), (limit.Id, "100")));

        // 把本筆上限改成 5：同組加總 10 超過新的上限
        var r = await Run(new UpdateRecordRequest(rec.Id, Vals((limit.Id, "5")), rec.RowVersion));

        r.IsInvalid.Should().BeTrue();
    }

    /// <summary>
    /// 空組（最後一列退出，ac2r 第二輪審查）：沒有任何列就沒有東西可超限，lte／lt 不論上限是缺值、0 還是負數都放行；
    /// 同組還有別的列時照常驗，缺上限照常擋。
    /// </summary>
    [Theory]
    [InlineData("lte", null, false, true)]
    [InlineData("lte", "0", false, true)]
    [InlineData("lte", "-1", false, true)]
    [InlineData("lt", null, false, true)]
    [InlineData("lt", "0", false, true)]
    [InlineData("lt", "-1", false, true)]
    [InlineData("gte", "1", false, false)]
    [InlineData("lte", null, true, false)]
    [InlineData("lte", "2", true, false)]
    [InlineData("lt", "3", true, false)]
    [InlineData("lt", null, true, false)]
    [InlineData("lte", "3", true, true)]
    public async Task Upper_bounds_do_not_apply_to_a_group_without_rows(string op, string? limit, bool others, bool allowed)
    {
        var s = await BuildStock("che");
        var bound = await MustAdd(s.Move, FieldType.Decimal, new FieldConfig { IsFilterable = true }, "上限");
        var leaving = await MustCreate(s.Move, Vals((s.MoveTitle, "\"t\""), (s.MoveItem, "\"A\""), (s.MoveQty, "10"), (bound.Id, limit ?? "null")));
        if (others) await MustCreate(s.Move, Vals((s.MoveTitle, "\"t\""), (s.MoveItem, "\"A\""), (s.MoveQty, "3"), (bound.Id, "3")));
        (await SaveCheck(s, "che-max", SumGte0([s.MoveItem], s.MoveQty, limit: new CheckLimit(null, bound.Id, null), op: op))).IsCreated.Should().BeTrue();

        // 移到 B 組（新的上限剛好容得下自己），A 組少了這一列
        var r = await Run(new UpdateRecordRequest(leaving.Id, Vals((s.MoveItem, "\"B\""), (bound.Id, op == "gte" ? "10" : "11")), leaving.RowVersion));

        r.IsSuccess.Should().Be(allowed, string.Join(";", r.Errors.SelectMany(e => e.Value)));
    }

    [Fact]
    public async Task Text_group_keys_that_look_alike_are_different_groups()
    {
        var s = await BuildStock("chk");
        (await SaveCheck(s, "chk-min", SumGte0([s.MoveItem, s.MoveWhere], s.MoveQty))).IsCreated.Should().BeTrue();
        var old = ($"A|||;{s.MoveWhere}=B", "C");
        var fresh = ("A", $"B|||;{s.MoveWhere}=C");   // 舊組鍵串接後與 old 完全相同
        await MustCreate(s.Move, Move(s, old.Item1, "1", old.Item2));
        var minus = await MustCreate(s.Move, Move(s, old.Item1, "-1", old.Item2));

        // 把 −1 移到空的新組：新組變 −1
        var r = await Run(new UpdateRecordRequest(minus.Id, Vals((s.MoveItem, JsonSerializer.Serialize(fresh.Item1)), (s.MoveWhere, JsonSerializer.Serialize(fresh.Item2))), minus.RowVersion));

        r.IsInvalid.Should().BeTrue();
    }

    [Fact]
    public async Task A_contains_condition_is_case_sensitive_like_the_rule_evaluator()
    {
        var s = await BuildStock("chc");
        var where = J($$"""{"all":[{"field":{{s.MoveItem}},"op":"contains","value":"A"}]}""");
        (await SaveCheck(s, "chc-min", SumGte0([], s.MoveQty, where))).IsCreated.Should().BeTrue();
        await MustCreate(s.Move, Move(s, "a", "10"));   // 不符合 where（區分大小寫），不屬於這個檢查

        // 符合 where 的只有 ("A", −8)，真值 −8；SQL 的 LIKE 不分大小寫會把 "a" 的 +10 算進來變成 2
        (await Run(new CreateRecordRequest(s.Move, Move(s, "A", "-8")))).IsInvalid.Should().BeTrue();
    }

    [Fact]
    public async Task A_where_on_a_sortable_only_field_enables_filterable_so_writes_keep_working()
    {
        var s = await BuildStock("chf");
        var tag = await MustAdd(s.Move, FieldType.Text, new FieldConfig { IsSortable = true }, "標籤");
        var where = J($$"""{"all":[{"field":{{tag.Id}},"op":"eq","value":"x"}]}""");
        var def = new CheckDefinition([], "count", null, where, new CheckAssert("lte", new CheckLimit(100, null, null)), new I18nText([KeyValuePair.Create("zh-TW", "太多")]));
        (await Send(new CreateCheckRequest(new CheckInput("chf-cnt", Text("cnt"), s.Move, true, def)))).IsCreated.Should().BeTrue();

        (await Detail(s.Move)).Blocks.SelectMany(b => b.Fields).Single(f => f.Id == tag.Id).Config.IsFilterable.Should().BeTrue();
        (await Run(new CreateRecordRequest(s.Move, Vals((s.MoveTitle, "\"t\""), (tag.Id, "\"x\""))))).IsCreated.Should().BeTrue();
    }

    [Fact]
    public async Task A_text_constant_that_spells_fieldRef_is_not_a_field_comparison()
    {
        var s = await BuildStock("chr");
        var where = J($$"""{"all":[{"field":{{s.MoveItem}},"op":"eq","value":"fieldRef"}]}""");
        var r = await SaveCheck(s, "chr-min", SumGte0([], s.MoveQty, where));
        r.IsCreated.Should().BeTrue(string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));

        // 真正的 fieldRef 仍然被擋
        var real = J($$$"""{"all":[{"field":{{{s.MoveQty}}},"op":"gt","value":{"fieldRef":{{{s.MoveQty}}}}}]}""");
        (await SaveCheck(s, "chr-real", SumGte0([], s.MoveQty, real))).IsInvalid.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Postgres")]
    public async Task Backfill_RecordPolicy()
    {
        await NewModule("chb");
        var item = await MustAdd("chb", FieldType.Text, label: "品項");     // 不可篩選：儲存檢查時要回填
        var qty = await MustAdd("chb", FieldType.Decimal, label: "數量");
        await Send(new DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest("chb"));
        var moduleId = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == "chb").Id;
        var version = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Id == moduleId).Version;
        // 技術下限 1000：直接寫 1001 筆空記錄，不走建檔流程
        Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AddRange(Enumerable.Range(0, 1001).Select(_ =>
        {
            var rec = new DynamicModules.Domain.Entities.Dynamic.Record { ModuleId = moduleId, OwnerUserId = "admin", RowVersion = Guid.NewGuid().ToString() };
            rec.StampCreated("admin", new DateTime(2026, 11, 3, 9, 0, 0));
            return rec;
        }));
        await Db.Context.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();
        (await Send(new UpdateSystemPolicyRequest(PolicyCatalog.CheckMaxBackfillRecords.Code, JsonSerializer.SerializeToElement(1000))))
            .IsSuccess.Should().BeTrue();

        var def = new CheckDefinition([item.Id], "sum", qty.Id, null, new CheckAssert("lte", new CheckLimit(10, null, null)), Text("太多"));
        var r = await Run(new CreateCheckRequest(new CheckInput("chb-cap", Text("cap"), "chb", true, def)));

        r.IsConflict.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        r.Message.Should().Be("這個模組有 1001 筆記錄，超過 1000 筆，一次回填索引會長時間占住寫入鎖；請在低峰時段分次處理");

        // 被拒絕後整筆回滾：檢查沒建、欄位沒被改成可篩選、模組版本沒動
        Db.Context.ChangeTracker.Clear();
        Db.Context.Set<ModuleCheck>().AsNoTracking().Any(c => c.Key == "chb-cap").Should().BeFalse();
        Db.Context.Set<Field>().AsNoTracking().Single(f => f.Id == item.Id).Config.IsFilterable.Should().BeFalse();
        Db.Context.Set<Module>().AsNoTracking().Single(m => m.Id == moduleId).Version.Should().Be(version);
    }
}
