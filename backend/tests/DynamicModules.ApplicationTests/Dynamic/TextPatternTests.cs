using System.Diagnostics;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>文字欄位格式樣式（s3c 設計 §10 K-10，驗收 T-K6）。定義都在測試裡（第二用途以測試模組證明）。</summary>
public class TextPatternTests : DesignerTestBase
{
    private const string Code = @"[A-Z]{2}\d{8}";

    private async Task<(string Module, FieldResponse Code, FieldResponse Memo)> Build(string? pattern = Code)
    {
        var m = await NewModule("tp-doc");
        var code = await MustAdd(m, FieldType.Text, new FieldConfig { Pattern = pattern }, "編號");
        var memo = await MustAdd(m, FieldType.Text, label: "備註");
        await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest(m));
        return (m, code, memo);
    }

    private async Task<ServiceResult> Create(string module, params (FieldResponse Field, string Value)[] values)
    {
        var input = values.ToDictionary(v => $"f_{v.Field.Id}", v => (JsonElement?)J(JsonSerializer.Serialize(v.Value)));
        input[$"f_{(await Detail(module)).TitleFieldId}"] = J("\"標題\"");
        return await Send(new CreateRecordRequest(module, input));
    }

    [Fact]
    public async Task T_K6_Valid_value_passes_and_wrong_values_are_400()
    {
        var (m, code, _) = await Build();
        (await Create(m, (code, "AB12345678"))).IsCreated.Should().BeTrue();

        // 前端繞過（直接呼叫）時後端仍擋：大小寫不符、少一碼
        foreach (var bad in new[] { "ab12345678", "AB1234567", "XAB12345678" })
        {
            var r = await Create(m, (code, bad));
            r.IsInvalid.Should().BeTrue(bad);
            Err(r, $"f_{code.Id}").Should().Be("「編號」格式不正確");
        }
    }

    [Fact]
    public async Task Pathological_pattern_answers_within_timeout()
    {
        var m = await NewModule("tp-redos");
        var f = await MustAdd(m, FieldType.Text, new FieldConfig { Pattern = "(a+)+b", MaxLength = 4000 }, "值");
        await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest(m));
        var watch = Stopwatch.StartNew();
        var r = await Create(m, (f, new string('a', 3999) + "c"));
        watch.Stop();
        r.IsInvalid.Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "NonBacktracking 是線性時間，病態樣式不會卡住");
    }

    [Fact]
    public async Task Designer_rejects_bad_patterns()
    {
        var m = await NewModule("tp-bad");
        Err(await AddField(m, FieldType.Text, new FieldConfig { Pattern = @"(a)\1" }), "Config.Pattern").Should().Contain("回溯參照");
        Err(await AddField(m, FieldType.Text, new FieldConfig { Pattern = "(?=a)a" }), "Config.Pattern").Should().Contain("環視");
        Err(await AddField(m, FieldType.Text, new FieldConfig { Pattern = "[a-" }), "Config.Pattern").Should().Contain("規則運算式");
        Err(await AddField(m, FieldType.Text, new FieldConfig { Pattern = new string('a', TextPattern.MaxLength + 1) }), "Config.Pattern")
            .Should().Contain(TextPattern.MaxLength.ToString());
        Err(await AddField(m, FieldType.Integer, new FieldConfig { Pattern = "\\d+" }), "Config.Pattern").Should().Be("格式樣式只能用在文字欄位");
        // 不平衡的括號不能藉 ^(?:…)$ 的包裝變成合法樣式
        Err(await AddField(m, FieldType.Text, new FieldConfig { Pattern = "a)|(b" }), "Config.Pattern").Should().Contain("規則運算式");
    }

    [Fact]
    public async Task T_K6_Unchanged_old_value_is_exempt()
    {
        // 先存一筆不合格式的值，之後才加樣式（政策調嚴不溯及既有資料）
        var (m, code, memo) = await Build(pattern: null);
        var created = (DynamicRecordResponse)(await Create(m, (code, "legacy-1"))).Data!;
        (await Update(code, code.Config with { Pattern = Code })).IsSuccess.Should().BeTrue();

        // 只改別的欄位 → 存得進去
        var r1 = await Send(new UpdateRecordRequest(created.Id, new() { [$"f_{memo.Id}"] = J("\"備註\"") }, created.RowVersion));
        r1.IsSuccess.Should().BeTrue(string.Join(";", r1.Errors.SelectMany(e => e.Value)));
        var after1 = (DynamicRecordResponse)r1.Data!;

        // 舊值原樣送回（表單整份送出）→ 也放行
        var r2 = await Send(new UpdateRecordRequest(created.Id, new() { [$"f_{code.Id}"] = J("\"legacy-1\"") }, after1.RowVersion));
        r2.IsSuccess.Should().BeTrue();
        var after2 = (DynamicRecordResponse)r2.Data!;

        // 改成另一個不合的值 → 400；改成合格的值 → 200
        (await Send(new UpdateRecordRequest(created.Id, new() { [$"f_{code.Id}"] = J("\"legacy-2\"") }, after2.RowVersion))).IsInvalid.Should().BeTrue();
        (await Send(new UpdateRecordRequest(created.Id, new() { [$"f_{code.Id}"] = J("\"CD87654321\"") }, after2.RowVersion))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Domain_match_is_whole_value_and_fails_closed()
    {
        TextPattern.IsMatch(Code, "AB12345678").Should().BeTrue();
        TextPattern.IsMatch(Code, "AB123456789").Should().BeFalse();
        TextPattern.IsMatch(@"(a)\1", "aa").Should().BeFalse("編譯不了的樣式一律不符合（fail closed）");
    }
}
