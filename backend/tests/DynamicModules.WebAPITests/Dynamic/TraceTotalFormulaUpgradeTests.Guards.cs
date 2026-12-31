using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 升級改加總來源公式的保證（ac2r 第二輪審查）：例外只給純粹當加總來源的公式；重算後用新版的最終設定檢查上下限與結果檢查，
/// 這次造成的新違規整次回滾，原本就違規、沒有變差的不擋；固定的列、簽核中的單據、設計器路徑照舊受保護。
/// </summary>
public partial class TraceTotalFormulaUpgradeTests
{
    private const string Hours = "field:jline.hours", Used = "field:equip.used";

    /// <summary>以共用套件為底改一版；<paramref name="formula"/> 是 jline.hours 的公式。</summary>
    private static JsonObject Variant(string version, string formula, params Action<JsonObject>[] changes)
    {
        var p = JsonNode.Parse(Package(version, 1))!.AsObject();
        FieldOf(p, "jline", "hours")["config"]!["formula"] = formula;
        Fields(p, "equip").Add(JsonNode.Parse(Field("cap", "integer")));
        Fields(p, "equip").Add(JsonNode.Parse(Field("floor", "integer")));
        Fields(p, "job").Add(JsonNode.Parse(Field("day", "date")));
        foreach (var change in changes) change(p);
        return p;
    }

