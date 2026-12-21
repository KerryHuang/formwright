using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>gr1 修正第一輪：狀態變更才必填的豁免（P1-02）、同群組範圍（P1-03）、連帶刪除與清空（P1-04）、隱藏狀態（P1-05）、只有刪除權（S-02）、超出範圍的數字（P2-04）。</summary>
public partial class StateEditGroupTests
{
    /// <summary>「備註」在狀態改成「審查中」時才必填；<paramref name="statusReadOnlyByRule"/> 再加一條規則讓狀態欄位一律唯讀。</summary>
    private async Task RequireNoteOnReviewAsync(Doc d, bool statusReadOnlyByRule = false)
    {
        var noteId = long.Parse(d.Note[2..], System.Globalization.CultureInfo.InvariantCulture);
        var rules = new List<object>
        {
            new { kind = "required", targets = new[] { $"field:{noteId}" }, active = true, condition = new { field = d.StatusId, op = "eq", value = $"opt_{d.Review}" } },
        };
        if (statusReadOnlyByRule)
            rules.Add(new { kind = "readOnly", targets = new[] { $"field:{d.StatusId}" }, active = true, condition = new { all = Array.Empty<object>() } });
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/rules", new { rules });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>不帶原因的通用 403（P1-05 第二輪）：繁中全文「你目前不能修改這筆單據」。</summary>
    private const string NoReason = "你目前不能修改這筆單據";

    private const string CascadeLocked = "會連帶刪除或清空的記錄裡，有你所在的群組目前不能修改的，不能刪除";

    private static async Task ShouldBeGenericForbidden(HttpResponseMessage res, string message, params string[] hidden)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        var json = JsonDocument.Parse(body).RootElement;
        json.GetProperty("code").GetString().Should().Be("StateEditForbidden");
        json.GetProperty("message").GetString().Should().Be(message);
        foreach (var h in hidden) body.Should().NotContain(h);
    }

