using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U4 修正輪：佔用守衛與佔用不足照真實值擋，訊息裡的維度、單位與來源單標題要操作者看得到。</summary>
public sealed partial class AllocationCoreTests
{
    [Theory]
    [InlineData("visible", false, "有單位的物件 的 2 瓶")]
    [InlineData("titleHidden", false, "其他記錄 的 2 瓶")]
    [InlineData("titleHidden", true, "其他記錄 的 2 瓶")]
    [InlineData("noRead", false, "其他記錄 的 2")]
    [InlineData("outOfScope", false, "其他記錄 的 2")]
    [InlineData("unitFieldHidden", false, "有單位的物件 的 2")]
    [InlineData("unitNoRead", false, "有單位的物件 的 2")]
    public async Task U4R2_Guard_names_only_visible_dims_and_unit(string access, bool block, string expected)
    {
        await SetupAsync(block ? UnitPackage().Replace("\"severity\": \"warn\" } } }", "\"severity\": \"block\" } } }") : UnitPackage());
        var bottle = await CreateAsync("tal-unit", ("名稱", "瓶"));
        var thing = await CreateAsync(Thing, ("名稱", "有單位的物件"), ("單位", bottle));
        await CreateAsync(Stock, ("物件", thing), ("數量", 10), ("說明", "期初"));
        var extra = await CreateAsync(Stock, ("物件", thing), ("數量", 8), ("說明", "補進"));
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 12));
        (await SendDocAsync(doc)).StatusCode.Should().Be(HttpStatusCode.OK);

        var group = await GroupWithViewerAsync();
        await GrantEditAsync(Stock, group);
        await GrantAsync(Thing, group, access == "outOfScope" ? "own" : "all", access == "unitFieldHidden" ? ["單位"] : []);
        if (access == "titleHidden") await HideAsync(Thing, "名稱", group);
        if (access != "unitNoRead") await GrantAsync("tal-unit", group);

        // 沖銷會驗物件讀不讀得到，所以看不到物件的兩種在守衛取標題的前一刻才收回（守衛以 id 找那筆之後、判斷範圍之前）
        if (access is "noRead" or "outOfScope")
        {
            VisibilityTestKit.OwnedBy(_app, Viewer, thing);
            _app.HookMethods = [nameof(IRecordRepository.LocateAsync)];
            _app.AfterScopeCheck = (thing, () =>
            {
                var db = _app.RequestServices!.GetRequiredService<DynamicDbContext>();
                var code = db.Set<Module>().Single(m => m.Key == Thing).ProgramCode;
                if (access == "outOfScope") db.Set<Record>().Where(r => r.Id == thing).ExecuteUpdate(u => u.SetProperty(r => r.OwnerUserId, "admin"));
                else db.Set<GroupProgramPrivilege>().Where(p => p.GroupId == group && p.ProgramCode == code).ExecuteDelete();
            });
        }
        var res = await _app.AsUser(Viewer).PostAsJsonAsync($"{Base}/records/{extra}/reverse", new { });

        var body = await Body(res);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在守衛找物件時觸發");
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain(block ? "AllocationGuardBlocked" : "AllocationGuardWarning").And.Contain(expected);
        if (access is "titleHidden" or "noRead" or "outOfScope") body.Should().NotContain("有單位的物件");
        if (access is not ("visible" or "titleHidden")) body.Should().NotContain("瓶");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task U4R2_Shortage_names_the_source_only_when_its_title_is_visible(bool hidden)
    {
        var thing = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 20));
        var title = (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"))).GetProperty("title").GetString()!;
        title.Should().StartWith("AD-");
        var group = await GroupWithViewerAsync();
        await GrantEditAsync(Doc, group);
        if (hidden) await HideAsync(Doc, "單號", group);

        var fields = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray());
        var key = (await FieldsByLabel(_admin, Doc))["狀態"];
        var sent = fields.Single(f => f.GetProperty("key").GetString() == key).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已送出").GetProperty("value").GetString();
        var res = await ViewerPutAsync(doc, key, sent);

        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("AllocationShort").And.Contain($"{(hidden ? "其他記錄" : title)} #1 需要 20，可用 10");
        if (hidden) body.Should().NotContain(title);
    }

    /// <summary>
    /// 來源單的標題只有確定要拒絕時才查，而且只查一次：數量夠的佔用、允許部分佔用的不足都不為訊息多查。
    /// </summary>
    [Theory]
    [InlineData(5, false, 0)]
    [InlineData(20, true, 0)]
    [InlineData(20, false, 1)]
    public async Task U4R3_Source_title_is_looked_up_only_when_refusing(int quantity, bool partial, int lookups)
    {
        var thing = await SetupAsync();
        if (partial)
            VisibilityTestKit.Db(_app, db =>
            {
                foreach (var rule in db.Set<ModuleEvent>().AsEnumerable().Where(e => e.Definition.Effects.Any(x => x.Kind == EventEffect.ClaimKind)).ToList())
                    rule.Definition = rule.Definition with { Effects = rule.Definition.Effects.Select(x => x.Kind == EventEffect.ClaimKind ? x with { OnShort = "partial" } : x).ToList() };
            });
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", quantity));
        var (key, sent) = ((await FieldsByLabel(_admin, Doc))["狀態"], (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).SelectMany(f => f.GetProperty("options").EnumerateArray())
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已送出").GetProperty("value").GetString());
        var version = (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"))).GetProperty("rowVersion").GetString();
        _app.GateCalls = [];

        var res = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new { values = new Dictionary<string, object?> { [key] = sent }, rowVersion = version });

        res.StatusCode.Should().Be(lookups == 0 ? HttpStatusCode.OK : HttpStatusCode.Conflict, await Body(res));
        _app.GateCalls.Count(c => c.Method == nameof(Application.Common.Visibility.IRecordGate.LocateAsync) && c.Args[0] is long id && id == doc)
            .Should().Be(lookups);
    }

    /// <summary>標題欄位不能從權限頁設成隱藏，這裡直接做出這種存量資料。</summary>
    private async Task HideAsync(string module, string label, long group)
    {
        var id = long.Parse((await FieldsByLabel(_admin, module))[label][2..]);
        VisibilityTestKit.Db(_app, db => db.Set<FieldPermission>().Add(new FieldPermission { FieldId = id, GroupId = group, Access = FieldAccess.Hidden }));
    }

    private async Task GrantEditAsync(string module, long group)
    {
        await GrantAsync(module, group);
        VisibilityTestKit.Db(_app, db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == module).ProgramCode;
            var privilege = db.Set<GroupProgramPrivilege>().Single(p => p.GroupId == group && p.ProgramCode == code);
            (privilege.CanAdd, privilege.CanEdit) = (true, true);
        });
    }

    private async Task<HttpResponseMessage> ViewerPutAsync(long id, string key, object? value)
    {
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));
        return await _app.AsUser(Viewer).PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?> { [key] = value }, rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }
}
