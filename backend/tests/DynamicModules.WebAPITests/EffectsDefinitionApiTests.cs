using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests;

/// <summary>事件、檢查、分錄的設計器端點：路由、權限（只有設計器 Edit 才能寫）、錯誤回應的形狀。</summary>
public class EffectsDefinitionApiTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;
    private readonly HttpClient _admin;

    public EffectsDefinitionApiTests(TestApp app)
    {
        _app = app;
        _admin = app.AsUser("admin");
    }

    private static object Name(string key) => new Dictionary<string, string> { ["zh-TW"] = key };

    [Fact]
    public async Task Designer_endpoints_are_forbidden_for_business_users()
    {
        var sales = _app.AsUser("sales01");
        foreach (var path in new[] { "events", "checks", "modules/x/ledger" })
            (await sales.GetAsync($"{Base}/{path}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
        var ev = new
        {
            key = "ev-x", name = Name("x"), sourceModuleKey = "x", active = true,
            definition = new { trigger = new { on = "create" }, effects = Array.Empty<object>() }
        };
        (await sales.PostAsJsonAsync($"{Base}/events", ev)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await sales.PutAsJsonAsync($"{Base}/modules/x/ledger", new { reversalFieldId = 1, negate = Array.Empty<long>(), swap = Array.Empty<long[]>(), confirmFreeze = false }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Event_null_items_are_400_not_500()   // s2e-b2 修正輪 1 必修 7：格式 17 的新鍵與既有清單的 null 項目
    {
        var m = await CreateModule(_admin);
        var text = await AddField(_admin, m, "text");
        await Activate(_admin, m);
        object Ev(object effect) => new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = Name("x"), sourceModuleKey = m, active = true,
            definition = new { trigger = new { on = "create" }, effects = new[] { effect } }
        };
        var set = new[] { new { to = text.Id, @const = "x" } };
        foreach (var (label, effect) in new (string, object)[]
                 {
                     ("eachWhere [null]", new { code = "c", kind = "create", targetModuleKey = m, eachWhere = new object?[] { null }, set }),
                     ("optionIds [null]", new { code = "c", kind = "create", targetModuleKey = m, eachWhere = new[] { new { fieldId = text.Id, optionIds = new long?[] { null } } }, set }),
                     ("set [null]", new { code = "c", kind = "create", targetModuleKey = m, set = new object?[] { null } }),
                 })
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/events", Ev(effect));
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{label}: {await res.Content.ReadAsStringAsync()}");
        }
        var nullEffect = await _admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-null", name = Name("x"), sourceModuleKey = m, active = true,
            definition = new { trigger = new { on = "create" }, effects = new object?[] { null }, catchUp = new { states = new long?[] { null } } }
        });
        nullEffect.StatusCode.Should().Be(HttpStatusCode.BadRequest, await nullEffect.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Check_roundtrips_over_http_with_camelCase_json()
    {
        var m = await CreateModule(_admin);
        var item = await AddField(_admin, m, "text");
        var qty = await AddField(_admin, m, "decimal");
        await Activate(_admin, m);
        var key = "chk-" + Guid.NewGuid().ToString("N")[..8];

        var create = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = Name(key), moduleKey = m, active = true,
            definition = new
            {
                groupBy = new[] { item.Id }, function = "sum", fieldId = qty.Id,
                assert = new { op = "gte", limit = new { @const = 0 } }, message = Name("不足")
            }
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());

        var got = await JsonOf(await _admin.GetAsync($"{Base}/checks/{key}"));
        got.GetProperty("definition").GetProperty("assert").GetProperty("limit").GetProperty("const").GetDecimal().Should().Be(0);

        var bad = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key = key + "x", name = Name(key), moduleKey = m, active = true,
            definition = new { groupBy = new[] { qty.Id }, function = "sum", fieldId = qty.Id, assert = new { op = "gte", limit = new { @const = 0 } }, message = Name("x") }
        });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(bad)).GetProperty("errors").GetProperty("definition.groupBy").GetArrayLength().Should().BeGreaterThan(0);

        (await _admin.DeleteAsync($"{Base}/checks/{key}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _admin.GetAsync($"{Base}/checks/{key}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Ledger_endpoint_saves_and_conflicts_when_removing_with_records()
    {
        var m = await CreateModule(_admin);
        var rev = await AddField(_admin, m, "reference", new { refTarget = new { kind = "module", key = m }, readOnly = true });
        var qty = await AddField(_admin, m, "decimal");
        await Activate(_admin, m);
        _app.GrantBusinessGroups(m);

        var put = await _admin.PutAsJsonAsync($"{Base}/modules/{m}/ledger",
            new { reversalFieldId = rev.Id, negate = new[] { qty.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());

        var title = await TitleKey(_admin, m);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{m}/records", new { values = new Dictionary<string, object> { [title] = "a" } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.DeleteAsync($"{Base}/modules/{m}/ledger")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    private async Task<(string Module, string Title, string Qty, string Reversal)> LedgerModuleAsync(bool grant = true)
    {
        var m = await CreateModule(_admin);
        var rev = await AddField(_admin, m, "reference", new { refTarget = new { kind = "module", key = m }, readOnly = true });
        var qty = await AddField(_admin, m, "decimal");
        await Activate(_admin, m);
        if (grant) _app.GrantBusinessGroups(m);
        (await _admin.PutAsJsonAsync($"{Base}/modules/{m}/ledger",
            new { reversalFieldId = rev.Id, negate = new[] { qty.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return (m, await TitleKey(_admin, m), qty.Key, rev.Key);
    }

    [Fact]
    public async Task Reverse_endpoint_creates_a_linked_mirror_and_blocks_edit_delete_and_a_second_reversal()
    {
        var (m, title, qty, rev) = await LedgerModuleAsync();
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{m}/records",
            new { values = new Dictionary<string, object> { [title] = "a", [qty] = 5 } });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var original = await JsonOf(created);
        var id = original.GetProperty("id").GetInt64();

        var reversed = await _admin.PostAsJsonAsync($"{Base}/records/{id}/reverse", new { });
        reversed.StatusCode.Should().Be(HttpStatusCode.Created, await reversed.Content.ReadAsStringAsync());
        var mirror = await JsonOf(reversed);
        mirror.GetProperty("values").GetProperty(qty).GetDecimal().Should().Be(-5);

        var link = await JsonOf(await _admin.GetAsync($"{Base}/records/{id}/ledger"));
        link.GetProperty("reversible").GetBoolean().Should().BeFalse();
        link.GetProperty("reversedBy").GetProperty("id").GetInt64().Should().Be(mirror.GetProperty("id").GetInt64());

        (await _admin.PostAsJsonAsync($"{Base}/records/{id}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _admin.DeleteAsync($"{Base}/records/{id}?rowVersion={original.GetProperty("rowVersion").GetString()}"))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _admin.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object> { [title] = "b" }, rowVersion = original.GetProperty("rowVersion").GetString() }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{m}/schema"))).GetProperty("ledger").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Reverse_is_404_for_users_who_cannot_see_the_record_like_unknown_records()
    {
        var (m, title, qty, _) = await LedgerModuleAsync(grant: false);
        var id = (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{m}/records",
            new { values = new Dictionary<string, object> { [title] = "a", [qty] = 1 } }))).GetProperty("id").GetInt64();

        // 模組沒授權給業務群組：sales01 沒有任何權限，看不到這筆就和不存在相同（#15）；有 Read 沒 Add 的 403 見 InventoryAppTests
        var outsider = _app.AsUser("sales01");
        (await outsider.PostAsJsonAsync($"{Base}/records/{id}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _admin.PostAsJsonAsync($"{Base}/records/999999999/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Check_scan_endpoint_reports_existing_violations_and_save_returns_notices()
    {
        var m = await CreateModule(_admin);
        var item = await AddField(_admin, m, "text");
        var qty = await AddField(_admin, m, "decimal");
        await Activate(_admin, m);
        _app.GrantBusinessGroups(m);
        var title = await TitleKey(_admin, m);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{m}/records",
            new { values = new Dictionary<string, object> { [title] = "a", [item.Key] = "A", [qty.Key] = -2 } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var key = "scn-" + Guid.NewGuid().ToString("N")[..8];
        var create = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = Name(key), moduleKey = m, active = true,
            definition = new
            {
                groupBy = new[] { item.Id }, function = "sum", fieldId = qty.Id,
                assert = new { op = "gte", limit = new { @const = 0 } }, message = Name("不足")
            }
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        (await JsonOf(create)).GetProperty("notices").GetArrayLength().Should().BeGreaterThan(0);

        var scan = await JsonOf(await _admin.PostAsync($"{Base}/checks/{key}/scan", null));
        scan.GetProperty("violations").GetArrayLength().Should().Be(1);
        scan.GetProperty("violations")[0].GetProperty("value").GetDecimal().Should().Be(-2);
        scan.GetProperty("truncated").GetBoolean().Should().BeFalse();

        (await _app.AsUser("sales01").PostAsync($"{Base}/checks/{key}/scan", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _admin.PostAsync($"{Base}/checks/nope-nope/scan", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// #85 審查：非管理員設計者試跑時，加總欄位被群組隱藏就不給數字。全域 JSON 是 WhenWritingNull，所以回應裡沒有 value 屬性；
    /// 看得到時有數字。用一位獨立的設計者（自己的群組），不動共用 fixture 裡 sales01 的權限。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scan_omits_value_when_sum_field_hidden_from_designer(bool hidden)
    {
        var m = await CreateModule(_admin);
        var item = await AddField(_admin, m, "text");
        var qty = await AddField(_admin, m, "decimal");
        await Activate(_admin, m);
        var title = await TitleKey(_admin, m);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{m}/records",
            new { values = new Dictionary<string, object> { [title] = "a", [item.Key] = "A", [qty.Key] = -2 } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var key = "scm-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = Name(key), moduleKey = m, active = true,
            definition = new
            {
                groupBy = new[] { item.Id }, function = "sum", fieldId = qty.Id,
                assert = new { op = "gte", limit = new { @const = 0 } }, message = Name("不足")
            }
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var user = "scan" + Guid.NewGuid().ToString("N")[..8];
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + user[4..], NameI18n = new() };
            db.Set<PermissionGroup>().Add(group);
            db.Set<AppUser>().Add(new AppUser { UserId = user, DisplayName = "試跑設計者" });
            db.SaveForTests();
            db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = group.Id, UserId = user });
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = SystemProgramCodes.Designer, CanRead = true });
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = db.Set<Module>().Single(x => x.Key == m).ProgramCode, CanRead = true
            });
            if (hidden) db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = qty.Id, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }

        var res = await _app.AsUser(user).PostAsync($"{Base}/checks/{key}/scan", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var violation = (await JsonOf(res)).GetProperty("violations")[0];
        if (hidden) violation.TryGetProperty("value", out _).Should().BeFalse(violation.GetRawText());
        else violation.GetProperty("value").GetDecimal().Should().Be(-2);
        violation.GetProperty("limit").GetDecimal().Should().Be(0, "常數下限不遮");
        violation.GetProperty("message").GetString().Should().Be("不足");
    }
}