    /// <summary>
    /// P1-02：狀態欄位對使用者唯讀（欄位權限）、隱藏、或被規則設成唯讀時，送「新狀態＋這個狀態才必填的欄位」不能拿到豁免：
    /// 狀態會被丟掉、必填欄位卻寫進去。一律 403、值不變。
    /// </summary>
    [Theory]
    [InlineData("readOnly")]
    [InlineData("hidden")]
    [InlineData("rule")]
    public async Task Required_by_status_change_is_not_exempt_when_status_is_not_writable(string how)
    {
        var sales = await GroupAsync("sales");
        var d = await SetupAsync(fields: how == "rule" ? null : status => [new { fieldId = status, groupId = sales, access = how }]);
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "偽造豁免")).GetProperty("id").GetInt64();
        await MoveAsync(d, id, d.Submitted);
        await RequireNoteOnReviewAsync(d, statusReadOnlyByRule: how == "rule");

        var res = await PutAsync(sales03, id, new() { [d.Status] = $"opt_{d.Review}", [d.Note] = "被鎖仍想寫" });
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        var stored = await GetAsync(_admin, id);
        Text(stored, d.Note).Should().BeNull();
        Text(stored, d.Status).Should().Be($"opt_{d.Submitted}");
    }

    /// <summary>P1-02 正向：狀態可寫、真的轉移到「審查中」，同時補上這次才必填的備註，照常通過（轉移本身沒有限群組）。</summary>
    [Fact]
    public async Task Legal_transition_with_its_required_field_passes()
    {
        var d = await SetupAsync();
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "合法轉移")).GetProperty("id").GetInt64();
        await MoveAsync(d, id, d.Submitted);
        await RequireNoteOnReviewAsync(d);

        var res = await PutAsync(sales03, id, new() { [d.Status] = $"opt_{d.Review}", [d.Note] = "送審理由" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var stored = await GetAsync(_admin, id);
        Text(stored, d.Note).Should().Be("送審理由");
        Text(stored, d.Status).Should().Be($"opt_{d.Review}");

        // 狀態沒變（送回原狀態）時沒有豁免：備註照一般修改判斷
        var again = await PutAsync(app.AsUser("sales03"), id, new() { [d.Status] = $"opt_{d.Review}", [d.Note] = "審查中改" });
        again.StatusCode.Should().Be(HttpStatusCode.OK, "sales 在「審查中」的清單裡，本來就能改");
    }

    /// <summary>
    /// P1-03：sales01 同在 inv-viewer（全部、不在清單）與 sales（同群組、在「審查中」清單）。同群組範圍只算 sales 的成員，
    /// planner01（只在 inv-viewer）建立的單不能改；sales03（同在 sales）的可以。
    /// </summary>
    [Fact]
    public async Task Group_scope_counts_only_members_of_the_listed_group()
    {
        var d = await SetupAsync(salesScope: "group");
        var sales01 = app.AsUser("sales01");
        var planners = (await CreateAsync(app.AsUser("planner01"), d, "計畫員的單")).GetProperty("id").GetInt64();
        var mates = (await CreateAsync(app.AsUser("sales03"), d, "同組的單")).GetProperty("id").GetInt64();
        await MoveAsync(d, planners, d.Submitted, d.Review);
        await MoveAsync(d, mates, d.Submitted, d.Review);

        await ShouldBeStateForbidden(await PutAsync(sales01, planners, new() { [d.Note] = "改計畫員的" }), "審查中");
        (await PutAsync(sales01, mates, new() { [d.Note] = "改同組的" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// P1-04：刪除別的模組的記錄時，連帶刪除（cascade）或清空參照（setNull）會動到被鎖的單據，就整個拒絕（403、通用訊息、不帶狀態與單據）；
    /// 系統管理員照常可刪。
    /// </summary>
    [Theory]
    [InlineData("cascade")]
    [InlineData("setNull")]
    public async Task Cascade_or_set_null_into_a_locked_record_is_forbidden(string onDelete)
    {
        var parent = await CreateModule(_admin);
        await Activate(_admin, parent);
        var sales = await GroupAsync("sales");
        (await _admin.PutAsJsonAsync($"{Base}/modules/{parent}/permissions", new
        {
            groups = new[] { new { groupId = sales, privileges = Priv(true), scope = "all" } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var parentTitle = await TitleKey(_admin, parent);
        var d = await SetupAsync(refModule: parent, onDelete: onDelete);
        var sales03 = app.AsUser("sales03");
        var created = await sales03.PostAsJsonAsync($"{Base}/modules/{parent}/records", new { values = new Dictionary<string, object> { [parentTitle] = "上層" } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var parentId = (await JsonOf(created)).GetProperty("id").GetInt64();
        var doc = await sales03.PostAsJsonAsync($"{Base}/modules/{d.Key}/records",
            new { values = new Dictionary<string, object> { [d.Title] = "引用上層的單", [d.Ref] = parentId } });
        doc.StatusCode.Should().Be(HttpStatusCode.Created, await doc.Content.ReadAsStringAsync());
        var docId = (await JsonOf(doc)).GetProperty("id").GetInt64();
        await MoveAsync(d, docId, d.Submitted);

        var version = (await GetAsync(_admin, parentId)).GetProperty("rowVersion").GetString();
        await ShouldBeGenericForbidden(await sales03.DeleteAsync($"{Base}/records/{parentId}?rowVersion={version}"), CascadeLocked, "已送出", "引用上層的單");
        (await _admin.GetAsync($"{Base}/records/{parentId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetAsync(_admin, docId)).GetProperty("values").GetProperty(d.Ref).ValueKind.Should().NotBe(JsonValueKind.Null);

        (await _admin.DeleteAsync($"{Base}/records/{parentId}?rowVersion={version}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// P1-05：狀態欄位對使用者隱藏時，403 用不帶狀態名稱的通用訊息（改、刪都一樣）；讀單筆照樣帶 stateEditLocked，但不帶任何原因。
    /// </summary>
    [Fact]
    public async Task Hidden_status_gets_a_generic_message()
    {
        var sales = await GroupAsync("sales");
        var d = await SetupAsync(salesDelete: true, fields: status => [new { fieldId = status, groupId = sales, access = "hidden" }]);
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "看不到狀態的單")).GetProperty("id").GetInt64();
        await MoveAsync(d, id, d.Submitted);

        await ShouldBeGenericForbidden(await PutAsync(sales03, id, new() { [d.Note] = "改" }), NoReason, "已送出");
        var version = (await GetAsync(_admin, id)).GetProperty("rowVersion").GetString();
        await ShouldBeGenericForbidden(await sales03.DeleteAsync($"{Base}/records/{id}?rowVersion={version}"), NoReason, "已送出");
        var read = await GetAsync(sales03, id);
        read.GetProperty("stateEditLocked").GetBoolean().Should().BeTrue();
        read.GetRawText().Should().NotContain("已送出");
    }

    /// <summary>
    /// P1-05 第二輪 A：只有修改權、沒有讀取權的人看不到狀態，被擋時同樣只拿到不帶原因的通用訊息。
    /// inv-viewer 改成「新增＋修改、沒有讀取」：planner01 只在這個群組，讀取範圍退回本人，改的是自己建立的單。
    /// </summary>
    [Fact]
    public async Task Edit_without_read_gets_the_generic_message()
    {
        var d = await SetupAsync();
        var editOnly = new { read = false, add = true, edit = true, delete = true, printExport = false, pricing = false, approve = false };
        var perms = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/permissions", new
        {
            groups = new[]
            {
                new { groupId = d.Sales, privileges = Priv(), scope = "own" },
                new { groupId = d.Manager, privileges = Priv(true), scope = "all" },
                new { groupId = d.Viewer, privileges = (object)editOnly, scope = "all" }
            },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        perms.StatusCode.Should().Be(HttpStatusCode.OK, await perms.Content.ReadAsStringAsync());
        var planner = app.AsUser("planner01");
        var id = (await CreateAsync(planner, d, "只能改不能讀")).GetProperty("id").GetInt64();
        await MoveAsync(d, id, d.Submitted);

        await ShouldBeGenericForbidden(await PutAsync(planner, id, new() { [d.Note] = "改" }), NoReason, "已送出");
        var version = (await GetAsync(_admin, id)).GetProperty("rowVersion").GetString();
        await ShouldBeGenericForbidden(await planner.DeleteAsync($"{Base}/records/{id}?rowVersion={version}"), NoReason, "已送出");
    }

    /// <summary>S-02：只有刪除權（沒有修改權）的人讀單筆也帶 stateEditLocked，畫面才會收起刪除。inv-viewer 改成只讀與刪除、範圍全部。</summary>
    [Fact]
    public async Task Delete_only_reader_also_gets_the_flag()
    {
        var d = await SetupAsync();
        var deleteOnly = new { read = true, add = false, edit = false, delete = true, printExport = false, pricing = false, approve = false };
        var perms = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/permissions", new
        {
            groups = new[]
            {
                new { groupId = d.Sales, privileges = Priv(), scope = "own" },
                new { groupId = d.Manager, privileges = Priv(true), scope = "all" },
                new { groupId = d.Viewer, privileges = (object)deleteOnly, scope = "all" }
            },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        perms.StatusCode.Should().Be(HttpStatusCode.OK, await perms.Content.ReadAsStringAsync());
        var id = (await CreateAsync(_admin, d, "只能刪的人看")).GetProperty("id").GetInt64();
        await MoveAsync(d, id, d.Submitted);
        var read = await app.AsUser("planner01").GetAsync($"{Base}/records/{id}");
        read.StatusCode.Should().Be(HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
        (await JsonOf(read)).GetProperty("stateEditLocked").GetBoolean().Should().BeTrue();
    }

    /// <summary>P2-04：數字超出 decimal 範圍（1e100）不能比對時視為不同，照鎖回 403，不是 500。</summary>
    [Fact]
    public async Task Out_of_range_number_is_treated_as_changed()
    {
        var d = await SetupAsync();
        var sales03 = app.AsUser("sales03");
        var id = (await CreateAsync(sales03, d, "大數字")).GetProperty("id").GetInt64();
        (await PutAsync(sales03, id, new() { [d.Num] = 5 })).StatusCode.Should().Be(HttpStatusCode.OK);
        await MoveAsync(d, id, d.Submitted);

        var current = await GetAsync(_admin, id);
        var body = new StringContent(
            $$"""{ "values": { "{{d.Num}}": 1e100 }, "rowVersion": "{{current.GetProperty("rowVersion").GetString()}}" }""",
            System.Text.Encoding.UTF8, "application/json");
        await ShouldBeStateForbidden(await sales03.PutAsync($"{Base}/records/{id}", body), "已送出");
    }
}
