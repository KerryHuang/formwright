using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.RecordService.Deleted;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>主批次還原提交之後，組「沒接回」的說明時出例外：只少一筆說明，不能變成整個請求失敗、後面的參照也不接回。</summary>
[Trait("Category", "Postgres")]
public sealed class RestoreRelinkFaultTests : IDisposable
{
    private readonly Fault _fault = new();
    private readonly TestApp _app;
    private readonly RestoreRig _rig;

    public RestoreRelinkFaultTests()
    {
        _app = new TestApp
        {
            ExtraServices = s =>
            {
                var original = s.Last(d => d.ServiceType == typeof(IRecordDeleteBatchRepository));
                s.Remove(original);
                s.AddScoped(sp => FaultProxy.Wrap((IRecordDeleteBatchRepository)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), _fault));
            }
        };
        _rig = new RestoreRig(_app);
    }

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task 說明沒接回的原因時出例外_算進看不到的筆數_後面的照常接回()
    {
        var (project, item) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        await _rig.OpenAsync(project, item);
        var (p, other) = (await _rig.AddAsync(project, "專案"), await _rig.AddAsync(project, "別的專案"));
        var broken = await _rig.AddAsync(item, "說明會失敗", (by.Key, p));
        var changed = await _rig.AddAsync(item, "改掉了", (by.Key, p));
        var kept = await _rig.AddAsync(item, "仍空", (by.Key, p));
        await _rig.DeleteAsync(p);
        foreach (var id in new[] { broken, changed }) await _rig.SetAsync(id, (by.Key, other));
        _rig.Batch(p).ClearedRefs.Select(c => c.RecordId).Should().Equal([broken, changed, kept], "會失敗的排在最前面");
        _fault.RecordId = broken;

        var res = await _rig.RestoreOkAsync(p);

        _fault.Hits.Should().Be(1);
        res.GetProperty("skippedRelinks").EnumerateArray().Select(s => s.GetProperty("recordId").GetInt64()).Should().Equal(changed);
        res.GetProperty("hiddenSkipped").GetInt32().Should().Be(1);
        RestoreRig.Value(await _rig.GetAsync(kept), by.Key)!.Value.GetInt64().Should().Be(p, "後面的照常接回");
        _app.Logs.Records.Should().Contain(l => l.Level == LogLevel.Warning && l.Exception != null && l.Exception.Message == Fault.Text);
    }

    /// <summary>主批次提交後使用者斷線（請求的權杖取消）：剩下的照常接回，不然已經還原過的批次再也接不回（#597）。</summary>
    [Fact]
    public async Task 主批次提交後斷線_剩下的照常接回()
    {
        var (project, item) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        await _rig.OpenAsync(project, item);
        var (p, other) = (await _rig.AddAsync(project, "專案"), await _rig.AddAsync(project, "別的專案"));
        var changed = await _rig.AddAsync(item, "改掉了", (by.Key, p));
        var kept = await _rig.AddAsync(item, "仍空", (by.Key, p));
        await _rig.DeleteAsync(p);
        await _rig.SetAsync(changed, (by.Key, other));
        var batch = _rig.Batch(p);
        batch.ClearedRefs.Select(c => c.RecordId).Should().Equal([changed, kept], "斷線發生在第一筆，第二筆還沒接");
        using var request = new CancellationTokenSource();
        _fault.OnRead = (changed, request.Cancel);

        using var scope = _app.Services.CreateScope();
        using var acting = ActingScope.Begin("admin");
        var result = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new RestoreDeletedBatchRequest(batch.Id, batch.RowVersion), request.Token);

        request.IsCancellationRequested.Should().BeTrue("有走到斷線的時點");
        result.IsSuccess.Should().BeTrue();
        RestoreRig.Value(await _rig.GetAsync(kept), by.Key)!.Value.GetInt64().Should().Be(p);
        RestoreRig.Value(await _rig.GetAsync(changed), by.Key)!.Value.GetInt64().Should().Be(other);
    }

    public sealed class Fault
    {
        public const string Text = "測試用：讀取失敗";
        public long? RecordId { get; set; }
        public int Hits { get; set; }

        /// <summary>讀到這一筆時先執行一次動作，再照常讀。</summary>
        public (long RecordId, Action Action)? OnRead { get; set; }
    }

    /// <summary>只讀指定那一筆時拋例外，其餘原樣轉呼叫。</summary>
    public class FaultProxy : DispatchProxy
    {
        private IRecordDeleteBatchRepository _inner = null!;
        private Fault _fault = null!;

        public static IRecordDeleteBatchRepository Wrap(IRecordDeleteBatchRepository inner, Fault fault)
        {
            var proxy = Create<IRecordDeleteBatchRepository, FaultProxy>();
            var self = (FaultProxy)(object)proxy;
            (self._inner, self._fault) = (inner, fault);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IRecordDeleteBatchRepository.ListAnyAsync) && args![0] is IReadOnlyCollection<long> ids
                && _fault.RecordId is { } target && ids.SequenceEqual([target]))
            {
                _fault.Hits++;
                return Task.FromException<List<Record>>(new InvalidOperationException(Fault.Text));
            }
            if (method.Name == nameof(IRecordDeleteBatchRepository.ListAnyAsync) && _fault.OnRead is { } hook && ((IReadOnlyCollection<long>)args![0]!).SequenceEqual([hook.RecordId]))
            {
                _fault.OnRead = null;
                hook.Action();
            }
            try { return method.Invoke(_inner, args); }
            catch (TargetInvocationException e) when (e.InnerException is not null) { ExceptionDispatchInfo.Throw(e.InnerException); throw; }
        }
    }
}
