using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>EffectReferences 收齊格式 17 新鍵的欄位依賴（修正輪 1 必修 2）：from.via、eachWhere、ofRecord；$row 不引用欄位。</summary>
public class EffectReferencesTests
{
    [Fact]
    public void Of_CollectsViaEachWhereOfRecordFields()
    {
        var e = new ModuleEvent
        {
            Key = "e",
            Definition = new EventDefinition(new EventTrigger("transition", null, 1, null), null,
            [
                new EventEffect("c", "create", "dst", "src-line", null,
                    [new EventSet(10, new EventFrom("header", 21, ViaFieldId: 20), null, null, false),
                     new EventSet(11, new EventFrom("line", 0, Row: true), null, null, false)],
                    null, null, null, null,
                    EachWhere: [new EventEachWhere(30, 31, [1]), new EventEachWhere(null, 32, [2])]),
                // ofRecord 只能用在 reverse 效果（EventValidator）
                new EventEffect("r", "reverse", "dst", null, null, null, "e", "c", null, null, OfRecordFieldId: 40)
            ])
        };

        var refs = EffectReferences.Of(e, "src");

        refs.FieldIds.Should().Contain([10, 11, 20, 21, 30, 31, 32, 40]);
        refs.FieldIds.Should().NotContain(0);
    }
}
