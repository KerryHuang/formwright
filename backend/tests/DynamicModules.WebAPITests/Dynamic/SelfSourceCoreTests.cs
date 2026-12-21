using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c4 核心（套件格式 34）的第二用途，以測試套件證明、不動內建套件（鐵則 3；第一用途是會計的銷項發票分錄帶來源發票、表頭含稅合計）：
/// 事件 set 的 <c>$self</c>（新記錄指回來源記錄本身）、事件來源可以是「本模組明細的彙總」（記帳後事實鎖凍結明細，不會漂移）。
/// 情境：服務單建立時，產生一筆服務紀錄，指回服務單並帶工時合計。非明細的彙總（指向本模組的一般參照）仍不能當來源。
/// </summary>
public class SelfSourceCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-c4";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SelfSourceCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "c4-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    /// <param name="hoursFrom">服務紀錄的工時從服務單哪個欄位來（預設 hours：明細工時的彙總）。</param>
    private const string LeadGroup = """{ "code": "lead", "name": { "zh-TW": "測試主管" } }""";
    private const string HideTaskHours = "\"fieldAccess\": [ { \"field\": \"task.hours\", \"group\": \"lead\", \"access\": \"hidden\" } ],";
    private const string AllowHidden = """, "allowHiddenSource": true""";
    private static readonly string[] ParentSecretHeader = [Field("secret", "decimal", """{ "scale": 2 }"""),
        Field("costs", "rollup", """{ "rollup": { "sourceField": "task.job", "function": "sum", "aggregateField": "task.cost" } }""")];
    private const string HideTaskLimit = "\"fieldAccess\": [ { \"field\": \"task.limit\", \"group\": \"lead\", \"access\": \"hidden\" } ],";
    private static readonly string[] ConditionRefHeader = [Field("capped", "rollup",
        """{ "rollup": { "sourceField": "task.job", "function": "sum", "aggregateField": "task.hours", "condition": { "field": "hours", "op": "gt", "value": { "fieldRef": "limit" } } } }""")];
    private static readonly string[] ConditionRefLine = [Field("limit", "decimal", """{ "scale": 2 }""")];
    private static readonly string[] ParentSecretLine = [Field("cost", "formula", """{ "formula": "{$parent.secret}", "resultType": "number", "scale": 2 }""")];

    /// <param name="hideTaskHours">明細工時對一個群組隱藏（s3c4 審查必修 1）。</param>
    /// <param name="parentSecret">表頭機密數、明細公式 cost＝{$parent.secret}、表頭彙總 costs＝sum(cost)（s3c4 複審必修 A：經 $parent 相依）。</param>
    public static string Package(int formatVersion = 34, string hoursFrom = "job.hours", bool hideTaskHours = false, bool allowHidden = false,
        bool parentSecret = false, bool hiddenConditionRef = false) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心 s3c4（測試）" } },
          "groups": [{{(hideTaskHours || hiddenConditionRef ? LeadGroup : "")}}],
          {{(hideTaskHours ? HideTaskHours : "")}}{{(hiddenConditionRef ? HideTaskLimit : "")}}
          "modules": [
            {{Module("job", "no", [Field("no", "text", """{ "required": true }"""),
                Field("hours", "rollup", """{ "rollup": { "sourceField": "task.job", "function": "sum", "aggregateField": "task.hours" } }"""),
                Field("double", "formula", """{ "formula": "{hours} * 2", "resultType": "number", "scale": 2 }"""),
                Field("notes", "rollup", """{ "rollup": { "sourceField": "remark.job", "function": "count" } }"""), .. (parentSecret ? ParentSecretHeader : []), .. (hiddenConditionRef ? ConditionRefHeader : [])])}},
            {{Module("task", "name", [Field("job", "reference", """{ "refTarget": { "kind": "module", "key": "job" }, "relation": "detail" }"""),
                Field("name", "text"), Field("hours", "decimal", """{ "scale": 2 }"""), .. (parentSecret ? ParentSecretLine : []), .. (hiddenConditionRef ? ConditionRefLine : [])])}},
            {{Module("remark", "text", Field("job", "reference", """{ "refTarget": { "kind": "module", "key": "job" } }"""), Field("text", "text"))}},
            {{Module("log", "title", Field("title", "text"), Field("job", "reference", """{ "refTarget": { "kind": "module", "key": "job" } }"""),
                Field("hours", "decimal", """{ "scale": 2 }"""))}}
          ],
          "events": [
            { "code": "c4-job-log", "name": { "zh-TW": "服務單建立紀錄" }, "active": true, "source": "job", "trigger": { "on": "create" },
              "effects": [ { "code": "log", "kind": "create", "target": "log", "set": [
                { "to": "log.title", "from": { "side": "header", "field": "job.no" } },
                { "to": "log.job", "from": { "side": "header", "field": "$self" } },
                { "to": "log.hours", "from": { "side": "header", "field": "{{hoursFrom}}" }{{(allowHidden ? AllowHidden : "")}} } ] } ] }
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private T Db<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private List<Field> Fields(string module) => Db(db =>
    {
        var id = db.Set<Module>().Single(m => m.Key == module).Id;
        var blocks = db.Set<Block>().Where(b => b.ModuleId == id).Select(b => b.Id).ToList();
        return db.Set<Field>().AsNoTracking().Where(f => blocks.Contains(f.BlockId)).OrderBy(f => f.Id).ToList();
    });

    [Fact]
    public async Task Self_and_own_detail_rollup_run_from_a_package_and_export_back()
    {
        var imported = await Import(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());

        var job = Fields("c4-job");
        var task = Fields("c4-task");
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c4-job/records", new
        {
            values = new Dictionary<string, object> { [job.First(f => f.Type == FieldType.Text).Key] = "J-1" },
            details = new Dictionary<string, object[]>
            {
                ["c4-task"] = [new { values = new Dictionary<string, object> { [task.First(f => f.Type == FieldType.Text).Key] = "拆機", [task.First(f => f.Type == FieldType.Decimal).Key] = 1.5m } },
                               new { values = new Dictionary<string, object> { [task.First(f => f.Type == FieldType.Text).Key] = "清潔", [task.First(f => f.Type == FieldType.Decimal).Key] = 2m } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var jobId = (await JsonOf(res)).GetProperty("id").GetInt64();

        var log = Fields("c4-log");
        var row = Db(db =>
        {
            var id = db.Set<Module>().Single(m => m.Key == "c4-log").Id;
            return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(r => r.ModuleId == id && !r.DeleteFlag);
        });
        var values = JsonNode.Parse(row.ValuesJson)!;
        values[log.Single(f => f.Type == FieldType.Reference).Key]!.GetValue<long>().Should().Be(jobId, "$self：指回來源服務單");
        values[log.Single(f => f.Type == FieldType.Decimal).Key]!.GetValue<decimal>().Should().Be(3.5m, "本模組明細的彙總可以當來源");

        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        ((int)exported["formatVersion"]!).Should().Be(AppPackageData.CurrentFormatVersion);
        var sets = exported["events"]!.AsArray().Single(e => (string?)e!["code"] == "c4-job-log")!["effects"]![0]!["set"]!.AsArray();
        sets.Should().Contain(s => (string?)s!["from"]!["field"] == "$self" && (string?)s["from"]!["side"] == "header");
    }

    [Fact]
    public async Task Formula_over_own_detail_rollup_is_a_valid_source_too()
    {
        var imported = await Import(Package(hoursFrom: "job.double"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rollup_over_a_non_detail_reference_is_still_rejected()
    {
        var imported = await Import(Package(hoursFrom: "job.notes"));
        var res = imported.IsSuccessStatusCode
            ? await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() })
            : imported;
        res.IsSuccessStatusCode.Should().BeFalse();
        (await res.Content.ReadAsStringAsync()).Should().Contain("是彙總欄位或依賴彙總的公式");
    }

    // ---- 審查必修 1：明細彙總當來源時，明細欄位的隱藏一樣受保護 ----

    private async Task<HttpResponseMessage> ImportAndOpen(string json)
    {
        var imported = await Import(json);
        if (!imported.IsSuccessStatusCode) return imported;
        return await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
    }

    [Fact]
    public async Task Rollup_of_a_hidden_detail_field_needs_allowHiddenSource()
    {
        var res = await ImportAndOpen(Package(hideTaskHours: true));
        res.IsSuccessStatusCode.Should().BeFalse("工時合計加總的是被隱藏的明細工時");
        (await res.Content.ReadAsStringAsync()).Should().Contain("allowHiddenSource");
    }

    [Fact]
    public async Task Formula_over_a_rollup_of_a_hidden_detail_field_needs_allowHiddenSource_too()
    {
        var res = await ImportAndOpen(Package(hoursFrom: "job.double", hideTaskHours: true));
        res.IsSuccessStatusCode.Should().BeFalse("公式間接引用隱藏明細欄位的彙總");
        (await res.Content.ReadAsStringAsync()).Should().Contain("allowHiddenSource");
    }

    [Fact]
    public async Task Rollup_of_a_hidden_detail_field_with_allowHiddenSource_is_accepted()
    {
        var res = await ImportAndOpen(Package(hideTaskHours: true, allowHidden: true));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Hiding_the_detail_field_afterwards_is_blocked_by_the_guard()
    {
        var res = await ImportAndOpen(Package());
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var group = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "工時檢視", locale = "zh-TW" });
        group.StatusCode.Should().Be(HttpStatusCode.Created, await group.Content.ReadAsStringAsync());
        var groupId = (await JsonOf(group)).GetProperty("id").GetInt64();
        var hours = Fields("c4-task").Single(f => f.Type == FieldType.Decimal);
        var put = await _admin.PutAsJsonAsync($"{Base}/modules/c4-task/permissions", new
        {
            groups = Array.Empty<object>(),   // 明細模組的權限沿用表頭，這裡只設欄位例外
            users = Array.Empty<object>(),
            fields = new[] { new { fieldId = hours.Id, groupId, access = "hidden" } },
            options = Array.Empty<object>()
        });
        put.StatusCode.Should().Be(HttpStatusCode.BadRequest, "服務單的工時合計是明細工時的彙總，事件把它複製到看得到的紀錄");
        (await put.Content.ReadAsStringAsync()).Should().Contain("c4-job-log");
    }

    [Fact]
    public async Task Self_needs_format_34()
    {
        var res = await Import(Package(formatVersion: 33));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 34");
    }

    // ---- s3c4 複審必修 A：明細公式經 $parent 讀表頭隱藏欄位，表頭再彙總這個公式 ----

    private async Task<HttpResponseMessage> HideJobSecretAsync()
    {
        var group = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "機密檢視", locale = "zh-TW" });
        group.StatusCode.Should().Be(HttpStatusCode.Created, await group.Content.ReadAsStringAsync());
        var groupId = (await JsonOf(group)).GetProperty("id").GetInt64();
        var secret = Fields("c4-job").Single(f => f.Type == FieldType.Decimal);
        return await _admin.PutAsJsonAsync($"{Base}/modules/c4-job/permissions", new
        {
            groups = new[] { new { groupId, privileges = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope = "all" } },
            users = Array.Empty<object>(),
            fields = new[] { new { fieldId = secret.Id, groupId, access = "hidden" } },
            options = Array.Empty<object>()
        });
    }

    [Fact]
    public async Task Hiding_a_header_field_read_by_a_detail_formula_via_parent_is_blocked_by_the_guard()
    {
        var res = await ImportAndOpen(Package(hoursFrom: "job.costs", parentSecret: true));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var put = await HideJobSecretAsync();
        put.StatusCode.Should().Be(HttpStatusCode.BadRequest, "costs 彙總明細的 cost，cost 讀表頭 secret，事件把 costs 複製到看得到的紀錄");
        (await put.Content.ReadAsStringAsync()).Should().Contain("c4-job-log");
    }

    [Fact]
    public async Task Event_source_reaching_a_hidden_header_field_via_parent_needs_allowHiddenSource()
    {
        var res = await ImportAndOpen(Package(hoursFrom: "job.costs", parentSecret: true));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/events/c4-job-log")).Content.ReadAsStringAsync())!.AsObject();
        (await _admin.DeleteAsync($"{Base}/events/c4-job-log")).IsSuccessStatusCode.Should().BeTrue();
        var put = await HideJobSecretAsync();
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var again = await _admin.PostAsJsonAsync($"{Base}/events", body);
        again.StatusCode.Should().Be(HttpStatusCode.BadRequest, "costs 經明細 cost 的 $parent 讀到隱藏的 secret：" + await again.Content.ReadAsStringAsync());
        (await again.Content.ReadAsStringAsync()).Should().Contain("allowHiddenSource");
    }

    [Fact]
    public async Task Rollup_condition_comparing_with_a_hidden_field_is_caught_by_the_package_check()
    {
        // 條件右側（value.fieldRef）引用隱藏欄位：匯入的靜態檢查就要擋，和開啟、執行期一致（s3c4 複審建議 C）
        var res = await Import(Package(hoursFrom: "job.capped", hiddenConditionRef: true));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("allowHiddenSource");
    }
}
