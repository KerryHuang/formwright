using System.Text.Json;
using DynamicModules.Application.Dynamic.FieldService.Data;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

public class FormulaResultTypeTests
{
    private static string[] Shared()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "shared", "formula-result-types.json")))
            dir = dir.Parent;
        var path = dir is null
            ? throw new FileNotFoundException("找不到 shared/formula-result-types.json")
            : Path.Combine(dir.FullName, "shared", "formula-result-types.json");
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))!;
    }

    [Fact]
    public void ResultTypes_MatchSharedList()
    {
        FieldRules.FormulaResultTypes.Should().Equal(Shared());
        Shared().Should().OnlyContain(t => FieldRules.IsFormulaResultType(t));
        FieldRules.IsFormulaResultType("text").Should().BeFalse();
        FieldRules.IsFormulaResultType(null).Should().BeFalse();
    }
}
