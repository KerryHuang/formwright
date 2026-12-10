using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>AI 服務連接器展示列只在 Demo 站產生（mcp4 設計 §11.2；Demo 站的正向路徑在 WebAPI 的啟動產生測試）。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class DemoMcpConnectorTests(DemoGeneratedFixture demo)
{
    [Fact]
    public async Task CustomerInstall_GeneratingDemoData_AddsNoConnectorRows()
    {
        demo.Result.IsSuccess.Should().BeTrue();
        (await demo.Host.Services.GetRequiredService<IMcpTokenRepository>().ListAsync(null, CancellationToken.None)).Should().BeEmpty();
    }
}
