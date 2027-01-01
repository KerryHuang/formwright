using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using FluentAssertions.Execution;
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

    private int _stamp = 1000;

    /// <summary>
    /// 這個人經寫入 API 真的寫得進去的（動作, 欄位）：新增一筆、逐筆修改，每個欄位都送新的值，再由管理員讀回來比對。
    /// 不能寫的欄位後端是默默丟掉，所以看存進去的值，不看狀態碼。
    /// </summary>
    private async Task<HashSet<string>> WrittenAsync(string user, params long[] records)
    {
        var client = _rig.App.AsUser(user);
        var bound = _rig.Db(db => db.Set<AppField>().AsNoTracking().Where(f => f.Name.StartsWith("doc.")).ToList().ToDictionary(f => f.Name, f => $"f_{f.FieldId}"));
        var fields = new[] { "title", "cost", "memo", "amount" }.Where(n => bound.ContainsKey($"doc.{n}")).ToDictionary(n => n, n => bound[$"doc.{n}"]);
        var written = new HashSet<string>();
        Dictionary<string, object> Values()
        {
            var n = ++_stamp;
            return fields.ToDictionary(f => f.Value, f => f.Key is "cost" or "amount" ? n : (object)$"寫入-{n}");
        }
        async Task<JsonElement> StoredAsync(long id) => await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}"));
        async Task CollectAsync(string prefix, long id, Dictionary<string, object> sent)
        {
            var stored = (await StoredAsync(id)).GetProperty("values");
            written.UnionWith(fields.Where(f => stored.TryGetProperty(f.Value, out var v) && v.ToString() == sent[f.Value].ToString()).Select(f => $"{prefix}:{f.Key}"));
        }

        var values = Values();
        var created = await client.PostAsJsonAsync($"{Base}/modules/gm-doc/records", new { values });
        if (created.IsSuccessStatusCode) await CollectAsync("add", (await JsonOf(created)).GetProperty("id").GetInt64(), values);
        foreach (var (id, i) in records.Select((r, i) => (r, i)))
        {
            values = Values();
            var rowVersion = (await StoredAsync(id)).GetProperty("rowVersion").GetString();
            var res = await client.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion });
            if (res.IsSuccessStatusCode) await CollectAsync($"edit:{i}", id, values);
        }
        return written;
    }

    private static List<JsonElement> AccessRefused(JsonElement preview, string module) => preview.GetProperty("notApplied").EnumerateArray()
        .Where(n => n.GetProperty("kind").GetString() == "access" && n.GetProperty("moduleKey").GetString() == module).ToList();

    /// <summary>
    /// 各種既有授權疊上套件的（讀、新增、修改，全部；成本隱藏、備註唯讀、沒有價格）。每個人能讀到的（記錄, 欄位）、能寫的（動作, 欄位）前後比對，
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
            // 可寫欄位逐動作比：一個動作原本能寫，不代表新得到的動作也能寫
            ("addsSameFields", ("all", ["read", "add"]), null, [(cost, "hidden"), (memo, "readOnly")], null),
            ("addsMemo", ("all", ["read", "add"]), null, [(cost, "hidden")], "fieldExposed"),
            ("editsMemo", ("all", ["read", "edit"]), null, [(cost, "hidden")], "fieldExposed"),
            ("addsCost", ("all", ["read", "add"]), null, [(memo, "readOnly")], "fieldExposed"),
            ("otherAddsMemo", null, ("all", ["read", "add"]), [(cost, "hidden")], "fieldExposed"),
        };
        var limit = await SeenAsync("reference", foreign);
        limit.Should().BeEquivalentTo(["0:title", "0:memo"], "對照：套件只給看標題與備註");
        (await WrittenAsync("reference", foreign)).Should().BeEquivalentTo(["add:title", "edit:0:title"], "對照：套件只給寫標題");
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
            var wrote = new Dictionary<string, HashSet<string>>();
            foreach (var u in mine.Keys)
            {
                before[u] = await SeenAsync(u, foreign, mine[u]);
                wrote[u] = await WrittenAsync(u, foreign, mine[u]);
            }
            var rows = Rows("gm-doc", target);

            var preview = await PreviewOkAsync("staff", target);
            await MapOkAsync("staff", target);

            foreach (var u in mine.Keys)
            {
                var after = await SeenAsync(u, foreign, mine[u]);
                before[u].Except(after).Should().BeEmpty($"{c.Name}：{u} 不能失去原本看得到的");
                after.Except(before[u]).Should().BeSubsetOf(["0:title", "0:memo", "1:title", "1:memo"], $"{c.Name}：{u} 不能看到套件沒給的");
                var writes = await WrittenAsync(u, foreign, mine[u]);
                wrote[u].Except(writes).Should().BeEmpty($"{c.Name}：{u} 不能失去原本能寫的");
                writes.Except(wrote[u]).Should().BeSubsetOf(["add:title", "edit:0:title", "edit:1:title"], $"{c.Name}：{u} 不能寫套件沒給的");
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

    /// <summary>
    /// 可寫欄位逐動作比：原本在某個動作能寫的欄位，不能因為套件新給另一個動作就跟著能寫（套件把備註設成唯讀、成本設成隱藏）。
    /// 限制寫下去成員會失去原本能填的，不寫又會多得，所以整組不給。
    /// </summary>
    [Theory]
    [InlineData("add", "edit", "memo")]
    [InlineData("edit", "add", "memo")]
    [InlineData("add", "edit", "cost")]
    [InlineData("edit", "add", "cost")]
    public async Task FieldWritableInOneAction_IsNotHandedToTheNewAction(string had, string given, string field)
    {
        await OpenAsync(package: GmPriced);
        var (cost, memo) = (FieldId("doc.cost"), FieldId("doc.memo"));
        await SavePermissionsAsync("gm-doc", b =>
        {
            SetGroup(b, Grant(Target, "all", "read", had));
            // 另一個欄位已經和套件一樣，只剩要測的那個
            if (field == "memo") SetField(b, cost, Target, "hidden");
            else SetField(b, memo, Target, "readOnly");
        });
        AddUser("m01", Target);
        var doc = await DocAsync("admin");
        var before = await WrittenAsync("m01", doc);
        before.Should().Contain(had == "add" ? $"add:{field}" : $"edit:0:{field}");
        before.Should().NotContain(w => w.StartsWith(given, StringComparison.Ordinal));
        var rows = Rows("gm-doc", Target);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await WrittenAsync("m01", doc)).Should().BeEquivalentTo(before);
        AccessRefused(preview, "gm-doc").Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("fieldExposed");
        Rows("gm-doc", Target).Where(r => !r.StartsWith("o:", StringComparison.Ordinal)).Should().Equal(rows);
    }

    /// <summary>目標群組現在藏起來的備註，套件只要唯讀：放寬之後看得到，但原有的新增與新得到的修改都不會變成能寫。</summary>
    [Fact]
    public async Task HiddenFieldRelaxedToReadOnly_IsSeen_ButNotWritableInAnyAction()
    {
        await OpenAsync(package: GmPriced);
        var (cost, memo) = (FieldId("doc.cost"), FieldId("doc.memo"));
        await SavePermissionsAsync("gm-doc", b =>
        {
            SetGroup(b, Grant(Target, "all", "read", "add"));
            SetField(b, cost, Target, "hidden");
            SetField(b, memo, Target, "hidden");
        });
        AddUser("m01", Target);
        var doc = await DocAsync("admin");
        (await SeenAsync("m01", doc)).Should().BeEquivalentTo(["0:title"]);
        (await WrittenAsync("m01", doc)).Should().BeEquivalentTo(["add:title"]);

        await MapOkAsync("staff", Target);

        (await SeenAsync("m01", doc)).Should().BeEquivalentTo(["0:title", "0:memo"]);
        (await WrittenAsync("m01", doc)).Should().BeEquivalentTo(["add:title", "edit:0:title"]);
    }

    /// <summary>自動編號、公式，以及設定成唯讀、又沒有任何別的寫入路徑（轉換、履約手記、簽核可編輯）的欄位沒有人能寫：套件把它們設成唯讀不算收緊，也不能因此整組不給。</summary>
    [Fact]
    public async Task ComputedFields_AndReadOnlyFieldsWithoutAnotherWritePath_AreNotComparedAsWritable()
    {
        await OpenAsync(package: GmComputed);
        await SavePermissionsAsync("gm-doc", b =>
        {
            SetGroup(b, Grant(Target, "all", "read", "add"));
            SetField(b, FieldId("doc.cost"), Target, "hidden");
            SetField(b, FieldId("doc.memo"), Target, "readOnly");
        });

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        preview.GetProperty("notApplied").GetArrayLength().Should().Be(0, preview.ToString());
        Rows("gm-doc", Target).Should().Contain($"p:{Target}:TrueTrueTrueFalseFalseFalseFalse")
            .And.Contain(new[] { "no", "twice", "stamp" }.Select(n => $"f:{FieldId($"doc.{n}")}:{Target}:ReadOnly"));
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

    /// <summary>
    /// 共用主檔的價格逐動作記範圍，沒有涵蓋讀取範圍就整個模組看不到金額：把讀取放寬成全部，只有本人價格的人連自己那幾筆的金額都會失去。
    /// 價格可能是目標群組自己的，也可能來自成員的另一個群組。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Master_WideningRead_MustNotTakeAwayPricing(bool pricingOnTheTarget)
    {
        await OpenAsync(master: BpPriced);
        var (phone, credit) = (_rig.FieldId("bp", "partner.phone"), _rig.FieldId("bp", "partner.credit"));
        var priced = pricingOnTheTarget ? Target : AddGroup("priced");
        AddUser("m01", pricingOnTheTarget ? [Target] : [Target, priced]);
        await SavePermissionsAsync(Partner, b =>
        {
            var g = Grant(priced, "own", "read", "pricing");
            g["actionScopes"] = new JsonArray(
                new JsonObject { ["action"] = "read", ["scope"] = "own" }, new JsonObject { ["action"] = "pricing", ["scope"] = "own" });
            SetGroup(b, g);
            // 電話的限制已經和套件一樣，不讓它成為不給的原因
            foreach (var group in new[] { Target, priced }.Distinct()) SetField(b, phone, group, "hidden");
        });
        var id = (await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
            { [$"f_{_rig.FieldId("bp", "partner.name")}"] = "甲公司", [$"f_{credit}"] = 5000 })).GetProperty("id").GetInt64();
        _rig.Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).OwnerUserId = "m01"; });
        async Task<string?> CreditAsync()
        {
            var values = (await GetOkAsync(_rig.App, _rig.App.AsUser("m01"), $"{Base}/records/{id}")).GetProperty("values");
            return values.TryGetProperty($"f_{credit}", out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;
        }
        (await CreditAsync()).Should().Be("5000");
        var rows = Rows(Partner, Target);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await CreditAsync()).Should().Be("5000", "成員不能失去原本看得到的金額");
        AccessRefused(preview, Partner).Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("wouldTighten");
        Rows(Partner, Target).Should().Equal(rows);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 價格只負責解開金額的遮罩，不是看到記錄的途徑（#570）：目標群組讀取只有本人、價格是全部，套件給讀取（全部）沒給價格，
    /// 套下去會看到全部記錄的金額，不能當成「原本就看得到」。
    /// </summary>
    [Fact]
    public async Task Master_WideningRead_MustNotOpenUpAmounts_WhenOnlyPricingWasWide()
    {
        await OpenAsync(master: BpPriced);
        var (phone, credit) = (_rig.FieldId("bp", "partner.phone"), _rig.FieldId("bp", "partner.credit"));
        AddUser("m01", Target);
        await SavePermissionsAsync(Partner, b =>
        {
            var g = Grant(Target, "own", "read", "pricing");
            g["actionScopes"] = new JsonArray(
                new JsonObject { ["action"] = "read", ["scope"] = "own" }, new JsonObject { ["action"] = "pricing", ["scope"] = "all" });
            SetGroup(b, g);
            SetField(b, phone, Target, "hidden");
        });
        var id = (await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
            { [$"f_{_rig.FieldId("bp", "partner.name")}"] = "甲公司", [$"f_{credit}"] = 5000 })).GetProperty("id").GetInt64();
        var rows = Rows(Partner, Target);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        AccessRefused(preview, Partner).Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("wouldExceed");
        Rows(Partner, Target).Should().Equal(rows);
        (await _rig.App.AsUser("m01").GetAsync($"{Base}/records/{id}")).IsSuccessStatusCode.Should().BeFalse("套件的讀取整組不給");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 主檔的明細也可以標成可擴充、被貢獻欄位（驗證器不擋）。明細沿用表頭的動作與範圍，所以宣告在明細上的權限和開啟時一樣記在明細、不會變成表頭的權限；
    /// 群組拿到的是看得到那個欄位。範圍照樣守界線：套件只給本人，目標群組在表頭看得到全部，就整組不給。
    /// </summary>
    [Theory]
    [InlineData("all", null)]
    [InlineData("own", "wouldExceed")]
    public async Task ContributionOnAMasterDetail_GivesWhatOpeningGives_NotHeaderAccess(string scope, string? refused)
    {
        await OpenAsync(package: GmOnDetail(scope), master: BpWithDetail);
        await SavePermissionsAsync(Partner, b => SetGroup(b, Grant(Target, "all", "read", "edit")));
        AddUser("m01", Target);
        var (header, grade) = (Rows(Partner, Target), FieldId("bp/site.grade"));
        List<string> Given(long group) => _rig.Db(db => db.Set<AppGrant>().AsNoTracking().Where(g => g.GroupId == group && g.SourceKind == GrantSource.App).ToList()
            .Select(g => $"{g.ModuleId}:{g.Action}:{g.Scope}")
            .Concat(db.Set<FieldGrant>().AsNoTracking().Where(g => g.GroupId == group).ToList().Select(g => $"visible:{g.FieldId}")).Order(StringComparer.Ordinal).ToList());
        async Task<bool> SeesAsync() => (await _rig.App.AsUser("m01").GetStringAsync($"{Base}/modules/{Partner}/schema")).Contains($"f_{grade}", StringComparison.Ordinal);
        (await SeesAsync()).Should().BeFalse();
        Given(Sales).Should().Contain($"visible:{grade}", "對照：開啟時對應的群組");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        // 不給的時候列明細模組與欄位：表頭的動作套件沒有宣告，不能寫成表頭不給
        AccessRefused(preview, Partner).Should().BeEmpty();
        preview.GetProperty("notApplied").EnumerateArray().Where(n => n.GetProperty("moduleKey").GetString() == "master-bp-site")
            .Select(n => $"{n.GetProperty("kind")}:{n.GetProperty("name").GetProperty("zh-TW")}:{n.GetProperty("wanted")}:{n.GetProperty("reason")}")
            .Should().Equal(refused is null ? [] : [$"field:評等:visible:{refused}"]);
        preview.GetProperty("modules").EnumerateArray().Should().NotContain(m => m.GetProperty("moduleKey").GetString() == Partner);
        preview.GetProperty("fields").EnumerateArray().Where(f => f.GetProperty("moduleKey").GetString() == "master-bp-site")
            .Select(f => f.GetProperty("fieldId").GetInt64()).Should().Equal(refused is null ? [grade] : []);
        Rows(Partner, Target).Should().Equal(header, "宣告在明細上的權限不能變成表頭的權限");
        Given(Target).Should().Equal(refused is null ? Given(Sales) : []);
        (await SeesAsync()).Should().Be(refused is null);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>一般模組只存得下一個範圍：套件對同一個群組宣告兩列、範圍不同時，不能併成最寬的給出去（讀取只給本人，不能因為修改是全部就變成讀全部）。</summary>
    [Fact]
    public async Task TwoRowsWithDifferentScopes_AreNotMergedIntoTheWidest()
    {
        await OpenAsync(staff: "skip", package: GmRows("read:own,edit:all"));
        AddUser("m01", Target);
        var foreign = (await _rig.CreateRecordAsync(_rig.Admin, "gm-extra", new Dictionary<string, object> { [$"f_{FieldId("extra.title")}"] = "別人的" })).GetProperty("id").GetInt64();

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await _rig.App.AsUser("m01").GetAsync($"{Base}/records/{foreign}")).IsSuccessStatusCode.Should().BeFalse("套件只給讀本人的");
        AccessRefused(preview, "gm-extra").Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be("wouldExceed");
        Rows("gm-extra", Target).Should().BeEmpty();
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

    // ---- 其他已對應群組沒生效的限制（#599） ----

    /// <summary>承辦（staff）對應的業務群組：成本隱藏是套件宣告的；<paramref name="limited"/> 是 false 時管理員把它拿掉。業務只讀得到自己的單據。</summary>
    private Task SalesReadsOwnAsync(bool limited) => SavePermissionsAsync("gm-doc", b =>
    {
        SetGroup(b, Grant(Sales, "own", "read"));
        var cost = FieldId("doc.cost");
        var fields = b["fields"]!.AsArray();
        foreach (var f in fields.Where(f => f!["fieldId"]!.GetValue<long>() == cost && f["groupId"]!.GetValue<long>() == Sales).ToList()) fields.Remove(f);
        if (limited) SetField(b, cost, Sales, "hidden");
    });

    private static List<string> Refusals(JsonElement preview) => preview.GetProperty("notApplied").EnumerateArray()
        .Select(n => $"{n.GetProperty("moduleKey").GetString()}:{n.GetProperty("kind").GetString()}:{n.GetProperty("reason").GetString()}").ToList();

    /// <summary>
    /// 主管（boss）調整到目標群組；成員也在業務群組。套件要對業務隱藏成本，現在沒生效：給了主管的「讀取全部」，成員就看得到別人單據的成本，套件沒有要給他，所以不給。
    /// 限制生效中，或成員不在業務群組，都照給。業務原有的權限一律不收回。
    /// </summary>
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public async Task AnotherGroupsRestrictionNotInEffect_OnlyBlocksWhatItWouldExpose_599(bool limited, bool alsoSales, bool given)
    {
        await OpenAsync(package: GmPriced);
        await SalesReadsOwnAsync(limited);
        AddUser("m01", alsoSales ? [Target, Sales] : [Target]);
        var (mine, others) = (await DocAsync("m01"), await DocAsync("admin"));
        var (seen, sales) = (await SeenAsync("m01", mine, others), Rows("gm-doc", Sales));

        var preview = await PreviewOkAsync("boss", Target);
        var applied = await MapOkAsync("boss", Target);

        using var all = new AssertionScope();
        Refusals(preview).Should().Equal(given ? [] : new[] { "gm-doc:access:fieldExposed" });
        Refusals(applied).Should().Equal(Refusals(preview));
        var now = await SeenAsync("m01", mine, others);
        seen.Except(now).Should().BeEmpty("既有的不收回");
        now.Contains("1:title").Should().Be(given);
        now.Contains("1:cost").Should().Be(given && !limited);
        Rows("gm-doc", Sales).Should().Equal(sales, "不動別的群組");
        Rows("gm-doc", Target).Count.Should().Be(given ? 2 : 0);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>
    /// 承辦要隱藏的成本、主管要隱藏的備註是兩個不同的欄位，成員經業務都看得到，兩個限制都套不上：把兩邊都補齊就給得了，
    /// 所以原因是欄位（不是動作或範圍），並列出承辦被降級的那一欄（審查必修 3）。
    /// </summary>
    [Fact]
    public async Task TwoDifferentRestrictionsNotInEffect_AreReportedAsFieldExposed_599()
    {
        var package = JsonNode.Parse(Gm)!;
        package["fieldAccess"] = JsonNode.Parse("""[ { "field": "doc.cost", "group": "staff", "access": "hidden" }, { "field": "doc.memo", "group": "boss", "access": "hidden" } ]""");
        await OpenAsync(staff: "skip", package: package.ToJsonString());
        await MapOkAsync("boss", Sales);
        await SavePermissionsAsync("gm-doc", b =>
        {
            SetGroup(b, Grant(Sales, "own", "read"));
            var fields = b["fields"]!.AsArray();
            foreach (var f in fields.Where(f => f!["groupId"]!.GetValue<long>() == Sales).ToList()) fields.Remove(f);
        });
        AddUser("m01", Target, Sales);

        var preview = await PreviewOkAsync("staff", Target);

        Refusals(preview).Where(r => r.StartsWith("gm-doc:") && !r.Contains(":option:")).Should().BeEquivalentTo("gm-doc:access:fieldExposed", "gm-doc:field:wouldTighten");
    }

    /// <summary>預覽後別的群組的限制被拿掉或加上：結果會不同，套用要重新預覽。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherGroupsRestrictionChangedAfterThePreview_Is409Stale_599(bool limited)
    {
        await OpenAsync();
        await SalesReadsOwnAsync(limited);
        AddUser("m01", Target, Sales);
        var token = (await PreviewOkAsync("boss", Target)).GetProperty("token").GetString();
        await SalesReadsOwnAsync(!limited);

        var res = await ApplyAsync("boss", new { mode = "map", groupId = Target, token });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("groupMapStale");
        Rows("gm-doc", Target).Should().BeEmpty();
        StoredMap()["boss"].Should().BeNull();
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

    // ---- 同一動作宣告兩種範圍（#593）：預覽與寫入用同一套合併 ----

    /// <summary>gm 的 boss 先給目標群組較窄的範圍，staff 對同一動作宣告「同群組」又宣告「本部門含下級」；同群組由管理員另外給過，才不會變成無法比較。</summary>
    private async Task TwoScopesAsync(string boss, string staff, params (string Action, string[] Scopes)[] manual)
    {
        var p = JsonNode.Parse(GmContributing(staff))!;
        // 含下級的範圍要格式 31，簽核跟著換成流程圖的寫法
        p["formatVersion"] = 31;
        p["approvalFlows"] = JsonNode.Parse(GmGraph)!["approvalFlows"]!.DeepClone();
        // 不帶貢獻欄位：boss 給得比目標群組現有的窄，帶了會因為欄位看得太多而整組不給，走不到要測的合併
        p["contributions"]![0]!["fields"] = new JsonArray();
        var rows = p["contributions"]![0]!["permissions"]!.AsArray();
        foreach (var row in JsonNode.Parse(GmContributing(boss))!["contributions"]![0]!["permissions"]!.AsArray().Select(r => r!.DeepClone()))
        {
            row["group"] = "boss";
            rows.Add(row);
        }
        await OpenAsync(staff: "skip", package: p.ToJsonString(), master: BpPriced);
        await SavePermissionsAsync(Partner, b =>
        {
            var g = Grant(Target, "group", [.. manual.Select(m => m.Action)]);
            g["actionScopes"] = new JsonArray([.. manual.SelectMany(m => m.Scopes.Select(s => (JsonNode)new JsonObject { ["action"] = m.Action, ["scope"] = s }))]);
            SetGroup(b, g);
            SetField(b, _rig.FieldId("bp", "partner.phone"), Target, "hidden");
        });
        await MapOkAsync("boss", Target);
    }

    private List<DataScope> ScopesOf(PermissionAction action) => _rig.Db(db =>
    {
        var module = db.Set<Module>().AsNoTracking().Single(m => m.Key == Partner).Id;
        return db.Set<ModuleActionScope>().AsNoTracking().Where(s => s.ModuleId == module && s.GroupId == Target && s.Action == action).Select(s => s.Scope).ToList();
    });

    [Theory]
    [InlineData("read:group,read:departmentTree")]
    [InlineData("read:departmentTree,read:group")]
    public async Task Master_TwoScopesForOneAction_WritesWhatThePreviewShows(string staff)
    {
        await TwoScopesAsync("read:department", staff, ("read", ["group"]));
        ScopesOf(PermissionAction.Read).Should().BeEquivalentTo([DataScope.Group, DataScope.Department]);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        var change = ModuleOf(preview, Partner).GetProperty("changes").EnumerateArray().Single(c => Actions(c).Contains("read"));
        Strings(change, "after").Should().BeEquivalentTo("group", "departmentTree");
        ScopesOf(PermissionAction.Read).Should().BeEquivalentTo([DataScope.Group, DataScope.DepartmentTree], "預覽說會變成含下級");
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>只有價格宣告兩種範圍：讀取變成含下級、價格卻停在本部門的話，價格蓋不住讀取，原本看得到的金額會整個不見。</summary>
    [Fact]
    public async Task Master_TwoScopesForPricing_DoesNotHideAmounts()
    {
        await TwoScopesAsync("read:department,pricing:department", "read:departmentTree,pricing:group,pricing:departmentTree", ("read", ["own"]), ("pricing", ["group"]));
        var credit = $"f_{_rig.FieldId("bp", "partner.credit")}";
        AddUser("m01", Target);
        var id = (await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object>
            { [$"f_{_rig.FieldId("bp", "partner.name")}"] = "甲公司", [credit] = 5000 })).GetProperty("id").GetInt64();
        _rig.Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).OwnerUserId = "m01"; });
        async Task<string?> CreditAsync()
        {
            var values = (await GetOkAsync(_rig.App, _rig.App.AsUser("m01"), $"{Base}/records/{id}")).GetProperty("values");
            return values.TryGetProperty(credit, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;
        }
        (await CreditAsync()).Should().Be("5000");

        await MapOkAsync("staff", Target);

        ScopesOf(PermissionAction.Read).Should().Contain(DataScope.DepartmentTree);
        ScopesOf(PermissionAction.Pricing).Should().BeEquivalentTo([DataScope.Group, DataScope.DepartmentTree]);
        (await CreditAsync()).Should().Be("5000", "調整對應只新增或放寬");
        await _rig.AssertIntegrityAsync();
    }
}
