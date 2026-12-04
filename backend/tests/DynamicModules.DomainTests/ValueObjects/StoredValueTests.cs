using System.Text.Json;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.DomainTests.ValueObjects;

public class StoredValueTests
{
    [Theory]
    [InlineData("null", true)]
    [InlineData("\"\"", true)]
    [InlineData("\"   \"", true)]
    [InlineData("[]", true)]
    [InlineData("\"a\"", false)]
    [InlineData("[1]", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("true", false)]
    [InlineData("{}", false)]
    public void IsEmpty_ByValueKind(string json, bool expected) =>
        StoredValue.IsEmpty(JsonDocument.Parse(json).RootElement).Should().Be(expected);

    [Fact]
    public void IsEmpty_Undefined_IsEmpty() => StoredValue.IsEmpty(default).Should().BeTrue();
}
