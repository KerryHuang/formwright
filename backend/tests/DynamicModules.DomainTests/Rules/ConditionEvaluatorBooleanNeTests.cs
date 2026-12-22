using System.Text.Json;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using static DynamicModules.DomainTests.FieldTypes.HandlerTestKit;

namespace DynamicModules.DomainTests.Rules;

/// <summary>
/// 審查建議 5：布林欄位 ne true 的記憶體判斷——否與沒填都成立、是不成立。
/// 清單 SQL（DynamicQueryBuilder 的 NOT IN 子查詢）同一份語意由 WebAPITests 的 InventorySignReceiptTests 驗（出廠檢視「簽收單未回收」）。
/// </summary>
public class ConditionEvaluatorBooleanNeTests
{
    private static readonly FieldTypeRegistry Registry = FieldTypeRegistry.CreateDefault();

    private static readonly Module Mod = new()
    {
        Blocks = [new Block { Fields = [new Field { Id = 1, Key = "f_1", Type = FieldType.Boolean, Status = FieldStatus.Active, Config = new FieldConfig { IsFilterable = true } }] }]
    };

    [Theory]
    [InlineData("false", true)]
    [InlineData("null", true)]
    [InlineData(null, true)]
    [InlineData("true", false)]
    public void Ne_true_holds_for_false_and_blank(string? stored, bool expected)
    {
        var parsed = ConditionParser.Parse(J("""{ "field": 1, "op": "ne", "value": true }"""), Mod, Registry, ConditionUsage.ListFilter, new HashSet<string>());
        parsed.Error.Should().BeNull();
        var values = new Dictionary<string, JsonElement?>();
        if (stored is not null) values["f_1"] = JsonDocument.Parse(stored).RootElement.Clone();
        ConditionEvaluator.Evaluate(parsed.Node!, values, Registry, new DateOnly(2026, 12, 22)).Should().Be(expected);
    }
}
