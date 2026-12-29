using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 狀態的可修改群組（gr1 設計 §4～§7，K-01）在不開任何積木包的自建模組上（鐵則 4：空系統也能用）。
/// 群組：sales（sales01～03，範圍本人）、sales-manager（manager01，全部）、inv-viewer（planner01、sales01、sales02，全部、可改）。
/// 狀態：草稿（不限）→ 已送出（只有 sales-manager）→ 審查中（只有 sales）→ 已結案（唯讀）；已送出 → 草稿 是撤回轉移。
/// 驗收 T-GR04、T-GR08、T-GR10、T-GR13、T-GR15（設計器）、T-GR18、T-GR20。範圍查詢進 PostgreSQL 雙跑集。
/// </summary>
[Trait("Category", "Postgres")]
public partial class StateEditGroupTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly HttpClient _admin = app.AsUser("admin");

    private sealed record Doc(string Key, string Title, string Note, string Status, long StatusId, long AttachmentId,
        long Draft, long Submitted, long Review, long Closed, long Sales, long Manager, long Viewer)
    {
        /// <summary>數字欄位（P2-04 超出範圍的比對）。</summary>
        public string Num { get; init; } = "";
        /// <summary>參照另一個模組的欄位（P1-04 連帶刪除、清空）；沒帶 refModule 時是空字串。</summary>
        public string Ref { get; init; } = "";
    }

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    private async Task<long> GroupAsync(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
        .Single(g => g.GetProperty("key").GetString() == key).GetProperty("id").GetInt64();

    private static object Priv(bool delete = false) =>
        new { read = true, add = true, edit = true, delete, printExport = false, pricing = false, approve = false };

    /// <param name="salesScope">sales 群組的資料範圍（P1-03 用 group）。</param>
    /// <param name="fields">依狀態欄位 Id 給欄位權限（P1-02、P1-05 把狀態欄位設成唯讀或隱藏）。</param>
    /// <param name="refModule">有值時加一個參照它的欄位，刪除行為照 <paramref name="onDelete"/>。</param>
    private async Task<Doc> SetupAsync(bool salesDelete = false, object[]? users = null, string salesScope = "own",
        Func<long, object[]>? fields = null, string? refModule = null, string onDelete = "cascade")
    {
        var key = await CreateModule(_admin);
        var status = await AddField(_admin, key, "enum");
        var note = await AddField(_admin, key, "text");
        var attachment = await AddField(_admin, key, "attachment");
        var num = await AddField(_admin, key, "decimal");
        var reference = refModule is null ? default : await AddField(_admin, key, "reference", new { refTarget = new { kind = "module", key = refModule }, onDelete });
        var draft = await OptionAsync(status.Id, "草稿");
        var submitted = await OptionAsync(status.Id, "已送出");
        var review = await OptionAsync(status.Id, "審查中");
        var closed = await OptionAsync(status.Id, "已結案");
        await Activate(_admin, key);
        var (sales, manager, viewer) = (await GroupAsync("sales"), await GroupAsync("sales-manager"), await GroupAsync("inv-viewer"));
        var perms = await _admin.PutAsJsonAsync($"{Base}/modules/{key}/permissions", new
        {
            groups = new[]
            {
                new { groupId = sales, privileges = Priv(salesDelete), scope = salesScope },
                new { groupId = manager, privileges = Priv(true), scope = "all" },
                new { groupId = viewer, privileges = Priv(), scope = "all" }
            },
            users = users ?? [], fields = fields?.Invoke(status.Id) ?? [], options = Array.Empty<object>()
        });
        perms.StatusCode.Should().Be(HttpStatusCode.OK, await perms.Content.ReadAsStringAsync());
        var saved = await _admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[]
            {
                new { optionId = draft }, new { optionId = submitted, editGroupIds = new[] { manager } },
                new { optionId = review, editGroupIds = new[] { sales } }, new { optionId = closed, readOnly = true }
            },
            transitions = new[]
            {
                new { from = draft, to = submitted, groupIds = Array.Empty<long>() }, new { from = submitted, to = draft, groupIds = Array.Empty<long>() },
                new { from = submitted, to = review, groupIds = Array.Empty<long>() }, new { from = review, to = closed, groupIds = Array.Empty<long>() }
            }
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        return new Doc(key, await TitleKey(_admin, key), note.Key, status.Key, status.Id, attachment.Id, draft, submitted, review, closed, sales, manager, viewer)
        {
            Num = num.Key, Ref = reference.Key ?? "",
        };
    }

    private static async Task<JsonElement> CreateAsync(HttpClient c, Doc d, string title)
    {
        var res = await c.PostAsJsonAsync($"{Base}/modules/{d.Key}/records", new { values = new Dictionary<string, object> { [d.Title] = title } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<JsonElement> GetAsync(HttpClient c, long id) => await JsonOf(await c.GetAsync($"{Base}/records/{id}"));

    private async Task<HttpResponseMessage> PutAsync(HttpClient c, long id, Dictionary<string, object?> values)
    {
        var current = await GetAsync(_admin, id);
        return await c.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    /// <summary>管理員把記錄推到某個狀態（路徑：草稿 → 已送出 → 審查中）。</summary>
    private async Task MoveAsync(Doc d, long id, params long[] path)
    {
        foreach (var state in path)
        {
            var res = await PutAsync(_admin, id, new() { [d.Status] = $"opt_{state}" });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        }
    }

    private static async Task ShouldBeStateForbidden(HttpResponseMessage res, string stateLabel)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        var json = JsonDocument.Parse(body).RootElement;
        json.GetProperty("code").GetString().Should().Be("StateEditForbidden");
        body.Should().Contain(stateLabel);
    }

    private static string? Text(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static MultipartFormDataContent Form()
    {
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new MultipartFormDataContent { { file, "file", "a.txt" } };
    }

    /// <summary>
    /// 不在清單的群組：改表頭 403、版本不變；只改狀態（撤回）照常通過、之後在草稿能改（T-GR04）；原值送回不算修改；
    /// 清單裡的群組與系統管理員能改（T-GR13 前半）；讀單筆只有被鎖的人帶 stateEditLocked（T-GR20）。
    /// </summary>
    [Fact]
    public async Task Listed_groups_edit_others_are_forbidden_and_status_only_passes()
    {
        var d = await SetupAsync();
        var sales03 = app.AsUser("sales03");
        var manager = app.AsUser("manager01");
        var id = (await CreateAsync(sales03, d, "甲單")).GetProperty("id").GetInt64();
        (await PutAsync(sales03, id, new() { [d.Note] = "草稿可改" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await MoveAsync(d, id, d.Submitted);

        var before = await GetAsync(_admin, id);
        await ShouldBeStateForbidden(await PutAsync(sales03, id, new() { [d.Note] = "送出後再改" }), "已送出");
        var after = await GetAsync(_admin, id);
        after.GetProperty("rowVersion").GetString().Should().Be(before.GetProperty("rowVersion").GetString());
        Text(after, d.Note).Should().Be("草稿可改");

        // 讀單筆旗標：被鎖的人帶 true，可改的人與系統管理員沒有這個鍵
        (await GetAsync(sales03, id)).GetProperty("stateEditLocked").GetBoolean().Should().BeTrue();
        (await GetAsync(sales03, id)).GetProperty("editAccess").GetString().Should().Be("limited", "被鎖仍能改狀態（撤回），編輯等級不是 none（fl1 I-17）");
        (await GetAsync(manager, id)).TryGetProperty("stateEditLocked", out _).Should().BeFalse();
        (await GetAsync(_admin, id)).TryGetProperty("stateEditLocked", out _).Should().BeFalse();

        // 原值送回（含狀態）不算修改
        var whole = await GetAsync(sales03, id);
        var echo = whole.GetProperty("values").EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        var resend = await sales03.PutAsJsonAsync($"{Base}/records/{id}", new { values = echo, rowVersion = whole.GetProperty("rowVersion").GetString() });
        resend.StatusCode.Should().Be(HttpStatusCode.OK, await resend.Content.ReadAsStringAsync());

        // 清單裡的群組、系統管理員可以改
        (await PutAsync(manager, id, new() { [d.Note] = "主管代改" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAsync(_admin, id, new() { [d.Note] = "管理員改" })).StatusCode.Should().Be(HttpStatusCode.OK);

        // 撤回：原值＋狀態改草稿照常通過（T-GR04），回到草稿後可以改
        var current = await GetAsync(sales03, id);
        var withdraw = current.GetProperty("values").EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        withdraw[d.Status] = $"opt_{d.Draft}";
        var back = await sales03.PutAsJsonAsync($"{Base}/records/{id}", new { values = withdraw, rowVersion = current.GetProperty("rowVersion").GetString() });
        back.StatusCode.Should().Be(HttpStatusCode.OK, await back.Content.ReadAsStringAsync());
        (await PutAsync(sales03, id, new() { [d.Note] = "撤回後再改" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAsync(sales03, id)).TryGetProperty("stateEditLocked", out _).Should().BeFalse();
    }

    /// <summary>草稿裡改內容並同時送出：以請求前的狀態判斷，一次存檔照常通過（T-GR03）。</summary>
    [Fact]
    public async Task Editing_and_submitting_in_one_request_passes()
    {
        var d = await SetupAsync();
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "乙單")).GetProperty("id").GetInt64();
        var res = await PutAsync(sales03, id, new() { [d.Note] = "改完送出", [d.Status] = $"opt_{d.Submitted}" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var stored = await GetAsync(_admin, id);
        Text(stored, d.Note).Should().Be("改完送出");
        Text(stored, d.Status).Should().Be($"opt_{d.Submitted}");
        (await JsonOf(res)).GetProperty("stateEditLocked").GetBoolean().Should().BeTrue("存檔回應也帶旗標，表單不用重讀就能鎖起來");
    }

    /// <summary>
    /// T-GR08 群組混搭不放寬：sales01 同時在 sales（本人、在「審查中」清單）與 inv-viewer（全部、不在清單），
    /// 只能改自己建立、處於「審查中」的記錄，別人建立的 403。
    /// </summary>
    [Fact]
    public async Task Mixed_groups_do_not_widen_the_scope()
    {
        var d = await SetupAsync();
        var sales01 = app.AsUser("sales01");
        var theirs = (await CreateAsync(app.AsUser("sales03"), d, "別人的單")).GetProperty("id").GetInt64();
        var mine = (await CreateAsync(sales01, d, "自己的單")).GetProperty("id").GetInt64();
        await MoveAsync(d, theirs, d.Submitted, d.Review);
        await MoveAsync(d, mine, d.Submitted, d.Review);

        await ShouldBeStateForbidden(await PutAsync(sales01, theirs, new() { [d.Note] = "改別人的" }), "審查中");
        (await PutAsync(sales01, mine, new() { [d.Note] = "改自己的" })).StatusCode.Should().Be(HttpStatusCode.OK);
        // inv-viewer 讓他看得到別人的單，但旗標照樣標鎖
        (await GetAsync(sales01, theirs)).GetProperty("stateEditLocked").GetBoolean().Should().BeTrue();
    }

    /// <summary>T-GR10 附件：被鎖的人上傳、刪除（改附件欄位的值）都 403，附件不變；清單裡的群組可以上傳。</summary>
    [Fact]
    public async Task Attachments_cannot_be_added_or_removed_when_locked()
    {
        var d = await SetupAsync();
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "附件單")).GetProperty("id").GetInt64();
        var uploaded = await sales03.PostAsync($"{Base}/records/{id}/attachments/{d.AttachmentId}", Form());
        uploaded.StatusCode.Should().Be(HttpStatusCode.Created, await uploaded.Content.ReadAsStringAsync());
        await MoveAsync(d, id, d.Submitted);
        var attachmentKey = $"f_{d.AttachmentId}";
        var before = (await GetAsync(_admin, id)).GetProperty("values").GetProperty(attachmentKey).GetRawText();

        await ShouldBeStateForbidden(await sales03.PostAsync($"{Base}/records/{id}/attachments/{d.AttachmentId}", Form()), "已送出");
        await ShouldBeStateForbidden(await PutAsync(sales03, id, new() { [attachmentKey] = Array.Empty<object>() }), "已送出");
        (await GetAsync(_admin, id)).GetProperty("values").GetProperty(attachmentKey).GetRawText().Should().Be(before);

        (await app.AsUser("manager01").PostAsync($"{Base}/records/{id}/attachments/{d.AttachmentId}", Form()))
            .StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>#561：值裡有重複的屬性名稱（<c>{"id":1,"id":1}</c>）是壞掉的輸入，要回格式錯誤或照鎖擋下，不能變成 500。</summary>
    [Fact]
    public async Task Duplicate_property_names_are_rejected_not_500_561()
    {
        var d = await SetupAsync();
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "重複鍵")).GetProperty("id").GetInt64();
        (await sales03.PostAsync($"{Base}/records/{id}/attachments/{d.AttachmentId}", Form())).StatusCode.Should().Be(HttpStatusCode.Created);
        async Task<HttpResponseMessage> SendAsync(HttpClient c)
        {
            var version = (await GetAsync(_admin, id)).GetProperty("rowVersion").GetString();
            return await c.PutAsync($"{Base}/records/{id}", new StringContent(
                $$"""{ "values": { "f_{{d.AttachmentId}}": [ { "id": 1, "id": 1 } ] }, "rowVersion": "{{version}}" }""", System.Text.Encoding.UTF8, "application/json"));
        }

        (await SendAsync(sales03)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await MoveAsync(d, id, d.Submitted);
        await ShouldBeStateForbidden(await SendAsync(sales03), "已送出");
        (await SendAsync(app.AsUser("manager01"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>#561：多選欄位在每次存檔都會比「有沒有改到」，同樣不能 500。</summary>
    [Fact]
    public async Task Duplicate_property_names_in_multi_choice_are_a_format_error_561()
    {
        var key = await CreateModule(_admin);
        var multi = await AddField(_admin, key, "multiEnum");
        var option = await OptionAsync(multi.Id, "甲");
        await Activate(_admin, key);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
            new { values = new Dictionary<string, object> { [await TitleKey(_admin, key)] = "t", [multi.Key] = new[] { $"opt_{option}" } } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var record = await JsonOf(created);

        var res = await _admin.PutAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}", new StringContent(
            $$"""{ "values": { "{{multi.Key}}": [ { "id": 1, "id": 1 } ] }, "rowVersion": "{{record.GetProperty("rowVersion").GetString()}}" }""",
            System.Text.Encoding.UTF8, "application/json"));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    /// <summary>T-GR11 刪除一起管（U-02）：有刪除權的 sales03 刪自己的草稿 200；刪自己已送出的 403。</summary>
    [Fact]
    public async Task Delete_is_governed_by_the_same_list()
    {
        var d = await SetupAsync(salesDelete: true);
        var sales03 = app.AsUser("sales03");
        var draft = await CreateAsync(sales03, d, "草稿要刪");
        (await sales03.DeleteAsync($"{Base}/records/{draft.GetProperty("id").GetInt64()}?rowVersion={draft.GetProperty("rowVersion").GetString()}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var sent = (await CreateAsync(sales03, d, "送出要刪")).GetProperty("id").GetInt64();
        await MoveAsync(d, sent, d.Submitted);
        var version = (await GetAsync(_admin, sent)).GetProperty("rowVersion").GetString();
        await ShouldBeStateForbidden(await sales03.DeleteAsync($"{Base}/records/{sent}?rowVersion={version}"), "已送出");
        (await _admin.GetAsync($"{Base}/records/{sent}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>T-GR13 後半：個人授權不屬於任何群組，設了清單的狀態不採計；不受限的狀態照個人授權能改。</summary>
    [Fact]
    public async Task Personal_grant_is_not_counted()
    {
        var d = await SetupAsync(users: [new { userId = "designer01", privileges = Priv() }]);
        var solo = app.AsUser("designer01");
        var id = (await CreateAsync(solo, d, "個人授權的單")).GetProperty("id").GetInt64();
        (await PutAsync(solo, id, new() { [d.Note] = "草稿可改" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await MoveAsync(d, id, d.Submitted);
        await ShouldBeStateForbidden(await PutAsync(solo, id, new() { [d.Note] = "送出後" }), "已送出");
    }

    /// <summary>T-GR15 設計器存檔：唯讀狀態帶清單、清單含不存在的群組、送空清單、重複群組都 400，訊息各自對應 §5.2。</summary>
    [Fact]
    public async Task Designer_rejects_invalid_edit_groups()
    {
        var d = await SetupAsync();
        async Task<string> Save(object closedState, object? submittedState = null)
        {
            var res = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/workflow", new
            {
                statusFieldId = d.StatusId, initialOptionId = d.Draft,
                states = new[] { new { optionId = d.Draft }, submittedState ?? new { optionId = d.Submitted }, closedState },
                transitions = new[] { new { from = d.Draft, to = d.Submitted, groupIds = Array.Empty<long>() } }
            });
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            return body;
        }
        (await Save(new { optionId = d.Closed, readOnly = true, editGroupIds = new[] { d.Manager } })).Should().Contain("唯讀狀態不能再設可修改的群組");
        (await Save(new { optionId = d.Closed }, new { optionId = d.Submitted, editGroupIds = new[] { 987654321L } })).Should().Contain("可修改的群組必須存在");
        (await Save(new { optionId = d.Closed }, new { optionId = d.Submitted, editGroupIds = new[] { d.Manager, d.Manager } })).Should().Contain("可修改的群組必須存在");
        (await Save(new { optionId = d.Closed }, new { optionId = d.Submitted, editGroupIds = Array.Empty<long>() })).Should().Contain("至少選一個");

        // 讀回設計器：清單照存
        var wf = await JsonOf(await _admin.GetAsync($"{Base}/modules/{d.Key}/workflow"));
        var states = wf.GetProperty("states").EnumerateArray().ToList();
        states.Single(s => s.GetProperty("optionId").GetInt64() == d.Submitted).GetProperty("editGroupIds").EnumerateArray()
            .Select(x => x.GetInt64()).Should().Equal(d.Manager);
        states.Single(s => s.GetProperty("optionId").GetInt64() == d.Draft).TryGetProperty("editGroupIds", out _).Should().BeFalse();
    }

    /// <summary>
    /// T-GR18 刪群組清理（§5.5）：刪掉清單裡唯一的群組，狀態清單變空（只有系統管理員能改），不是 null；
    /// 之後新建的群組（就算拿到相同 Id）也不會繼承修改權。
    /// </summary>
    [Fact]
    public async Task Deleting_a_group_removes_it_from_edit_groups()
    {
        var d = await SetupAsync();
        var created = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "暫時的審核組", locale = "zh-TW" });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var temp = (await JsonOf(created)).GetProperty("id").GetInt64();
        var wf = await JsonOf(await _admin.GetAsync($"{Base}/modules/{d.Key}/workflow"));
        var resave = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/workflow", new
        {
            statusFieldId = d.StatusId, initialOptionId = d.Draft,
            states = new object[] { new { optionId = d.Draft }, new { optionId = d.Submitted, editGroupIds = new[] { temp } }, new { optionId = d.Review }, new { optionId = d.Closed, readOnly = true } },
            transitions = wf.GetProperty("transitions")
        });
        resave.StatusCode.Should().Be(HttpStatusCode.OK, await resave.Content.ReadAsStringAsync());
        var id = (await CreateAsync(app.AsUser("manager01"), d, "刪群組的單")).GetProperty("id").GetInt64();
        await MoveAsync(d, id, d.Submitted);

        (await _admin.DeleteAsync($"{Base}/admin/groups/{temp}")).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var moduleId = db.Set<Module>().Single(m => m.Key == d.Key).Id;
            var stored = db.Set<Workflow>().AsNoTracking().Single(w => w.ModuleId == moduleId);
            stored.States.Single(s => s.OptionId == d.Submitted).EditGroupIds.Should().NotBeNull().And.BeEmpty();
        }

        // 新建群組（可能拿到相同 Id），成員改不到；系統管理員可以
        var again = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "新審核組", locale = "zh-TW" }));
        var newGroup = again.GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{newGroup}/members", new { userIds = new[] { "floor01" } })).EnsureSuccessStatusCode();
        var perms = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/permissions", new
        {
            groups = new[] { new { groupId = newGroup, privileges = Priv(), scope = "all" }, new { groupId = d.Manager, privileges = Priv(true), scope = "all" } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        perms.StatusCode.Should().Be(HttpStatusCode.OK, await perms.Content.ReadAsStringAsync());
        await ShouldBeStateForbidden(await PutAsync(app.AsUser("floor01"), id, new() { [d.Note] = "新群組改" }), "已送出");
        await ShouldBeStateForbidden(await PutAsync(app.AsUser("manager01"), id, new() { [d.Note] = "主管也不行" }), "已送出");
        (await PutAsync(_admin, id, new() { [d.Note] = "管理員可以" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
