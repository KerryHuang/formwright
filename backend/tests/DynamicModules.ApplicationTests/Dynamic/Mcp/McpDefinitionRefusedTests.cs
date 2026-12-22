using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.McpService.Design;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.McpService.Tools.Read;
using DynamicModules.Application.Dynamic.McpService.Tools.Write;
using FluentAssertions;
using MediatR;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>
/// #275 審查 M1：沒試算成的定義（權限不足或其他失敗）不得往下送驗證或建立。試算和後面的請求各查一次權限，中間可能剛好被授權，
/// 所以假的 ISender 只有試算回失敗、其他一律成功：工具若還送出定義，結果就會是成功。
/// </summary>
public class McpDefinitionRefusedTests
{
    public static TheoryData<string> Refusals => new() { "forbidden", "conflict" };

    private static ServiceResult Refusal(string kind) =>
        kind == "forbidden" ? ServiceResult.Forbidden() : ServiceResult.Conflict(MessageRef.Literal("試算失敗"), "probeFailed");

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Preview_ProbeRefused_ReturnsRefusal_NeverSendsDefinition(string kind)
    {
        var refusal = Refusal(kind);
        var sender = new ProbeRefusingSender(refusal);

        var outcome = await new PreviewModuleDefinitionTool(sender).RunAsync(Call(), CancellationToken.None);

        outcome.Failure.Should().BeSameAs(refusal);
        sender.Sent.Should().ContainSingle().Which.Should().BeOfType<McpDefinitionProbeRequest>();
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Create_ProbeRefused_EnvelopeCarriesRefusal_HandlerDoesNotExecute(string kind)
    {
        var refusal = Refusal(kind);
        var sender = new ProbeRefusingSender(refusal);

        await new CreateModulesFromDefinitionTool(sender).RunAsync(Call(), CancellationToken.None);

        var envelope = sender.Sent.OfType<McpDesignChangeRequest>().Should().ContainSingle().Subject;
        envelope.Refused.Should().BeSameAs(refusal);
        // 拒絕結果不進請求雜湊（冪等雜湊用序列化結果）：同 key 重送才回放得到
        JsonSerializer.Serialize(envelope).Should().Be(JsonSerializer.Serialize(envelope with { Refused = null }));

        var command = new RecordingCommand(envelope.Tool);
        var handler = new McpDesignChangeHandler(new TestRequestChannel { Channel = RequestChannel.Mcp }, [command], null!, null!);
        (await handler.Handle(envelope, CancellationToken.None)).Should().BeSameAs(refusal);
        command.Executed.Should().BeFalse();
    }

    private static McpToolCall Call() => new(JsonSerializer.SerializeToElement(new
    {
        idempotencyKey = "k-refused-definition",
        definition = new
        {
            modules = new object[]
            {
                new
                {
                    code = "equip", key = "ai-equip", name = "設備", titleField = "name", rules = Array.Empty<object>(), views = Array.Empty<object>(),
                    blocks = new[] { new { code = "main", label = "基本資料", collapsed = false, fields = new[] { new { code = "name", type = "text", label = "設備名稱" } } } },
                },
            },
        },
    }), null!, null!);

    private sealed class ProbeRefusingSender(ServiceResult refusal) : ISender
    {
        public List<object> Sent { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Sent.Add(request);
            return Task.FromResult((TResponse)(object)(request is McpDefinitionProbeRequest ? refusal : ServiceResult.Success(new { })));
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingCommand(string tool) : IMcpDesignCommand
    {
        public string Tool => tool;
        public bool Executed { get; private set; }

        public Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
        {
            Executed = true;
            return Task.FromResult(ServiceResult.Success());
        }
    }
}
