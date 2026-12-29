using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.AppTestPackagesGroupMap;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 調整群組對應（階段 5 設計 §9.3，驗收 T-V36～T-V38，#385）：預覽只列目標群組沒有或較窄的權限；套用只新增或放寬、
/// 原群組不動、更新基準的群組對應、稽核一筆；沒有權限設定權、內容過期、群組不存在、已刪的模組與欄位各自的結果。
/// 套件 gm 見 <see cref="AppTestPackagesGroupMap"/>：staff 開啟時對應「業務」（sales，成員 sales01），boss 略過；
/// 改對應的目標用「倉管」（warehouse）。
/// </summary>
[Trait("Category", "Postgres")]
public class AppGroupMapTests : IDisposable
{
    private const string Partner = "master-bp-partner";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private long Sales => _rig.GroupId("sales");
    private long Target => _rig.GroupId("warehouse");

    private async Task OpenAsync(string? staff = "map")
    {
        await _rig.ImportAsync(SharedMasterPackages.Bp);
        await _rig.ImportAsync(Gm);
        await _rig.OpenOkAsync("gm", new
        {
            groupMap = new Dictionary<string, object>
            {
                ["staff"] = staff == "map" ? new { mode = "map", groupId = Sales } : new { mode = "skip" }, ["boss"] = new { mode = "skip" }
            },
            masters = new Dictionary<string, object> { ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
        });
    }

    private Task<HttpResponseMessage> PreviewAsync(object body, HttpClient? client = null, string app = "gm") =>
        (client ?? _rig.Admin).PostAsJsonAsync($"{SharedMasterRig.Apps}/{app}/group-map/preview", body);

    private async Task<JsonElement> PreviewOkAsync(string group, long target, string app = "gm")
    {
        var res = await PreviewAsync(new { group, mode = "map", groupId = target }, app: app);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    private Task<HttpResponseMessage> ApplyAsync(string group, object body, HttpClient? client = null, string app = "gm") =>
        (client ?? _rig.Admin).PutAsJsonAsync($"{SharedMasterRig.Apps}/{app}/group-map/{group}", body);

    /// <summary>預覽後立刻套用；回套用的回應內容。</summary>
    private async Task<JsonElement> MapOkAsync(string group, long target, string app = "gm")
    {
        var token = (await PreviewOkAsync(group, target, app)).GetProperty("token").GetString();
        var res = await ApplyAsync(group, new { mode = "map", groupId = target, token }, app: app);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    private async Task<JsonElement> GetMapAsync(string app = "gm")
    {
        var res = await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/{app}/group-map");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement Row(JsonElement map, string code) =>
        map.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("code").GetString() == code);

    private Dictionary<string, long?> StoredMap(string app = "gm") => _rig.Db(db => JsonSerializer.Deserialize<Dictionary<string, long?>>(
        db.Set<AppBaseline>().AsNoTracking().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == app).Id).GroupMapJson))!;

    /// <summary>模組上全部授權列的文字快照（群組權限、範圍、欄位例外、選項範圍），比對「沒有動到別人」用。</summary>
    private List<string> Rows(string moduleKey, long? group = null) => _rig.Db(db =>
    {
        var m = db.Set<Module>().AsNoTracking().Single(x => x.Key == moduleKey);
        var fields = db.Set<Field>().AsNoTracking().Where(f => f.ModuleId == m.Id).Select(f => f.Id).ToList();
        var options = db.Set<FieldOption>().AsNoTracking().Where(o => fields.Contains(o.FieldId)).Select(o => o.Id).ToList();
        return db.Set<GroupProgramPrivilege>().AsNoTracking().Where(p => p.ProgramCode == m.ProgramCode).ToList()
                .Select(p => (p.GroupId, $"p:{p.GroupId}:{p.CanRead}{p.CanAdd}{p.CanEdit}{p.CanDelete}{p.CanPrint}{p.CanAmt}{p.CanApprove}"))
            .Concat(db.Set<ModuleDataScope>().AsNoTracking().Where(s => s.ModuleId == m.Id).ToList().Select(s => (s.GroupId, $"s:{s.GroupId}:{s.Scope}")))
            .Concat(db.Set<FieldPermission>().AsNoTracking().Where(f => fields.Contains(f.FieldId)).ToList().Select(f => (f.GroupId, $"f:{f.FieldId}:{f.GroupId}:{f.Access}")))
            .Concat(db.Set<FieldOptionScope>().AsNoTracking().Where(o => options.Contains(o.OptionId)).ToList().Select(o => (o.GroupId, $"o:{o.OptionId}:{o.GroupId}")))
            .Where(x => group is null || x.GroupId == group).Select(x => x.Item2).Order(StringComparer.Ordinal).ToList();
    });

    /// <summary>管理員在權限頁改模組權限：拿 GET 的內容改完原樣送回。</summary>
    private async Task SavePermissionsAsync(string moduleKey, Action<JsonNode> change)
    {
        var body = JsonNode.Parse(await _rig.Admin.GetStringAsync($"{Base}/modules/{moduleKey}/permissions"))!;
        change(body);
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{moduleKey}/permissions", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private static JsonObject Grant(long group, string scope, params string[] actions)
    {
        var p = new JsonObject();
        foreach (var a in new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }) p[a] = actions.Contains(a);
        return new JsonObject { ["groupId"] = group, ["privileges"] = p, ["scope"] = scope };
    }

    /// <summary>整組換掉（權限頁的 groups 每個群組都列，沒授權的是全空）。</summary>
    private static void SetGroup(JsonNode body, JsonObject grant)
    {
        var groups = body["groups"]!.AsArray();
        foreach (var g in groups.Where(g => g!["groupId"]!.GetValue<long>() == grant["groupId"]!.GetValue<long>()).ToList()) groups.Remove(g);
        groups.Add(grant);
    }

    private static List<string> Actions(JsonElement change) => change.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!).ToList();

