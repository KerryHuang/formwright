using System.Net;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// T-PL17（s3b 設計 D-06）：鎖定與寫入同時送，兩者之一先完成、另一個看到結果——不會「鎖定成功、又在鎖定期間多一筆記錄」。
/// 每一輪同時送「鎖定到 D」與「新增 D 的草稿單據」；草稿是未完成記錄，所以兩個不可能都成功。PostgreSQL 用無鎖模式（不靠全域寫入序列化，
/// 只靠鎖定組的列鎖）；SQLite 單一寫入者。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockConcurrencyTests
{
    private const int Rounds = 20;

    [Fact]
    public async Task TPL17_LockAndWriteRace_NeverBothSucceed()
    {
        using var app = new TestApp { WithoutWriteSerialization = true };
        var rig = new PeriodLockRig(app);
        var d = await rig.SetupAsync();
        var writer = app.AsUser("admin");
        var day = new DateOnly(2020, 1, 1);
        await rig.LockAsync(d, Iso(day));

        var (locked, created) = (0, 0);
        for (var i = 0; i < Rounds; i++)
        {
            day = day.AddDays(1);
            var lockTask = rig.ThroughAsync(d, Iso(day));
            var createTask = PeriodLockRig.CreateAsAsync(writer, d, Iso(day));
            var results = await Task.WhenAll(lockTask, createTask);
            var (lockRes, createRes) = (results[0], results[1]);
            var lockOk = lockRes.StatusCode == HttpStatusCode.OK;
            var createOk = createRes.StatusCode == HttpStatusCode.Created;
            (lockOk && createOk).Should().BeFalse($"第 {i + 1} 輪鎖定與新增不能都成功：{await lockRes.Content.ReadAsStringAsync()} / {await createRes.Content.ReadAsStringAsync()}");
            lockRes.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Conflict], await lockRes.Content.ReadAsStringAsync() + ServerErrors(app));
            createRes.StatusCode.Should().BeOneOf([HttpStatusCode.Created, HttpStatusCode.BadRequest, HttpStatusCode.Conflict],
                await createRes.Content.ReadAsStringAsync() + ServerErrors(app));
            if (lockOk) locked++;
            if (createOk)
            {
                created++;
                // 新增先完成：鎖定被未完成記錄擋下；把它過帳後再鎖，下一輪從這一天開始
                var id = (await JsonOf(createRes)).GetProperty("id").GetInt64();
                (await rig.SetAsync(id, new() { [d.Status] = $"opt_{d.Posted}" })).StatusCode.Should().Be(HttpStatusCode.OK);
                await rig.LockAsync(d, Iso(day));
            }
        }

        // 每一天的單據都在鎖定之前提交且已過帳；沒有任何草稿落在鎖定期間
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var moduleId = db.Set<Module>().Single(m => m.Key == d.Key).Id;
        var drafts = db.Set<Record>().Where(r => r.ModuleId == moduleId && !r.DeleteFlag).AsEnumerable()
            .Count(r => r.ValuesJson.Contains($"opt_{d.Draft}"));
        drafts.Should().Be(0);
        (locked + created).Should().BeGreaterThanOrEqualTo(Rounds);
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");
}
