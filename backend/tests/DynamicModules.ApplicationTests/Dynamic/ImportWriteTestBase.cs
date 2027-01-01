using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.ImportService.Commands.ImportRecords;
using DynamicModules.Application.Dynamic.ImportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>匯入走同一套寫入請求（im1 設計 §4、§5）的共用工具；每個請求自己一個 DI scope，和正式環境一致。</summary>
public abstract class ImportWriteTestBase : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    protected static byte[] Csv(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");

    protected static string Dump(ServiceResult r) =>
        $"{r.Message} [{r.Code}] " + string.Join("; ", r.Errors.Select(e => $"{e.Key}={string.Join("/", e.Value)}"));

    /// <summary>失敗的請求回滾後，測試共用的 DbContext 還追蹤著失敗時的狀態；正式環境每個請求自己一個 scope。</summary>
    protected async Task<ServiceResult> Run(IRequest<ServiceResult> request)
    {
        var result = await Send(request);
        if (!result.IsSuccess) Db.Context.ChangeTracker.Clear();
        return result;
    }

    protected Task<ServiceResult> Import(string module, params string[] lines) => Run(new ImportRecordsRequest(module, Csv(lines)));

    protected async Task<ImportResultResponse> MustImport(string module, params string[] lines)
    {
        var r = await Import(module, lines);
        r.IsSuccess.Should().BeTrue(Dump(r));
        return (ImportResultResponse)r.Data!;
    }

    protected async Task<ImportPreviewResponse> Preview(string module, params string[] lines)
    {
        var r = await Run(new PreviewImportRequest(module, Csv(lines)));
        r.IsSuccess.Should().BeTrue(Dump(r));
        return (ImportPreviewResponse)r.Data!;
    }

    protected List<Record> Records(string module)
    {
        var id = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == module).Id;
        return [.. Db.Context.Set<Record>().AsNoTracking().Where(r => r.ModuleId == id && !r.DeleteFlag).OrderBy(r => r.Id)];
    }

    protected static string? Value(Record r, long field) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.ValuesJson)!.TryGetValue(K(field), out var v) ? v.ToString() : null;

    protected async Task<long> Title(string module) => (await Detail(module)).TitleFieldId!.Value;

    protected async Task AddEvent(EventInput input)
    {
        var r = await Run(new CreateEventRequest(input));
        r.IsCreated.Should().BeTrue(Dump(r));
    }

    protected static EventTrigger OnCreate => new("create", null, null, null);

    /// <summary>同品項、同倉庫的數量合計不可為負（或自訂上下限）；<paramref name="severity"/> 為 warn 時只是警告。</summary>
    protected async Task AddCheck(string key, string module, List<long> groupBy, long sum, string op, decimal limit, string message, string? severity = null)
    {
        var def = new CheckDefinition(groupBy, "sum", sum, null, new CheckAssert(op, new CheckLimit(limit, null, null)), Text(message)) { Severity = severity };
        var r = await Run(new CreateCheckRequest(new CheckInput(key, Text(key), module, true, def)));
        r.IsCreated.Should().BeTrue(Dump(r));
    }

    protected static object? Param(ServiceResult r, string name) => r.Params?.GetType().GetProperty(name)?.GetValue(r.Params);
}
