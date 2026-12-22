using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2e-b2 測試共用的操作（測試積木包見 <see cref="AppTestPackagesPartnerEvent"/>）。</summary>
public abstract class PartnerEventTestKit : IDisposable
{
    protected const string Apps = Base + "/apps";
    protected readonly TestApp App;
    protected readonly HttpClient Admin;

    protected PartnerEventTestKit() : this(new TestApp()) { }

    /// <summary>用指定的測試主機（例：<see cref="ScopeHookApp"/> 模擬查詢之間的並行交易，#539）。</summary>
    protected PartnerEventTestKit(TestApp app)
    {
        App = app;
        Admin = App.AsUser();
    }

    /// <summary>主機啟動前先設定（例：加入 EF 攔截器注入失敗）。</summary>
    protected PartnerEventTestKit(Action<TestApp> configure)
    {
        App = new TestApp();
        configure(App);
        Admin = App.AsUser();
    }

    public void Dispose()
    {
        App.Dispose();
        GC.SuppressFinalize(this);
    }

    protected Task<HttpResponseMessage> ImportAsync(string json) =>
        Admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    protected async Task ImportOkAsync(string json)
    {
        var res = await ImportAsync(json);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    protected async Task<string> RejectedAsync(string json)
    {
        var res = await ImportAsync(json);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    protected async Task OpenAsync(string id)
    {
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap = new Dictionary<string, object>() });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    protected async Task CloseAsync(string app)
    {
        var res = await Admin.PostAsJsonAsync($"{Apps}/{app}/close", new { cascade = false });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    protected async Task ReopenAsync(string app)
    {
        var res = await Admin.PostAsync($"{Apps}/{app}/reopen", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    protected async Task SetIntegrationAsync(string app, string code, bool enabled)
    {
        var res = await Admin.PutAsJsonAsync($"{Apps}/{app}/integrations/{code}", new { enabled });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    protected async Task<JsonElement> DeleteCheckAsync(string app) => await JsonOf(await Admin.GetAsync($"{Apps}/{app}/delete-check"));

    protected async Task<HttpResponseMessage> DeleteAppAsync(string app)
    {
        var check = await DeleteCheckAsync(app);
        return await Admin.DeleteAsync($"{Apps}/{app}?purged={check.GetProperty("purgedTotal").GetInt32()}");
    }

    protected T Db<T>(Func<DynamicDbContext, T> body)
    {
        using var scope = App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    protected AppIntegration Integration(string code) => Db(db => db.Set<AppIntegration>().AsNoTracking().Single(x => x.Code == code));

    protected void Grant(params string[] moduleKeys)
    {
        foreach (var moduleKey in moduleKeys)
            Db(db =>
            {
                var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
                var granted = db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code).Select(x => x.GroupId).ToHashSet();
                foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList().Where(g => !granted.Contains(g.Id)))
                    db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
                    {
                        GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanPrint = true, CanAmt = true
                    });
                return 0;
            });
    }

    /// <summary>匯入並開啟 Y、X（與 Z），啟用 X 的整合。</summary>
    protected async Task SetupAsync(string? x = null, bool withZ = true, string? y = null)
    {
        await ImportOkAsync(y ?? P.YPackage());
        if (withZ) await ImportOkAsync(P.ZPackage());
        await ImportOkAsync(x ?? P.XPackage(toZ: withZ));
        await OpenAsync(P.Y);
        if (withZ) await OpenAsync(P.Z);
        await OpenAsync(P.X);
        await SetIntegrationAsync(P.X, P.FromY, true);
        if (withZ) await SetIntegrationAsync(P.X, P.ToZ, true);
        Grant(P.Kind, P.Req, P.ReqLine, P.Job, P.Rep);
        if (withZ) Grant(P.Store, P.Mv);
    }

    protected async Task<string> OptionAsync(string module, string fieldLabel, string optionLabel)
    {
        var json = await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"));
        var field = json.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == fieldLabel);
        return field.GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == optionLabel).GetProperty("value").GetString()!;
    }

    protected async Task<long> CreateAsync(string module, Dictionary<string, object?> byLabel, Dictionary<string, List<Dictionary<string, object?>>>? details = null)
    {
        var f = await FieldsByLabel(Admin, module);
        var body = new Dictionary<string, object?> { ["values"] = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) };
        if (details is not null)
        {
            var d = new Dictionary<string, object[]>();
            foreach (var (child, rows) in details)
            {
                var cf = await FieldsByLabel(Admin, child);
                d[child] = rows.Select(r => (object)new { values = r.ToDictionary(kv => cf[kv.Key], kv => kv.Value) }).ToArray();
            }
            body["details"] = d;
        }
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", body);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>類型主檔一筆；type、mode 是選項標籤（甲／乙、建／買），null＝不填。</summary>
    protected async Task<long> KindAsync(string? type, string? mode, string name = "K")
    {
        var values = new Dictionary<string, object?> { ["name"] = name };
        if (type is not null) values["類型"] = await OptionAsync(P.Kind, "類型", type);
        if (mode is not null) values["方式"] = await OptionAsync(P.Kind, "方式", mode);
        return await CreateAsync(P.Kind, values);
    }

    /// <summary>草稿申請單；每列（kind Id 或 null、qty）。回（表頭 Id、列 Id 依建立順序）。</summary>
    protected async Task<(long Id, List<long> Lines)> ReqAsync(string no, params (long? Kind, decimal Qty)[] lines)
    {
        var rows = lines.Select(l =>
        {
            var r = new Dictionary<string, object?> { ["item"] = "零件", ["qty"] = l.Qty, ["due"] = "2030-01-15" };
            if (l.Kind is { } k) r["kind"] = k;
            return r;
        }).ToList();
        var id = await CreateAsync(P.Req, new() { ["no"] = no }, new() { [P.ReqLine] = rows });
        var lineIds = (await RecordAsync(id)).GetProperty("details").GetProperty(P.ReqLine).EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).ToList();
        return (id, lineIds);
    }

    protected async Task<JsonElement> RecordAsync(long id, HttpClient? as_ = null) => await JsonOf(await (as_ ?? Admin).GetAsync($"{Base}/records/{id}"));

    protected async Task<HttpResponseMessage> SetStatusAsync(string module, long id, string optionLabel, HttpClient? as_ = null)
    {
        var f = await FieldsByLabel(Admin, module);
        var rv = (await RecordAsync(id)).GetProperty("rowVersion").GetString();
        return await (as_ ?? Admin).PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [f["status"]] = await OptionAsync(module, "status", optionLabel) }, rowVersion = rv
        });
    }

    protected async Task<HttpResponseMessage> UpdateAsync(long id, Dictionary<string, object?> byLabel, string module)
    {
        var f = await FieldsByLabel(Admin, module);
        var rv = (await RecordAsync(id)).GetProperty("rowVersion").GetString();
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", new { values = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value), rowVersion = rv });
    }

    /// <summary>某模組未刪除記錄的值（依 Id 排序）。</summary>
    protected List<(long Id, JsonElement Values)> Rows(string module) => Db(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag)
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.ValuesJson }).ToList()
            .Select(r => (r.Id, JsonDocument.Parse(r.ValuesJson).RootElement.Clone())).ToList();
    });

    protected int Facts(string eventKey) => Db(db => db.Set<EventFact>().Count(f => f.EventKey == eventKey));

    protected async Task<string> KeyAsync(string module, string label) => (await FieldsByLabel(Admin, module))[label];
}
