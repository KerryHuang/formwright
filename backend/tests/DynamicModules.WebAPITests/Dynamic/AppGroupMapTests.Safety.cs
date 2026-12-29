using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using DynamicModules.TestSupport;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.AppTestPackagesGroupMap;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 修正輪的整類測試：<c>套用前 ⊆ 套用後 ⊆ 套用前 ∪ 套件宣告</c>（X1～X3、X7）、token 涵蓋的輸入（X4）、稽核內容（X9）、頂替清單（X10）、
/// 路由（X11）、並行與回滾。有效權限一律走讀取 API 看，不從權限列推。
/// </summary>
public partial class AppGroupMapTests
{
    // ---- 套用前 ⊆ 套用後 ⊆ 套用前 ∪ 套件宣告 ----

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

    private void Join(long group, params string[] users) => _rig.Db(db =>
    {
        foreach (var u in users) db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = group, UserId = u });
    });

    /// <summary>一筆單據，負責人指定；成本與金額都有值。</summary>
    private async Task<long> DocAsync(string owner)
    {
        var record = await _rig.CreateRecordAsync(_rig.Admin, "gm-doc", new Dictionary<string, object>
        {
            [$"f_{FieldId("doc.title")}"] = $"單據-{owner}", [$"f_{FieldId("doc.cost")}"] = 120, [$"f_{FieldId("doc.memo")}"] = "備註", [$"f_{FieldId("doc.amount")}"] = 500
        });
        var id = record.GetProperty("id").GetInt64();
        _rig.Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).OwnerUserId = owner; });
        return id;
    }

    /// <summary>這個人經讀取 API 看得到的（記錄, 欄位）。</summary>
    private async Task<HashSet<string>> SeenAsync(string user, params long[] records)
    {
        var client = _rig.App.AsUser(user);
        var names = new[] { "title", "cost", "memo", "amount" }.ToDictionary(n => $"f_{FieldId($"doc.{n}")}", n => n);
        var seen = new HashSet<string>();
        foreach (var (id, i) in records.Select((r, i) => (r, i)))
        {
            var res = await client.GetAsync($"{Base}/records/{id}");
            if (!res.IsSuccessStatusCode) continue;
            foreach (var v in (await JsonOf(res)).GetProperty("values").EnumerateObject().Where(v => names.ContainsKey(v.Name) && v.Value.ValueKind != JsonValueKind.Null))
                seen.Add($"{i}:{names[v.Name]}");
        }
        return seen;
    }

    private static List<JsonElement> AccessRefused(JsonElement preview, string module) => preview.GetProperty("notApplied").EnumerateArray()
        .Where(n => n.GetProperty("kind").GetString() == "access" && n.GetProperty("moduleKey").GetString() == module).ToList();

    /// <summary>
    /// 各種既有授權疊上套件的（讀、新增、修改，全部；成本隱藏、備註唯讀、沒有價格）。每個人能讀到的（記錄, 欄位）前後比對，
    /// 上限用另一個只有套件原樣授權的人當對照。目標群組自己的動作與範圍也不能多出套件沒給的。
    /// </summary>
    [Fact]
    public async Task EveryMember_KeepsEverything_AndGainsNothingBeyondThePackage()
    {
        await OpenAsync(package: GmPriced);
        var (cost, memo) = (FieldId("doc.cost"), FieldId("doc.memo"));
        AddUser("reference", Sales);
        var foreign = await DocAsync("admin");
        // （名稱, 目標群組原有的授權, 成員的另一個群組的授權, 目標群組原有的欄位設定, 是否整組套用, 整組不套的原因）
        var cases = new (string Name, (string Scope, string[] Actions)? Own, (string Scope, string[] Actions)? Other, (long Field, string Access)[] Fields, string? Refused)[]
        {
            ("empty", null, null, [], null),
            ("sameFields", ("own", ["read"]), null, [(cost, "hidden"), (memo, "readOnly")], null),
            ("seesCost", ("own", ["read"]), null, [], "fieldExposed"),
            ("ownDelete", ("own", ["read", "delete"]), null, [(cost, "hidden")], "wouldExceed"),
            ("ownApprove", ("group", ["read", "approve", "printExport"]), null, [(cost, "hidden")], "wouldExceed"),
            ("pricingWithoutRead", ("own", ["pricing"]), null, [(cost, "hidden")], "wouldExceed"),
            ("pricingOwn", ("own", ["read", "pricing"]), null, [(cost, "hidden")], "wouldExceed"),
            ("otherPricing", null, ("own", ["read", "pricing"]), [], "wouldExceed"),
            ("otherSeesCost", null, ("own", ["read"]), [], "fieldExposed"),
            ("otherEverything", null, ("all", ["read", "add", "edit", "delete", "pricing"]), [], "fieldExposed"),
        };
        var limit = await SeenAsync("reference", foreign);
        limit.Should().BeEquivalentTo(["0:title", "0:memo"], "對照：套件只給看標題與備註");
        foreach (var c in cases)
        {
            var (target, other) = (AddGroup($"t-{c.Name}"), AddGroup($"o-{c.Name}"));
            var (member, alone) = ($"m-{c.Name}", $"a-{c.Name}");
            AddUser(member, target, other);
            AddUser(alone, target);
            await SavePermissionsAsync("gm-doc", b =>
            {
                if (c.Own is { } own) SetGroup(b, Grant(target, own.Scope, own.Actions));
                if (c.Other is { } o) SetGroup(b, Grant(other, o.Scope, o.Actions));
                foreach (var (field, access) in c.Fields) SetField(b, field, target, access);
            });
            var mine = new Dictionary<string, long> { [member] = await DocAsync(member), [alone] = await DocAsync(alone) };
            var before = new Dictionary<string, HashSet<string>>();
            foreach (var u in mine.Keys) before[u] = await SeenAsync(u, foreign, mine[u]);
            var rows = Rows("gm-doc", target);

            var preview = await PreviewOkAsync("staff", target);
            await MapOkAsync("staff", target);

            foreach (var u in mine.Keys)
            {
                var after = await SeenAsync(u, foreign, mine[u]);
                before[u].Except(after).Should().BeEmpty($"{c.Name}：{u} 不能失去原本看得到的");
                after.Except(before[u]).Should().BeSubsetOf(["0:title", "0:memo", "1:title", "1:memo"], $"{c.Name}：{u} 不能看到套件沒給的");
            }
            var refused = AccessRefused(preview, "gm-doc");
            refused.Select(n => n.GetProperty("reason").GetString()).Should().Equal(c.Refused is null ? [] : [c.Refused], c.Name);
            if (c.Refused is null)
            {
                Rows("gm-doc", target).Should().Contain($"s:{target}:All", c.Name);
                continue;
            }
            // 整組不套：動作、範圍與新的欄位限制都沒寫，預覽列出套件原本要給什麼
            Rows("gm-doc", target).Where(r => !r.StartsWith("o:", StringComparison.Ordinal)).Should().Equal(rows, c.Name);
            Strings(refused[0], "actions").Should().Equal("read", "add", "edit");
            refused[0].GetProperty("wanted").GetString().Should().Be("all");
            preview.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("moduleKey").GetString()).Should().NotContain("gm-doc", c.Name);
        }
    }

    [Theory]
    [InlineData("department")]
    [InlineData("departmentTree")]
    public async Task IncomparableScope_IsRefusedAsAWhole_NotHalf(string scope)
    {
        await OpenAsync();
        // 套件給 gm-extra 的是同群組；目標已有本部門的讀取：不能只加新增與修改、留著舊範圍
        await SavePermissionsAsync("gm-extra", b => SetGroup(b, Grant(Target, scope, "read")));
        var before = Rows("gm-extra", Target);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        AccessRefused(preview, "gm-extra").Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("notComparable");
        Rows("gm-extra", Target).Should().Equal(before);
        Rows("gm-doc", Target).Should().Contain($"s:{Target}:All", "其他模組照常套用");
    }

    /// <summary>S3／X2：甲經別的群組看得到成本，替目標群組寫隱藏會讓甲看不到；不寫隱藏，只在目標群組的乙就會看到成本。所以這個模組整組不給。</summary>
    [Fact]
    public async Task OneMemberNeedsTheField_AnotherMustNotSeeIt_NothingIsGiven()
    {
        await OpenAsync(package: GmPriced);
        var lead = AddGroup("lead");
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(lead, "all", "read")));
        AddUser("lead01", lead, Target);
        AddUser("plain01", Target);
        var doc = await DocAsync("admin");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        AccessRefused(preview, "gm-doc").Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("fieldExposed");
        preview.GetProperty("notApplied").EnumerateArray().Should().Contain(n => n.GetProperty("kind").GetString() == "field"
            && n.GetProperty("wanted").GetString() == "hidden" && n.GetProperty("reason").GetString() == "wouldTighten");
        (await SeenAsync("lead01", doc)).Should().Contain("0:cost");
        (await SeenAsync("plain01", doc)).Should().BeEmpty();
        Rows("gm-doc", Target).Should().NotContain(r => r.StartsWith("f:", StringComparison.Ordinal) || r.StartsWith("p:", StringComparison.Ordinal));
    }

    /// <summary>共用主檔：目標已有的動作由管理員給、範圍較窄；套件只給讀與修改，刪除的範圍不能跟著變寬（主檔逐動作記範圍，可以照常套）。</summary>
    [Fact]
    public async Task Master_WidensOnlyTheDeclaredActions()
    {
        await OpenAsync();
        await SavePermissionsAsync(Partner, b =>
        {
            var g = Grant(Target, "own", "read", "delete");
            g["actionScopes"] = new JsonArray(
                new JsonObject { ["action"] = "read", ["scope"] = "own" }, new JsonObject { ["action"] = "delete", ["scope"] = "own" });
            SetGroup(b, g);
            SetField(b, _rig.FieldId("bp", "partner.phone"), Target, "hidden");
        });

        await MapOkAsync("staff", Target);

        var module = _rig.Db(db => db.Set<Module>().Single(m => m.Key == Partner).Id);
        _rig.Db(db => db.Set<ModuleActionScope>().AsNoTracking().Where(s => s.ModuleId == module && s.GroupId == Target).ToList().Select(s => $"{s.Action}:{s.Scope}"))
            .Should().BeEquivalentTo(["Read:All", "Edit:All", "Delete:Own"]);
        await _rig.AssertIntegrityAsync();
    }

    // ---- X7 共用主檔的限制來源 ----

    [Fact]
    public async Task MasterRestriction_FromAnotherSource_IsNeverRelaxed()
    {
        var package = JsonNode.Parse(SharedMasterPackages.Bp)!;
        package["fieldAccess"] = JsonNode.Parse("""[ { "field": "partner.phone", "group": "steward", "access": "readOnly" } ]""");
        await _rig.ImportAsync(package.ToJsonString());
        await _rig.ImportAsync(Gm);
        await _rig.OpenOkAsync("gm", new
        {
            groupMap = new Dictionary<string, object> { ["staff"] = new { mode = "map", groupId = Target }, ["boss"] = new { mode = "skip" } },
            masters = new Dictionary<string, object> { ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
        });
        var phone = _rig.FieldId("bp", "partner.phone");
        Rows(Partner, Target).Should().Contain($"f:{phone}:{Target}:Hidden", "對應測試把電話對承辦隱藏");

        var preview = await PreviewOkAsync("steward", Target, "bp");
        await MapOkAsync("steward", Target, "bp");

        preview.GetProperty("notApplied").EnumerateArray().Should().Contain(n => n.GetProperty("reason").GetString() == "managed");
        Rows(Partner, Target).Should().Contain($"f:{phone}:{Target}:Hidden");
        await _rig.AssertIntegrityAsync();
    }

    [Fact]
    public async Task MasterRestriction_AlreadyStrictEnough_StillRecordsThisAppAsASource()
    {
        await OpenAsync();
        var phone = _rig.FieldId("bp", "partner.phone");
        await SavePermissionsAsync(Partner, b => SetField(b, phone, Target, "hidden"));

        await MapOkAsync("staff", Target);

        var gm = _rig.Db(db => db.Set<App>().Single(a => a.Key == "gm").Id);
        _rig.Db(db => db.Set<MasterFieldRestriction>().AsNoTracking().Where(r => r.FieldId == phone && r.GroupId == Target).ToList().Select(r => (r.SourceKind, r.AppId)))
            .Should().BeEquivalentTo([(GrantSource.Manual, (long?)null), (GrantSource.App, (long?)gm)]);
        await _rig.AssertIntegrityAsync();
    }

    // ---- X4 token 涵蓋的輸入 ----

    /// <summary>預覽之後，任何一項計算輸入變了都要重新預覽；沒有寫入、沒有稽核。</summary>
    [Theory]
    [InlineData("renameTarget")]
    [InlineData("addMember")]
    [InlineData("removeMember")]
    [InlineData("adminMember")]
    [InlineData("memberJoinsAnotherGroup")]
    [InlineData("memberOtherGroupGrant")]
    [InlineData("memberOwnGrant")]
    [InlineData("masterGrant")]
    [InlineData("rowVersion")]
    [InlineData("fieldDeleted")]
    [InlineData("moduleDeleted")]
    [InlineData("otherCodeMapped")]
    public async Task AnyInputChangedAfterThePreview_Is409Stale(string change)
    {
        await OpenAsync();
        AddUser("m01", Target, _rig.GroupId("floor"));
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        switch (change)
        {
            case "renameTarget":
                _rig.Db(db => { db.Set<PermissionGroup>().Single(g => g.Id == Target).NameI18n = new I18nText([KeyValuePair.Create("zh-TW", "倉管新名")]); });
                break;
            case "addMember": AddUser("m02", Target); break;
            case "removeMember":
                _rig.Db(db => { db.Set<UserGroupMapping>().Remove(db.Set<UserGroupMapping>().Single(m => m.UserId == "m01" && m.GroupId == Target)); });
                break;
            case "adminMember": _rig.Db(db => { db.Set<AppUser>().Single(u => u.UserId == "m01").IsSystemAdmin = true; }); break;
            case "memberJoinsAnotherGroup": Join(_rig.GroupId("qa"), "m01"); break;
            case "memberOtherGroupGrant": await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(_rig.GroupId("floor"), "own", "read"))); break;
            case "memberOwnGrant":
                _rig.Db(db =>
                {
                    var code = db.Set<Module>().Single(m => m.Key == "gm-doc").ProgramCode;
                    db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege { UserId = "m01", ProgramCode = code, CanRead = true });
                });
                break;
            case "masterGrant": await MapOkAsync("steward", Target, "bp"); break;
            case "rowVersion": await _rig.CloseOkAsync("gm"); await _rig.ReopenOkAsync("gm"); break;
            case "fieldDeleted":
                await _rig.SetFieldStatusOkAsync(FieldId("doc.cost"), "Inactive");
                await DeleteOkAsync($"{Base}/fields/{FieldId("doc.cost")}");
                break;
            case "moduleDeleted":
                (await _rig.Admin.PostAsync($"{Base}/modules/gm-extra/deactivate", null)).StatusCode.Should().Be(HttpStatusCode.OK);
                await DeleteOkAsync($"{Base}/modules/gm-extra");
                break;
            case "otherCodeMapped": await MapOkAsync("boss", _rig.GroupId("qa")); break;
        }
        var (rows, audits) = (Rows("gm-doc"), Audits());

        var res = await ApplyAsync("staff", new { mode = "map", groupId = Target, token });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("groupMapStale");
        Rows("gm-doc").Should().Equal(rows);
        Audits().Should().Be(audits);
        StoredMap()["staff"].Should().Be(Sales);
    }

    [Fact]
    public async Task UnrelatedChange_DoesNotMakeThePreviewStale()
    {
        await OpenAsync();
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        // 目標群組的人都不在這個群組
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(_rig.GroupId("qa"), "own", "read")));

        (await ApplyAsync("staff", new { mode = "map", groupId = Target, token })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ResendingTheSameToken_Is409_AndAuditsOnce()
    {
        await OpenAsync();
        // 對應沒變、權限也都有了，再送一次同一份預覽仍要擋：token 帶積木包版本
        await MapOkAsync("staff", Target);
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        (await ApplyAsync("staff", new { mode = "map", groupId = Target, token })).StatusCode.Should().Be(HttpStatusCode.OK);
        var (version, audits) = (Version(), Audits());

        (await ApplyAsync("staff", new { mode = "map", groupId = Target, token })).StatusCode.Should().Be(HttpStatusCode.Conflict);

        Version().Should().Be(version);
        Audits().Should().Be(audits);
    }

    private int Audits() => _rig.Db(db => db.Set<AuditLogEntry>().AsNoTracking().Count(a => a.Action == "app.groupMap"));
    private string Version() => _rig.Db(db => db.Set<App>().AsNoTracking().Single(a => a.Key == "gm").RowVersion);

    // ---- X9 稽核與關閉中 ----

    [Fact]
    public async Task Audit_RecordsTheSources_EvenWhenTheEffectivePermissionsStay()
    {
        await OpenAsync();
        // 主檔管理員先把全部動作給了目標；之後承辦的對應只多來源記錄
        await MapOkAsync("steward", Target, "bp");
        var phone = _rig.FieldId("bp", "partner.phone");
        await SavePermissionsAsync(Partner, b => SetField(b, phone, Target, "hidden"));

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        preview.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("moduleKey").GetString()).Should().NotContain(Partner);
        var summary = _rig.Db(db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == "app.groupMap" && a.TargetId == "gm").Single().SummaryJson);
        summary.Should().Contain($"{Partner}/group:{Target}.read.source:gm").And.Contain($"{Partner}/group:{Target}.edit.source:gm")
            .And.Contain($"{Partner}/field:{phone}/group:{Target}.source:gm");
        summary.Should().NotContain($"{Partner}/group:{Target}.edit\"", "有效權限沒變就不記成變更");
    }

    [Fact]
    public async Task ClosedApp_MarksWriteActionsAsAfterReopen_InPreviewAndAudit()
    {
        await OpenAsync();
        await _rig.CloseOkAsync("gm");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        var changes = ModuleOf(preview, Partner).GetProperty("changes").EnumerateArray().ToList();
        changes.Where(c => c.GetProperty("afterReopen").GetBoolean()).SelectMany(Actions).Should().Equal("edit");
        changes.Where(c => !c.GetProperty("afterReopen").GetBoolean()).SelectMany(Actions).Should().Equal("read");
        var summary = _rig.Db(db => db.Set<AuditLogEntry>().AsNoTracking().Single(a => a.Action == "app.groupMap").SummaryJson);
        summary.Should().Contain("afterReopen").And.Contain($"{Partner}/group:{Target}.edit.source:gm").And.Contain($"{Partner}/group:{Target}.read\"");
        summary.Should().NotContain($"\"key\":\"{Partner}/group:{Target}.edit\"", "還沒生效的動作不記成有效權限");
    }

    // ---- X10 頂替清單看目前的簽核定義 ----

    private void EditFlow(Func<DynamicModules.Domain.Approvals.ApproverSource, DynamicModules.Domain.Approvals.ApproverSource> change) => _rig.Db(db =>
    {
        var flow = db.Set<ApprovalFlow>().Single(f => f.Key == "gm-doc-ok");
        var version = db.Set<ApprovalFlowVersion>().Single(v => v.Id == flow.CurrentVersionId);
        // 開啟時存成流程圖
        version.Definition = version.Definition with { Nodes = version.Definition.Nodes!.Select(n => n.Approvers is { } a ? n with { Approvers = change(a) } : n).ToList() };
    });

    [Fact]
    public async Task Substitutions_FollowTheCurrentFlow_NotTheMap()
    {
        await OpenAsync();
        async Task<int> CountAsync() => Row(await GetMapAsync(), "boss").GetProperty("substitutions").GetArrayLength();
        (await CountAsync()).Should().Be(1);

        // 補了對應，流程沒改：仍由備援頂替
        await MapOkAsync("boss", Target);
        (await CountAsync()).Should().Be(1);

        // 在設計器接回去：不再列
        EditFlow(a => a with { GroupIds = [Target], UnmatchedGroups = null });
        (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Substitutions_FixedInTheDesigner_AreNotListed_EvenWithoutAMapping()
    {
        await OpenAsync();

        EditFlow(a => a with { GroupIds = [Target], UnmatchedGroups = null });

        var boss = Row(await GetMapAsync(), "boss");
        boss.GetProperty("status").GetString().Should().Be("unmapped");
        boss.GetProperty("substitutions").GetArrayLength().Should().Be(0);
    }

    /// <summary>四種頂替（簽核人、候選、備援、知會）都照目前定義判斷：補對應不會讓它們消失，逐一接回後各自消失。</summary>
    [Fact]
    public async Task Substitutions_EveryKind_DisappearsOnlyWhenItsOwnPlaceIsFixed()
    {
        await OpenAsync(package: GmGraph);
        async Task<List<string>> ListAsync() => [.. Row(await GetMapAsync(), "boss").GetProperty("substitutions").EnumerateArray()
            .Select(s => $"{(s.TryGetProperty("stage", out var stage) ? stage.GetString() : "")}:{s.GetProperty("kind").GetString()}").Order(StringComparer.Ordinal)];
        void Edit(Func<DynamicModules.Domain.Approvals.ApprovalDefinition, DynamicModules.Domain.Approvals.ApprovalDefinition> change) => _rig.Db(db =>
        {
            var flow = db.Set<ApprovalFlow>().Single(f => f.Key == "gm-doc-ok");
            var version = db.Set<ApprovalFlowVersion>().Single(v => v.Id == flow.CurrentVersionId);
            version.Definition = change(version.Definition);
        });
        void EditNode(string id, Func<DynamicModules.Domain.Approvals.ApprovalNodeDef, DynamicModules.Domain.Approvals.ApprovalNodeDef> change) =>
            Edit(d => d with { Nodes = d.Nodes!.Select(n => n.Id == id ? change(n) : n).ToList() });
        string[] all = [":fallback", "lead:approvers", "only:notify", "pick:candidates", "tell:notify"];
        (await ListAsync()).Should().Equal(all);

        await MapOkAsync("boss", Target);
        (await ListAsync()).Should().Equal(all, "只改對應，簽核流程沒有跟著改");

        EditNode("lead", n => n with { Approvers = n.Approvers! with { GroupIds = [Target], UnmatchedGroups = null } });
        (await ListAsync()).Should().Equal(all.Except(["lead:approvers"]));
        EditNode("pick", n => n with { Approvers = n.Approvers! with { CandidateGroupIds = [Target], CandidatesUnmatched = false } });
        (await ListAsync()).Should().Equal(":fallback", "only:notify", "tell:notify");
        EditNode("tell", n => n with { Recipients = [.. n.Recipients!, new DynamicModules.Domain.Approvals.NotifyRecipientDef("group", GroupIds: [Target])] });
        // 只知會主管的節點開啟時整個拿掉了；在別的通知節點知會同一個群組也算接回去
        (await ListAsync()).Should().Equal(":fallback");
        Edit(d => d with { FallbackApprovers = new DynamicModules.Domain.Approvals.ApproverSource("group", GroupIds: [Target]) });
        (await ListAsync()).Should().BeEmpty();
    }

    // ---- 主檔詳細頁的依賴清單 ----

    /// <summary>gm 只貢獻欄位與權限、沒有參照主檔的欄位；主檔的「依賴它的積木包」仍要列出，關閉後就不列。</summary>
    [Fact]
    public async Task MasterDetail_ListsAppsThatOnlyContribute()
    {
        await OpenAsync();
        async Task<List<string>> DependentsAsync() => Strings(await GetOkAsync(_rig.App, _rig.Admin, $"{SharedMasterRig.Apps}/bp"), "dependents");
        (await DependentsAsync()).Should().Equal("gm");

        await _rig.CloseOkAsync("gm");

        (await DependentsAsync()).Should().BeEmpty();
    }

    // ---- X11 代號 packages ----

    [Fact]
    public async Task AppNamedPackages_IsReachable()
    {
        await _rig.ImportAsync(SharedMasterPackages.Bp);
        await _rig.ImportAsync(Gm.Replace("\"id\": \"gm\"", "\"id\": \"packages\"", StringComparison.Ordinal));
        await _rig.OpenOkAsync("packages", new
        {
            groupMap = new Dictionary<string, object> { ["staff"] = new { mode = "map", groupId = Sales }, ["boss"] = new { mode = "skip" } },
            masters = new Dictionary<string, object> { ["bp"] = new Dictionary<string, object> { ["steward"] = new { mode = "create" } } }
        });

        Row(await GetMapAsync("packages"), "staff").GetProperty("groupId").GetInt64().Should().Be(Sales);
        await MapOkAsync("staff", Target, "packages");
        StoredMap("packages")["staff"].Should().Be(Target);
    }

    // ---- 門檻、並行、回滾 ----

    [Fact]
    public async Task OrdinaryUser_CannotReadTheMap()
    {
        await OpenAsync();

        (await _rig.App.AsUser("sales01").GetAsync($"{Maps}/gm")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>兩位管理員拿各自的預覽同時套用：只有一個成功，另一個 409；沒套成的目標群組什麼都沒得到。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentApplies_OnlyOneWins(bool sameTarget)
    {
        _rig.Dispose();
        _rig = new SharedMasterRig(fileDatabase: true);
        await OpenAsync();
        long[] targets = [Target, sameTarget ? Target : _rig.GroupId("qa")];
        var tokens = new List<string?>();
        foreach (var t in targets) tokens.Add((await PreviewOkAsync("staff", t)).GetProperty("token").GetString());

        var results = await Task.WhenAll(targets.Zip(tokens, (t, token) => ApplyAsync("staff", new { mode = "map", groupId = t, token }, _rig.App.AsUser())));

        results.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        var won = targets[Array.FindIndex(results, r => r.StatusCode == HttpStatusCode.OK)];
        StoredMap()["staff"].Should().Be(won);
        Audits().Should().Be(1);
        Rows("gm-doc", won).Should().NotBeEmpty();
        if (!sameTarget) Rows("gm-doc", targets.Single(t => t != won)).Should().BeEmpty();
        await _rig.AssertIntegrityAsync();
    }

    [Fact]
    public async Task CreateTwiceWithTheSameName_MakesOneGroup()
    {
        await OpenAsync();
        var token = (await JsonOf(await PreviewAsync(new { group = "staff", mode = "create", name = "業務二組" }))).GetProperty("token").GetString();
        var body = new { mode = "create", name = "業務二組", token };

        (await ApplyAsync("staff", body)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApplyAsync("staff", body)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().ToList().Count(g => g.NameI18n.Resolve("zh-TW") == "業務二組")).Should().Be(1);
    }

    /// <summary>寫基準（最後一步）時丟例外的開關：之前已建群組、寫完權限與來源。</summary>
    private sealed class BaselineSwitch : SaveChangesInterceptor
    {
        public bool On { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            On && eventData.Context?.ChangeTracker.Entries<AppBaseline>().Any(e => e.State == EntityState.Modified) == true
                ? throw new InvalidOperationException("injected baseline failure") : ValueTask.FromResult(result);
    }

    [Fact]
    public async Task FailureOnTheLastStep_RollsBackEverything()
    {
        var fault = new BaselineSwitch();
        _rig.Dispose();
        var app = new TestApp();
        app.Interceptors.Add(fault);
        _rig = new SharedMasterRig(app);
        await OpenAsync();
        var token = (await JsonOf(await PreviewAsync(new { group = "staff", mode = "create", name = "業務二組" }))).GetProperty("token").GetString();
        var (doc, partner, version) = (Rows("gm-doc"), Rows(Partner), Version());
        int Sources() => _rig.Db(db => db.Set<AppGrant>().Count() + db.Set<FieldGrant>().Count() + db.Set<MasterFieldRestriction>().Count());
        var sources = Sources();

        fault.On = true;
        try { (await ApplyAsync("staff", new { mode = "create", name = "業務二組", token })).IsSuccessStatusCode.Should().BeFalse(); }
        finally { fault.On = false; }

        Rows("gm-doc").Should().Equal(doc);
        Rows(Partner).Should().Equal(partner);
        Sources().Should().Be(sources);
        Version().Should().Be(version);
        StoredMap()["staff"].Should().Be(Sales);
        Audits().Should().Be(0);
        _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().ToList().Any(g => g.NameI18n.Resolve("zh-TW") == "業務二組")).Should().BeFalse();
        // 同一份預覽仍然有效
        (await ApplyAsync("staff", new { mode = "create", name = "業務二組", token })).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
