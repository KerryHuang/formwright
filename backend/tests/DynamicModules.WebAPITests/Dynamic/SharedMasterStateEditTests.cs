using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// gr1 修正第二輪：共用主檔模組（往來對象）由設計器加上狀態機、「已送出」只有 ops-manager 能改。
/// P1-05 A：逐動作範圍下修改範圍涵蓋、讀取範圍沒涵蓋的記錄，被擋時不回狀態名稱；
/// P2-02：主檔匯出照舊省略流程，但有空清單的狀態時下載與警告端點都 400。
/// </summary>
public class SharedMasterStateEditTests : IDisposable
{
    private const string Partner = "master-bp-partner";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private sealed record Flow(long StatusId, long Draft, long Sent, string StatusKey);

    /// <summary>主檔模組加「審核狀態」欄位與狀態機：草稿 → 已送出，「已送出」只有 ops-manager 能改。</summary>
    private async Task<Flow> AddWorkflowAsync(long? editGroup = null)
    {
        var status = await _rig.AddDesignerFieldAsync(Partner, _rig.BlockId("bp", "partner.main"), "enum", "審核狀態");
        var draft = await _rig.AddDesignerOptionAsync(status, "草稿");
        var sent = await _rig.AddDesignerOptionAsync(status, "已送出");
        var saved = await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{Partner}/workflow", new
        {
            statusFieldId = status, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = sent, editGroupIds = new[] { editGroup ?? _rig.GroupId("ops-manager") } } },
            transitions = new[] { new { from = draft, to = sent, groupIds = Array.Empty<long>() } }
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        return new Flow(status, draft, sent, $"f_{status}");
    }

    private async Task SetActionScopeAsync(string groupKey, string action, string scope)
    {
        var perms = JsonNode.Parse(await _rig.Admin.GetStringAsync($"{Base}/modules/{Partner}/permissions"))!;
        var group = perms["groups"]!.AsArray().Single(g => g!["groupId"]!.GetValue<long>() == _rig.GroupId(groupKey))!;
        group["actionScopes"]!.AsArray().Single(a => a!["action"]!.GetValue<string>() == action)!["scope"] = scope;
        var res = await _rig.Admin.PutAsync($"{Base}/modules/{Partner}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> SentPartnerAsync(Flow flow, string name)
    {
        var record = await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object> { [_rig.FieldKey("bp", "partner.name")] = name });
        var id = record.GetProperty("id").GetInt64();
        var fresh = await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}"));
        var moved = await _rig.Admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [flow.StatusKey] = $"opt_{flow.Sent}" }, rowVersion = fresh.GetProperty("rowVersion").GetString()
        });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        return await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}"));
    }

    /// <summary>sales 讀取只到本人、修改全部：改系統管理員建立、處於「已送出」的往來對象被擋，訊息不帶狀態名稱。</summary>
    [Fact]
    public async Task Edit_scope_covers_but_read_scope_does_not_gets_the_generic_message()
    {
        _rig.GroupMap["stk"] = ("clerk", "sales");
        await _rig.ImportAllAsync();
        await _rig.OpenOkAsync("crmx");
        await _rig.OpenOkAsync("stk");
        await SetActionScopeAsync("sales", "read", "own");
        await SetActionScopeAsync("sales", "edit", "all");
        var flow = await AddWorkflowAsync();
        var partner = await SentPartnerAsync(flow, "甲公司");

        var sales01 = _rig.App.AsUser("sales01");
        var res = await sales01.PutAsJsonAsync($"{Base}/records/{partner.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object> { [_rig.FieldKey("bp", "partner.name")] = "改名" }, rowVersion = partner.GetProperty("rowVersion").GetString()
        });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        var json = JsonDocument.Parse(body).RootElement;
        json.GetProperty("code").GetString().Should().Be("StateEditForbidden");
        json.GetProperty("message").GetString().Should().Be("你目前不能修改這筆單據");
    }

    /// <summary>主檔加了狀態機、刪光最後一個可修改群組（清單變空）後，下載與警告端點都 400 並列出狀態；清單不空時主檔照舊可匯出。</summary>
    [Fact]
    public async Task Master_with_an_empty_edit_group_list_cannot_be_exported()
    {
        await _rig.ImportAllAsync();
        await _rig.OpenOkAsync("crmx");
        var created = await _rig.Admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "暫時的審核組", locale = "zh-TW" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var temp = (await JsonOf(created)).GetProperty("id").GetInt64();
        var flow = await AddWorkflowAsync(temp);
        var ok = await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/bp/export");
        ok.StatusCode.Should().Be(HttpStatusCode.OK, "清單不空時照舊省略流程後匯出；" + await ok.Content.ReadAsStringAsync());

        (await _rig.Admin.DeleteAsync($"{Base}/admin/groups/{temp}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var moduleId = _rig.Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Module>().Single(m => m.Key == Partner).Id);
        _rig.Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Workflow>().Single(w => w.ModuleId == moduleId)
            .States.Single(s => s.OptionId == flow.Sent).EditGroupIds).Should().NotBeNull().And.BeEmpty();
        foreach (var path in new[] { "export", "export/warnings" })
        {
            var res = await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/bp/{path}");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("已送出").And.Contain("狀態流程");
        }
    }
}
