using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>檢查訊息揭露的欄位可見性（#507）：明細模組解析不到表頭時要 fail closed，不能退回明細自己的欄位權限。</summary>
public class CheckEvaluatorHiddenFieldsTests
{
    [Fact]
    public async Task Detail_without_resolvable_header_is_treated_as_all_hidden()
    {
        var line = new Module
        {
            Id = 2, Key = "l", ProgramCode = "DYN00008",
            Blocks = [new Block { Fields = [new Field
            {
                Id = 20, Key = "f_20", Type = FieldType.Reference, Status = FieldStatus.Active,
                Config = new FieldConfig { RefTarget = null, Relation = ReferenceRelation.Detail }
            }] }]
        };
        // 這條路徑在查任何權限前就要回 null；相依都不該被用到
        var evaluator = new CheckEvaluator(null!, null!, null!, null!, null!, null!, null!, null!);

        (await evaluator.HiddenFieldsAsync(line, CancellationToken.None)).Should().BeNull();
    }
}