    private static JsonArray Fields(JsonObject p, string module) =>
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]![0]!["fields"]!.AsArray();

    private static JsonNode FieldOf(JsonObject p, string module, string code) => Fields(p, module).Single(f => (string?)f!["code"] == code)!;

    private static Action<JsonObject> Bound(string key, string field) => p =>
        FieldOf(p, "equip", "used")["config"]!["traceTotal"]![key] = new JsonObject { ["field"] = field };

    private static Action<JsonObject> Check(string op, string limit, string module = "jline", string groupBy = "jline.equip", string field = "jline.hours") => p =>
        p["checks"] = JsonNode.Parse($$"""
            [ { "code": "ttf-limit", "name": { "zh-TW": "工時上限" }, "active": true, "module": "{{module}}", "groupBy": ["{{groupBy}}"], "function": "sum",
                "field": "{{field}}", "where": null, "assert": { "op": "{{op}}", "limit": {{limit}} }, "message": { "zh-TW": "工時 {value} 不合上限 {limit}" } } ]
            """);

    private async Task OpenVariantAsync(JsonObject package, params string[] newGroups)
    {
        await ImportAsync(package.ToJsonString());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open",
            new { groupMap = newGroups.ToDictionary(code => code, _ => (object)new { mode = "create" }) });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private async Task<long> EquipAsync(int? cap = null, int? floor = null, string? bought = null)
    {
        var values = new Dictionary<string, object> { [await Key("equip", "serial")] = $"E-{Guid.NewGuid():N}" };
        if (cap is { } c) values[await Key("equip", "cap")] = c;
        if (floor is { } f) values[await Key("equip", "floor")] = f;
        if (bought is not null) values[await Key("equip", "bought")] = bought;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/ttf-equip/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<long> JobAsync(long equip, int days, string? day = null, int? moreDays = null)
    {
        var values = new Dictionary<string, object> { [await Key("job", "no")] = $"J-{Guid.NewGuid():N}" };
        if (day is not null) values[await Key("job", "day")] = day;
        var (daysKey, equipKey) = (await Key("jline", "days"), await Key("jline", "equip"));
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/ttf-job/records", new
        {
            values,
            details = new Dictionary<string, object[]>
            {
                ["ttf-jline"] = [.. new[] { days, moreDays }.OfType<int>().Select(d => new { values = new Dictionary<string, object> { [daysKey] = d, [equipKey] = equip } })]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> UpgradeAsync(JsonObject package, params string[] items)
    {
        await ImportAsync(package.ToJsonString());
        var preview = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var json = await JsonOf(preview);
        var listed = json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
        listed.Should().Contain(items, "夾具要真的產生這些項目");
        return await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade", new { token = json.GetProperty("token").GetString(), items });
    }

    private T Read<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    /// <summary>整次回滾：版號、公式、每一列的工時、累計都是升級前的。</summary>
    private async Task ShouldBeUntouchedAsync(string formulaPart, long equip, decimal used, params decimal[] hours)
    {
        Read(db => db.Set<App>().Single(a => a.Key == AppId).PackageVersion).Should().Be("1.0.0");
        var field = (await JsonOf(await _admin.GetAsync($"{Base}/modules/ttf-jline"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "hours");
        field.GetProperty("config").GetProperty("formula").GetString().Should().EndWith(formulaPart);
        (await HoursAsync()).Should().BeEquivalentTo(hours);
        (await UsedAsync(equip)).Should().Be(used);
    }

    private async Task<List<decimal>> HoursAsync()
    {
        var key = await Key("jline", "hours");
        return Read(db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == "ttf-jline").Id;
            return db.Set<Record>().Where(r => r.ModuleId == module && !r.DeleteFlag).OrderBy(r => r.Id).Select(r => r.ValuesJson).ToList()
                .Select(v => JsonDocument.Parse(v).RootElement.GetProperty(key).GetDecimal()).ToList();
        });
    }

    // ── C4：上下限與結果檢查 ──

    [Theory]
    [InlineData("max", "{days} * 8")]
    [InlineData("min", "{days} * 0")]
    [InlineData("check", "{days} * 8")]
    [InlineData("check-via", "{days} * 8")]
    public async Task Upgrade_that_breaks_a_bound_or_a_check_is_rolled_back(string rule, string formula)
    {
        var change = rule switch
        {
            "max" => Bound("max", "cap"), "min" => Bound("min", "floor"), "check" => Check("lte", """{ "const": 10 }"""),
            _ => Check("lte", """{ "via": "jline.equip", "field": "equip.cap" }""")
        };
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", change));
        var equip = await EquipAsync(cap: 10, floor: 1);
        await JobAsync(equip, 2);
        var res = await UpgradeAsync(Variant("1.1.0", formula, change), Hours);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("沒有套用任何變更");
        await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }

    /// <summary>新版同時加上規則，既有資料原本就不合：沒有變差（或變好）就放行，變差才擋。</summary>
    [Theory]
    [InlineData("max", "{days} * 2 + 0", true)]
    [InlineData("max", "{days} * 1", true)]
    [InlineData("max", "{days} * 3", false)]
    [InlineData("check", "{days} * 2 + 0", true)]
    [InlineData("check", "{days} * 1", true)]
    [InlineData("check", "{days} * 3", false)]
    public async Task Existing_violation_blocks_only_when_it_gets_worse(string rule, string formula, bool allowed)
    {
        await OpenVariantAsync(Variant("1.0.0", "{days} * 2"));
        var equip = await EquipAsync(cap: 1);
        await JobAsync(equip, 2);
        var res = rule == "max"
            ? await UpgradeAsync(Variant("1.1.0", formula, Bound("max", "cap")), Hours, Used)
            : await UpgradeAsync(Variant("1.1.0", formula, Check("lte", """{ "const": 1 }""")), Hours, "check:ttf-limit");
        res.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        if (!allowed) await ShouldBeUntouchedAsync("* 2", equip, 4, 4);
        else (await UsedAsync(equip)).Should().Be(formula.Contains("* 1", StringComparison.Ordinal) ? 2 : 4);
    }

    /// <summary>同一個欄位既是加總來源又是另一個累計的上限：放寬會讓上限跟著變，不在例外內。</summary>
    [Fact]
    public async Task Formula_that_is_also_a_bound_stays_locked()
    {
        void AlsoBound(JsonObject p)
        {
            Fields(p, "jline").Add(JsonNode.Parse(Field("done", "decimal",
                """{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none", "max": { "field": "hours" } } }""")));
            p["modules"]!.AsArray().Add(JsonNode.Parse(Module("log", "no", Field("no", "text"))));
            p["modules"]!.AsArray().Add(JsonNode.Parse(Module("logline", "memo",
                Field("log", "reference", """{ "refTarget": { "kind": "module", "key": "log" }, "relation": "detail" }"""), Field("memo", "text"), Field("qty", "decimal"),
                Field("src", "reference", """{ "refTarget": { "kind": "module", "key": "jline" }, "relation": "lineTrace", "linePick": { "pickerFields": ["memo"] } }"""))));
            p["traceTotals"]!.AsArray().Add(JsonNode.Parse("""{ "target": "jline.done", "module": "logline", "trace": "logline.src", "sum": "logline.qty" }"""));
        }
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", AlsoBound));
        var equip = await EquipAsync();
        await JobAsync(equip, 2);
        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 8", AlsoBound), Hours);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("履約計算引用");
        await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }

    // ── O5：同一版一起改公式與規則 ──

    [Theory]
    [InlineData("max")]
    [InlineData("check")]
    [InlineData("auto-check")]
    public async Task Formula_and_relaxed_rule_in_one_version_are_judged_by_the_new_rule(string rule)
    {
        // auto-check：累計到量時設備自動轉狀態，轉移後的檢查引用累計；舊上限 10、新上限 100
        void Auto(JsonObject p)
        {
            FieldOf(p, "equip", "status")["options"]!.AsArray().Add(JsonNode.Parse("""{ "code": "full", "label": { "zh-TW": "full" } }"""));
            p["workflows"] = JsonNode.Parse("""
                [ { "module": "equip", "statusField": "status", "initial": "active", "states": [ { "option": "active" }, { "option": "full" } ],
                    "transitions": [ { "from": "active", "to": "full", "groups": [], "auto": { "field": "equip.used", "op": "gte", "compareTo": { "field": "equip.floor" } } } ] } ]
                """);
        }
        Action<JsonObject> Rule(int limit) => rule switch
        {
            "max" => Bound("max", limit == 10 ? "cap" : "floor"),
            "check" => Check("lte", $$"""{ "const": {{limit}} }"""),
            _ => p => { Auto(p); Check("lte", $$"""{ "const": {{limit}} }""", "equip", "equip.serial", "equip.used")(p); }
        };
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Rule(10)));
        var equip = await EquipAsync(cap: 10, floor: 16);
        await JobAsync(equip, 2);
        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 8", Rule(100)), Hours, rule == "max" ? Used : "check:ttf-limit");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await UsedAsync(equip)).Should().Be(16);
    }

    // ── O3：公式例外沒有打開別的保護 ──

    private static void Locks(JsonObject p)
    {
        p["groups"] = JsonNode.Parse("""[ { "code": "closer", "name": { "zh-TW": "結帳人員" } } ]""");
        p["periodLocks"] = JsonNode.Parse("""
            [ { "code": "ttfClose", "name": { "zh-TW": "工時結帳" }, "members": [ { "module": "job", "dateField": "day", "openStates": [] } ],
                "lockGroups": ["closer"], "unlockGroups": ["closer"] } ]
            """);
    }

    private async Task LockThroughAsync(string day)
    {
        var group = (await JsonOf(await _admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("name").ToString().Contains("工時結帳"));
        var locked = await _admin.PutAsJsonAsync($"{Base}/period-locks/{group.GetProperty("code").GetString()}/through",
            new { through = day, reason = (string?)null, rowVersion = group.GetProperty("rowVersion").GetString() });
        locked.StatusCode.Should().Be(HttpStatusCode.OK, await locked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rows_in_a_locked_period_keep_their_value()
    {
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Locks));
        var equip = await EquipAsync();
        await JobAsync(equip, 2, "2026-01-10");
        await JobAsync(equip, 3, "2026-02-10");
        await LockThroughAsync("2026-01-31");

        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 8", Locks), Hours);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await HoursAsync()).Should().Equal(2, 24);
        (await UsedAsync(equip)).Should().Be(26, "累計＝鎖定列的原值加上重算過的列");
    }

    [Fact]
    public async Task Pending_approval_blocks_the_formula()
    {
        static void Approval(JsonObject p)
        {
            p["groups"] = JsonNode.Parse("""[ { "code": "lead", "name": { "zh-TW": "主管" } } ]""");
            Fields(p, "job").Add(JsonNode.Parse(Field("state", "enum", "{}",
                """{ "code": "draft", "label": { "zh-TW": "draft" } }, { "code": "done", "label": { "zh-TW": "done" } }""")));
            p["workflows"] = JsonNode.Parse("""
                [ { "module": "job", "statusField": "state", "initial": "draft", "states": [ { "option": "draft" }, { "option": "done", "readOnly": true } ],
                    "transitions": [ { "from": "draft", "to": "done", "groups": [], "approval": { "required": true } } ] } ]
                """);
            p["approvalFlows"] = JsonNode.Parse("""
                [ { "code": "ttf-close", "name": { "zh-TW": "結案簽核" }, "active": true, "module": "job", "to": "done", "priority": 1, "shape": "graph",
                    "nodes": [ { "id": "start", "kind": "start" }, { "id": "end", "kind": "end" },
                      { "id": "s1", "kind": "approval", "name": { "zh-TW": "主管" }, "approvers": { "source": "group", "groups": ["lead"] }, "mode": "any" } ],
                    "edges": [ { "id": "e1", "from": "start", "to": "s1" }, { "id": "e2", "from": "s1", "to": "end" } ] } ]
                """);
        }
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Approval), "lead");
        Read(db =>
        {
            var lead = db.Set<PermissionGroup>().AsEnumerable().Single(g => g.NameI18n.Resolve("zh-TW") == "主管");
            db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = lead.Id, UserId = "sales01" });
            db.SaveForTests();
            return 0;
        });
        var equip = await EquipAsync();
        var job = await JobAsync(equip, 2);
        var option = (await JsonOf(await _admin.GetAsync($"{Base}/modules/ttf-job"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "state")
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "done").GetProperty("id").GetInt64();
        var submitted = await _admin.PostAsJsonAsync($"{Base}/records/{job}/approval/submit", new
        {
            to = option, recordRowVersion = (await JsonOf(await _admin.GetAsync($"{Base}/records/{job}"))).GetProperty("rowVersion").GetString()
        });
        submitted.StatusCode.Should().Be(HttpStatusCode.Created, await submitted.Content.ReadAsStringAsync());

        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 8", Approval), Hours);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("簽核");
        await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }

    [Fact]
    public async Task Later_failure_rolls_back_the_formula_and_the_total()
    {
        Action<JsonObject> Miles(int scale) => p =>
        {
            Fields(p, "jline").Add(JsonNode.Parse(Field("miles", "formula", $$"""{ "formula": "{days} * 5", "resultType": "number", "scale": {{scale}} }""")));
            Fields(p, "equip").Add(JsonNode.Parse(Field("run", "decimal", """{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none" } }""")));
            p["traceTotals"]!.AsArray().Add(JsonNode.Parse("""{ "target": "equip.run", "module": "jline", "trace": "jline.equip", "sum": "jline.miles" }"""));
        };
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Miles(6)));
        var equip = await EquipAsync();
        await JobAsync(equip, 2);
        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 8", Miles(2)), Hours, "field:jline.miles");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }

    /// <summary>設計器路徑不在例外內；請求夾帶內部旗標也沒有用。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Designer_cannot_change_the_formula(bool smuggled)
    {
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1"));
        var equip = await EquipAsync();
        await JobAsync(equip, 2);
        var block = (await JsonOf(await _admin.GetAsync($"{Base}/modules/ttf-jline"))).GetProperty("blocks").EnumerateArray().Single();
        var hours = JsonNode.Parse(block.GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "hours").GetRawText())!;
        var config = hours["config"]!.DeepClone();
        config["formula"] = ((string)config["formula"]!).Replace("* 1", "* 8");
        var body = new JsonObject { ["type"] = "formula", ["label"] = hours["label"]!.DeepClone(), ["config"] = config, ["blockId"] = block.GetProperty("id").GetInt64() };
        if (smuggled) { body["packageFormulaUpgrade"] = true; body["PackageFormulaUpgrade"] = true; body["designer"] = false; }
        var res = await _admin.PutAsync($"{Base}/fields/{(long)hours["id"]!}{(smuggled ? "?packageFormulaUpgrade=true&designer=false" : "")}",
            new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("履約計算引用");
        await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }
}
