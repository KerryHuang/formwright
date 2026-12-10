using System.Text.Json;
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
}
