using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 和採購、庫存無關的測試套件（實驗室耗材）：自己的品項、收發帳、申請單與一個計畫，證明計畫核心不靠任何內建應用程式（T-P40、鐵則 3）。
/// 沒有批量、沒有單位換算、沒有夥伴，也沒有單據來源，只看自己的收發帳餘額。
/// </summary>
internal static class RefillPackage
{
    public const string Id = "test-refill", PlanKey = "test-refill.top-up";
    public const string Thing = "trf-thing", Move = "trf-move", Ask = "trf-ask", AskLine = "trf-ask-line", Run = "trf-run", RunLine = "trf-run-line";
    public static readonly string[] Headers = [Thing, Move, Ask, Run];

    private static string L(string zh) => $$"""{ "zh-TW": "{{zh}}", "en-US": "{{zh}}", "th": "{{zh}}", "vi": "{{zh}}" }""";
    private static string Field(string code, string type, string label, string config = "{}", string? options = null) =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": {{L(label)}}, {{(options is null ? "" : $"\"options\": [{options}], ")}}"config": {{config}} }""";
    private static string Option(string code, string label) => $$"""{ "code": "{{code}}", "label": {{L(label)}}, "color": null }""";
    private static string Module(string code, string key, string name, string title, params string[] fields) =>
        $$"""{ "code": "{{code}}", "key": "{{key}}", "name": {{L(name)}}, "kind": "standalone", "titleField": "{{title}}", "blocks": [ { "code": "main", "label": {{L("基本")}}, "fields": [ {{string.Join(",\n", fields)}} ] } ] }""";
    private const string Ro = "{ \"readOnly\": true }", Dec = "{ \"readOnly\": true, \"scale\": 3 }";
    private static string To(string module, string more = "") => $$"""{ "refTarget": { "kind": "module", "key": "{{module}}" }{{more}} }""";

    public static string Json(string version = "1.0.0") => $$"""
    {
      "format": "formwright-app", "formatVersion": 41,
      "manifest": { "id": "{{Id}}", "version": "{{version}}", "name": {{L("耗材（測試）")}} },
      "groups": [],
      "modules": [
        {{Module("thing", Thing, "耗材", "name", Field("name", "text", "名稱", "{ \"required\": true }"), Field("min", "decimal", "下限", "{ \"scale\": 3 }"))}},
        {{Module("move", Move, "收發帳", "note", Field("thing", "reference", "耗材", To("thing", ", \"required\": true, \"isFilterable\": true")),
            Field("qty", "decimal", "數量", "{ \"scale\": 3, \"required\": true, \"isFilterable\": true }"), Field("note", "text", "說明"), Field("reverses", "reference", "沖銷", To("move", ", \"readOnly\": true")))}},
        {{Module("ask", Ask, "申請單", "no", Field("no", "autonumber", "單號", "{ \"format\": \"ASK-{0000}\" }"), Field("due", "date", "希望日"))}},
        {{Module("ask-line", AskLine, "申請明細", "note", Field("ask", "reference", "申請單", To("ask", ", \"relation\": \"detail\"")), Field("thing", "reference", "耗材", To("thing")),
            Field("qty", "decimal", "數量", "{ \"scale\": 3 }"), Field("note", "text", "說明"))}},
        {{Module("run", Run, "補充檢查", "no", Field("no", "autonumber", "檢查單號", "{ \"format\": \"T-{0000}\" }"), Field("date", "date", "執行日", Ro),
            Field("status", "enum", "狀態", Ro, Option("ok", "成功") + "," + Option("bad", "失敗")), Field("by", "enum", "觸發", Ro, Option("hand", "手動") + "," + Option("clock", "排程")),
            Field("checked", "integer", "檢查數", Ro), Field("below", "integer", "不足數", Ro), Field("suggested", "integer", "建議數", Ro), Field("count", "integer", "張數", Ro),
            Field("nos", "textarea", "單號清單", Ro), Field("reason", "textarea", "原因", Ro), Field("started", "datetime", "開始", Ro), Field("finished", "datetime", "結束", Ro), Field("note", "text", "備註"))}},
        {{Module("run-line", RunLine, "檢查結果", "seq", Field("run", "reference", "補充檢查", To("run", ", \"relation\": \"detail\"")), Field("seq", "autonumber", "項次", "{ \"format\": \"{0}\", \"scope\": \"parent\" }"),
            Field("thing", "reference", "耗材", To("thing", ", \"readOnly\": true")), Field("min", "decimal", "下限", Dec), Field("stock", "decimal", "現量", Dec), Field("total", "decimal", "合計", Dec), Field("qty", "decimal", "建議量", Dec),
            Field("result", "enum", "結果", Ro, string.Join(",", Option("yes", "已建議"), Option("no", "足夠"), Option("unknown", "算不出"), Option("unit", "單位不可用"))),
            Field("notes", "multienum", "附註", Ro, Option("u1", "單位停用") + "," + Option("u2", "小數位")), Field("ask", "text", "申請單號", Ro))}}
      ],
      "ledgers": [ { "module": "move", "reversalField": "move.reverses", "negate": ["move.qty"], "swap": [], "balance": { "qty": "move.qty", "dims": ["move.thing"] } } ],
      "plans": [ {
        "code": "top-up", "name": {{L("耗材補充")}}, "kind": "reorder", "subject": { "module": "thing" }, "threshold": "thing.min",
        "supply": [ { "code": "stock", "balance": "move", "measure": "available" } ],
        "outputs": [ { "code": "ask", "target": "ask", "lines": "ask-line", "per": "run", "set": [ { "to": "ask.due", "from": "$date" } ],
          "lineSet": [ { "to": "ask-line.thing", "from": "$subject" }, { "to": "ask-line.qty", "from": "$qty" } ] } ],
        "runLog": { "module": "run", "lines": "run-line", "note": "run.note", "rows": "belowMin",
          "header": { "status": { "field": "run.status", "succeeded": "ok", "failed": "bad" }, "reason": "run.reason", "trigger": { "field": "run.by", "manual": "hand", "scheduled": "clock" },
            "date": "run.date", "startedAt": "run.started", "finishedAt": "run.finished", "checked": "run.checked", "below": "run.below", "suggested": "run.suggested", "outputCount": "run.count", "outputs": "run.nos" },
          "columns": { "subject": "run-line.thing", "threshold": "run-line.min", "supply": { "stock": "run-line.stock" }, "total": "run-line.total", "qty": "run-line.qty", "result": "run-line.result", "notes": "run-line.notes", "output": "run-line.ask" },
          "results": { "suggested": "yes", "notNeeded": "no", "incomplete": "unknown", "noUnit": "unit", "unitInactive": "u1", "unitScale": "u2" } },
        "schedule": { "time": "06:00" } } ]
    }
    """;

    public static async Task OpenAsync(HttpClient admin)
    {
        var res = await admin.PostAsync($"{ApiTestKit.Base}/apps/packages/import", new StringContent(Json(), Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.Created, SalesRig.Text(await res.Content.ReadAsStringAsync()));
        var opened = await admin.PostAsJsonAsync($"{ApiTestKit.Base}/apps/packages/{Id}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, SalesRig.Text(await opened.Content.ReadAsStringAsync()));
    }
}
