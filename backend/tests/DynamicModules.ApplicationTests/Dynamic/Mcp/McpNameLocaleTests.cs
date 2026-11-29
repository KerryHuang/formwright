using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.McpService.Tools.Read;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using MediatR;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>票 #121：MCP 的名稱解析沿請求語系的退回鏈（要求的語系 → 系統預設語系 → 繁中），不是只退回繁中。</summary>
public class McpNameLocaleTests
{
    private static readonly I18nText Name = new([KeyValuePair.Create("zh-TW", "訂單"), KeyValuePair.Create("en-US", "Orders")]);

    /// <summary>系統預設英文、呼叫語系 ja。</summary>
    private static McpToolCall Call() =>
        new(JsonDocument.Parse("{}").RootElement.Clone(), null!, new LocaleContext("ja", ["en-US", "zh-TW"]));

    private static string NameOf(McpToolOutcome outcome) =>
        JsonSerializer.SerializeToElement(outcome.Data, new JsonSerializerOptions(JsonSerializerDefaults.Web))[0].GetProperty("name").GetString()!;

    [Fact]
    public async Task ListReports_FallsBackToSystemDefault()
    {
        var sender = new StubSender(ServiceResult.Success(new[] { new ReportItem(1, Name, "admin", true, [], "order") }.AsEnumerable()));

        NameOf(await new ListReportsTool(sender).RunAsync(Call(), default)).Should().Be("Orders");
    }

    [Fact]
    public async Task ListModules_FallsBackToSystemDefault()
    {
        var sender = new StubSender(new List<MenuItem> { new("order", Name, null, null) });

        NameOf(await new ListModulesTool(sender).RunAsync(Call(), default)).Should().Be("Orders");
    }

    private sealed class StubSender(object response) : ISender
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken ct = default) => Task.FromResult((TResponse)response);
        public Task Send<TRequest>(TRequest request, CancellationToken ct = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
