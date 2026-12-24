using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 複審 r3 新必修 2：報表專用的「是其中之一（含下級）」（inTree）不能經事件條件進積木包。
/// 共用的條件轉換（<c>AppEffectsCodec.ImportCondition</c>）一律拒絕，不看欄位型別；部門參照這類身分欄位另外算指定了具體對象。純函式。
/// </summary>
public class AppConditionInTreeTests
{
    private static readonly AppReportCodec.Lookups Lookups = new(
        code => code == "m" ? "mod-m" : null,
        name => name switch { "m.dept" => 11, "m.title" => 12, _ => null },
        _ => null,
        name => name switch { "m.dept" => FieldType.Reference, "m.title" => FieldType.Text, _ => null });

    private static AppEvent Event(string field) => new(
        "e1", new I18nText([KeyValuePair.Create("zh-TW", "e1")]), true, "m", new AppEventTrigger("create", null, null, null),
        JsonDocument.Parse($$"""{ "all": [ { "field": "{{field}}", "op": "inTree", "value": ["7"] } ] }""").RootElement.Clone(), []);

    [Theory]
    [InlineData("m.dept", true)]
    [InlineData("m.title", false)]
    public void EventCondition_InTree_Rejected(string field, bool identity)
    {
        var (_, errors) = AppEffectsCodec.ToInput(Event(field), Lookups);
        errors.Should().Contain(AppEffectsCodec.InTreeMessage);
        if (identity) errors.Should().Contain(AppEffectsCodec.ConcreteRecordMessage);
    }

    /// <summary>
    /// 參照欄位和同一筆的另一個參照欄位比（fieldRef）沒有指定具體記錄，匯入、匯出都收，來回不變（s4p3 第二輪審查 N1）；寫死記錄 Id 照舊兩邊都拒絕。
    /// </summary>
    [Theory]
    [InlineData("""{ "field": "m.dept", "op": "eq", "value": { "fieldRef": "m.other" } }""", """{ "field": 11, "op": "eq", "value": { "fieldRef": 13 } }""", true)]
    [InlineData("""{ "field": "m.dept", "op": "eq", "value": 7 }""", """{ "field": 11, "op": "eq", "value": 7 }""", false)]
    public void Reference_condition_accepts_field_ref_but_not_a_concrete_record(string packaged, string stored, bool accepted)
    {
        var lookups = new AppReportCodec.Lookups(_ => "mod-m", name => name == "m.dept" ? 11 : name == "m.other" ? 13 : null, _ => null, _ => FieldType.Reference);
        var names = new AppReportCodec.Names(_ => "m", id => id == 11 ? "m.dept" : id == 13 ? "m.other" : null, (_, _) => null, _ => false, _ => FieldType.Reference);
        var trigger = new AppEventTrigger("create", null, null, null);
        var title = new I18nText([KeyValuePair.Create("zh-TW", "e1")]);
        var (input, importErrors) = AppEffectsCodec.ToInput(new AppEvent("e1", title, true, "m", trigger, JsonDocument.Parse(packaged).RootElement, []), lookups);
        var source = new Module { Id = 1, Key = "mod-m" };
        var (exported, exportErrors) = AppEffectsCodec.ToPackage(new ModuleEvent
        {
            Key = "e1", NameI18n = title, SourceModuleId = 1, Definition = new EventDefinition(new EventTrigger("create", null, null, null), JsonDocument.Parse(stored).RootElement, [])
        }, source, _ => "m", names);
        (importErrors.Count == 0, exportErrors.Count == 0).Should().Be((accepted, accepted));
        if (!accepted) return;
        JsonNode.DeepEquals(JsonNode.Parse(input!.Definition.When!.Value.GetRawText()), JsonNode.Parse(stored)).Should().BeTrue();
        JsonNode.DeepEquals(JsonNode.Parse(exported!.When!.Value.GetRawText()), JsonNode.Parse(packaged)).Should().BeTrue();
    }
}
