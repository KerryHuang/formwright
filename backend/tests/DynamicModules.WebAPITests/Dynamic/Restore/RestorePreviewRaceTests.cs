using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.ExceptionServices;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>
/// 還原預覽分好幾次查詢讀出來，中途批次被清除或還原時要回 409，不能把剩下的當成完整的一批（#597 第二輪）。
/// 交錯點用替換過的 repository 固定：指定的那一次讀取完成後，先做完別人的操作才往下走。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class RestorePreviewRaceTests : IDisposable
{
    private readonly Hook _hook = new();
    private readonly TestApp _app;
    private readonly RestoreRig _rig;

    public RestorePreviewRaceTests()
    {
        _app = new TestApp { ExtraServices = s => { Wrap<IRecordDeleteBatchRepository>(s); Wrap<IRecordRepository>(s); } };
        _rig = new RestoreRig(_app);
    }

    public void Dispose() => _app.Dispose();

    private void Wrap<T>(IServiceCollection services) where T : class
    {
        var original = services.Last(d => d.ServiceType == typeof(T));
        services.Remove(original);
        services.AddScoped(sp => HookProxy<T>.Wrap((T)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), _hook));
    }

    /// <summary>真的跑一次到期清除，不是直接刪資料列。</summary>
    private async Task PurgeAsync()
    {
        _app.Time.Advance(TimeSpan.FromDays(31));
        var runner = SchedulerTestKit.Runner(_app, _app.Time, _app.Services.GetServices<IScheduledJob>().Where(j => j.Key == "record.purgedeleted"));
        await runner.EnsureJobsAsync(CancellationToken.None);
        await SchedulerTestKit.Update(_app, "record.purgedeleted", j => j.NextDueUtc = _app.Time.GetUtcNow().UtcDateTime.AddMinutes(-1));
        await runner.TickAsync(CancellationToken.None);
        (await SchedulerTestKit.Row(_app, "record.purgedeleted")).LastStatus.Should().Be(ScheduledJobStatus.Succeeded, "{0}", ServerErrors(_app));
    }

    /// <summary>表頭＋兩列明細，已刪除。</summary>
    private async Task<(RestoreRig.Mod Line, long Head)> DeletedDocAsync()
    {
        var (head, line) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        await _rig.RefAsync(line, head, detail: true);
        await _rig.OpenAsync(line, head);
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{head.Key}/records", new
        {
            values = new Dictionary<string, object> { [head.Title] = "單" },
            details = new Dictionary<string, object[]>
            {
                [line.Key] = [new { values = new Dictionary<string, object> { [line.Title] = "列一" } }, new { values = new Dictionary<string, object> { [line.Title] = "列二" } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        await _rig.DeleteAsync(id);
        return (line, id);
    }

    [Theory]
    [InlineData(nameof(IRecordDeleteBatchRepository.ListMembersAsync), "purge", "RestoreIncomplete")]   // 成員讀完、值還沒讀
    [InlineData(nameof(IRecordRepository.ListInScopeAsync), "purge", "RestoreIncomplete")]              // 表頭的值讀完、明細的值還沒讀
    [InlineData(nameof(IRecordRepository.ListInScopeAsync), "restore", "RestoreAlready")]
    public async Task 預覽讀到一半批次變了_409(string after, string change, string code)
    {
        var (_, head) = await DeletedDocAsync();
        var batch = _rig.Batch(head);
        _hook.After(after, () => change == "purge" ? PurgeAsync() : _rig.RestoreOkAsync(head));

        var res = await _rig.Admin.GetAsync($"{Base}/deleted-batches/{batch.Id}");

        _hook.Ran.Should().BeTrue("有走到交錯的時點");
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be(code);
    }

    /// <summary>看不到明細的讀者拿到的筆數本來就比較少：不能當成批次變了。</summary>
    [Fact]
    public async Task 明細看不到的讀者_照常200()
    {
        var (line, head) = await DeletedDocAsync();
        _rig.Change(db => db.Set<Domain.Entities.Dynamic.Module>().Single(m => m.Key == line.Key).Status = ModuleStatus.Draft);

        var res = await _rig.Admin.GetAsync($"{Base}/deleted-batches/{_rig.Batch(head).Id}");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("record").GetProperty("details").EnumerateObject().Should().BeEmpty();
    }

    public sealed class Hook
    {
        private (string Method, Func<Task> Action)? _next;
        public void After(string method, Func<Task> action) => _next = (method, action);
        public bool Ran => _next is null;

        public Func<Task>? Take(string method)
        {
            if (_next is not { } next || next.Method != method) return null;
            _next = null;   // 先清掉：動作自己也會用到同一個 repository
            return next.Action;
        }
    }

    /// <summary>指定的方法完成後先跑一次動作再回傳，其餘原樣轉呼叫。</summary>
    public class HookProxy<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private Hook _hook = null!;

        public static T Wrap(T inner, Hook hook)
        {
            var proxy = Create<T, HookProxy<T>>();
            var self = (HookProxy<T>)(object)proxy;
            (self._inner, self._hook) = (inner, hook);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(_inner, args); }
            catch (TargetInvocationException e) when (e.InnerException is not null) { ExceptionDispatchInfo.Throw(e.InnerException); throw; }
            if (result is Task read && _hook.Take(method.Name) is { } action)
            {
                read.GetAwaiter().GetResult();
                Task.Run(action).GetAwaiter().GetResult();
            }
            return result;
        }
    }
}
