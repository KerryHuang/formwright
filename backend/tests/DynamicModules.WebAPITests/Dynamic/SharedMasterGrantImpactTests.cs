using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.AppTestPackagesGroupMap;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #570：開啟與更新積木包寫共用主檔的群組權限時，和調整群組對應用同一套比對——成員不能失去原本的權限，也不能得到套件沒給的。
/// 不能套就整組不給（開啟、更新本身照做），預覽與回應的 masterNotApplied 列出項目與原因。
/// 套件 gi 需要主檔 bp（多一個金額欄位「信用額度」）；先由 seed 積木包把 bp 開起來，目標群組 crew 的既有權限由管理員在權限頁設定。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SharedMasterGrantImpactTests : IDisposable
{
    private const string Partner = "master-bp-partner", Phone = "bp/partner.phone";
    private readonly SharedMasterRig _rig = new();
    private long _crew;

    public void Dispose() => _rig.Dispose();

    // ---- 套件 ----

    /// <summary>groups：群組代號 → 對往來對象的動作（null 不給）、範圍、電話的限制（null 不限制；<c>credit:hidden</c> 是限制信用額度，<c>cost:hidden</c> 是限制自己貢獻的成本，可用逗號列幾項）。沒有任何一項就不貢獻主檔。</summary>
    private static string Package(string id, string version, string? extraField, params (string Group, string? Actions, string Scope, string? Phone)[] groups)
    {
        JsonObject Privileges(string actions)
        {
            var on = actions.Split('+');
            var p = new JsonObject();
            foreach (var a in new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }) p[a] = on.Contains(a);
            return p;
        }
        var permissions = new JsonArray([.. groups.Where(g => g.Actions is not null)
            .Select(g => (JsonNode)new JsonObject { ["group"] = g.Group, ["scope"] = g.Scope, ["privileges"] = Privileges(g.Actions!) })]);
        var access = new JsonArray([.. groups.Where(g => g.Phone is not null)
            .SelectMany(g => g.Phone!.Split(',').Select(a => (JsonNode)new JsonObject
                { ["field"] = a.Contains(':') ? $"bp/partner.{a.Split(':')[0]}" : Phone, ["group"] = g.Group, ["access"] = a.Split(':')[^1] }))]);
        // 一個欄位，或幾個欄位的陣列
        var extra = extraField is null ? new JsonArray() : JsonNode.Parse(extraField)!;
        var fields = extra as JsonArray ?? new JsonArray(extra);
        var contributes = permissions.Count + access.Count + fields.Count > 0;
        return new JsonObject
        {
            ["format"] = "formwright-app", ["formatVersion"] = 8,
            ["manifest"] = new JsonObject
            {
                ["id"] = id, ["version"] = version, ["name"] = new JsonObject { ["zh-TW"] = id },
                ["requires"] = new JsonObject { ["masters"] = new JsonArray(new JsonObject { ["id"] = "bp", ["modules"] = new JsonArray("partner") }) }
            },
            ["groups"] = new JsonArray([.. groups.Select(g => (JsonNode)new JsonObject { ["code"] = g.Group, ["name"] = new JsonObject { ["zh-TW"] = g.Group } })]),
            ["modules"] = new JsonArray(JsonNode.Parse($$"""
                { "code": "note", "key": "{{id}}-note", "name": { "zh-TW": "筆記" }, "kind": "standalone", "titleField": "title",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [ { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
                  "permissions": [ { "group": "{{groups[0].Group}}", "scope": "all", "privileges": {{Privileges("read").ToJsonString()}} } ] }
                """)),
            ["contributions"] = !contributes ? new JsonArray() : new JsonArray(new JsonObject
            {
                ["master"] = "bp", ["module"] = "partner", ["block"] = new JsonObject { ["code"] = id, ["name"] = new JsonObject { ["zh-TW"] = id } },
                ["fields"] = fields, ["permissions"] = permissions, ["fieldAccess"] = access
            })
        }.ToJsonString();
    }

    private const string Fee = """{ "code": "fee", "type": "currency", "label": { "zh-TW": "合約金額" }, "config": { "scale": 0 } }""";

    private static object Body(params (string Code, long Group)[] map) => new
    {
        groupMap = map.ToDictionary(m => m.Code, m => (object)new { mode = "map", groupId = m.Group }),
        masters = new Dictionary<string, object> { ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
    };

    /// <summary>先由另一個積木包把主檔開起來，才有既有權限可以比；seed 自己不給任何人主檔的權限。</summary>
    private async Task MasterAsync()
    {
        await _rig.ImportAsync(BpPriced);
        await _rig.ImportAsync(Package("seed", "1.0.0", null, ("s", null, "all", null)));
        await _rig.OpenOkAsync("seed", Body(("s", _rig.GroupId("qa"))));
        _crew = AddGroup("crew");
    }

    // ---- 人、群組、權限 ----

    private long AddGroup(string key) => _rig.Db(db =>
    {
        var g = new PermissionGroup { Key = key, NameI18n = new I18nText([KeyValuePair.Create("zh-TW", key)]) };
        db.Set<PermissionGroup>().Add(g);
        db.SaveForTests();
        return g.Id;
    });

    private void AddUser(string id, params long[] groups) => _rig.Db(db =>
    {
        db.Set<AppUser>().Add(new AppUser { UserId = id, DisplayName = id });
        foreach (var g in groups) db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = g, UserId = id });
    });

    /// <summary>管理員在權限頁給群組逐動作的範圍（<c>read:own,pricing:all</c>）。</summary>
    private async Task GrantAsync(long group, string rows)
    {
        var body = JsonNode.Parse(await _rig.Admin.GetStringAsync($"{Base}/modules/{Partner}/permissions"))!;
        var scopes = rows.Split(',').Select(r => r.Split(':')).ToDictionary(r => r[0], r => r[1]);
        var p = new JsonObject();
        foreach (var a in new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }) p[a] = scopes.ContainsKey(a);
        var groups = body["groups"]!.AsArray();
        foreach (var g in groups.Where(g => g!["groupId"]!.GetValue<long>() == group).ToList()) groups.Remove(g);
        groups.Add(new JsonObject
        {
            ["groupId"] = group, ["privileges"] = p, ["scope"] = scopes.GetValueOrDefault("read") ?? "own",
            ["actionScopes"] = new JsonArray([.. scopes.Select(s => (JsonNode)new JsonObject { ["action"] = s.Key, ["scope"] = s.Value })])
        });
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{Partner}/permissions", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<long> PartnerAsync(string owner)
    {
        var id = (await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
        {
            [_rig.FieldKey("bp", "partner.name")] = "甲公司", [_rig.FieldKey("bp", "partner.phone")] = "02-1234-5678", [_rig.FieldKey("bp", "partner.credit")] = 5000
        })).GetProperty("id").GetInt64();
        _rig.Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).OwnerUserId = owner; });
        return id;
    }

    /// <summary>這個人經讀取 API 看得到的欄位（name、phone、credit）；讀不到記錄是空的。</summary>
    private async Task<List<string>> SeenAsync(string user, long record)
    {
        var res = await _rig.App.AsUser(user).GetAsync($"{Base}/records/{record}");
        if (!res.IsSuccessStatusCode) return [];
        var values = (await JsonOf(res)).GetProperty("values");
        return [.. new[] { "credit", "name", "phone" }.Where(n => values.TryGetProperty(_rig.FieldKey("bp", $"partner.{n}"), out var v) && v.ValueKind != JsonValueKind.Null)];
    }

    /// <summary>積木包 gi 在主檔留下的來源記錄（動作、欄位可見、欄位收緊）。</summary>
    private List<string> SourcesOfGi() => _rig.Db(db =>
    {
        var app = db.Set<App>().AsNoTracking().Single(a => a.Key == "gi").Id;
        return db.Set<AppGrant>().AsNoTracking().Where(g => g.AppId == app).ToList().Select(g => $"{g.GroupId}:{g.Action}:{g.Scope}")
            .Concat(db.Set<FieldGrant>().AsNoTracking().Where(g => g.AppId == app).ToList().Select(g => $"{g.GroupId}:visible"))
            .Concat(db.Set<MasterFieldRestriction>().AsNoTracking().Where(g => g.AppId == app).ToList().Select(g => $"{g.GroupId}:phone:{g.Access}"))
            .Order(StringComparer.Ordinal).ToList();
    });

    // ---- 開啟、更新兩條路徑共用 ----

    private static List<string> NotApplied(JsonElement e) => e.GetProperty("masterNotApplied").EnumerateArray()
        .Select(n => (Group: n.GetProperty("groupName").GetProperty("zh-TW").GetString(), Item: n.GetProperty("item")))
        .Select(n => $"{n.Group}:{n.Item.GetProperty("kind").GetString()}:{n.Item.GetProperty("wanted").GetString()}:{n.Item.GetProperty("reason").GetString()}")
        .Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// open：直接開啟；upgrade：先開一份沒有貢獻主檔的 1.0.0，再更新到帶貢獻的 1.1.0（整筆貢獻是新的）。
    /// 回傳（預覽列出的不套用項目, 實際套用回應列出的）。
    /// </summary>
    private async Task<(List<string> Preview, List<string> Applied)> GiveAsync(string path, (string Code, long Group)[] map,
        string? extraField, params (string Group, string? Actions, string Scope, string? Phone)[] groups)
    {
        if (path == "open")
        {
            await _rig.ImportAsync(Package("gi", "1.0.0", extraField, groups));
            var preview = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/packages/gi/preview", Body(map));
            preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync() + _rig.LastError());
            var opened = await _rig.OpenAsync("gi", Body(map));
            opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync() + _rig.LastError());
            return (NotApplied(await JsonOf(preview)), NotApplied(await JsonOf(opened)));
        }
        await _rig.ImportAsync(Package("gi", "1.0.0", null, [.. groups.Select(g => (g.Group, (string?)null, "all", (string?)null))]));
        await _rig.OpenOkAsync("gi", Body(map));
        var next = await UpgradePreviewAsync(Package("gi", "1.1.0", extraField, groups));
        var done = await UpgradeOkAsync(next);
        // 預覽那一項列出的附帶權限要等於實際寫下的，整組不給、收緊降級都算在內
        var shown = next.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "contribution:bp/partner")
            .GetProperty("attachedPermissions").EnumerateArray()
            .Select(a => (Group: a.GetProperty("groupId").GetInt64(), Effect: a.GetProperty("effect").GetString()!, Scope: a.TryGetProperty("scope", out var scope) ? scope.GetString() : null))
            .Where(a => a.Effect != "visible" || extraField is not null)
            .Select(a => $"{a.Group}:{(a.Effect is "hidden" or "readOnly" ? $"phone:{a.Effect}" : a.Effect == "visible" ? a.Effect : $"{a.Effect}:{a.Scope}")}".ToLowerInvariant());
        // 附帶權限不寫是哪個欄位；對自己貢獻欄位的限制記在權限頁，不是來源記錄
        var own = _rig.Db(db =>
        {
            var app = db.Set<App>().AsNoTracking().Single(a => a.Key == "gi").Id;
            var fields = db.Set<AppField>().AsNoTracking().Where(f => f.AppId == app && f.Name.StartsWith("bp/")).Select(f => f.FieldId).ToList();
            return db.Set<FieldPermission>().AsNoTracking().Where(p => fields.Contains(p.FieldId)).ToList().Select(p => $"{p.GroupId}:phone:{p.Access}").ToList();
        });
        // 「看得到」預覽每個群組列一筆，實際是每個貢獻欄位一筆
        var written = SourcesOfGi().Concat(own).Select(x => x.ToLowerInvariant()).ToList();
        shown.Should().BeEquivalentTo(written.Where(x => !x.EndsWith(":visible", StringComparison.Ordinal)).Concat(written.Where(x => x.EndsWith(":visible", StringComparison.Ordinal)).Distinct()));
        return (NotApplied(next), NotApplied(done));
    }

    private async Task<JsonElement> UpgradePreviewAsync(string package)
    {
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/gi/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    private async Task<JsonElement> UpgradeOkAsync(JsonElement preview)
    {
        var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("defaultSelected").GetBoolean()).Select(i => i.GetProperty("id").GetString()).ToList();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/gi/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    /// <summary>
    /// 套件自己的新欄位照群組在主檔上原有的讀取與修改範圍走，不算多得：群組因別的積木包能修改主檔，套件只給讀取也照樣給得到（同開啟，更新設計審查 M2）；
    /// 群組原本讀得到全部，套件只給本人，新欄位也跟著全部看得到（共用主檔設計 §6 的聯集）。金額例外，見下面的測試。
    /// 否則一個群組身兼兩個積木包的角色就拿不到第二個積木包的欄位（示範站：生管能改品項，請購帶不出主供應商）。
    /// </summary>
    [Theory]
    [InlineData("open", "read:all,edit:all", "read", "all")]
    [InlineData("upgrade", "read:all,edit:all", "read", "all")]
    [InlineData("open", "read:all", "read+edit", "own")]
    [InlineData("upgrade", "read:all", "read+edit", "own")]
    public async Task I570_TheNewFieldsOfThePackage_FollowWhatTheGroupAlreadyHas(string path, string existing, string actions, string scope)
    {
        await MasterAsync();
        AddUser("m01", _crew);
        await GrantAsync(_crew, existing);

        var (preview, applied) = await GiveAsync(path, [("g", _crew)],
            """{ "code": "grade", "type": "text", "label": { "zh-TW": "等級" }, "config": {} }""", ("g", actions, scope, null));

        preview.Should().BeEmpty();
        applied.Should().BeEmpty();
        SourcesOfGi().Should().BeEquivalentTo([.. actions.Split('+').Select(a => $"{_crew}:{(a == "read" ? "Read" : "Edit")}:{(scope == "all" ? "All" : "Own")}"), $"{_crew}:visible"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>失去價格：群組原有讀取與價格（都只及本人），套件給讀取（全部）、沒給價格——讀取範圍大過價格範圍，金額整個被遮。</summary>
    [Theory]
    [InlineData("open")]
    [InlineData("upgrade")]
    public async Task I570_WideningRead_MustNotTakeAwayPricing(string path)
    {
        await MasterAsync();
        AddUser("m01", _crew);
        await GrantAsync(_crew, "read:own,pricing:own");
        var mine = await PartnerAsync("m01");
        (await SeenAsync("m01", mine)).Should().Equal("credit", "name", "phone");

        var (preview, applied) = await GiveAsync(path, [("g", _crew)], null, ("g", "read", "all", null));

        (await SeenAsync("m01", mine)).Should().Equal("credit", "name", "phone");
        preview.Should().Equal("crew:access:all:wouldTighten");
        applied.Should().Equal(preview);
        SourcesOfGi().Should().BeEmpty("整組不給");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>多得權限：群組原有讀取（本人）與價格（全部），套件給讀取（全部）、沒給價格——套下去會看到全部記錄的金額。</summary>
    [Theory]
    [InlineData("open")]
    [InlineData("upgrade")]
    public async Task I570_WideningRead_MustNotOpenUpAmountsThePackageNeverGave(string path)
    {
        await MasterAsync();
        AddUser("m01", _crew);
        await GrantAsync(_crew, "read:own,pricing:all");
        var foreign = await PartnerAsync("admin");
        (await SeenAsync("m01", foreign)).Should().BeEmpty();

        var (preview, applied) = await GiveAsync(path, [("g", _crew)], null, ("g", "read", "all", null));

        (await SeenAsync("m01", foreign)).Should().NotContain("credit", "套件沒有給價格");
        preview.Should().Equal("crew:access:all:wouldExceed");
        applied.Should().Equal(preview);
        SourcesOfGi().Should().BeEmpty();
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 失去欄位：套件對群組隱藏電話，成員原本經另一個群組看得到。限制套不上；群組自己原本看不到電話的話，連讀取也不能給（會露出電話）。
    /// </summary>
    [Theory]
    [InlineData("open", false)]
    [InlineData("open", true)]
    [InlineData("upgrade", false)]
    [InlineData("upgrade", true)]
    public async Task I570_HidingAField_MustNotTakeItFromMembersWhoSeeItElsewhere(string path, bool crewReads)
    {
        await MasterAsync();
        var lead = AddGroup("lead");
        AddUser("lead01", _crew, lead);
        AddUser("plain01", _crew);
        await GrantAsync(lead, "read:all");
        if (crewReads) await GrantAsync(_crew, "read:all");
        var record = await PartnerAsync("admin");
        var before = await SeenAsync("plain01", record);

        var (preview, applied) = await GiveAsync(path, [("g", _crew)], null, ("g", "read", "all", "hidden"));

        (await SeenAsync("lead01", record)).Should().Contain("phone", "經 lead 原本就看得到");
        (await SeenAsync("plain01", record)).Should().Equal(before);
        preview.Should().Equal(crewReads ? ["crew:field:hidden:wouldTighten"] : ["crew:access:all:fieldExposed", "crew:field:hidden:wouldTighten"]);
        applied.Should().Equal(preview);
        SourcesOfGi().Should().Equal(crewReads ? [$"{_crew}:Read:All", $"{_crew}:phone:ReadOnly"] : [], "隱藏套不上時退成唯讀，和調整群組對應相同");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>更新只多了一項基本欄位的限制：有成員經別的群組看得到，這一項不能勾並說明原因；沒有就照常可以套。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I570_UpgradeItemThatRestrictsABaseField_IsNotApplicable_WhenAMemberWouldLoseIt(bool seesElsewhere)
    {
        await MasterAsync();
        var lead = AddGroup("lead");
        AddUser("lead01", seesElsewhere ? [_crew, lead] : [_crew]);
        await GrantAsync(lead, "read:all");
        var record = await PartnerAsync("admin");
        await _rig.ImportAsync(Package("gi", "1.0.0", null, ("g", "read", "all", null)));
        await _rig.OpenOkAsync("gi", Body(("g", _crew)));

        var preview = await UpgradePreviewAsync(Package("gi", "1.1.0", null, ("g", "read", "all", "hidden")));

        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == $"fieldAccess:{Phone}:{_crew}");
        item.GetProperty("applicable").GetBoolean().Should().Be(!seesElsewhere, item.ToString());
        if (seesElsewhere) item.GetProperty("reason").GetString().Should().Be("restrictionWouldTighten");
        await UpgradeOkAsync(preview);
        (await SeenAsync("lead01", record)).Contains("phone").Should().Be(seesElsewhere);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>既有貢獻多一個金額欄位：群組看得到的記錄比套件給的多，欄位不能讓它看見；範圍沒有超出時照常看得見。</summary>
    [Theory]
    [InlineData("read:all,pricing:all", "own", false)]
    [InlineData(null, "all", true)]
    public async Task I570_NewContributedField_IsGivenOnlyWithinThePackagesScope(string? existing, string scope, bool given)
    {
        await MasterAsync();
        AddUser("m01", _crew);
        await _rig.ImportAsync(Package("gi", "1.0.0", null, ("g", "read+pricing", scope, null)));
        await _rig.OpenOkAsync("gi", Body(("g", _crew)));
        if (existing is not null) await GrantAsync(_crew, existing);

        var preview = await UpgradePreviewAsync(Package("gi", "1.1.0", Fee, ("g", "read+pricing", scope, null)));
        var applied = await UpgradeOkAsync(preview);

        NotApplied(preview).Should().Equal(given ? [] : ["crew:field:visible:wouldExceed"]);
        NotApplied(applied).Should().Equal(NotApplied(preview));
        SourcesOfGi().Contains($"{_crew}:visible").Should().Be(given);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>同一次開啟的兩個群組一起看：同時屬於兩組的人原本什麼都沒有，一組看得到電話、另一組隱藏電話，不算有人失去，兩組都照給。</summary>
    [Theory]
    [InlineData("open")]
    [InlineData("upgrade")]
    public async Task I570_AMemberOfTwoNewlyMappedGroups_IsComparedWithTheStateBeforeTheWholeAction(string path)
    {
        await MasterAsync();
        var lead = AddGroup("lead");
        AddUser("both01", _crew, lead);

        var (preview, applied) = await GiveAsync(path, [("boss", lead), ("g", _crew)], null, ("boss", "read+pricing", "all", null), ("g", "read", "all", "hidden"));

        preview.Should().BeEmpty();
        applied.Should().BeEmpty();
        SourcesOfGi().Should().BeEquivalentTo([$"{lead}:Read:All", $"{lead}:Pricing:All", $"{_crew}:Read:All", $"{_crew}:phone:Hidden"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>兩個群組都由套件隱藏電話：目標群組自己原本看得到的照舊收緊，同屬兩組的人不會互相擋住。</summary>
    [Fact]
    public async Task I570_BothMappedGroupsHideTheField_TheyDoNotBlockEachOther()
    {
        await MasterAsync();
        var lead = AddGroup("lead");
        AddUser("both01", _crew, lead);
        await GrantAsync(_crew, "read:all");
        await GrantAsync(lead, "read:all");

        var (preview, _) = await GiveAsync("open", [("boss", lead), ("g", _crew)], null, ("boss", "read", "all", "hidden"), ("g", "read", "all", "hidden"));

        preview.Should().BeEmpty();
        SourcesOfGi().Should().Contain([$"{lead}:phone:Hidden", $"{_crew}:phone:Hidden"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>幾個群組同時隱藏同一個欄位，成員原本經另一個沒有收緊的群組、或個人授權看得到：互相不能當成對方已經收走，全部退成唯讀。</summary>
    [Theory]
    [InlineData("open", false)]
    [InlineData("open", true)]
    [InlineData("upgrade", false)]
    [InlineData("upgrade", true)]
    public async Task I570_SeveralGroupsHideTheField_MustNotTakeWhatAMemberSeesElsewhere(string path, bool personal)
    {
        await MasterAsync();
        var (lead, viewer) = (AddGroup("lead"), AddGroup("viewer"));
        AddUser("all01", personal ? [_crew, lead] : [_crew, lead, viewer]);
        AddUser("both01", _crew, lead);
        foreach (var g in new[] { _crew, lead, viewer }) await GrantAsync(g, "read:all");
        if (personal)
            _rig.Db(db => { db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege { UserId = "all01", ProgramCode = db.Set<Module>().Single(m => m.Key == Partner).ProgramCode, CanRead = true }); });
        var record = await PartnerAsync("admin");
        (await SeenAsync("all01", record)).Should().Contain("phone");

        var (preview, applied) = await GiveAsync(path, [("boss", lead), ("g", _crew)], null, ("boss", "read", "all", "hidden"), ("g", "read", "all", "hidden"));

        (await SeenAsync("all01", record)).Should().Contain("phone");
        preview.Should().Equal("crew:field:hidden:wouldTighten", "lead:field:hidden:wouldTighten");
        applied.Should().Equal(preview);
        SourcesOfGi().Should().BeEquivalentTo([$"{lead}:Read:All", $"{lead}:phone:ReadOnly", $"{_crew}:Read:All", $"{_crew}:phone:ReadOnly"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>金額要一個群組的讀取加另一個群組的價格才看得到：哪一個群組自己都看不到，不算「目標群組自己原本看得到的」，不能收走。</summary>
    [Theory]
    [InlineData("open")]
    [InlineData("upgrade")]
    public async Task I570_AnAmountSeenOnlyByCombiningGroups_MustNotBeTaken(string path)
    {
        await MasterAsync();
        var pricing = AddGroup("pricing");
        AddUser("both01", _crew, pricing);
        await GrantAsync(_crew, "read:all");
        await GrantAsync(pricing, "pricing:all");
        var record = await PartnerAsync("admin");
        (await SeenAsync("both01", record)).Should().Contain("credit");

        var (preview, applied) = await GiveAsync(path, [("g", _crew)], null, ("g", "read", "all", "credit:hidden"));

        (await SeenAsync("both01", record)).Should().Contain("credit");
        preview.Should().Equal("crew:field:hidden:wouldTighten");
        applied.Should().Equal(preview);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 給不給和套件宣告群組的順序無關。成員經第三個群組看得到自己記錄的金額；crew 單獨放寬讀取會讓金額被遮，lead 連價格一起給就不會：兩組一起給沒有人失去，兩種順序都要全給。
    /// </summary>
    [Theory]
    [InlineData("open", false)]
    [InlineData("open", true)]
    [InlineData("upgrade", false)]
    [InlineData("upgrade", true)]
    public async Task I570_TheOrderOfTheGroups_DoesNotDecideWhoGetsRefused(string path, bool leadFirst)
    {
        await MasterAsync();
        var (lead, own) = (AddGroup("lead"), AddGroup("own"));
        AddUser("m01", _crew, lead, own);
        await GrantAsync(own, "read:own,pricing:own");
        var mine = await PartnerAsync("m01");
        (string, string?, string, string?)[] groups = [("g", "read", "all", null), ("boss", "read+pricing", "all", null)];
        if (leadFirst) Array.Reverse(groups);

        var (preview, applied) = await GiveAsync(path, [("g", _crew), ("boss", lead)], null, groups);

        (await SeenAsync("m01", mine)).Should().Equal("credit", "name", "phone");
        preview.Should().BeEmpty();
        applied.Should().BeEmpty();
        SourcesOfGi().Should().BeEquivalentTo([$"{_crew}:Read:All", $"{lead}:Read:All", $"{lead}:Pricing:All"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>兩組合起來會超出套件（一組讀全部、一組看全部價格）只能給一組：給哪一組也不看宣告順序。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task I570_TwoGroupsThatExceedTogether_TheSameOneIsRefusedInBothOrders(bool leadFirst)
    {
        await MasterAsync();
        var lead = AddGroup("lead");
        AddUser("m01", _crew, lead);
        (string, string?, string, string?)[] groups = [("g", "read", "all", null), ("boss", "pricing", "all", null)];
        if (leadFirst) Array.Reverse(groups);

        var (preview, applied) = await GiveAsync("open", [("g", _crew), ("boss", lead)], null, groups);

        applied.Should().Equal(preview);
        preview.Should().Equal("lead:access:all:wouldExceed");
        SourcesOfGi().Should().Equal($"{_crew}:Read:All");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>更新時只勾了其中一項限制：預覽當成兩組都會收緊，實際只收緊一組就會收走成員經另一組看得到的，退成唯讀並列在結果裡。</summary>
    [Fact]
    public async Task I570_PickedRestrictionThatEndsUpWeaker_IsListedInTheResult()
    {
        await MasterAsync();
        var lead = AddGroup("lead");
        AddUser("both01", _crew, lead);
        var record = await PartnerAsync("admin");
        await _rig.ImportAsync(Package("gi", "1.0.0", null, ("boss", "read", "all", null), ("g", "read", "all", null)));
        await _rig.OpenOkAsync("gi", Body(("boss", lead), ("g", _crew)));
        var preview = await UpgradePreviewAsync(Package("gi", "1.1.0", null, ("boss", "read", "all", "hidden"), ("g", "read", "all", "hidden")));
        NotApplied(preview).Should().BeEmpty();

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/gi/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { $"fieldAccess:{Phone}:{_crew}" } });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        NotApplied(await JsonOf(res)).Should().Equal("crew:field:hidden:wouldTighten");
        SourcesOfGi().Should().Contain($"{_crew}:phone:ReadOnly");
        (await SeenAsync("both01", record)).Should().Contain("phone");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>開啟時的貢獻欄位也在比對範圍：群組已看得到全部記錄與金額，套件只給本人，新的金額欄位不能連別人的記錄都看得見。</summary>
    [Fact]
    public async Task I570_ContributedAmount_IsComparedInTheOpenPreviewToo()
    {
        await MasterAsync();
        AddUser("m01", _crew);
        await GrantAsync(_crew, "read:all,pricing:all");

        var (preview, applied) = await GiveAsync("open", [("g", _crew)], Fee, ("g", "read+pricing", "own", null));

        preview.Should().Equal("crew:access:own:wouldExceed");
        applied.Should().Equal(preview);
        SourcesOfGi().Should().BeEmpty();
        await _rig.AssertIntegrityAsync();
    }

    // ---- 接回的孤兒欄位 ----

    private const string Cost = """{ "code": "cost", "type": "text", "label": { "zh-TW": "成本" }, "config": {} }""";

    /// <summary>管理員改主檔模組的權限頁。</summary>
    private async Task PermissionsAsync(Action<JsonNode> change)
    {
        var body = JsonNode.Parse(await _rig.Admin.GetStringAsync($"{Base}/modules/{Partner}/permissions"))!;
        change(body);
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{Partner}/permissions", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private Task RestrictAsync(long field, long group, string access) =>
        PermissionsAsync(p => p["fields"]!.AsArray().Add(new JsonObject { ["fieldId"] = field, ["groupId"] = group, ["access"] = access }));

    /// <summary>gi（帶貢獻欄位「成本」）開過又刪掉，有值的成本留成孤兒；管理員重新啟用，讓 <paramref name="visibleTo"/> 看得到。gi 還沒重新開啟。</summary>
    private async Task<(long Cost, JsonElement Record)> OrphanedCostAsync(string package, params long[] visibleTo)
    {
        var (ids, record) = await OrphanedAsync(package, ("cost", "100", visibleTo));
        return (ids[0], record);
    }

    /// <summary>同 <see cref="OrphanedCostAsync"/>，留下好幾個欄位：代號、值、管理員讓誰看得到。</summary>
    private async Task<(List<long> Fields, JsonElement Record)> OrphanedAsync(string package, params (string Code, object Value, long[] VisibleTo)[] fields)
    {
        await _rig.ImportAsync(package);
        await _rig.OpenOkAsync("gi", Body());
        var ids = fields.Select(f => _rig.FieldId("gi", $"bp/partner.{f.Code}")).ToList();
        var values = new Dictionary<string, object> { [_rig.FieldKey("bp", "partner.name")] = "甲公司", [_rig.FieldKey("bp", "partner.phone")] = "02-1234-5678" };
        foreach (var (field, id) in fields.Zip(ids)) values[$"f_{id}"] = field.Value;
        var record = await _rig.CreateRecordAsync(_rig.Admin, Partner, values);
        await _rig.CloseOkAsync("gi");
        var check = await JsonOf(await _rig.Admin.DeleteAsync($"{SharedMasterRig.Apps}/gi?purged=-1"));
        var deleted = await _rig.Admin.DeleteAsync($"{SharedMasterRig.Apps}/gi?purged={check.GetProperty("purgedTotal").GetInt32()}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
        foreach (var id in ids) (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "Active" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await PermissionsAsync(p => p["fieldGrants"] = new JsonArray([.. fields.Zip(ids).Select(x => (JsonNode)new JsonObject
            { ["fieldId"] = x.Second, ["groupIds"] = new JsonArray([.. x.First.VisibleTo.Select(g => (JsonNode)g)]) })]));
        return (ids, record);
    }

    /// <summary>最近一次 <see cref="ReopenAsync"/> 列出的欄位名稱（群組:欄位）。</summary>
    private List<string> _fieldsNotApplied = [];

    private static List<string> FieldsNotApplied(JsonElement e) => e.GetProperty("masterNotApplied").EnumerateArray()
        .Where(n => n.GetProperty("item").GetProperty("kind").GetString() == "field")
        .Select(n => $"{n.GetProperty("groupName").GetProperty("zh-TW").GetString()}:{n.GetProperty("item").GetProperty("name").GetProperty("zh-TW").GetString()}")
        .Order(StringComparer.Ordinal).ToList();

    /// <summary>重新開啟 gi；預覽與實際結果列出的要相同，成本要是接回的那一個。</summary>
    private async Task<List<string>> ReopenAsync(long cost, params (string Code, long Group)[] map)
    {
        var preview = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/packages/gi/preview", Body(map));
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync() + _rig.LastError());
        var opened = await _rig.OpenAsync("gi", Body(map));
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync() + _rig.LastError());
        _rig.FieldId("gi", "bp/partner.cost").Should().Be(cost, "接回同一個欄位");
        var (shown, done) = (await JsonOf(preview), await JsonOf(opened));
        var applied = NotApplied(done);
        NotApplied(shown).Should().Equal(applied);
        _fieldsNotApplied = FieldsNotApplied(done);
        FieldsNotApplied(shown).Should().Equal(_fieldsNotApplied);
        return applied;
    }

    private async Task<bool> SeesAsync(string user, JsonElement record, string field)
    {
        var res = await _rig.App.AsUser(user).GetAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}");
        return res.IsSuccessStatusCode && (await JsonOf(res)).GetProperty("values").TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Null;
    }

    private FieldAccess? AccessOf(long field, long group) => _rig.Db(db =>
        db.Set<FieldPermission>().AsNoTracking().Where(p => p.FieldId == field && p.GroupId == group).Select(p => (FieldAccess?)p.Access).SingleOrDefault());

    /// <summary>
    /// 套件限制自己貢獻的欄位，那個欄位是接回的：成員經別的群組原本就看得到（改得了），套下去會收走，要降級並列出。
    /// 其他不相干的收緊（同一個群組的電話、另一個群組的電話）照套，不能一起被判成會收走。套件只宣告限制、沒給動作權限時也一樣。
    /// 降級之後不替這個群組開放那個欄位：只屬於它的人原本看不到，不會因此看得到。
    /// </summary>
    [Theory]
    [InlineData("hidden", true)]
    [InlineData("hidden", false)]
    [InlineData("readOnly", true)]
    [InlineData("readOnly", false)]
    public async Task I570_ARestrictionOnAReattachedField_IsLoweredAlone(string want, bool grants)
    {
        await MasterAsync();
        var (lead, viewer) = (AddGroup("lead"), AddGroup("viewer"));
        AddUser("both01", _crew, viewer);
        AddUser("plain01", _crew);
        AddUser("lead01", lead);
        await GrantAsync(_crew, "read:all");
        await GrantAsync(lead, "read:all");
        await GrantAsync(viewer, want == "hidden" ? "read:all" : "read:all,edit:all");
        await RestrictAsync(_rig.FieldId("bp", "partner.phone"), viewer, "hidden");
        var actions = grants ? "read" : null;
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("g", actions, "all", $"cost:{want},hidden"), ("boss", actions, "all", "hidden")), viewer);
        var phone = _rig.FieldKey("bp", "partner.phone");
        (await SeesAsync("both01", record, $"f_{cost}")).Should().BeTrue("經 viewer 看得到");
        foreach (var user in new[] { "plain01", "lead01" }) (await SeesAsync(user, record, phone)).Should().BeTrue();

        var applied = await ReopenAsync(cost, ("g", _crew), ("boss", lead));

        using var all = new AssertionScope();
        (await SeesAsync("both01", record, $"f_{cost}")).Should().BeTrue();
        (await SeesAsync("plain01", record, $"f_{cost}")).Should().BeFalse("套件的限制沒套上，不能替它開放");
        // crew 的限制套不上，這次就不替任何群組開放成本：沒有限制的 lead 也拿不到，照樣列出
        applied.Should().Equal([$"crew:field:{want}:wouldTighten",
            .. want == "readOnly" && grants ? new[] { "crew:field:visible:fieldExposed" } : [], .. grants ? new[] { "lead:field:visible:fieldExposed" } : []]);
        (await SeesAsync("lead01", record, $"f_{cost}")).Should().BeFalse();
        AccessOf(cost, _crew).Should().Be(want == "hidden" ? FieldAccess.ReadOnly : null);
        SourcesOfGi().Should().Contain([$"{_crew}:phone:Hidden", $"{lead}:phone:Hidden"], "和成本不相干的收緊照套");
        foreach (var user in new[] { "plain01", "lead01" }) (await SeesAsync(user, record, phone)).Should().BeFalse();
        if (want == "readOnly")
        {
            var current = await JsonOf(await _rig.App.AsUser("both01").GetAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}"));
            var res = await _rig.App.AsUser("both01").PutAsJsonAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}",
                new { values = new Dictionary<string, object> { [$"f_{cost}"] = "200" }, rowVersion = current.GetProperty("rowVersion").GetString() });
            res.StatusCode.Should().Be(HttpStatusCode.OK, "經 viewer 原本就改得了：" + await res.Content.ReadAsStringAsync());
        }
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>接回的欄位沒有人從別處看得到：套件的限制照套，不列。</summary>
    [Theory]
    [InlineData("hidden", FieldAccess.Hidden)]
    [InlineData("readOnly", FieldAccess.ReadOnly)]
    public async Task I570_ARestrictionOnAReattachedField_ThatTakesNothing_IsAppliedAsDeclared(string want, FieldAccess expected)
    {
        await MasterAsync();
        AddUser("plain01", _crew);
        await GrantAsync(_crew, "read:all,edit:all");
        // 群組自己原本看得到、改得了：照套件收緊
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("g", "read", "all", $"cost:{want}")), _crew);
        (await SeesAsync("plain01", record, $"f_{cost}")).Should().BeTrue();

        (await ReopenAsync(cost, ("g", _crew))).Should().BeEmpty();

        AccessOf(cost, _crew).Should().Be(expected);
        (await SeesAsync("plain01", record, $"f_{cost}")).Should().Be(want == "readOnly");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>群組早就列在成本的可見名單、只是沒有讀取：限制套不上時連讀取也不能給，否則只屬於它的人會看到套件要隱藏的成本。</summary>
    [Fact]
    public async Task I570_AReattachedFieldThatWouldBeExposed_HoldsBackTheWholeGroup()
    {
        await MasterAsync();
        var viewer = AddGroup("viewer");
        AddUser("both01", _crew, viewer);
        AddUser("plain01", _crew);
        await GrantAsync(viewer, "read:all");
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("g", "read", "all", "cost:hidden")), viewer, _crew);

        var applied = await ReopenAsync(cost, ("g", _crew));

        (await SeesAsync("both01", record, $"f_{cost}")).Should().BeTrue();
        (await SeesAsync("plain01", record, $"f_{cost}")).Should().BeFalse();
        applied.Should().Equal("crew:access:all:fieldExposed", "crew:field:hidden:wouldTighten");
        SourcesOfGi().Should().BeEmpty();
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>降級後寫入時，欄位上既有的限制照舊取最嚴。</summary>
    [Theory]
    [InlineData("readOnly", "hidden", FieldAccess.ReadOnly)]
    [InlineData("hidden", "readOnly", FieldAccess.Hidden)]
    public async Task I570_LoweringNeverRelaxesTheRestrictionAlreadyOnAReattachedField(string admin, string want, FieldAccess expected)
    {
        await MasterAsync();
        var viewer = AddGroup("viewer");
        AddUser("both01", _crew, viewer);
        await GrantAsync(_crew, "read:all");
        await GrantAsync(viewer, "read:all,edit:all");
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("g", "read", "all", $"cost:{want}")), viewer);
        await RestrictAsync(cost, _crew, admin);

        var applied = await ReopenAsync(cost, ("g", _crew));

        applied.Should().Equal(want == "hidden" ? ["crew:field:hidden:wouldTighten"] : []);
        AccessOf(cost, _crew).Should().Be(expected);
        (await SeesAsync("both01", record, $"f_{cost}")).Should().Be(admin == "readOnly");
        await _rig.AssertIntegrityAsync();
    }

    // ---- 接回的欄位：有一個群組的限制套不上，這次就不開放給任何群組 ----

    /// <summary>這個人把成本改成 200 再讀回來（用管理員讀）：不管 API 是擋下還是略過，值沒變就是改不了。</summary>
    private async Task<bool> ChangesAsync(string user, JsonElement record, long cost)
    {
        var url = $"{Base}/records/{record.GetProperty("id").GetInt64()}";
        var current = await JsonOf(await _rig.Admin.GetAsync(url));
        await _rig.App.AsUser(user).PutAsJsonAsync(url,
            new { values = new Dictionary<string, object> { [$"f_{cost}"] = "200" }, rowVersion = current.GetProperty("rowVersion").GetString() });
        return (await JsonOf(await _rig.Admin.GetAsync(url))).GetProperty("values").GetProperty($"f_{cost}").ToString() != "100";
    }

    private void OwnedBy(string user, JsonElement record)
    {
        var id = record.GetProperty("id").GetInt64();
        _rig.Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).OwnerUserId = user; });
    }

    /// <summary>隱藏成本的群組 hides 與沒有限制的群組 reads；誰的 id 比較小由參數決定。</summary>
    private (long Hides, long Reads) TwoGroups(bool hidesFirst)
    {
        var first = AddGroup(hidesFirst ? "hides" : "reads");
        var second = AddGroup(hidesFirst ? "reads" : "hides");
        return hidesFirst ? (first, second) : (second, first);
    }

    /// <summary>hides：讀取與修改全部、成本隱藏；reads：只讀本人、成本不限制。</summary>
    private static string HidesAndReads() =>
        Package("gi", "1.0.0", Cost, ("s", "read+edit", "all", "cost:hidden"), ("s2", "read", "own", null));

    /// <summary>
    /// viewer 原本就看得到成本（<paramref name="lowered"/> 是 none 時也改得了），成員 q01 也在 hides，所以 hides 的隱藏只能降成唯讀或不套。
    /// p01 同時在 hides 與 reads，原本什麼都沒有：讀取與修改全部來自 hides、可見列來自 reads，合起來會多得別人記錄的成本。
    /// </summary>
    [Theory]
    [InlineData(true, "readOnly")]
    [InlineData(true, "none")]
    [InlineData(false, "readOnly")]
    [InlineData(false, "none")]
    public async Task I570_AReattachedFieldOneGroupCannotRestrict_IsOpenedToNoGroup(bool hidesFirst, string lowered)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("p01", hides, reads);
        await GrantAsync(viewer, lowered == "readOnly" ? "read:all" : "read:all,edit:all");
        var (cost, record) = await OrphanedCostAsync(HidesAndReads(), viewer);

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:field:hidden:wouldTighten", "reads:field:visible:fieldExposed");
        AccessOf(cost, hides).Should().Be(lowered == "readOnly" ? FieldAccess.ReadOnly : null);
        (await SeesAsync("p01", record, _rig.FieldKey("bp", "partner.name"))).Should().BeTrue("記錄本身照套件給");
        (await SeesAsync("p01", record, $"f_{cost}")).Should().BeFalse("套件沒有給 p01 別人記錄的成本");
        (await ChangesAsync("p01", record, cost)).Should().BeFalse();
        (await SeesAsync("q01", record, $"f_{cost}")).Should().BeTrue("既有的不動");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>兩個接回的欄位只有成本的限制套不上：折讓的限制照套、可見列照給。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I570_OnlyTheReattachedFieldThatCannotBeRestricted_IsHeldBack(bool hidesFirst)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("s01", hides);
        AddUser("r01", reads);
        await GrantAsync(viewer, "read:all");
        var rebate = Cost.Replace("cost", "rebate").Replace("成本", "折讓");
        var package = Package("gi", "1.0.0", $"[{Cost},{rebate}]", ("s", "read", "all", "cost:hidden,rebate:hidden"), ("s2", "read", "all", null));
        var (ids, record) = await OrphanedAsync(package, ("cost", "100", [viewer]), ("rebate", "5", []));

        var applied = await ReopenAsync(ids[0], ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:field:hidden:wouldTighten", "reads:field:visible:fieldExposed");
        _rig.FieldId("gi", "bp/partner.rebate").Should().Be(ids[1], "也是接回的");
        AccessOf(ids[1], hides).Should().Be(FieldAccess.Hidden);
        (await SeesAsync("r01", record, $"f_{ids[1]}")).Should().BeTrue("折讓照給");
        (await SeesAsync("r01", record, $"f_{ids[0]}")).Should().BeFalse();
        (await SeesAsync("s01", record, $"f_{ids[1]}")).Should().BeFalse();
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>p01 只在 reads，另有個人授權的讀取與修改（及於本人）：套件只給 reads 讀取，可見列一給，p01 連自己記錄的成本都改得了。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I570_AMemberWithPersonalPrivileges_GetsNoHeldBackField(bool hidesFirst)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("p01", reads);
        _rig.Db(db => { db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege { UserId = "p01", ProgramCode = db.Set<Module>().Single(m => m.Key == Partner).ProgramCode, CanRead = true, CanEdit = true }); });
        await GrantAsync(viewer, "read:all,edit:all");
        var (cost, record) = await OrphanedCostAsync(HidesAndReads(), viewer);
        OwnedBy("p01", record);
        (await SeesAsync("p01", record, _rig.FieldKey("bp", "partner.name"))).Should().BeTrue("個人授權原本就讀得到這筆");

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:field:hidden:wouldTighten", "reads:field:visible:fieldExposed");
        (await SeesAsync("p01", record, $"f_{cost}")).Should().BeFalse();
        (await ChangesAsync("p01", record, cost)).Should().BeFalse();
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 管理員早就讓 reads 看得到成本：既有的可見列不動、不列。這時連 hides 的讀取也不能給，否則 p01 會看到別人記錄的成本；reads 的讀取本人也不能給，
    /// 否則 p01 會看到自己記錄的成本，而套件要對 hides 的成員隱藏它。和 id 順序無關。
    /// </summary>
    [Theory]
    [InlineData(true, "readOnly")]
    [InlineData(true, "none")]
    [InlineData(false, "readOnly")]
    [InlineData(false, "none")]
    public async Task I570_AGroupThatAlreadySeesTheHeldBackField_KeepsItButNobodyGainsMore(bool hidesFirst, string lowered)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("p01", hides, reads);
        await GrantAsync(viewer, lowered == "readOnly" ? "read:all" : "read:all,edit:all");
        var (cost, record) = await OrphanedCostAsync(HidesAndReads(), viewer, reads);

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:access:all:fieldExposed", "hides:field:hidden:wouldTighten", "reads:access:own:wouldExceed");
        (await SeesAsync("p01", record, $"f_{cost}")).Should().BeFalse();
        (await ChangesAsync("p01", record, cost)).Should().BeFalse();
        _rig.Db(db => db.Set<FieldGrant>().AsNoTracking().Where(g => g.FieldId == cost).Select(g => g.GroupId).ToList()).Should().BeEquivalentTo([viewer, reads]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 可見列來自不在這次對應裡的 viewer：p01 三組都在，原本只看得到（<paramref name="edits"/> 時也改得了）自己記錄的成本。hides 的隱藏套不上，
    /// 所以 hides、reads 的讀取全部都不能給 p01 別人記錄的成本；原本有的不能少。
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task I570_SightFromAGroupOutsideTheMap_IsNotWidenedByAnyMappedGroup(bool hidesFirst, bool edits)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("p01", viewer, hides, reads);
        await GrantAsync(viewer, edits ? "read:own,edit:own" : "read:own");
        var (cost, foreign) = await OrphanedCostAsync(
            Package("gi", "1.0.0", Cost, ("s", "read", "all", "cost:hidden"), ("s2", edits ? "read+edit" : "read", "all", null)), viewer);
        var mine = await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
            { [_rig.FieldKey("bp", "partner.name")] = "乙公司", [_rig.FieldKey("bp", "partner.phone")] = "02-1234-5678", [$"f_{cost}"] = "100" });
        OwnedBy("p01", mine);
        (await SeesAsync("p01", mine, $"f_{cost}")).Should().BeTrue();

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:access:all:fieldExposed", "hides:field:hidden:wouldTighten", "reads:access:all:wouldExceed");
        (await SeesAsync("p01", foreign, $"f_{cost}")).Should().BeFalse();
        (await ChangesAsync("p01", foreign, cost)).Should().BeFalse();
        (await SeesAsync("p01", mine, $"f_{cost}")).Should().BeTrue("原本就看得到");
        (await ChangesAsync("p01", mine, cost)).Should().Be(edits);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>reads 早就有可見列、原本沒有讀取，套件給它讀取全部：p01 也在 hides，不能因此看到成本。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I570_ReadForAGroupThatAlreadyHasSight_IsNotGiven_WhenAMemberShouldNotSeeTheField(bool hidesFirst)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("p01", hides, reads);
        await GrantAsync(viewer, "read:all");
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("s", "read", "all", "cost:hidden"), ("s2", "read", "all", null)), viewer, reads);

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:access:all:fieldExposed", "hides:field:hidden:wouldTighten", "reads:access:all:wouldExceed");
        (await SeesAsync("p01", record, $"f_{cost}")).Should().BeFalse();
        (await SeesAsync("q01", record, $"f_{cost}")).Should().BeTrue("原本就看得到");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>對照：r01 只在 reads 與 viewer，和 hides 套不上的限制無關，套件給 reads 的照給。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I570_AMemberOutsideTheRestrictedGroup_DoesNotHoldBackTheOtherGroup(bool hidesFirst)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("r01", reads, viewer);
        await GrantAsync(viewer, "read:own");
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("s", "read", "all", "cost:hidden"), ("s2", "read", "all", null)), viewer);
        (await SeesAsync("r01", record, $"f_{cost}")).Should().BeFalse();

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:access:all:fieldExposed", "hides:field:hidden:wouldTighten", "reads:field:visible:fieldExposed");
        (await SeesAsync("r01", record, $"f_{cost}")).Should().BeTrue("套件給 reads 讀取全部、不限制成本");
        (await SeesAsync("q01", record, $"f_{cost}")).Should().BeFalse();
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>套不上的是唯讀：套件本來就讓 hides 的成員看得到，只是不能改。reads 只給讀取照給；連修改都要給時 reads 整組不給。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task I570_AnUnmetReadOnlyRestriction_StillAllowsSeeingButNotEditing(bool hidesFirst, bool edits)
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("p01", hides, reads);
        await GrantAsync(viewer, "read:all,edit:all");
        var (cost, record) = await OrphanedCostAsync(
            Package("gi", "1.0.0", Cost, ("s", "read", "all", "cost:readOnly"), ("s2", edits ? "read+edit" : "read", "all", null)), viewer, reads);

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal(["hides:field:readOnly:wouldTighten", "hides:field:visible:fieldExposed", .. edits ? new[] { "reads:access:all:wouldExceed" } : []]);
        (await SeesAsync("p01", record, $"f_{cost}")).Should().BeTrue("套件讓 hides 唯讀地看得到");
        (await ChangesAsync("p01", record, cost)).Should().BeFalse();
        (await ChangesAsync("q01", record, cost)).Should().BeTrue("原本就改得了");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>hides 因為別的原因整組不給（讀取放寬會露出別人記錄的金額），成本的限制也就沒寫：一樣不替 reads 開放。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task I570_AGroupRefusedAltogether_AlsoHoldsBackTheReattachedFieldItRestricts(bool hidesFirst)
    {
        await MasterAsync();
        var (hides, reads) = TwoGroups(hidesFirst);
        AddUser("p01", hides, reads);
        await GrantAsync(hides, "read:own,pricing:all");
        var (cost, record) = await OrphanedCostAsync(Package("gi", "1.0.0", Cost, ("s", "read", "all", "cost:hidden"), ("s2", "read", "own", null)));
        OwnedBy("p01", record);

        var applied = await ReopenAsync(cost, ("s", hides), ("s2", reads));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:access:all:wouldExceed", "reads:field:visible:fieldExposed");
        (await SeesAsync("p01", record, _rig.FieldKey("bp", "partner.name"))).Should().BeTrue();
        (await SeesAsync("p01", record, $"f_{cost}")).Should().BeFalse("套件對 hides 的成員隱藏成本");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// hides 整組不給，但對真正新建欄位的限制照寫：新欄位原本沒有人看得到，不會收走誰的；不寫的話，同屬 reads 的 p01 會得到套件要對他限制的。
    /// 已經寫的限制不列成沒套用，只屬於 reads 的 r01 照常看得到、改得了。
    /// </summary>
    [Theory]
    [InlineData("open", true, "hidden")]
    [InlineData("open", true, "readOnly")]
    [InlineData("open", false, "hidden")]
    [InlineData("open", false, "readOnly")]
    [InlineData("upgrade", true, "hidden")]
    [InlineData("upgrade", true, "readOnly")]
    [InlineData("upgrade", false, "hidden")]
    [InlineData("upgrade", false, "readOnly")]
    public async Task I570_AGroupRefusedAltogether_StillRestrictsABrandNewField(string path, bool hidesFirst, string want)
    {
        await MasterAsync();
        // 修改來自不在對應裡的 editor：reads 自己給修改的話，p01 會因為既有的價格權多得金額的修改，reads 也就整組不給
        var ((hides, reads), editor) = (TwoGroups(hidesFirst), AddGroup("editor"));
        AddUser("p01", hides, reads, editor);
        AddUser("r01", reads, editor);
        await GrantAsync(hides, "read:own,pricing:all");
        await GrantAsync(editor, "read:own,edit:own");

        var (preview, applied) = await GiveAsync(path, [("s", hides), ("s2", reads)], Cost, ("s", "read", "all", $"cost:{want}"), ("s2", "read", "own", null));

        using var all = new AssertionScope();
        applied.Should().Equal("hides:access:all:wouldExceed");
        preview.Should().Equal(applied);
        var cost = _rig.FieldId("gi", "bp/partner.cost");
        AccessOf(cost, hides).Should().Be(want == "hidden" ? FieldAccess.Hidden : FieldAccess.ReadOnly);
        foreach (var user in new[] { "p01", "r01" })
        {
            var record = await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
                { [_rig.FieldKey("bp", "partner.name")] = "甲公司", [_rig.FieldKey("bp", "partner.phone")] = "02-1234-5678", [$"f_{cost}"] = "100" });
            OwnedBy(user, record);
            (await SeesAsync(user, record, _rig.FieldKey("bp", "partner.name"))).Should().BeTrue(user);
            (await SeesAsync(user, record, $"f_{cost}")).Should().Be(user == "r01" || want == "readOnly", user);
            (await ChangesAsync(user, record, cost)).Should().Be(user == "r01", user);
        }
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 主檔基本欄位的隱藏套不上（這裡是電話）：同屬 hides 的 p01 不會從 reads 得到別人記錄的電話，看不到也改不了。
    /// exceed：hides 因 q01 另有價格權而整組不給，隱藏也跟著不寫（比收緊時價格權也算看得到，所以隱藏先降級）；expose：p01 自己從 viewer 看得到本人的電話，隱藏降級，hides 整組不給。
    /// </summary>
    [Theory]
    [InlineData("open", true, "exceed", false)]
    [InlineData("open", false, "exceed", false)]
    [InlineData("upgrade", true, "exceed", false)]
    [InlineData("upgrade", false, "exceed", false)]
    [InlineData("open", true, "expose", false)]
    [InlineData("open", false, "expose", false)]
    [InlineData("upgrade", true, "expose", false)]
    [InlineData("upgrade", false, "expose", false)]
    [InlineData("open", true, "expose", true)]
    [InlineData("open", false, "expose", true)]
    [InlineData("upgrade", true, "expose", true)]
    [InlineData("upgrade", false, "expose", true)]
    public async Task I570_AnUnmetRestrictionOnABaseField_IsNotWidenedByAnotherGroup(string path, bool hidesFirst, string refused, bool edits)
    {
        await MasterAsync();
        var ((hides, reads), other) = (TwoGroups(hidesFirst), AddGroup("other"));
        var exceeds = refused == "exceed";
        if (exceeds)
        {
            AddUser("q01", hides, other);
            AddUser("p01", hides, reads);
            await GrantAsync(other, "pricing:all");
        }
        else
        {
            AddUser("p01", hides, reads, other);
            await GrantAsync(other, edits ? "read:own,edit:own" : "read:own");
        }
        var (mine, foreign) = (await PartnerAsync("p01"), await PartnerAsync("admin"));

        var (preview, applied) = await GiveAsync(path, [("s", hides), ("s2", reads)], null,
            ("s", "read", "all", "hidden"), ("s2", edits ? "read+edit" : "read", "all", null));

        using var all = new AssertionScope();
        applied.Should().Equal($"hides:access:all:{(exceeds ? "wouldExceed" : "fieldExposed")}", "hides:field:hidden:wouldTighten", "reads:access:all:wouldExceed");
        preview.Should().Equal(applied);
        (await SeenAsync("p01", foreign)).Should().NotContain("phone");
        if (!exceeds) (await SeenAsync("p01", mine)).Should().Contain("phone", "原本就看得到自己的");
        if (edits)
        {
            var phone = long.Parse(_rig.FieldKey("bp", "partner.phone")[2..], System.Globalization.CultureInfo.InvariantCulture);
            foreach (var owner in new[] { "p01", "admin" })
            {
                var record = await _rig.CreateRecordAsync(_rig.Admin, Partner,
                    new Dictionary<string, object> { [_rig.FieldKey("bp", "partner.name")] = "丙公司", [$"f_{phone}"] = "100" });
                OwnedBy(owner, record);
                (await ChangesAsync("p01", record, phone)).Should().Be(owner == "p01", $"{owner} 的記錄");
            }
        }
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 更新時單獨列成一項的限制套不上（不能勾），同一版又新增對表頭的貢獻給 reads：預覽因此不給 reads，套用時也要一樣。
    /// hides 要隱藏據點（明細）的電話，但 p01 從 viewer 看得到；同屬兩者的 p01 不會從 reads 看到別人的（<paramref name="edits"/>：改到別人的）。
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task I570_ARestrictionTheUpgradeCannotApply_StillCountsWhenApplying(bool hidesFirst, bool edits)
    {
        const string site = "master-bp-site";
        var master = JsonNode.Parse(BpPriced)!;
        var detail = JsonNode.Parse(BpWithDetail)!["modules"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == "site")!.DeepClone();
        detail["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse("""{ "code": "phone", "type": "text", "label": { "zh-TW": "據點電話" }, "config": {} }"""));
        master["modules"]!.AsArray().Add(detail);
        static string NeedsSite(string package) => package.Replace("""["partner"]""", """["partner","site"]""", StringComparison.Ordinal);
        // 舊版只在據點加一個欄位；新版對據點的電話多一項隱藏，並新增對往來對象的貢獻
        string Gi(string version, bool next)
        {
            var p = JsonNode.Parse(Package("gi", version, null, ("s", null, "all", null), ("s2", next ? edits ? "edit" : "read" : null, "all", null)))!;
            p["contributions"]!.AsArray().Add(new JsonObject
            {
                ["master"] = "bp", ["module"] = "site", ["block"] = JsonNode.Parse("""{ "code": "gisite", "name": { "zh-TW": "據點資料" } }"""),
                ["fields"] = JsonNode.Parse("""[ { "code": "grade", "type": "text", "label": { "zh-TW": "評等" }, "config": {} } ]"""), ["permissions"] = new JsonArray(),
                ["fieldAccess"] = next ? JsonNode.Parse("""[ { "field": "bp/site.phone", "group": "s", "access": "hidden" } ]""") : new JsonArray()
            });
            return NeedsSite(p.ToJsonString());
        }
        await _rig.ImportAsync(master.ToJsonString());
        await _rig.ImportAsync(NeedsSite(Package("seed", "1.0.0", null, ("s", null, "all", null))));
        await _rig.OpenOkAsync("seed", Body(("s", _rig.GroupId("qa"))));
        var ((hides, reads), viewer) = (TwoGroups(hidesFirst), AddGroup("viewer"));
        AddUser("p01", hides, reads, viewer);
        await GrantAsync(viewer, edits ? "read:all" : "read:own");
        var phone = _rig.FieldId("bp", "site.phone");
        // 明細跟著往來對象讀寫，沒有自己的端點
        Task<HttpResponseMessage> PutSiteAsync(string user, long partner, JsonElement read, object row) => _rig.App.AsUser(user).PutAsJsonAsync($"{Base}/records/{partner}",
            new { values = new Dictionary<string, object>(), details = new Dictionary<string, object[]> { [site] = [row] }, rowVersion = read.GetProperty("rowVersion").GetString() });
        async Task<JsonElement> ReadAsync(HttpClient c, long partner) => await JsonOf(await c.GetAsync($"{Base}/records/{partner}"));
        string? PhoneIn(JsonElement read) => read.TryGetProperty("details", out var d) && d.TryGetProperty(site, out var rows) && rows.GetArrayLength() == 1
            && rows[0].GetProperty("values").TryGetProperty($"f_{phone}", out var v) && v.ValueKind != JsonValueKind.Null ? v.GetString() : null;
        async Task<string?> SeesPhoneAsync(long partner) => PhoneIn(await ReadAsync(_rig.App.AsUser("p01"), partner));
        async Task<long> WithSiteAsync(string owner)
        {
            var partner = await PartnerAsync(owner);
            var put = await PutSiteAsync("admin", partner, await ReadAsync(_rig.Admin, partner),
                new { values = new Dictionary<string, object> { [_rig.FieldKey("bp", "site.name")] = "總部", [$"f_{phone}"] = "100" } });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            return partner;
        }
        var (mine, foreign) = (await WithSiteAsync("p01"), await WithSiteAsync("admin"));
        (await SeesPhoneAsync(mine)).Should().Be("100");
        (await SeesPhoneAsync(foreign)).Should().Be(edits ? "100" : null);
        await _rig.ImportAsync(Gi("1.0.0", next: false));
        await _rig.OpenOkAsync("gi", Body(("s", hides), ("s2", reads)));

        var preview = await UpgradePreviewAsync(Gi("1.1.0", next: true));
        var done = await UpgradeOkAsync(preview);

        using var all = new AssertionScope();
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == $"fieldAccess:bp/site.phone:{hides}");
        item.GetProperty("applicable").GetBoolean().Should().BeFalse();
        item.GetProperty("reason").GetString().Should().Be("restrictionWouldTighten");
        NotApplied(preview).Should().Equal("reads:access:all:wouldExceed");
        NotApplied(done).Should().Equal(NotApplied(preview));
        SourcesOfGi().Should().BeEmpty("預覽說不給");
        (await SeesPhoneAsync(mine)).Should().Be("100", "原本就看得到自己的");
        (await SeesPhoneAsync(foreign)).Should().Be(edits ? "100" : null, "和更新前一樣");
        if (edits)
        {
            var read = await ReadAsync(_rig.Admin, foreign);
            var row = read.GetProperty("details").GetProperty(site)[0];
            await PutSiteAsync("p01", foreign, read, new { id = row.GetProperty("id").GetInt64(), values = new Dictionary<string, object> { [$"f_{phone}"] = "200" },
                rowVersion = row.GetProperty("rowVersion").GetString() });
            PhoneIn(await ReadAsync(_rig.Admin, foreign)).Should().Be("100", "改不了別人的");
        }
        await _rig.AssertIntegrityAsync();
    }

    // ---- 預覽和實際結果的落差（#598）----

    /// <summary>兩個套件群組對應到同一個客戶群組、各動作範圍不同：預覽逐動作列實際寫入的範圍，不能把修改也列成全部（GiveAsync 逐列比對）。</summary>
    [Theory]
    [InlineData("all", "own")]
    [InlineData("own", "all")]
    [InlineData("group", "own")]
    public async Task I598_AttachedPermissions_ShowTheScopeOfEachAction(string read, string edit)
    {
        await MasterAsync();
        await GiveAsync("upgrade", [("a", _crew), ("b", _crew)], null, ("a", "read", read, null), ("b", "read+edit", edit, null));
        SourcesOfGi().Should().HaveCount(2);
    }

    /// <summary>同一個欄位一個套件群組宣告唯讀、一個宣告隱藏，取隱藏；另一個欄位的唯讀不能因此也顯示成隱藏（GiveAsync 逐列比對）。</summary>
    [Theory]
    [InlineData("readOnly", "hidden")]
    [InlineData("hidden", "readOnly")]
    public async Task I598_AttachedRestrictions_OfAnotherField_KeepTheirLevel(string first, string second)
    {
        await MasterAsync();
        await GiveAsync("upgrade", [("a", _crew), ("b", _crew)], null, ("a", "read", "all", first), ("b", "read", "all", $"{second},credit:readOnly"));
        SourcesOfGi().Where(x => x.Contains(":phone:")).Should().BeEquivalentTo([$"{_crew}:phone:Hidden", $"{_crew}:phone:ReadOnly"]);
    }

    /// <summary>新的公式引用同時新增、被隱藏的金額欄位：預覽的欄位還沒有 id，也要認得這個引用，不能說不給、套用時卻給。</summary>
    [Theory]
    [InlineData("open")]
    [InlineData("upgrade")]
    public async Task I598_NewFormulaOverAHiddenNewField_PreviewAgreesWithTheResult(string path)
    {
        await MasterAsync();
        AddUser("m01", _crew);
        await GrantAsync(_crew, "read:all,pricing:all");
        const string total = """{ "code": "total", "type": "formula", "label": { "zh-TW": "合計" }, "config": { "formula": "{fee} * 2", "resultType": "currency", "scale": 0 } }""";

        var (preview, applied) = await GiveAsync(path, [("g", _crew)], $"[{Fee},{total}]", ("g", "read+pricing", "own", "fee:hidden"));

        preview.Should().Equal(applied);
        SourcesOfGi().Should().NotBeEmpty("看不到金額，就沒有多得什麼");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>接回的公式欄位，新版改成引用沒開放的成本：開啟時會照新版改寫公式，預覽也要照新版算，兩邊列出的相同（ReopenAsync 逐項比對）。</summary>
    [Fact]
    public async Task I598_AReattachedFormula_IsPreviewedWithTheNewDefinition()
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(true), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("r01", reads);
        await GrantAsync(viewer, "read:all");
        static string Gi(string version, string expr) => Package("gi", version, $$"""
            [ { "code": "cost", "type": "integer", "label": { "zh-TW": "成本" }, "config": {} },
              { "code": "net", "type": "formula", "label": { "zh-TW": "淨額" }, "config": { "formula": "{{expr}}", "resultType": "number", "scale": 0 } } ]
            """, ("s", "read", "all", "cost:hidden"), ("s2", "read", "all", null));
        var (ids, _) = await OrphanedAsync(Gi("1.0.0", "1 + 1"), ("cost", 100, [viewer]));
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(Gi("1.1.0", "{cost} * 2"), Encoding.UTF8, "application/json"));
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());

        await ReopenAsync(ids[0], ("s", hides), ("s2", reads));

        _fieldsNotApplied.Should().BeEquivalentTo(["hides:成本", "reads:成本", "reads:淨額"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>套件把群組原本看得到的欄位改成隱藏：照套，但開啟預覽要說一聲；原本就看不到（沒有讀取、已經隱藏、沒有價格權或價格範圍蓋不住讀取的金額）的不說。</summary>
    [Theory]
    [InlineData("read:all", false, "hidden", true)]
    [InlineData("read:all", false, "readOnly", false)]
    [InlineData("read:all", true, "hidden", false)]
    [InlineData(null, false, "hidden", false)]
    [InlineData("read:all,pricing:all", false, "credit:hidden", true)]
    [InlineData("read:all", false, "credit:hidden", false)]
    [InlineData("read:all,pricing:own", false, "credit:hidden", false)]
    public async Task I598_HidingWhatTheGroupSeesNow_IsSaidInTheOpenPreview(string? grant, bool already, string access, bool said)
    {
        await MasterAsync();
        AddUser("m01", _crew);
        if (grant is not null) await GrantAsync(_crew, grant);
        if (already) await RestrictAsync(_rig.FieldId("bp", "partner.phone"), _crew, "Hidden");
        var (code, label) = access.StartsWith("credit", StringComparison.Ordinal) ? ("partner.credit", CreditLabel()) : ("partner.phone", "電話");
        await _rig.ImportAsync(Package("gi", "1.0.0", null, ("g", grant?.Contains("pricing", StringComparison.Ordinal) == true ? "read+pricing" : "read", "all", access)));

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/packages/gi/preview", Body(("g", _crew)));

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        var preview = await JsonOf(res);
        preview.GetProperty("canOpen").GetBoolean().Should().BeTrue();
        preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).Count(w => w.Contains("crew") && w.Contains(label) && w.Contains("隱藏")).Should().Be(said ? 1 : 0);
        await _rig.OpenOkAsync("gi", Body(("g", _crew)));
        AccessOf(_rig.FieldId("bp", code), _crew).Should().Be(access.EndsWith("hidden", StringComparison.Ordinal) || already ? FieldAccess.Hidden : FieldAccess.ReadOnly, "只說明、不擋");
    }

    private string CreditLabel() => _rig.Db(db => db.Set<Field>().Single(f => f.Id == _rig.FieldId("bp", "partner.credit")).LabelI18n.Resolve("zh-TW"));

    /// <summary>成本沒開放，引用它的公式（直接、經另一個公式）也跟著看不到：一起列出。公式是這次才新增的，預覽時還沒有 id。</summary>
    [Fact]
    public async Task I570_FormulasThatNeedAHeldBackField_AreListedToo()
    {
        await MasterAsync();
        var ((hides, reads), viewer) = (TwoGroups(true), AddGroup("viewer"));
        AddUser("q01", hides, viewer);
        AddUser("r01", reads);
        await GrantAsync(viewer, "read:all");
        const string cost = """{ "code": "cost", "type": "integer", "label": { "zh-TW": "成本" }, "config": {} }""";
        static string Formula(string code, string expr) => $$"""{ "code": "{{code}}", "type": "formula", "label": { "zh-TW": "{{code}}" }, "config": { "formula": "{{expr}}", "resultType": "number", "scale": 0 } }""";
        string Gi(string version, string fields) => Package("gi", version, fields, ("s", "read", "all", "cost:hidden"), ("s2", "read", "all", null));
        var (ids, record) = await OrphanedAsync(Gi("1.0.0", cost), ("cost", 100, [viewer]));
        var next = Gi("1.1.0", $"[{cost},{Formula("gross", "{net} + 1")},{Formula("net", "{cost} * 2")},{Formula("fixed", "1 + 1")}]");
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(next, Encoding.UTF8, "application/json"));
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());

        var applied = await ReopenAsync(ids[0], ("s", hides), ("s2", reads));

        applied.Should().Equal("hides:field:hidden:wouldTighten", "reads:field:visible:fieldExposed", "reads:field:visible:fieldExposed", "reads:field:visible:fieldExposed");
        _fieldsNotApplied.Should().BeEquivalentTo(["hides:成本", "reads:成本", "reads:net", "reads:gross"], "fixed 不靠成本，不列");
        // 公式是這次才加的：另外建一筆，四個欄位都有值
        var fresh = await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
            { [_rig.FieldKey("bp", "partner.name")] = "乙公司", [_rig.FieldKey("bp", "partner.phone")] = "02-1234-5678", [$"f_{ids[0]}"] = 100 });
        foreach (var code in new[] { "cost", "net", "gross", "fixed" })
            (await SeesAsync("r01", fresh, _rig.FieldKey("gi", $"bp/partner.{code}"))).Should().Be(code == "fixed", code);
        (await SeesAsync("r01", record, $"f_{ids[0]}")).Should().BeFalse();
        await _rig.AssertIntegrityAsync();
    }
}
