using System.Text.Json;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 事件的 when 條件（設計 §4.3）對來源值是否成立：寫入觸發（EventStage）、補連動（CatchUpPlanner）、手動動作與排程（s2g4b 審查 B2）共用。
/// 沒有條件（缺省或 null）＝成立；其他不是物件的值（false、[]、字串、數字）或解析不了＝不成立（fail closed，不執行，複審 C1）。
/// </summary>
public class EventWhen(IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time)
{
    public async Task<bool> HoldsAsync(EventDefinition definition, Module module, IReadOnlyDictionary<string, JsonElement?> values, CancellationToken ct)
    {
        if (definition.When is not { } when || when.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        if (when.ValueKind != JsonValueKind.Object) return false;
        var parsed = ConditionParser.Parse(when, module, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
        return parsed.Node is not null && ConditionEvaluator.Evaluate(parsed.Node, values, registry, time.Today);
    }
}
