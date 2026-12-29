using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AllocationService;
using DynamicModules.Application.Dynamic.AmendService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #559：值比較不能退回 JSON 原文。保存值的 JSON 會跳脫非 ASCII 與 HTML 敏感字元（急、&amp;），HTTP 請求的原文不跳脫；
/// 不變式：請求原文與保存值「值相同」就判相同，值不同照舊判不同，比不了（超出 decimal 範圍）算不同、不丟例外。
/// </summary>
public class RawTextCompareTests
{
    private static readonly FieldTypeRegistry Registry = FieldTypeRegistry.CreateDefault();
    private static readonly RuleContext Ctx = new(new DateOnly(2026, 11, 9), new LocaleContext("zh-TW", ["zh-TW"]), Application.Common.Localization.BuiltinMessageCatalog.Instance);

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>保存值：和資料庫一樣，經 Serialize 再 Parse（非 ASCII 已跳脫）。</summary>
    private static Dictionary<string, JsonElement?> Saved(string key, string json) =>
        RecordValueProcessor.Parse(RecordValueProcessor.Serialize(new Dictionary<string, JsonElement?> { [key] = J(json) }));

    private static Module Mod() => new()
    {
        Blocks = [new Block { Id = 1, Fields =
        [
            new Field { Id = 1, Key = "f_1", Type = FieldType.Text, Status = FieldStatus.Active, Config = new FieldConfig() },
            new Field { Id = 3, Key = "f_3", Type = FieldType.Integer, Status = FieldStatus.Active, Config = new FieldConfig() },
            new Field { Id = 4, Key = "f_4", Type = FieldType.MultiEnum, Status = FieldStatus.Active, Config = new FieldConfig() }
        ] }]
    };

    public static TheoryData<string, string, bool> TextCases => new()
    {
        { "\"急件\"", "\"急件\"", true },
        { "\"急件\"", "\"緊急\"", false },
        { "\"abc\"", "\"abc\"", true },
        { "\"abc\"", "\"abd\"", false },
        { "\"😀\"", "\"😀\"", true },
        { "\"A&B\"", "\"A&B\"", true },
        // 不放寬：大小寫、Unicode 正規化（NFC 對 NFD）不同就是不同
        { "\"ABC\"", "\"abc\"", false },
        { "\"\u00e9\"", "\"e\u0301\"", false },
    };

    [Theory]
    [MemberData(nameof(TextCases))]
    public void EventFactLock_ChangedKeys_ComparesTextByValue(string requested, string saved, bool same)
    {
        var changed = EventFactLock.ChangedKeys(Mod(), new Dictionary<string, JsonElement?> { ["f_1"] = J(requested) }, Saved("f_1", saved));
        changed.Should().Equal(same ? [] : ["f_1"]);
    }

    [Theory]
    [InlineData("1", "1", true)]
    [InlineData("1.0", "1", true)]
    [InlineData("2", "1", false)]
    [InlineData("1e30", "1", false)]
    public void EventFactLock_ChangedKeys_ComparesNumbersByValue_AndNeverThrows(string requested, string saved, bool same)
    {
        var changed = EventFactLock.ChangedKeys(Mod(), new Dictionary<string, JsonElement?> { ["f_3"] = J(requested) }, Saved("f_3", saved));
        changed.Should().Equal(same ? [] : ["f_3"]);
    }

    public static TheoryData<string, string, bool> ArrayCases => new()
    {
        // #561：多選值比內容。保存值跳脫中文、依選項順序排序、去重；請求端原樣（順序不定、有空白）
        { "[\"急件\",\"緊急\"]", "[\"急件\",\"緊急\"]", true },
        { "[\"緊急\",\"急件\"]", "[\"急件\",\"緊急\"]", true },
        { "[ \"opt_2\" , \"opt_1\" ]", "[\"opt_1\",\"opt_2\"]", true },
        { "[\"opt_1\",\"opt_1\"]", "[\"opt_1\"]", true },
        { "[\"急件\"]", "[\"緊急\"]", false },
        { "[\"急件\"]", "[\"急件\",\"緊急\"]", false },
        { "[\"急件\",\"緊急\"]", "[\"急件\"]", false },
        { "[]", "[\"opt_1\"]", false },
        { "[\"ABC\"]", "[\"abc\"]", false },
        // 物件陣列（附件）：逐元素依內容、順序有意義
        { """[{"id":"a","name":"圖面.pdf"}]""", """[{"id":"a","name":"圖面.pdf"}]""", true },
        { """[{"name":"圖面.pdf","id":"a"}]""", """[{"id":"a","name":"圖面.pdf"}]""", true },
        { """[{"id":"a","name":"圖面.pdf"}]""", """[{"id":"a","name":"合約.pdf"}]""", false },
        { """[{"id":"a"},{"id":"b"}]""", """[{"id":"b"},{"id":"a"}]""", false },
        { """[{"id":"a"}]""", """[{"id":"a","size":1}]""", false },
        { """[{"size":1.0,"ok":true}]""", """[{"size":1,"ok":true}]""", true },
        { """[{"ok":true}]""", """[{"ok":false}]""", false },
        { """[["a","b"],null]""", """[["a","b"],null]""", true },
        // 重複的屬性名稱：不丟例外、一律算不同，交給後面的格式驗證
        { """[{"id":1,"id":1}]""", """[{"id":1}]""", false },
        { """[{"id":1,"id":1}]""", """[{"id":1,"id":1}]""", false },
        { """[{"id":1}]""", """[{"id":1,"id":1}]""", false },
    };

