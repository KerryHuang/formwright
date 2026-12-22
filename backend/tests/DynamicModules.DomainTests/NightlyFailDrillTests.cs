using Xunit;

namespace DynamicModules.DomainTests;

public class NightlyFailDrillTests
{
    [Fact]
    public void AlwaysFails() => Assert.Fail("夜間失敗演練，不進 main");
}
