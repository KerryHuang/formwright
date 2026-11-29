using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 已轉量排除取消類目標（pb1 設計 D-07；驗收 PB1-01、PB1-02、PB1-28 步驟 2）：目標模組狀態機的取消類狀態上的目標單據不佔量，
/// 草稿照樣佔量；表頭轉換的目標都取消後可以再轉，記錄頁也不再說已轉換。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionCancelledTests : ConversionTestBase
{
    /// <summary>目標模組的狀態：草稿（起始）、已取消（唯讀、取消類），草稿 ⇄ 已取消。</summary>
    private sealed record TargetFlow(long Status, long Draft, long Cancelled);

    private async Task<TargetFlow> TargetWorkflow(Chain c)
    {
        var status = await MustAdd(c.Dst, FieldType.Enum, label: "狀態");
        var draft = ((OptionResponse)(await Send(new AddOptionRequest(status.Id, Text("草稿"), null))).Data!).Id;
        var cancelled = ((OptionResponse)(await Send(new AddOptionRequest(status.Id, Text("已取消"), null))).Data!).Id;
        var saved = await Send(new SaveWorkflowRequest(c.Dst, new WorkflowInput(status.Id, draft,
            [new WorkflowState(draft), new WorkflowState(cancelled, ReadOnly: true, Cancelled: true)],
            [new WorkflowTransition(draft, cancelled, []), new WorkflowTransition(cancelled, draft, [])])));
        saved.IsSuccess.Should().BeTrue(Why(saved));
        return new TargetFlow(status.Id, draft, cancelled);
    }

    private static string Why(ServiceResult r) => r.Message + string.Join(";", r.Errors.Select(e => e.Key + ":" + e.Value[0]));

    private async Task<DynamicRecordResponse> Reload(long id) => (DynamicRecordResponse)(await Send(new GetRecordRequest(id))).Data!;

    private Task<ServiceResult> Convert(DynamicRecordResponse src, string key, params (long Line, decimal Qty)[] lines) =>
        Send(new ConvertRecordRequest(src.Id, key, null, null, lines.Length == 0 ? null : lines.Select(l => new ConvertLineInput(l.Line, l.Qty)).ToList()));

    private async Task<DynamicRecordResponse> ConvertOk(DynamicRecordResponse src, string key, params (long Line, decimal Qty)[] lines)
    {
        var r = await Convert(await Reload(src.Id), key, lines);
        r.IsCreated.Should().BeTrue(Why(r));
        return (DynamicRecordResponse)r.Data!;
    }

    private async Task SetState(TargetFlow f, long recordId, long option)
    {
        var target = await Reload(recordId);
        var r = await Send(new UpdateRecordRequest(recordId,
            new Dictionary<string, JsonElement?> { [K(f.Status)] = J($"\"{Opt(option)}\"") }, target.RowVersion));
        r.IsSuccess.Should().BeTrue(Why(r));
    }

    private async Task<ConversionAvailability> Availability(DynamicRecordResponse src, string key)
    {
        var r = await Send(new GetRecordConversionsRequest(src.Id));
        r.IsSuccess.Should().BeTrue(Why(r));
        return ((List<ConversionAvailability>)r.Data!).Single(a => a.Key == key);
    }

    private ConversionDefinition HeaderOnly(Chain c) => new([],
        new ConversionHeader(c.DstFrom, [new FillMapping(c.SrcTitle, c.DstTitle), new FillMapping(c.SrcMemo, c.DstMemo)]), null);

    [Fact]
    public async Task Converted_ExcludesCancelledTargets()
    {
        // PB1-01：採購 10、進貨 10 取消後剩餘 10
        var c = await BuildChain("cx");
        var f = await TargetWorkflow(c);
        await DefineOk(c, "cx-to");
        var (src, lines) = await NewSource(c, ("螺絲", 10, 5));
        var dst = await ConvertOk(src, "cx-to", (lines[0], 10));
        (await Availability(src, "cx-to")).Lines![0].Remaining.Should().Be(0);

        await SetState(f, dst.Id, f.Cancelled);
        var line = (await Availability(src, "cx-to")).Lines![0];
        (line.Converted, line.Remaining).Should().Be((0m, 10m));
        await ConvertOk(src, "cx-to", (lines[0], 10));
    }

    [Fact]
    public async Task Converted_DraftTargetStillCounts()
    {
        // PB1-02：草稿 8 佔量、再轉 3 回「轉換數量超過剩餘量」
        var c = await BuildChain("cy");
        await TargetWorkflow(c);
        await DefineOk(c, "cy-to");
        var (src, lines) = await NewSource(c, ("螺絲", 10, 5));
        await ConvertOk(src, "cy-to", (lines[0], 8));

        var line = (await Availability(src, "cy-to")).Lines![0];
        (line.Converted, line.Remaining).Should().Be((8m, 2m));
        var r = await Convert(await Reload(src.Id), "cy-to", (lines[0], 3));
        r.IsSuccess.Should().BeFalse();
        r.Errors["lines[0].quantity"][0].Should().Be(ConvertRecordHandler.OverRemaining);
    }

    [Fact]
    public async Task HeaderConversion_AllTargetsCancelled_CanReconvert()
    {
        // PB1-28 步驟 2
        var c = await BuildChain("ch");
        var f = await TargetWorkflow(c);
        await DefineOk(c, "ch-hdr", HeaderOnly(c));
        var (src, _) = await NewSource(c, ("螺絲", 10, 5));
        // 測試共用一個 DbContext：被擋的轉換會留下已追蹤的來源版本號，所以「草稿還在時被擋」只放在最後驗（記錄頁另有案例）
        var first = await ConvertOk(src, "ch-hdr");

        await SetState(f, first.Id, f.Cancelled);
        var second = await ConvertOk(src, "ch-hdr");
        second.Id.Should().NotBe(first.Id);
        (await Convert(await Reload(src.Id), "ch-hdr")).Message.Should().Be(ConvertRecordHandler.AlreadyConverted);
    }

    [Fact]
    public async Task RecordConversions_HeaderAllCancelled_Available()
    {
        var c = await BuildChain("cr");
        var f = await TargetWorkflow(c);
        await DefineOk(c, "cr-hdr", HeaderOnly(c));
        var (src, _) = await NewSource(c, ("螺絲", 10, 5));
        var first = await ConvertOk(src, "cr-hdr");
        var before = await Availability(src, "cr-hdr");
        before.Allowed.Should().BeFalse();
        before.Reason.Should().Be(ConvertRecordHandler.AlreadyConverted);
        before.Targets.Select(t => t.Id).Should().Equal(first.Id);

        await SetState(f, first.Id, f.Cancelled);
        var after = await Availability(src, "cr-hdr");
        after.Allowed.Should().BeTrue();
        after.Reason.Should().BeNull();
        after.Targets.Should().BeEmpty("已轉目標清單只列不在取消類的目標");
    }

    [Fact]
    public async Task ConvertedForLines_MatchesConvertedAsync()
    {
        var c = await BuildChain("cl");
        var f = await TargetWorkflow(c);
        await DefineOk(c, "cl-to");
        var (src, lines) = await NewSource(c, ("螺絲", 10, 5), ("螺帽", 6, 3), ("墊片", 4, 1));
        var (other, otherLines) = await NewSource(c, ("螺絲", 7, 5));
        await ConvertOk(src, "cl-to", (lines[0], 3), (lines[1], 2));
        var cancelled = await ConvertOk(src, "cl-to", (lines[0], 4));
        await ConvertOk(src, "cl-to", (lines[1], 1));
        await ConvertOk(other, "cl-to", (otherLines[0], 5));
        await SetState(f, cancelled.Id, f.Cancelled);

        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var ledger = sp.GetRequiredService<ConversionLedger>();
        var modules = sp.GetRequiredService<IModuleRepository>();
        var conversion = (await sp.GetRequiredService<IConversionRepository>().GetByKeyAsync("cl-to", default))!;
        var target = (await modules.GetByKeyAsync(c.Dst, includeChildren: true, default))!;
        var targetLine = (await modules.GetByKeyAsync(c.DstLine, includeChildren: true, default))!;

        var byHeader = await ledger.ConvertedAsync(conversion, target, targetLine, src.Id, default);
        byHeader.Should().BeEquivalentTo(new Dictionary<long, decimal> { [lines[0]] = 3, [lines[1]] = 3 });
        var byLines = await ledger.ConvertedForLinesAsync(conversion, target, targetLine, [lines[0], lines[1], lines[2], otherLines[0]], default);
        byLines.Should().BeEquivalentTo(new Dictionary<long, decimal> { [lines[0]] = 3, [lines[1]] = 3, [otherLines[0]] = 5 });
        (await ledger.ConvertedForLinesAsync(conversion, target, targetLine, [lines[1]], default))
            .Should().BeEquivalentTo(new Dictionary<long, decimal> { [lines[1]] = 3 }, "只取要的列");
        (await ledger.ActiveTargetsOfAsync(conversion, target, src.Id, default)).Should().HaveCount(2);
        (await ledger.TargetsOfAsync(conversion, src.Id, default)).Should().HaveCount(3, "TargetsOfAsync 保留給既有呼叫端，不排除取消類");
    }
}