    [Theory]
    [MemberData(nameof(ArrayCases))]
    public void EventFactLock_ChangedKeys_ComparesArraysByContent_561(string requested, string saved, bool same)
    {
        var changed = EventFactLock.ChangedKeys(Mod(), new Dictionary<string, JsonElement?> { ["f_4"] = J(requested) }, Saved("f_4", saved));
        changed.Should().Equal(same ? [] : ["f_4"]);
    }

    /// <summary>#561 的同類位置：凍結欄位與「進入變更時表頭有沒有改」的陣列值同樣依內容比。</summary>
    [Fact]
    public void FrozenField_AndHeaderEdited_CompareArraysByContent_561()
    {
        // 舊資料含非選項的中文值：正規化會失敗，第一次比較就要判相同
        var mod = new Module { Blocks = [new Block { Id = 1, Fields =
            [new Field { Id = 1, Key = "f_1", Type = FieldType.MultiEnum, Status = FieldStatus.Active, Config = new FieldConfig() }] }] };
        var saved = Saved("f_1", "[\"急件\",\"緊急\"]");
        var act = () => RecordValueProcessor.Process(mod, new Dictionary<string, JsonElement?> { ["f_1"] = J("[\"緊急\",\"急件\"]") }, saved,
            new HashSet<string>(), Registry, Frozen(), Ctx);
        act.Should().NotThrow();
        AmendGate.HeaderEdited(mod, saved, new Dictionary<string, JsonElement?> { ["f_1"] = J("[\"緊急\",\"急件\"]") }).Should().BeFalse();
        AmendGate.HeaderEdited(mod, saved, new Dictionary<string, JsonElement?> { ["f_1"] = J("[\"急件\"]") }).Should().BeTrue();
    }

    [Fact]
    public void SavedJson_EscapesNonAscii_Premise()
    {
        // 保存值確實跳脫（前提驗證）：不跳脫就測不到原文比較的問題
        RecordValueProcessor.Serialize(Saved("f_1", "\"急\"")).Should().Contain("\\u6025");
        J("\"急\"").GetRawText().Should().Contain("急");
    }

    // 凍結欄位：f_1 凍結（Id 1）
    private static EffectivePermissions Frozen() => new(
        new HashSet<PermissionAction> { PermissionAction.Add, PermissionAction.Edit }, DataScope.All, RecordScope.All,
        new HashSet<long>(), new HashSet<long> { 1 }, new HashSet<long>(), "")
    {
        Frozen = new Dictionary<long, FieldLock> { [1] = new("crm", new I18nText([new("zh-TW", "客戶關係")])) }
    };

    [Theory]
    [MemberData(nameof(TextCases))]
    public void FrozenField_ComparesTextByValue(string requested, string saved, bool same)
    {
        var act = () => RecordValueProcessor.Process(Mod(), new Dictionary<string, JsonElement?> { ["f_1"] = J(requested) }, Saved("f_1", saved),
            new HashSet<string>(), Registry, Frozen(), Ctx);
        if (same) act.Should().NotThrow();
        else act.Should().Throw<FrozenFieldException>();
    }

    [Fact]
    public void FrozenField_UnchangedOldValue_PassesEvenWhenNoLongerValid()
    {
        // 上限調小後，舊的中文值原封送回：第一次比較就要判相同，不能落到 Normalize（超長）回「凍結欄位不能改」
        var mod = new Module { Blocks = [new Block { Id = 1, Fields =
            [new Field { Id = 1, Key = "f_1", Type = FieldType.Text, Status = FieldStatus.Active, Config = new FieldConfig { MaxLength = 2 } }] }] };
        var act = () => RecordValueProcessor.Process(mod, new Dictionary<string, JsonElement?> { ["f_1"] = J("\"急件處理\"") }, Saved("f_1", "\"急件處理\""),
            new HashSet<string>(), Registry, Frozen(), Ctx);
        act.Should().NotThrow();
    }

    /// <summary>
    /// 佔用來源守衛（s4p3 K-10，審查 M3）：維度來源欄位「值有沒有變」和事實鎖同一把尺。
    /// 佔用維度目前只能是參照欄位，文字、日期、下拉、小數在這一層一起驗，將來開放別的型別時不會退回原文比較。
    /// </summary>
    [Theory]
    [InlineData("\"急件\"", "\"\\u6025\\u4ef6\"", true)]
    [InlineData("\"A&B\"", "\"A\\u0026B\"", true)]
    [InlineData("\"急件\"", "\"緊急\"", false)]
    [InlineData("10", "10.000", true)]
    [InlineData("10", "10.001", false)]
    [InlineData("\"opt_draft\"", "\"opt_draft\"", true)]
    [InlineData("\"opt_draft\"", "\"opt_done\"", false)]
    [InlineData("\"2026-12-05\"", "\"2026-12-05\"", true)]
    [InlineData("\"2026-12-05\"", "\"2026-12-06\"", false)]
    [InlineData("41", "41", true)]
    [InlineData("41", "42", false)]
    [InlineData("\"\"", null, true)]
    [InlineData("null", null, true)]
    [InlineData("null", "\"\"", true)]
    [InlineData("41", null, false)]
    [InlineData("null", "41", false)]
    public void AllocationSource_ChangedDimension_ComparesByValue(string before, string? after, bool same)
    {
        var field = new Field { Id = 1, Key = "f_1", Type = FieldType.Reference, Status = FieldStatus.Active, Config = new FieldConfig() };
        var saved = new Dictionary<string, JsonElement?> { ["f_1"] = J(before) };
        var written = new Dictionary<string, JsonElement?>();
        if (after is not null) written["f_1"] = J(after);
        AllocationSourceInUseStage.ChangedDimension([field], saved, written).Should().Be(same ? null : field);
        AllocationSourceInUseStage.ChangedDimension([field], written, saved).Should().Be(same ? null : field);
    }
}
