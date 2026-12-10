using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.TestSupport.PeriodLockTestPackages;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// 套件格式 25 的 periodLocks（s3b 設計 §4.8、§9.1）：開啟時建立鎖定組（鎖定日空白、授權對到群組）、匯出帶回；
/// 升級補新成員，鎖定日與客戶加的授權不被覆蓋。T-PL19 第 1 步（庫存積木包的「庫存月結」）見 PeriodLockInventoryTests。
/// </summary>
[Trait("Category", "Postgres")]
public class PeriodLockPackageTests : IDisposable
{
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // ---- 開啟、匯出、升級（API） ----

    private async Task OpenAsync(JsonObject p)
    {
        await _rig.ImportAsync(p.ToJsonString());
        await _rig.OpenOkAsync(Id, new { groupMap = new Dictionary<string, object> { ["closer"] = new { mode = "create" } } });
    }

    private PeriodLockGroup Group() => _rig.Db(db => db.Set<PeriodLockGroup>().Single(g => g.Code == "tClose"));

    [Fact]
    public async Task Open_CreatesGroupUnlocked_WithMemberAndGrants_ExportCarriesIt()
    {
        await OpenAsync(Package());

        var group = Group();
        group.LockedThrough.Should().BeNull("開啟時不替客戶鎖任何期間");
        group.AppId.Should().NotBeNull();
        var docId = _rig.Db(db => db.Set<Module>().Single(m => m.Key == DocKey).Id);
        var member = _rig.Db(db => db.Set<PeriodLockMember>().Single(m => m.GroupId == group.Id));
        member.ModuleId.Should().Be(docId);
        var draft = _rig.Db(db => db.Set<AppOption>().Single(o => o.Name == "doc.draft").OptionId);
        member.OpenStateOptionIds.Should().Equal(draft);
        var closer = _rig.Db(db => db.Set<PermissionGroup>().AsEnumerable().Single(g => g.NameI18n.Values.Values.Contains("結帳人員")).Id);
        _rig.Db(db => db.Set<PeriodLockGrant>().Where(g => g.GroupId == group.Id).ToList())
            .Should().ContainSingle().Which.Should().Match<PeriodLockGrant>(g => g.UserGroupId == closer && g.CanLock && g.CanUnlock);

        var exported = await JsonOf(await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/{Id}/export"));
        var pkg = exported.TryGetProperty("package", out var inner) ? inner : exported;
        var locks = pkg.GetProperty("periodLocks").EnumerateArray().ToList();
        locks.Should().ContainSingle();
        locks[0].GetProperty("code").GetString().Should().Be("tClose");
        var m = locks[0].GetProperty("members")[0];
        m.GetProperty("module").GetString().Should().Be("doc");
        m.GetProperty("dateField").GetString().Should().Be("docDate");
        m.GetProperty("openStates").EnumerateArray().Select(s => s.GetString()).Should().Equal("draft");
        locks[0].GetProperty("lockGroups").GetArrayLength().Should().Be(1);
        locks[0].TryGetProperty("lockedThrough", out _).Should().BeFalse("鎖定日是客戶資料，不匯出");
    }

    [Fact]
    public async Task Upgrade_AddsNewMember_KeepsLockDateAndCustomerGrants()
    {
        await OpenAsync(Package());
        var rowVersion = Group().RowVersion;
        (await _rig.Admin.PutAsJsonAsync($"{Base}/period-locks/tClose/through", new { through = "2026-01-31", reason = (string?)null, rowVersion }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var group = Group();
        var extraGroup = _rig.GroupId("sales");
        // 客戶自己加一個可鎖定的群組（走定義 API）
        var closer = _rig.Db(db => db.Set<PeriodLockGrant>().Single(g => g.GroupId == group.Id).UserGroupId);
        var dateKey = _rig.Db(db => db.Set<Field>().Single(f => f.Id == db.Set<AppField>().Single(x => x.Name == "doc.docDate").FieldId).Key);
        var draft = _rig.Db(db => db.Set<AppOption>().Single(o => o.Name == "doc.draft").OptionId);
        var defined = await _rig.Admin.PutAsJsonAsync($"{Base}/period-locks/tClose", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "測試月結" },
            members = new[] { new { module = DocKey, dateField = dateKey, openStates = new[] { draft } } },
            lockGroups = new[] { closer, extraGroup }, unlockGroups = new[] { closer }, allowOpenRecords = false, rowVersion = group.RowVersion,
        });
        defined.StatusCode.Should().Be(HttpStatusCode.OK, await defined.Content.ReadAsStringAsync());

        // 新版：memo 加進鎖定組，doc 另加一個欄位讓升級有可勾的項目
        var v2 = Package(version: "1.1.0", locks: """
            [ { "code": "tClose", "name": { "zh-TW": "測試月結" },
                "members": [ { "module": "doc", "dateField": "docDate", "openStates": ["draft"] }, { "module": "memo", "dateField": "memoDate" } ],
                "lockGroups": ["closer"], "unlockGroups": ["closer"] } ]
            """);
        v2["modules"]![2]!["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse("""{ "code": "extra", "type": "text", "label": { "zh-TW": "extra" }, "config": {} }"""));
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(v2.ToJsonString(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade/preview", new { }));
        var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()).ToArray();
        items.Should().NotBeEmpty();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());

        var after = Group();
        after.LockedThrough.Should().Be(new DateOnly(2026, 1, 31), "升級不動鎖定日");
        var memoId = _rig.Db(db => db.Set<Module>().Single(m => m.Key == MemoKey).Id);
        _rig.Db(db => db.Set<PeriodLockMember>().Where(m => m.GroupId == after.Id).Select(m => m.ModuleId).ToList()).Should().Contain(memoId).And.HaveCount(2);
        _rig.Db(db => db.Set<PeriodLockGrant>().Where(g => g.GroupId == after.Id).Select(g => g.UserGroupId).ToList()).Should().Contain(extraGroup).And.HaveCount(2);
    }

    /// <summary>
    /// 審查必修 2：升級預覽列出新的鎖定組（附帶的授權標給權）、既有鎖定組的新成員；既有鎖定組上的授權變更是權限決定，只列出、不能套用、
    /// 套用後也不補。沒勾的新成員不建。
    /// </summary>
    [Fact]
    public async Task Upgrade_Preview_ListsNewGroupsMembersAndGrants_AppliesOnlyPicked()
    {
        await OpenAsync(Package(locks: """
            [ { "code": "tClose", "name": { "zh-TW": "測試月結" },
                "members": [ { "module": "doc", "dateField": "docDate", "openStates": ["draft"] } ], "lockGroups": ["closer"] } ]
            """));
        var v2 = Package(version: "1.1.0", locks: """
            [ { "code": "tClose", "name": { "zh-TW": "測試月結" },
                "members": [ { "module": "doc", "dateField": "docDate", "openStates": ["draft"] }, { "module": "memo", "dateField": "memoDate" } ],
                "lockGroups": ["closer"], "unlockGroups": ["closer"] },
              { "code": "tAudit", "name": { "zh-TW": "稽核鎖定" },
                "members": [ { "module": "memo", "dateField": "memoDate" } ], "lockGroups": ["closer"] } ]
            """);
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(v2.ToJsonString(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade/preview", new { }));
        var listed = preview.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);

        var closer = _rig.Db(db => db.Set<PermissionGroup>().AsEnumerable().Single(g => g.NameI18n.Values.Values.Contains("結帳人員")).Id);
        var newGroup = listed["periodLock:tAudit"];
        newGroup.GetProperty("category").GetString().Should().Be("added");
        newGroup.GetProperty("applicable").GetBoolean().Should().BeTrue();
        newGroup.GetProperty("attachedPermissions").EnumerateArray()
            .Should().ContainSingle(a => a.GetProperty("groupId").GetInt64() == closer && a.GetProperty("effect").GetString() == "periodLock" && a.GetProperty("grants").GetBoolean());
        listed["periodLockMember:tClose:memo"].GetProperty("applicable").GetBoolean().Should().BeTrue();
        var grant = listed[$"periodLockGrant:tClose:{closer}"];
        grant.GetProperty("applicable").GetBoolean().Should().BeFalse();
        grant.GetProperty("reason").GetString().Should().Be("existingPermission");

        var items = listed.Values.Where(i => i.GetProperty("applicable").GetBoolean()).Select(i => i.GetProperty("id").GetString())
            .Where(id => id != "periodLockMember:tClose:memo").ToArray();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Id}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());

        var close = Group();
        _rig.Db(db => db.Set<PeriodLockMember>().Count(m => m.GroupId == close.Id)).Should().Be(1, "沒勾的新成員不建");
        _rig.Db(db => db.Set<PeriodLockGrant>().Single(g => g.GroupId == close.Id)).CanUnlock.Should().BeFalse("既有鎖定組的授權升級不補");
        var audit = _rig.Db(db => db.Set<PeriodLockGroup>().Single(g => g.Code == "tAudit"));
        audit.LockedThrough.Should().BeNull();
        _rig.Db(db => db.Set<PeriodLockGrant>().Where(g => g.GroupId == audit.Id).ToList())
            .Should().ContainSingle().Which.Should().Match<PeriodLockGrant>(g => g.UserGroupId == closer && g.CanLock && !g.CanUnlock);
        _rig.Db(db => db.Set<PeriodLockMember>().Count(m => m.GroupId == audit.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Import_OverPolicyLimit_IsRejected()
    {
        (await _rig.Admin.PutAsJsonAsync($"{Base}/system/policies/design.maxPeriodLockGroups", new { value = 1 })).EnsureSuccessStatusCode();
        var p = Package();
        var second = p["periodLocks"]![0]!.DeepClone().AsObject();
        second["code"] = "tClose2";
        p["periodLocks"]!.AsArray().Add(second);
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(p.ToJsonString(), Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("periodLocks");
    }
}
