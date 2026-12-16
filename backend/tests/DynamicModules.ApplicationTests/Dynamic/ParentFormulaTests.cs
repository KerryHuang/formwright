using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 明細公式引用表頭 {$parent.x}（s3c 設計 §10.3 K-03，驗收 T-K4）：表頭欄位改了，全部明細重算、彙總更新；表頭彙總與明細互相引用 → 存檔 400「公式循環」。
/// 第二用途以測試模組證明（工時明細乘表頭費率）。
/// </summary>
public class ParentFormulaTests : DesignerTestBase
{
    private sealed record Kit(FieldResponse Rate, FieldResponse Amount, FieldResponse BaseNet, FieldResponse Total, long HeadTitle, long LineTitle);

    private async Task<Kit> Build()
    {
        await NewModule("pf-h");
        var rate = await MustAdd("pf-h", FieldType.Decimal, new FieldConfig { Scale = 4 }, "匯率");
        await NewModule("pf-l");
        var link = await MustAdd("pf-l", FieldType.Reference, RefTo("pf-h", ReferenceRelation.Detail), "表頭");
        var amount = await MustAdd("pf-l", FieldType.Decimal, label: "金額");
        var baseNet = await MustAdd("pf-l", FieldType.Formula,
            new FieldConfig { Formula = $"{{{amount.Id}}} * {{$parent.{rate.Id}}}", ResultType = "number" }, "本位幣淨額");
        var total = await MustAdd("pf-h", FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(link.Id, RollupFunction.Sum, baseNet.Id, null) }, "本位幣合計");
        (await Send(new ActivateModuleRequest("pf-l"))).IsSuccess.Should().BeTrue();
        (await Send(new ActivateModuleRequest("pf-h"))).IsSuccess.Should().BeTrue();
        return new Kit(rate, amount, baseNet, total, (await Detail("pf-h")).TitleFieldId!.Value, (await Detail("pf-l")).TitleFieldId!.Value);
    }

    private static Dictionary<string, JsonElement?> Vals(params (long Id, string Json)[] values) =>
        values.ToDictionary(v => $"f_{v.Id}", v => (JsonElement?)JsonDocument.Parse(v.Json).RootElement.Clone());

    private static decimal? Num(IReadOnlyDictionary<string, JsonElement?> values, FieldResponse f) =>
        values.GetValueOrDefault($"f_{f.Id}") is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : null;

    private static string Errors(ServiceResult r) => r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0]));

    private async Task<DynamicRecordResponse> CreateHeader(Kit k, string rate, params string[] amounts)
    {
        var r = await Send(new CreateRecordRequest("pf-h", Vals((k.HeadTitle, "\"h\""), (k.Rate.Id, rate)),
            Details: new() { ["pf-l"] = amounts.Select(a => new DetailRowInput(null, Vals((k.LineTitle, "\"l\""), (k.Amount.Id, a)), null)).ToList() }));
        r.IsCreated.Should().BeTrue(Errors(r));
        return (DynamicRecordResponse)r.Data!;
    }

    [Fact]
    public async Task T_K4_Header_change_recomputes_every_detail_row_and_the_rollup()
    {
        var k = await Build();
        var created = await CreateHeader(k, "2", "10", "5");
        created.Details!["pf-l"].Select(r => Num(r.Values, k.BaseNet)).Should().BeEquivalentTo(new decimal?[] { 20m, 10m });
        Num(created.Values, k.Total).Should().Be(30m);

        // 只改表頭匯率、不送任何明細列
        var updated = await Send(new UpdateRecordRequest(created.Id, Vals((k.Rate.Id, "3")), created.RowVersion));
        updated.IsSuccess.Should().BeTrue(Errors(updated));
        var after = (DynamicRecordResponse)updated.Data!;
        after.Details!["pf-l"].Select(r => Num(r.Values, k.BaseNet)).Should().BeEquivalentTo(new decimal?[] { 30m, 15m });
        Num(after.Values, k.Total).Should().Be(45m);

        // 改別的表頭欄位不動明細列（RowVersion 不變）
        var titleOnly = (DynamicRecordResponse)(await Send(new UpdateRecordRequest(after.Id, Vals((k.HeadTitle, "\"h2\"")), after.RowVersion))).Data!;
        titleOnly.Details!["pf-l"].Select(r => r.RowVersion).Should().BeEquivalentTo(after.Details!["pf-l"].Select(r => r.RowVersion));
    }

    [Fact]
    public async Task T_K4_Detail_formula_referencing_the_header_rollup_is_a_cycle()
    {
        var k = await Build();
        var r = await AddField("pf-l", FieldType.Formula, new FieldConfig { Formula = $"{{$parent.{k.Total.Id}}} * 2", ResultType = "number" });
        r.IsInvalid.Should().BeTrue();
        Err(r, "Config.Formula").Should().Contain("公式循環");

        // 經表頭公式間接依賴彙總也算；表頭公式原本沒依賴彙總、之後改成依賴，也擋
        var plain = await MustAdd("pf-h", FieldType.Formula, new FieldConfig { Formula = $"{{{k.Rate.Id}}} * 100", ResultType = "number" }, "百倍匯率");
        await MustAdd("pf-l", FieldType.Formula, new FieldConfig { Formula = $"{{$parent.{plain.Id}}} + 1", ResultType = "number" }, "引用表頭公式");
        var change = await Update(plain, plain.Config with { Formula = $"{{{k.Total.Id}}} * 2" });
        change.IsInvalid.Should().BeTrue();
        Err(change, "Config.Formula").Should().Contain("公式循環");
    }

    [Fact]
    public async Task Parent_references_are_only_for_detail_modules_and_guard_the_header_field()
    {
        var k = await Build();
        await NewModule("pf-solo");
        Err(await AddField("pf-solo", FieldType.Formula, new FieldConfig { Formula = $"{{$parent.{k.Rate.Id}}}", ResultType = "number" }), "Config.Formula")
            .Should().Contain("只有明細模組");
        Err(await AddField("pf-l", FieldType.Formula, new FieldConfig { Formula = "{$parent.999999}", ResultType = "number" }), "Config.Formula")
            .Should().Contain("不存在");
        // 被明細公式引用的表頭欄位不能停用
        var off = await Deactivate(k.Rate.Id);
        off.IsInvalid.Should().BeTrue();
        Err(off, "Status").Should().Contain("本位幣淨額");
    }

    [Fact]
    public async Task New_parent_formula_fills_existing_rows_from_their_header()
    {
        var k = await Build();
        var created = await CreateHeader(k, "4", "3");
        var doubled = await MustAdd("pf-l", FieldType.Formula, new FieldConfig { Formula = $"{{$parent.{k.Rate.Id}}} * 2", ResultType = "number" }, "兩倍匯率");
        var row = created.Details!["pf-l"][0];
        var stored = Application.Dynamic.RecordService.RecordValueProcessor.Parse((await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().FindAsync(row.Id))!.ValuesJson);
        Num(stored, doubled).Should().Be(8m);
    }

    /// <summary>
    /// s3c4：ROUND 的位數可以取表頭的整數欄位（發票明細依表頭幣別的金額位數取位）；第二用途是這裡的工時明細依表頭的位數取位。
    /// 表頭的非整數欄位仍不能當位數。
    /// </summary>
    [Fact]
    public async Task Round_digits_can_come_from_an_integer_header_field()
    {
        var k = await Build();
        var digits = await MustAdd("pf-h", FieldType.Integer, label: "位數");
        var rounded = await MustAdd("pf-l", FieldType.Formula,
            new FieldConfig { Formula = $"ROUND({{{k.Amount.Id}}} * {{$parent.{k.Rate.Id}}}, {{$parent.{digits.Id}}})", ResultType = "number", Scale = 6 }, "取位淨額");
        Err(await AddField("pf-l", FieldType.Formula, new FieldConfig { Formula = $"ROUND({{{k.Amount.Id}}}, {{$parent.{k.Rate.Id}}})", ResultType = "number" }), "Config.Formula")
            .Should().Contain("位數必須是 0 到 6 的整數或整數欄位");

        var r = await Send(new CreateRecordRequest("pf-h", Vals((k.HeadTitle, "\"h\""), (k.Rate.Id, "1.234"), (digits.Id, "1")),
            Details: new() { ["pf-l"] = [new DetailRowInput(null, Vals((k.LineTitle, "\"l\""), (k.Amount.Id, "10")), null)] }));
        r.IsCreated.Should().BeTrue(Errors(r));
        Num(((DynamicRecordResponse)r.Data!).Details!["pf-l"][0].Values, rounded).Should().Be(12.3m, "10 × 1.234 = 12.34，取表頭位數 1");
    }
}
