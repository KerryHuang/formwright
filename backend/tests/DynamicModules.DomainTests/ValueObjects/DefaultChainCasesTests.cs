using System.Text.Json;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.DomainTests.Localization;
using FluentAssertions;

namespace DynamicModules.DomainTests.ValueObjects;

/// <summary>讀 shared/default-chain-cases.json：帶值鏈取第一個有值來源的共用案例，前端 vitest 讀同一份。</summary>
public class DefaultChainCasesTests
{
    private static readonly JsonElement Doc = SharedFile.Load("default-chain-cases.json");

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Doc.GetProperty("cases").EnumerateArray()) data.Add(c.GetProperty("name").GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SharedCases(string name)
    {
        var c = Doc.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var candidates = c.GetProperty("candidates").EnumerateArray().Select(e => (JsonElement?)e.Clone()).ToList();
        var result = DefaultChain.Resolve(candidates);
        var expected = c.GetProperty("expected");
        if (expected.ValueKind == JsonValueKind.Null) result.Should().BeNull(name);
        else result!.Value.GetRawText().Should().Be(expected.GetRawText(), name);
    }
}
