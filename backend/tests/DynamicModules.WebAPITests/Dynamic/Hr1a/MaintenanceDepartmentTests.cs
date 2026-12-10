using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// 維修申請的報修部門（HRM 設計 §18.2，hr1a）：maintenance 1.1.0（格式 28）在報修單加「報修部門」，fromUser: requester、snapshot。
/// 建立時帶入申請人當時的部門、之後調動不跟著變；已開啟 1.0.0（格式 13、沒有報修部門）的系統升級後補上這個欄位。
/// </summary>
public sealed class MaintenanceDepartmentTests : IDisposable
{
    private const string Apps = Base + "/apps", Equipment = "master-equipment", Repair = "maint-repair";
    private readonly List<IDisposable> _owned = [];
    private string? _oldDir;

    public void Dispose()
    {
        foreach (var d in Enumerable.Reverse(_owned)) d.Dispose();
        if (_oldDir is not null) Directory.Delete(_oldDir, true);
    }

    private TestApp Own(TestApp app)
    {
        _owned.Add(app);
        return app;
    }

    private static Dictionary<string, long> GroupIds(TestApp app)
    {
        using var scope = app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id);
    }

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private static async Task OpenAsync(TestApp app)
    {
        var ids = GroupIds(app);
        await Expect(await app.AsUser().PostAsJsonAsync($"{Apps}/packages/maintenance/open", new
        {
            groupMap = new Dictionary<string, object>
            {
                ["maint"] = new { mode = "map", groupId = ids["maint"] }, ["floor"] = new { mode = "map", groupId = ids["floor"] },
            },
            masters = new Dictionary<string, object>
            {
                ["equipment"] = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = ids["mis"] } },
            },
        }), HttpStatusCode.Created);
    }

    private static async Task<long> DeptAsync(HttpClient admin, string code)
    {
        var res = await admin.PostAsJsonAsync($"{Base}/departments", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = code }, parentId = (long?)null, managerUserId = (string?)null, sortOrder = 0, active = true,
        });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static async Task MoveAsync(HttpClient admin, string user, long dept) =>
        await Expect(await admin.PutAsJsonAsync($"{Base}/admin/users/{user}/department", new { departmentId = dept }), HttpStatusCode.OK);

    private static async Task<long> RepairAsync(HttpClient admin, string requester)
    {
        var e = await FieldsByLabel(admin, Equipment);
        var equip = await admin.PostAsJsonAsync($"{Base}/modules/{Equipment}/records",
            new { values = new Dictionary<string, object> { [e["設備編號"]] = "EQ-" + Guid.NewGuid().ToString("N")[..6], [e["名稱"]] = "測試空壓機" } });
        await Expect(equip, HttpStatusCode.Created);
        var r = await FieldsByLabel(admin, Repair);
        var res = await admin.PostAsJsonAsync($"{Base}/modules/{Repair}/records", new
        {
            values = new Dictionary<string, object>
            {
                [r["設備"]] = (await JsonOf(equip)).GetProperty("id").GetInt64(), [r["申請人"]] = requester, [r["故障說明"]] = "漏氣",
            },
        });
        await Expect(res, HttpStatusCode.Created);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static async Task<string?> DeptOfAsync(HttpClient admin, long repair)
    {
        var key = (await FieldsByLabel(admin, Repair))["報修部門"];
        var rec = await JsonOf(await admin.GetAsync($"{Base}/records/{repair}"));
        return rec.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    [Fact]
    public async Task ReportingDepartment_SnapshotOfRequester_NotFollowingTransfers()
    {
        var app = Own(new TestApp());
        var admin = app.AsUser();
        var production = await DeptAsync(admin, "m-production");
        var quality = await DeptAsync(admin, "m-quality");
        await MoveAsync(admin, "floor01", production);
        await OpenAsync(app);

        var repair = await RepairAsync(admin, "floor01");
        (await DeptOfAsync(admin, repair)).Should().Be(production.ToString());
        await MoveAsync(admin, "floor01", quality);
        (await DeptOfAsync(admin, repair)).Should().Be(production.ToString(), "snapshot 不跟著調動");
        // 被報修單引用的部門不能刪
        await Expect(await admin.DeleteAsync($"{Base}/departments/{production}"), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Maintenance100_Upgrade_AddsReportingDepartment()
    {
        _oldDir = Path.Combine(Path.GetTempPath(), $"dm-oldapps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_oldDir);
        foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
            File.Copy(file, Path.Combine(_oldDir, Path.GetFileName(file)));
        var path = Path.Combine(_oldDir, "maintenance.app.json");
        var package = JsonNode.Parse(File.ReadAllText(path))!;
        package["formatVersion"] = 13;
        package["manifest"]!["version"] = "1.0.0";
        package["manifest"]!["requires"]!.AsObject().Remove("entities");
        foreach (var block in package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "repair")!["blocks"]!.AsArray())
        {
            var fields = block!["fields"]!.AsArray();
            if (fields.FirstOrDefault(f => (string?)f!["code"] == "requesterDept") is { } dept) fields.Remove(dept);
        }
        // 舊版沒有 v1 的「報修看板」（格式 29 的看板檢視）
        var views = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "repair")!["views"]!.AsArray();
        foreach (var board in views.Where(v => v!["display"] is not null).ToList()) views.Remove(board);
        File.WriteAllText(path, package.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var catalog = AppCatalog.Load(_oldDir);
        var old = Own(new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } });
        await OpenAsync(old);
        (await FieldsByLabel(old.AsUser(), Repair)).Should().NotContainKey("報修部門");

        var now = Own(new TestApp(seedDemoPeople: false, sharedConnectionString: old.ConnectionString));
        var admin = now.AsUser();
        var previewed = await admin.PostAsJsonAsync($"{Apps}/maintenance/upgrade/preview", new { });
        await Expect(previewed, HttpStatusCode.OK);
        var preview = await JsonOf(previewed);
        var items = preview.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()!).ToArray();
        items.Should().Contain(i => i.Contains("requesterDept"));
        await Expect(await admin.PostAsJsonAsync($"{Apps}/maintenance/upgrade",
            new { token = preview.GetProperty("token").GetString(), items, masters = new Dictionary<string, string[]>() }), HttpStatusCode.OK);

        var production = await DeptAsync(admin, "u-production");
        await MoveAsync(admin, "admin", production);
        var repair = await RepairAsync(admin, "admin");
        (await DeptOfAsync(admin, repair)).Should().Be(production.ToString());
    }
}
