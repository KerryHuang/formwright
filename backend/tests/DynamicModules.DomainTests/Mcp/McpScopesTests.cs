using DynamicModules.Domain.Mcp;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Mcp;

public class McpScopesTests
{
    [Fact]
    public void All_SixInFixedOrder() =>
        McpScopes.All.Should().Equal("business.read", "business.write", "design.read", "design.write", "ops.read", "ops.act");

    /// <summary>mcp3a（T-07）：業務範圍一律可建；設計讀取只在呼叫端算出可以時加上；設計寫入與維運範圍還沒有工具，不給建。</summary>
    [Fact]
    public void Issuable_DependsOnDesignRead()
    {
        McpScopes.Issuable(designRead: false).Should().Equal("business.read", "business.write");
        McpScopes.Issuable(designRead: true).Should().Equal("business.read", "business.write", "design.read");
    }

    [Fact]
    public void DefaultChecked_ReadOnly_SubsetOfIssuable()
    {
        McpScopes.DefaultChecked.Should().Equal("business.read");
        McpScopes.Issuable(designRead: false).Should().Contain(McpScopes.DefaultChecked);
    }

    [Fact]
    public void Requires_OnlyBusinessWriteNeedsBusinessRead()
    {
        McpScopes.Requires.Should().HaveCount(1).And.ContainKey("business.write").WhoseValue.Should().Be("business.read");
        McpScopes.MissingRequired(["business.write"]).Should().Equal("business.read");
        McpScopes.MissingRequired(["business.read", "business.write"]).Should().BeEmpty();
        McpScopes.MissingRequired(["business.read"]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("business.read,unknown")]
    [InlineData("")]
    [InlineData("business.read,,design.read")]
    [InlineData("Business.Read")]
    public void TryParse_UnknownOrEmpty_False(string csv) => McpScopes.TryParse(csv, out _).Should().BeFalse();

    [Fact]
    public void TryParse_DedupesAndOrdersByAll()
    {
        McpScopes.TryParse("design.read,business.read,design.read", out var scopes).Should().BeTrue();
        scopes.Should().Equal("business.read", "design.read");
    }

    [Fact]
    public void Join_RoundTrips()
    {
        var csv = McpScopes.Join(["ops.read", "business.read"]);
        csv.Should().Be("business.read,ops.read");
        McpScopes.TryParse(csv, out var back).Should().BeTrue();
        back.Should().Equal("business.read", "ops.read");
    }
}
