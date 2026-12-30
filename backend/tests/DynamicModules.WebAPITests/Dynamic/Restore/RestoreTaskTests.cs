using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>T-V29c（U-13）：還原時任務改回刪除當時的狀態。</summary>
[Trait("Category", "Postgres")]
public class RestoreTaskTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly RestoreRig _rig = new(app);

    private async Task<long> TaskAsync(string url, string title, string? status = null)
    {
        var res = await _rig.Admin.PostAsJsonAsync(url, new { title });
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        if (status is not null) await MoveAsync(id, status);
        return id;
    }

    private async Task MoveAsync(long id, string status)
    {
        var res = await _rig.Admin.PatchAsJsonAsync($"{Base}/tasks/{id}", new { status });
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    private Dictionary<string, TaskItemStatus> States(long recordId) => _rig.Query(db => db.Set<TaskItem>().AsNoTracking()
        .Where(t => t.RecordId == recordId).ToDictionary(t => t.Title, t => t.Status));

    [Fact]
    public async Task T_V29c_各回各的狀態_連做兩次結果相同()
    {
        var m = await _rig.ModuleAsync();
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲");
        var url = $"{Base}/records/{id}/tasks";
        await TaskAsync(url, "進行中", "inProgress");
        await TaskAsync(url, "待辦");
        await TaskAsync(url, "已完成", "done");
        await TaskAsync(url, "先前已取消", "cancelled");
        var parent = await TaskAsync(url, "父");
        await TaskAsync($"{Base}/tasks/{parent}/subtasks", "子");
        await MoveAsync(_rig.Query(db => db.Set<TaskItem>().Single(t => t.RecordId == id && t.Title == "子").Id), "inProgress");
        await MoveAsync(parent, "todo");
        var before = States(id);
        before["父"].Should().Be(TaskItemStatus.Todo);
        before["子"].Should().Be(TaskItemStatus.InProgress);

        for (var round = 0; round < 2; round++)
        {
            await _rig.DeleteAsync(id);
            States(id).Where(t => t.Key != "已完成").Should().OnlyContain(t => t.Value == TaskItemStatus.Cancelled);
            await _rig.RestoreOkAsync(id);
            States(id).Should().BeEquivalentTo(before, $"第 {round + 1} 次");
        }
        _rig.Query(db => db.Set<TaskComment>().Count(c => c.SystemEvent == TaskSystemEvents.RecordRestored && db.Set<TaskItem>().Any(t => t.Id == c.TaskId && t.RecordId == id))).Should().Be(8);
    }

    [Fact]
    public async Task T_V29c_刪除後被人改過狀態的不動()
    {
        var m = await _rig.ModuleAsync();
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲");
        var changed = await TaskAsync($"{Base}/records/{id}/tasks", "改過");
        await TaskAsync($"{Base}/records/{id}/tasks", "沒改過");
        await _rig.DeleteAsync(id);
        // 畫面上掛在已刪除記錄的任務仍開得起來；人改成待辦又取消，最後一次改狀態就不是系統的取消
        _rig.Change(db => db.Set<TaskComment>().Add(new TaskComment
        {
            TaskId = changed, Kind = TaskCommentKind.System, AuthorUserId = "admin", Body = "", SystemEvent = TaskSystemEvents.StatusChanged,
            SystemData = """{"from":"todo","to":"cancelled"}""", CreatedTime = DateTime.SpecifyKind(DateTime.Now.AddMinutes(1), DateTimeKind.Unspecified)
        }));

        await _rig.RestoreOkAsync(id);

        States(id).Should().BeEquivalentTo(new Dictionary<string, TaskItemStatus> { ["改過"] = TaskItemStatus.Cancelled, ["沒改過"] = TaskItemStatus.Todo });
    }
}
