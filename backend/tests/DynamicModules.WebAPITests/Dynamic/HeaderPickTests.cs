using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 格式 35 的 K-07 表頭模式（s3c5）：表頭追溯欄位可以手選，候選是目標記錄本身（不是明細列）。會計用途是收款明細挑發票（AccountingReceiptTests）；
/// 這裡用和會計不相干的第二用途證明（鐵則 3）：維修工單的明細挑設備，一次多選、只列同客戶且狀態是「使用中」的設備、選入時帶保固剩餘天數，
/// 寫入時不符的設備 400，推得（derive）把設備的型號寫進明細，34 以下整份拒絕。
/// </summary>
public class HeaderPickTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-hpick";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public HeaderPickTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}", string options = "") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options == "" ? "" : $", \"options\": [{options}]")}} }""";

    private static string Module(string code, string titleField, params string[] fields) => ModuleWith(code, titleField, "[]", fields);

    /// <summary>
    /// 群組 tech 可看設備（保固天數隱藏）、開工單；temp 只能開工單、看不到設備；viewer 看得到設備但型號隱藏；mine 只看得到自己建的設備（負向測試用）。
    /// </summary>
    private static string Perm(string group, bool add, string scope = "all") =>
        $$"""{ "group": "{{group}}", "scope": "{{scope}}", "privileges": { "read": true, "add": {{(add ? "true" : "false")}}, "edit": {{(add ? "true" : "false")}}, "delete": false, "printExport": true, "pricing": true, "approve": false } }""";

    private static string ModuleWith(string code, string titleField, string permissions, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "hp-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "permissions": {{permissions}},
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    /// <param name="requiredCopy">I-55 必填（s3c5 第四輪複審必修 1）：wcopy 設為唯讀＋必填，另加獨立模組 ticket（單選挑設備、推得保固天數到唯讀必填的 ticket.wcopy，給匯入入口用）。</param>
    private static string Package(int formatVersion = 35, bool requiredCopy = false) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "表頭挑選（測試）" } },
          "groups": [ { "code": "tech", "name": { "zh-TW": "技師" } }, { "code": "temp", "name": { "zh-TW": "臨時工" } },
            { "code": "viewer", "name": { "zh-TW": "助理" } }, { "code": "mine", "name": { "zh-TW": "外包" } } ],
          "fieldAccess": [ { "field": "equip.warrantyDays", "group": "tech", "access": "hidden" }, { "field": "equip.model", "group": "viewer", "access": "hidden" } ],
          "traceTotals": [ { "target": "equip.usedDays", "module": "jline", "trace": "jline.equip", "sum": "jline.days" } ],
          "modules": [
            {{ModuleWith("equip", "serial", $"[ {Perm("tech", false)}, {Perm("viewer", false)}, {Perm("mine", false, "own")} ]", Field("serial", "text"), Field("cust", "text"), Field("model", "text"), Field("warrantyDays", "integer"),
                Field("usedDays", "decimal", """{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none", "max": { "field": "warrantyDays" } } }"""),
                Field("status", "enum", """{ "required": true, "defaultValue": "opt_active" }""",
                    """{ "code": "active", "label": { "zh-TW": "active" } }, { "code": "retired", "label": { "zh-TW": "retired" } }"""))}},
            {{ModuleWith("job", "no", $"[ {Perm("tech", true)}, {Perm("temp", true)}, {Perm("viewer", true)}, {Perm("mine", true)} ]", Field("no", "text"), Field("cust", "text"))}},
            {{Module("jline", "memo", Field("job", "reference", """{ "refTarget": { "kind": "module", "key": "job" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("days", "integer"), Field("model", "text", """{ "readOnly": true }"""),
                Field("wcopy", "integer", requiredCopy ? """{ "readOnly": true, "required": true }""" : """{ "readOnly": true }"""), Field("echo", "formula", """{ "formula": "{wcopy} + 0", "resultType": "number", "scale": 0 }"""),
                Field("equip2", "reference", """
                  { "refTarget": { "kind": "module", "key": "equip" }, "relation": "headerTrace",
                    "linePick": { "headerGuard": { "field": "equip.status", "in": ["active"] }, "pickerFields": ["serial"] },
                    "derive": [ { "from": "equip.warrantyDays", "to": "jline.wcopy" } ] }
                  """),
                Field("equip", "reference", """
                  { "refTarget": { "kind": "module", "key": "equip" }, "relation": "headerTrace",
                    "linePick": { "headerGuard": { "field": "equip.status", "in": ["active"] }, "pickerFields": ["serial", "model"], "multiple": true,
                      "match": [ { "field": "equip.cust", "eq": "job.cust" } ],
                      "defaults": [ { "from": "equip.warrantyDays", "to": "jline.days" } ] },
                    "derive": [ { "from": "equip.model", "to": "jline.model" } ] }
                  """))}}{{(requiredCopy ? "," + ModuleWith("ticket", "no", $"[ {Perm("tech", true)} ]", Field("no", "text"),
                Field("wcopy", "integer", """{ "readOnly": true, "required": true }"""),
                Field("equip3", "reference", """
                  { "refTarget": { "kind": "module", "key": "equip" }, "relation": "headerTrace",
                    "linePick": { "headerGuard": { "field": "equip.status", "in": ["active"] }, "pickerFields": ["serial"] },
                    "derive": [ { "from": "equip.warrantyDays", "to": "ticket.wcopy" } ] }
                  """)) : "")}}
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private async Task ImportAndOpen(bool requiredCopy = false)
    {
        var imported = await Import(Package(requiredCopy: requiredCopy));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open",
            new { groupMap = new Dictionary<string, object> { ["tech"] = new { mode = "create" }, ["temp"] = new { mode = "create" }, ["viewer"] = new { mode = "create" }, ["mine"] = new { mode = "create" } } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        foreach (var (name, user) in new[] { ("技師", Tech), ("臨時工", Temp), ("助理", Viewer), ("外包", Mine) })
        {
            var group = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == name);
            var put = await _admin.PutAsJsonAsync($"{Base}/admin/groups/{group.GetProperty("id").GetInt64()}/members", new { userIds = new[] { user } });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        }
    }

    private const string Tech = "keeper01", Temp = "buyer01", Viewer = "planner01", Mine = "ops01";

    private readonly Dictionary<string, JsonElement> _schemas = [];

    private async Task<JsonElement> Schema(string module) =>
        _schemas.TryGetValue(module, out var s) ? s : _schemas[module] = await JsonOf(await _admin.GetAsync($"{Base}/modules/hp-{module}"));

    private async Task<string> Key(string module, string code) =>
        (await Schema(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == code).GetProperty("key").GetString()!;

    private async Task<string> Opt(string module, string field, string option) =>
        (await Schema(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == field)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == option).GetProperty("value").GetString()!;

    private async Task<long> Equip(string serial, string cust, string model, int days, string status = "active")
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/hp-equip/records", new
        {
            values = new Dictionary<string, object>
            {
                [await Key("equip", "serial")] = serial, [await Key("equip", "cust")] = cust, [await Key("equip", "model")] = model,
                [await Key("equip", "warrantyDays")] = days, [await Key("equip", "status")] = await Opt("equip", "status", status),
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static string RowValues(JsonElement record) =>
        string.Join("\n", record.GetProperty("details").GetProperty("hp-jline").EnumerateArray().Select(r => r.GetProperty("values").GetRawText()));

    private async Task<HttpResponseMessage> Job(string cust, params long[] equips) => await JobAs(_admin, cust, equips);

    private async Task<HttpResponseMessage> JobAs(HttpClient client, string cust, long[] equips, int? days = null)
    {
        var equip = await Key("jline", "equip");
        var model = await Key("jline", "model");
        var daysKey = await Key("jline", "days");
        return await client.PostAsJsonAsync($"{Base}/modules/hp-job/records", new
        {
            values = new Dictionary<string, object> { [await Key("job", "no")] = "J1", [await Key("job", "cust")] = cust },
            details = new Dictionary<string, object[]>
            {
                ["hp-jline"] = equips.Select(e => (object)new
                {
                    values = days is { } d ? new Dictionary<string, object> { [equip] = e, [model] = "竄改", [daysKey] = d } : new Dictionary<string, object> { [equip] = e, [model] = "竄改" }
                }).ToArray()
            }
        });
    }

    [Fact]
    public async Task HeaderTrace_pick_lists_target_records_matching_header_and_guard()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var a2 = await Equip("E-2", "甲", "M200", 90);
        await Equip("E-3", "甲", "M300", 10, "retired");
        var b1 = await Equip("E-4", "乙", "M100", 60);

        var equip = await Key("jline", "equip");
        var url = $"{Base}/fields/{equip["f_".Length..]}/line-options?match.{await Key("job", "cust")}={Uri.EscapeDataString("甲")}";
        var items = (await JsonOf(await _admin.GetAsync(url))).GetProperty("items").EnumerateArray().ToList();
        items.Select(i => long.Parse(i.GetProperty("id").GetString()!)).Should().Equal([a1, a2], "同客戶、使用中的設備，依標題排序；停用與別的客戶的不出現");
        items.Select(i => i.GetProperty("label").GetString()).Should().Equal(["E-1", "E-2"], "表頭模式的標籤就是目標記錄的標題");
        var days = await Key("jline", "days");
        items.Select(i => i.GetProperty("defaults").GetProperty(days).GetDecimal()).Should().Equal(30m, 90m);

        var ok = await Job("甲", a1, a2);
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        var job = await JsonOf(await _admin.GetAsync($"{Base}/records/{(await JsonOf(ok)).GetProperty("id").GetInt64()}"));
        var model = await Key("jline", "model");
        job.GetProperty("details").GetProperty("hp-jline").EnumerateArray().Select(l => l.GetProperty("values").GetProperty(model).GetString())
            .Should().BeEquivalentTo(["M100", "M200"], "derive 由系統讀設備寫入，覆蓋送來的值");

        (await Job("甲", b1)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "別的客戶的設備：寫入時 match 不符");
    }

    /// <summary>#516 第二用途：維修工單挑好甲客戶的設備後，只改表頭客戶成乙被擋（400）；表頭的單號照常可改。</summary>
    [Fact]
    public async Task Changing_the_header_match_field_rechecks_picked_lines()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var created = await Job("甲", a1);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var job = await JsonOf(created);
        var id = job.GetProperty("id").GetInt64();
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [await Key("job", "cust")] = "乙" }, rowVersion = job.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain(await Key("job", "cust"));
        var renamed = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [await Key("job", "no")] = "J2" }, rowVersion = job.GetProperty("rowVersion").GetString()
        });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
    }

    /// <summary>s3c5 走查必修 B：明細試算要和存檔一樣回追溯推得的欄位，畫面才能用它跑驗證；挑選不符時試算不帶、也不報錯（存檔由後端擋）。</summary>
    [Fact]
    public async Task Row_preview_returns_derived_fields_of_the_pick()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var b1 = await Equip("E-2", "乙", "M200", 30);
        var (equip, model, cust) = (await Key("jline", "equip"), await Key("jline", "model"), await Key("job", "cust"));
        async Task<JsonElement> Preview(long id) => (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/hp-jline/rows/preview", new
        {
            values = new Dictionary<string, object> { [equip] = id }, headerValues = new Dictionary<string, object> { [cust] = "甲" }
        }))).GetProperty("patch");
        (await Preview(a1)).GetProperty(model).GetString().Should().Be("M100");
        (await Preview(b1)).TryGetProperty(model, out _).Should().BeFalse("別的客戶的設備不推得");
    }

    /// <summary>
    /// s3c5 複審必修 3：試算回推得值前看來源欄位的讀取權。型號（來源）對助理隱藏、工單明細的型號可見 → 試算不帶；
    /// 看不到設備（臨時工）、設備不在資料範圍（外包只看自己建的）也不帶。看得到的人照常帶。
    /// </summary>
    [Fact]
    public async Task Row_preview_does_not_leak_derived_values_from_unreadable_sources()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var (equip, model, cust) = (await Key("jline", "equip"), await Key("jline", "model"), await Key("job", "cust"));
        async Task<string> Preview(string user)
        {
            var res = await _app.AsUser(user).PostAsJsonAsync($"{Base}/modules/hp-jline/rows/preview", new
            {
                values = new Dictionary<string, object> { [equip] = a1 }, headerValues = new Dictionary<string, object> { [cust] = "甲" }
            });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return await res.Content.ReadAsStringAsync();
        }
        (await Preview(Tech)).Should().Contain("M100", "看得到型號的人照常帶");
        foreach (var user in new[] { Viewer, Temp, Mine })
            (await Preview(user)).Should().NotContain("M100", $"{user} 讀不到來源的型號");

    }

    /// <summary>
    /// s3c5 第三輪複審必修 1：同一列兩個追溯欄位，第一個推得，第二個送不存在的設備使推得失敗；前面寫進的值要整次回滾，不能經公式 echo 外露。
    /// 技師：保固天數對他隱藏（I-55 不推得）。助理：保固天數讀得到，第一個確實推得 731 → 回滾後 echo 是送來的原值 11（第四輪建議 1）；
    /// 先清空唯讀目的（追溯清空連帶清 wcopy）、後失敗也要撤回清空，echo 仍是 11。
    /// </summary>
    [Fact]
    public async Task Row_preview_rolls_back_partial_derive_when_a_later_pick_fails()
    {
        await ImportAndOpen();
        var e8 = await Equip("E-8", "甲", "M8", 11);
        var e9 = await Equip("E-9", "甲", "M9", 731);
        var (equip, equip2, wcopy, echo, cust) = (await Key("jline", "equip"), await Key("jline", "equip2"), await Key("jline", "wcopy"),
            await Key("jline", "echo"), await Key("job", "cust"));
        async Task<HttpResponseMessage> Preview(string user, Dictionary<string, object?> values, Dictionary<string, object>? previous = null) =>
            await _app.AsUser(user).PostAsJsonAsync($"{Base}/modules/hp-jline/rows/preview", new
            {
                values, previous, headerValues = new Dictionary<string, object> { [cust] = "甲" }
            });

        var hidden = await Preview(Tech, new() { [equip2] = e9, [equip] = 987654321L });
        hidden.StatusCode.Should().Be(HttpStatusCode.OK, await hidden.Content.ReadAsStringAsync());
        (await hidden.Content.ReadAsStringAsync()).Should().NotContain("731", "推得失敗時前面寫進的秘密值與相依公式都不外露");

        var derived = await Preview(Viewer, new() { [equip2] = e9, [equip] = 987654321L }, new() { [wcopy] = 11 });
        derived.StatusCode.Should().Be(HttpStatusCode.OK, await derived.Content.ReadAsStringAsync());
        (await JsonOf(derived)).GetProperty("patch").GetProperty(echo).GetDecimal().Should().Be(11m, "第一筆確實推得 731，第二筆失敗後恢復原值");
        (await JsonOf(await Preview(Viewer, new() { [equip2] = e9 }, new() { [wcopy] = 11 }))).GetProperty("patch").GetProperty(echo).GetDecimal().Should().Be(731m, "對照：沒有失敗時助理確實推得");

        var cleared = await Preview(Viewer, new() { [equip2] = null, [equip] = 987654321L }, new() { [equip2] = e8, [wcopy] = 11 });
        cleared.StatusCode.Should().Be(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        (await JsonOf(cleared)).GetProperty("patch").GetProperty(echo).GetDecimal().Should().Be(11m, "先清空唯讀目的、後失敗：清空也撤回");
    }

    /// <summary>
    /// s3c5 第四輪複審必修 1（I-55）：來源讀不到而略過推得的目的欄位，唯讀又必填時仍要檢查最終值（不套使用者可寫的豁免）：
    /// 技師（保固天數隱藏、wcopy 可見）新增工單挑 E-9 → 400 掛在該列 wcopy；修改既有列改挑 E-9 → 400；匯入獨立模組 ticket（共用新增管線）→ 該列 400。
    /// 對照：讀得到來源的管理者照常推得、存檔成功；沒挑選的唯讀必填欄位維持既有豁免。
    /// </summary>
    [Fact]
    public async Task Skipped_derive_still_requires_readonly_required_target()
    {
        await ImportAndOpen(requiredCopy: true);
        var e9 = await Equip("E-9", "甲", "M9", 731);
        var (equip2, wcopy, memo, cust, no) = (await Key("jline", "equip2"), await Key("jline", "wcopy"), await Key("jline", "memo"),
            await Key("job", "cust"), await Key("job", "no"));
        var tech = _app.AsUser(Tech);
        object JobBody(Dictionary<string, object> row) => new
        {
            values = new Dictionary<string, object> { [no] = "J1", [cust] = "甲" },
            details = new Dictionary<string, object[]> { ["hp-jline"] = [new { values = row }] }
        };
        var rowKey = $"details.hp-jline[0].{wcopy}";

        var created = await tech.PostAsJsonAsync($"{Base}/modules/hp-job/records", JobBody(new() { [equip2] = e9 }));
        var body = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var errors = JsonDocument.Parse(body).RootElement.GetProperty("errors");
        errors.TryGetProperty(rowKey, out _).Should().BeTrue(body);
        errors.GetRawText().Should().NotContain("731");

        (await _admin.PostAsJsonAsync($"{Base}/modules/hp-job/records", JobBody(new() { [equip2] = e9 }))).StatusCode
            .Should().Be(HttpStatusCode.Created, "讀得到來源的人照常推得");
        var plain = await tech.PostAsJsonAsync($"{Base}/modules/hp-job/records", JobBody(new() { [memo] = "x" }));
        plain.StatusCode.Should().Be(HttpStatusCode.Created, "沒挑選時唯讀必填欄位維持既有豁免：" + await plain.Content.ReadAsStringAsync());

        var job = await JsonOf(await tech.GetAsync($"{Base}/records/{(await JsonOf(plain)).GetProperty("id").GetInt64()}"));
        var row = job.GetProperty("details").GetProperty("hp-jline")[0];
        var edit = await tech.PutAsJsonAsync($"{Base}/records/{job.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object>(), rowVersion = job.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                ["hp-jline"] = [new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [equip2] = e9 } }]
            }
        });
        body = await edit.Content.ReadAsStringAsync();
        edit.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("errors").TryGetProperty(rowKey, out _).Should().BeTrue(body);

        var (ticketNo, ticketEquip, ticketCopy) = (await Key("ticket", "no"), await Key("ticket", "equip3"), await Key("ticket", "wcopy"));
        HttpContent Csv() => new MultipartFormDataContent
        {
            { new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes($"{ticketNo},{ticketEquip}\r\nT1,E-9\r\n")), "file", "import.csv" }
        };
        var imported = await tech.PostAsync($"{Base}/modules/hp-ticket/import?commit=true", Csv());
        body = await imported.Content.ReadAsStringAsync();
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        errors = JsonDocument.Parse(body).RootElement.GetProperty("errors");
        errors.TryGetProperty($"rows[2].{ticketCopy}", out _).Should().BeTrue(body);
        errors.GetRawText().Should().NotContain("731");
        var byAdmin = await _admin.PostAsync($"{Base}/modules/hp-ticket/import?commit=true", Csv());
        byAdmin.StatusCode.Should().Be(HttpStatusCode.OK, "讀得到來源的人匯入照常推得：" + await byAdmin.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// s3c5 第三輪複審必修 2：互動挑選時，來源欄位操作者讀不到、目的欄位他看得到的那一對不推得。
    /// 助理（型號隱藏）建工單挑 E-1：試算、存檔回應、重讀都看不到 M100；技師（看得到型號）照常推得；技師挑 E-9 時保固天數（對他隱藏）不推進可見的 wcopy。
    /// </summary>
    [Fact]
    public async Task Interactive_pick_does_not_copy_unreadable_source_into_visible_target()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var e9 = await Equip("E-9", "甲", "M9", 731);
        var (equip, equip2, model, cust) = (await Key("jline", "equip"), await Key("jline", "equip2"), await Key("jline", "model"), await Key("job", "cust"));
        var viewer = _app.AsUser(Viewer);

        var preview = await viewer.PostAsJsonAsync($"{Base}/modules/hp-jline/rows/preview", new
        {
            values = new Dictionary<string, object> { [equip] = a1 }, headerValues = new Dictionary<string, object> { [cust] = "甲" }
        });
        (await preview.Content.ReadAsStringAsync()).Should().NotContain("M100", "試算");
        var created = await JobAs(viewer, "甲", [a1]);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        (await created.Content.ReadAsStringAsync()).Should().NotContain("M100", "存檔回應");
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        (await (await viewer.GetAsync($"{Base}/records/{id}")).Content.ReadAsStringAsync()).Should().NotContain("M100", "重新讀取");
        (await (await _admin.GetAsync($"{Base}/records/{id}")).Content.ReadAsStringAsync()).Should().NotContain("M100", "沒推得就沒有存下來源值");

        var tech = _app.AsUser(Tech);
        var byTech = await JobAs(tech, "甲", [a1]);
        byTech.StatusCode.Should().Be(HttpStatusCode.Created, await byTech.Content.ReadAsStringAsync());
        var techJob = await JsonOf(await tech.GetAsync($"{Base}/records/{(await JsonOf(byTech)).GetProperty("id").GetInt64()}"));
        techJob.GetProperty("details").GetProperty("hp-jline").EnumerateArray().Single().GetProperty("values").GetProperty(model).GetString()
            .Should().Be("M100", "讀得到來源的人照常推得");

        var secret = await tech.PostAsJsonAsync($"{Base}/modules/hp-job/records", new
        {
            values = new Dictionary<string, object> { [await Key("job", "no")] = "J9", [cust] = "甲" },
            details = new Dictionary<string, object[]> { ["hp-jline"] = [new { values = new Dictionary<string, object> { [equip2] = e9 } }] }
        });
        secret.StatusCode.Should().Be(HttpStatusCode.Created, await secret.Content.ReadAsStringAsync());
        // 只看明細列的值：整份回應含時間戳記，毫秒數字可能剛好含 731
        var secretJob = await JsonOf(secret);
        RowValues(secretJob).Should().NotContain("731", "保固天數對技師隱藏，不推進他看得到的 wcopy 與公式");
        RowValues(await JsonOf(await tech.GetAsync($"{Base}/records/{secretJob.GetProperty("id").GetInt64()}"))).Should().NotContain("731");
    }

    /// <summary>
    /// 負向（s3c5 修正第一輪必修 8）：看不到設備的人挑選清單是空的、直接送設備 ID 被拒；
    /// 看得到設備但上限欄位（保固天數）被隱藏的人超過上限時，訊息不帶設備標題與數字。
    /// </summary>
    [Fact]
    public async Task Header_pick_and_over_limit_do_not_leak_to_readers_without_access()
    {
        await ImportAndOpen();
        var a1 = await Equip("E-1", "甲", "M100", 30);
        var equip = await Key("jline", "equip");
        var url = $"{Base}/fields/{equip["f_".Length..]}/line-options?match.{await Key("job", "cust")}={Uri.EscapeDataString("甲")}";

        var temp = _app.AsUser(Temp);
        var listed = await temp.GetAsync(url);
        if (listed.StatusCode == HttpStatusCode.OK)
            (await JsonOf(listed)).GetProperty("items").GetArrayLength().Should().Be(0, "看不到設備的人沒有候選");
        else listed.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        var forged = await JobAs(temp, "甲", [a1]);
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest, await forged.Content.ReadAsStringAsync());
        (await forged.Content.ReadAsStringAsync()).Should().NotContain("M100").And.NotContain("E-1");

        var tech = _app.AsUser(Tech);
        (await JsonOf(await tech.GetAsync(url))).GetProperty("items").GetArrayLength().Should().Be(1, "看得到設備的人照常挑");
        var over = await JobAs(tech, "甲", [a1], days: 40);
        over.StatusCode.Should().Be(HttpStatusCode.Conflict, await over.Content.ReadAsStringAsync());
        var body = await over.Content.ReadAsStringAsync();
        body.Should().Contain("你無權檢視該單據").And.NotContain("E-1").And.NotContain("上限");

        var admin = await Job("甲", a1);
        admin.StatusCode.Should().Be(HttpStatusCode.Created, "30 天以內照常");
        var adminOver = await JobAs(_admin, "甲", [a1], days: 31);
        adminOver.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await adminOver.Content.ReadAsStringAsync()).Should().Contain("E-1").And.Contain("上限 30", "看得到的人拿到單號與上限");
    }

    [Fact]
    public async Task HeaderTrace_pick_needs_format_35()
    {
        var res = await Import(Package(34));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 35");
    }

    [Fact]
    public async Task HeaderTrace_pick_round_trips_through_export()
    {
        await ImportAndOpen();
        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        var config = exported["modules"]!.AsArray().Single(m => (string?)m!["code"] == "jline")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "equip")!["config"]!;
        ((string?)config["relation"]).Should().Be("headerTrace");
        ((string?)config["linePick"]!["match"]![0]!["field"]).Should().Be("equip.cust");
        ((string?)config["linePick"]!["defaults"]![0]!["from"]).Should().Be("equip.warrantyDays");
        ((string?)config["derive"]![0]!["to"]).Should().Be("jline.model");
        ((int)exported["formatVersion"]!).Should().Be(AppPackageData.CurrentFormatVersion);
    }
}