    private static List<string> Strings(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(a => a.GetString()!).ToList();

    private static JsonElement ModuleOf(JsonElement preview, string key) =>
        preview.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("moduleKey").GetString() == key);

    private long FieldId(string name) => _rig.Db(db => db.Set<AppField>().AsNoTracking().Single(f => f.Name == name).FieldId);
    private long OptionId(string name) => _rig.Db(db => db.Set<AppOption>().AsNoTracking().Single(f => f.Name == name).OptionId);

    // ---- 清單 ----

    [Fact]
    public async Task Get_ListsEveryPackageGroup_WithItsStatus_AndSubstitutionsOnlyForUnmapped()
    {
        await OpenAsync();

        var map = await GetMapAsync();

        map.GetProperty("available").GetBoolean().Should().BeTrue();
        var staff = Row(map, "staff");
        staff.GetProperty("status").GetString().Should().Be("mapped");
        staff.GetProperty("groupId").GetInt64().Should().Be(Sales);
        staff.GetProperty("substitutions").GetArrayLength().Should().Be(0);
        var boss = Row(map, "boss");
        boss.GetProperty("status").GetString().Should().Be("unmapped");
        var substitution = boss.GetProperty("substitutions").EnumerateArray().Should().ContainSingle().Subject;
        substitution.GetProperty("flow").GetString().Should().Be("gm-doc-ok");
        substitution.GetProperty("moduleKey").GetString().Should().Be("gm-doc");
    }

    [Fact]
    public async Task Get_MappedGroupDeleted_IsMissing()
    {
        await OpenAsync();
        await MapOkAsync("boss", Target);
        (await _rig.Admin.DeleteAsync($"{Base}/admin/groups/{Target}")).IsSuccessStatusCode.Should().BeTrue();

        Row(await GetMapAsync(), "boss").GetProperty("status").GetString().Should().Be("missing");
    }

