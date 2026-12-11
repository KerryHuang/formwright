using System.Reflection;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>檢查訊息揭露的欄位可見性（#507）：明細或子表的父明細解析不到表頭時要 fail closed，不能退回明細自己的欄位權限。</summary>
public class CheckEvaluatorHiddenFieldsTests
{
    private static Module Detail(long id, string key, string? parentKey) => new()
    {
        Id = id, Key = key, ProgramCode = "DYN00008",
        Blocks = [new Block { Fields = [new Field
        {
            Id = id * 10, Key = $"f_{id * 10}", Type = FieldType.Reference, Status = FieldStatus.Active,
            Config = new FieldConfig
            {
                RefTarget = parentKey is null ? null : new ReferenceTarget(ReferenceTarget.ModuleKind, parentKey), Relation = ReferenceRelation.Detail
            }
        }] }]
    };

    // 私有方法（不為測試擴大公開介面）；這兩條路徑在查任何權限前就要回 null，權限相依都不該被用到
    private static async Task<IReadOnlySet<long>?> HiddenAsync(Module module, IModuleRepository? modules = null)
    {
        var evaluator = new CheckEvaluator(null!, modules!, null!, null!, null!, null!, null!, null!);
        var method = typeof(CheckEvaluator).GetMethod("HiddenFieldsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return await (Task<IReadOnlySet<long>?>)method.Invoke(evaluator, [module, CancellationToken.None])!;
    }

    [Fact]
    public async Task Detail_without_resolvable_header_is_treated_as_all_hidden() =>
        (await HiddenAsync(Detail(2, "l", null))).Should().BeNull();

    [Fact]
    public async Task Subtable_whose_parent_detail_lacks_a_header_is_treated_as_all_hidden()
    {
        var modules = DispatchProxy.Create<IModuleRepository, Modules>();
        ((Modules)(object)modules).ByKey["l"] = Detail(2, "l", null);

        (await HiddenAsync(Detail(3, "s", "l"), modules)).Should().BeNull();
    }

    public class Modules : DispatchProxy
    {
        public Dictionary<string, Module> ByKey = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IModuleRepository.GetByKeyAsync)
                ? Task.FromResult(ByKey.GetValueOrDefault((string)args![0]!))
                : throw new NotSupportedException(targetMethod.Name);
    }
}