    [Fact]
    public async Task Template_HasNoGroupMap_AndPreviewIs409()
    {
        await _rig.ImportAsync(AppTestPackagesV6.Master);
        await _rig.ImportAsync(AppTestPackagesTemplate.TplA);
        await _rig.OpenOkAsync("tpl-a", new
        {
            groupMap = new Dictionary<string, object> { ["staff"] = new { mode = "create" } },
            masters = new Dictionary<string, object> { ["partner-lite"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
        });

        (await GetMapAsync("tpl-a")).GetProperty("available").GetBoolean().Should().BeFalse();
        (await PreviewAsync(new { group = "staff", mode = "map", groupId = Target }, app: "tpl-a")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    // ---- T-V36 預覽與套用 ----

    [Fact]
    public async Task TV36_Preview_ListsOnlyWhatTheTargetLacks_AndWritesNothing()
    {
        await OpenAsync();
        // 目標已有讀取（本人）：套件給 staff 讀、新增、修改（全部）
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(Target, "own", "read")));
        var before = Rows("gm-doc");

        var preview = await PreviewOkAsync("staff", Target);

        var changes = ModuleOf(preview, "gm-doc").GetProperty("changes").EnumerateArray().ToList();
        var added = changes.Single(c => c.GetProperty("added").GetBoolean());
        Actions(added).Should().Equal("add", "edit");
        Strings(added, "after").Should().Equal("all");
        var widened = changes.Single(c => !c.GetProperty("added").GetBoolean());
        Actions(widened).Should().Equal("read");
        Strings(widened, "before").Should().Equal("own");
        Strings(widened, "after").Should().Equal("all");
        preview.GetProperty("currentGroupId").GetInt64().Should().Be(Sales);
        preview.GetProperty("skipped").GetArrayLength().Should().Be(0);
        Rows("gm-doc").Should().Equal(before);
        StoredMap()["staff"].Should().Be(Sales);
    }

    [Fact]
    public async Task TV36_Apply_AddsToTheTarget_KeepsTheOriginalGroup_UpdatesTheBaseline_AndAuditsOnce()
    {
        await OpenAsync();
        var original = Rows("gm-doc", Sales);
        var originalOnMaster = Rows(Partner, Sales);

        await MapOkAsync("staff", Target);

        Rows("gm-doc", Sales).Should().Equal(original);
        Rows(Partner, Sales).Should().Equal(originalOnMaster);
        // 目標群組與原群組得到同樣的模組權限、範圍、欄位例外與選項範圍
        Rows("gm-doc", Target).Should().Equal(original.Select(r => r.Replace($":{Sales}", $":{Target}")));
        StoredMap().Should().Contain("staff", Target).And.Contain("boss", null);
        var audit = _rig.Db(db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == "app.groupMap").ToList())
            .Should().ContainSingle().Subject;
        audit.TargetId.Should().Be("gm");
        audit.SummaryJson.Should().Contain("staff").And.Contain($"gm-doc/group:{Target}.edit").And.Contain($"{Sales}");
        await _rig.AssertIntegrityAsync();
        // 再預覽一次：沒有可加的
        var again = await PreviewOkAsync("staff", Target);
        foreach (var list in new[] { "modules", "fields", "options" }) again.GetProperty(list).GetArrayLength().Should().Be(0, list);
    }

    [Fact]
    public async Task Apply_OnlyAddsOrWidens_CustomerGrantsStay()
    {
        await OpenAsync();
        var cost = FieldId("doc.cost");
        // 目標已有套件沒給的刪除與價格、欄位沒有限制、範圍全部
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(Target, "all", "read", "delete", "pricing")));

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        Rows("gm-doc", Target).Should().Contain($"p:{Target}:TrueTrueTrueTrueFalseTrueFalse").And.Contain($"s:{Target}:All");
        // 套件對 staff 隱藏成本，但目標群組現在看得到：不寫隱藏、列在沒有套用；原本就不能改，所以唯讀不算收緊
        Rows("gm-doc", Target).Should().Contain($"f:{cost}:{Target}:ReadOnly");
        preview.GetProperty("notApplied").EnumerateArray()
            .Should().Contain(n => n.GetProperty("kind").GetString() == "field" && n.GetProperty("reason").GetString() == "wouldTighten");
    }

    [Fact]
    public async Task FieldRestriction_NotAdded_WhenAMemberCanReadThroughAnotherGroup()
    {
        await OpenAsync();
        var cost = FieldId("doc.cost");
        // sales01 另外加入目標群組：他經「業務主管」看得到成本；替目標群組寫隱藏會讓他看不到
        var lead = _rig.GroupId("sales-manager");
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(lead, "all", "read")));
        _rig.Db(db =>
        {
            foreach (var g in new[] { lead, Target })
                if (!db.Set<UserGroupMapping>().Any(m => m.GroupId == g && m.UserId == "sales01"))
                    db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = g, UserId = "sales01" });
        });

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        Rows("gm-doc", Target).Should().NotContain($"f:{cost}:{Target}:Hidden");
        preview.GetProperty("notApplied").EnumerateArray().Select(n => n.GetProperty("reason").GetString()).Should().Contain("wouldTighten");
    }

    [Fact]
    public async Task HiddenField_IsRelaxedToReadOnly_NeverTheOtherWay()
    {
        await OpenAsync();
        var (cost, memo) = (FieldId("doc.cost"), FieldId("doc.memo"));
        // 套件：成本隱藏、備註唯讀；目標現況反過來
        await SavePermissionsAsync("gm-doc", b =>
        {
            b["fields"]!.AsArray().Add(new JsonObject { ["fieldId"] = cost, ["groupId"] = Target, ["access"] = "readOnly" });
            b["fields"]!.AsArray().Add(new JsonObject { ["fieldId"] = memo, ["groupId"] = Target, ["access"] = "hidden" });
        });

        await MapOkAsync("staff", Target);

        Rows("gm-doc", Target).Should().Contain($"f:{cost}:{Target}:ReadOnly").And.Contain($"f:{memo}:{Target}:ReadOnly");
    }

    [Fact]
    public async Task OptionScope_IsJoined_ButAnOpenOptionIsNotRestricted()
    {
        await OpenAsync();
        var (vip, normal) = (OptionId("doc.vip"), OptionId("doc.normal"));
        // 客戶把 normal 的選項範圍整個拿掉（人人可選）：加列會收緊別人
        await SavePermissionsAsync("gm-doc", b =>
        {
            var options = b["options"]!.AsArray();
            foreach (var o in options.Where(o => o!["optionId"]!.GetValue<long>() == normal).ToList()) options.Remove(o);
        });

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        preview.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("optionId").GetInt64()).Should().Equal(vip);
        Rows("gm-doc").Should().Contain($"o:{vip}:{Target}").And.NotContain(r => r.StartsWith($"o:{normal}:", StringComparison.Ordinal));
        preview.GetProperty("notApplied").EnumerateArray().Should().Contain(n => n.GetProperty("kind").GetString() == "option");
    }

    [Fact]
    public async Task Contribution_GrantsOnTheMaster_ThroughSourceRecords()
    {
        await OpenAsync();

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        Actions(ModuleOf(preview, Partner).GetProperty("changes")[0]).Should().Contain("read");
        var gm = _rig.Db(db => db.Set<App>().Single(a => a.Key == "gm").Id);
        _rig.Db(db => db.Set<AppGrant>().AsNoTracking().Where(g => g.AppId == gm && g.GroupId == Target).Select(g => g.Action).ToList())
            .Should().BeEquivalentTo([PermissionAction.Read, PermissionAction.Edit]);
        // 貢獻欄位可看見、主檔基本欄位（電話）的收緊記成這個積木包的來源
        var grade = FieldId("bp/partner.grade");
        preview.GetProperty("fields").EnumerateArray().Should().Contain(f => f.GetProperty("fieldId").GetInt64() == grade && f.GetProperty("after").GetString() == "visible");
        _rig.Db(db => db.Set<FieldGrant>().AsNoTracking().Any(g => g.FieldId == grade && g.GroupId == Target && g.AppId == gm)).Should().BeTrue();
        _rig.Db(db => db.Set<MasterFieldRestriction>().AsNoTracking().Any(r => r.GroupId == Target && r.AppId == gm && r.Access == FieldAccess.Hidden)).Should().BeTrue();
        await _rig.AssertIntegrityAsync();
        // 之後任何一次重算結果不變
        var rows = Rows(Partner);
        await _rig.RecalcAllAsync();
        Rows(Partner).Should().Equal(rows);
    }

    [Fact]
    public async Task MasterApp_StewardCanBeMapped()
    {
        await OpenAsync();

        await MapOkAsync("steward", Target, "bp");

        StoredMap("bp")["steward"].Should().Be(Target);
        Rows(Partner, Target).Should().Contain($"p:{Target}:TrueTrueTrueTrueTrueTrueTrue");
        await _rig.AssertIntegrityAsync();
    }

    [Fact]
    public async Task ClosedApp_CanBeMapped_WriteActionsTakeEffectAfterReopen()
    {
        await OpenAsync();
        await _rig.CloseOkAsync("gm");

        Actions(ModuleOf(await PreviewOkAsync("staff", Target), Partner).GetProperty("changes")[0]).Should().Contain("edit");
        await MapOkAsync("staff", Target);
        await _rig.AssertIntegrityAsync();
        Rows(Partner, Target).Should().Contain($"p:{Target}:TrueFalseFalseFalseFalseFalseFalse");
        await _rig.ReopenOkAsync("gm");

        Rows(Partner, Target).Should().Contain($"p:{Target}:TrueFalseTrueFalseFalseFalseFalse");
    }

    [Fact]
    public async Task SkippedGroup_CanBeMapped_AndTheSubstitutionsAreReturned()
    {
        await OpenAsync();

        var preview = await PreviewOkAsync("boss", Target);

        preview.GetProperty("substitutions").GetArrayLength().Should().Be(1);
        (await MapOkAsync("boss", Target)).GetProperty("substitutions").GetArrayLength().Should().Be(1);
        // 簽核流程不跟著改：來源仍是開啟時的頂替
        Row(await GetMapAsync(), "boss").GetProperty("status").GetString().Should().Be("mapped");
    }

    // ---- 建立新群組 ----

    [Fact]
    public async Task Create_MakesTheGroup_AndGivesItThePermissions()
    {
        await OpenAsync();
        var res = await PreviewAsync(new { group = "staff", mode = "create", name = "業務二組" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var token = (await JsonOf(res)).GetProperty("token").GetString();

        var applied = await ApplyAsync("staff", new { mode = "create", name = "業務二組", token });

        applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync() + _rig.LastError());
        var id = StoredMap()["staff"]!.Value;
        id.Should().NotBe(Sales);
        _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().Single(g => g.Id == id).NameI18n.Resolve("zh-TW")).Should().Be("業務二組");
        Rows("gm-doc", id).Should().Equal(Rows("gm-doc", Sales).Select(r => r.Replace($":{Sales}", $":{id}")));
        _rig.Db(db => db.Set<AuditLogEntry>().AsNoTracking().Count(a => a.Action == "group.create")).Should().Be(0, "只有外層的調整對應寫一筆稽核");
    }

    [Fact]
    public async Task Create_WithATakenName_SuggestsMapping()
    {
        await OpenAsync();
        var name = _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().Single(g => g.Id == Sales).NameI18n.Resolve("zh-TW"));

        var res = await PreviewAsync(new { group = "staff", mode = "create", name });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("對應現有群組");
    }

    // ---- 負向 ----

    [Fact]
    public async Task TV37_WithoutPermissionAdmin_Is403_AndNothingChanges()
    {
        await OpenAsync();
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        // 只有設計器、沒有權限設定（SYS00001）的人
        _rig.Db(db =>
        {
            db.Set<AppUser>().Add(new AppUser { UserId = "designer-only", DisplayName = "設計者" });
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "designer-only", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
        });
        var designer = _rig.App.AsUser("designer-only");
        var before = Rows("gm-doc");

        (await ApplyAsync("staff", new { mode = "map", groupId = Target, token }, designer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PreviewAsync(new { group = "staff", mode = "map", groupId = Target }, designer)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        Rows("gm-doc").Should().Equal(before);
        StoredMap()["staff"].Should().Be(Sales);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0000")]
    public async Task Apply_WithoutAValidToken_Is409Stale(string? token)
    {
        await OpenAsync();

        var res = await ApplyAsync("staff", new { mode = "map", groupId = Target, token });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("groupMapStale");
        StoredMap()["staff"].Should().Be(Sales);
    }

    [Fact]
    public async Task Apply_AfterPermissionsChanged_Is409Stale()
    {
        await OpenAsync();
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(Target, "own", "read")));
        var before = Rows("gm-doc");

        var res = await ApplyAsync("staff", new { mode = "map", groupId = Target, token });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Rows("gm-doc").Should().Equal(before);
    }

    [Fact]
    public async Task Apply_AfterTheMapWasChangedByAnother_Is409Stale()
    {
        await OpenAsync();
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        await MapOkAsync("staff", Target);

        (await ApplyAsync("staff", new { mode = "map", groupId = Target, token })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Token_IsBoundToTheChosenGroup()
    {
        await OpenAsync();
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();

        (await ApplyAsync("staff", new { mode = "map", groupId = _rig.GroupId("floor"), token })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task InvalidRequests_AreRejected()
    {
        await OpenAsync();

        (await PreviewAsync(new { group = "staff", mode = "map", groupId = 999999 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ApplyAsync("staff", new { mode = "map", groupId = 999999, token = "x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PreviewAsync(new { group = "staff", mode = "map" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PreviewAsync(new { group = "staff", mode = "skip" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PreviewAsync(new { group = "staff", mode = "create", name = " " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PreviewAsync(new { group = "nobody", mode = "map", groupId = Target })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PreviewAsync(new { group = "staff", mode = "map", groupId = Target }, app: "nope")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- T-V38 已刪的模組與欄位 ----

    [Fact]
    public async Task TV38_DeletedModuleAndField_AreSkipped_TheRestApplies()
    {
        await OpenAsync();
        var cost = FieldId("doc.cost");
        (await _rig.Admin.PostAsync($"{Base}/modules/gm-extra/deactivate", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        await DeleteOkAsync($"{Base}/modules/gm-extra");
        await _rig.SetFieldStatusOkAsync(cost, "Inactive");
        await DeleteOkAsync($"{Base}/fields/{cost}");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        preview.GetProperty("skipped").EnumerateArray().Select(s => $"{s.GetProperty("kind").GetString()}:{s.GetProperty("code").GetString()}")
            .Should().BeEquivalentTo(["module:extra", "field:doc.cost"]);
        Rows("gm-doc", Target).Should().Contain($"p:{Target}:TrueTrueTrueFalseFalseFalseFalse");
    }

    // ---- 整合 ----

    /// <summary>生產的訂單整合事件帶通知群組（amend.notify）；改了對應之後，重試不會把它當成定義被改過而受阻，通知對象也維持原樣。</summary>
    [Fact]
    public async Task RemappingANotifiedGroup_DoesNotBlockTheIntegration()
    {
        await _rig.OpenOkAsync("sales", new { groupMap = new Dictionary<string, object>() });
        await _rig.OpenOkAsync("production", new { groupMap = new Dictionary<string, object> { ["planner"] = new { mode = "map", groupId = _rig.GroupId("planner") } } });
        var integration = _rig.Db(db => db.Set<ModuleEvent>().AsNoTracking().ToList().Single(e => e.Definition.Amend?.NotifyGroupIds is { Count: > 0 }));
        var detail = await GetOkAsync(_rig.App, _rig.Admin, $"{SharedMasterRig.Apps}/production");
        var row = detail.GetProperty("integrations").EnumerateArray()
            .Single(i => i.GetProperty("catchUp").EnumerateArray().Any(c => c.GetProperty("event").GetString() == integration.Key));
        row.GetProperty("status").GetString().Should().Be("Active");

        await MapOkAsync("planner", Target, "production");
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/production/integrations/{row.GetProperty("code").GetString()}/retry", null);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("integrations").EnumerateArray().Single(i => i.GetProperty("code").GetString() == row.GetProperty("code").GetString())
            .GetProperty("status").GetString().Should().Be("Active");
        _rig.Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == integration.Key)).Definition.Amend!.NotifyGroupIds
            .Should().Equal(_rig.GroupId("planner"));
    }

    private async Task DeleteOkAsync(string url)
    {
        var res = await _rig.Admin.DeleteAsync(url);
        if (!res.IsSuccessStatusCode) res = await _rig.Admin.DeleteAsync($"{url}?purged=0");
        res.IsSuccessStatusCode.Should().BeTrue($"{url} → {(int)res.StatusCode} {await res.Content.ReadAsStringAsync()}");
    }
}
