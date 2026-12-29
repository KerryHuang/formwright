using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    /// <summary>執行紀錄受遮罩的欄位（供給、合計、單號）不能經別的模組透露（s4p 設計 D-97）：設計端拒絕引用，讀取端對既存的定義一律隱藏。</summary>
    [Trait("Category", "Postgres")]
    public sealed class MaskedRefs : PlanReorderTests
    {
        private const string Reader = "sales03", Masked = "PlanMaskedField";
        private static readonly string[] Leaks = ["可用量加總", "合計加總", "同單號筆數", "可用量加總兩倍"], Open = ["檢查次數", "建議量加總"];

        private async Task<Dictionary<string, long>> IdsAsync(string module) =>
            (await Rig.FieldsAsync(module)).ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("id").GetInt64());

        private async Task<HttpResponseMessage> PostFieldAsync(string module, string type, string label, object config)
        {
            var block = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
            return await Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new { blockId = block, type, label = new Dictionary<string, string> { ["zh-TW"] = label }, config });
        }

        private async Task<long> FieldAsync(string module, string type, string label, object config) => R.Id(await R.OkAsync(await PostFieldAsync(module, type, label, config)));

        private static object Rollup(long source, string function, long? aggregate = null, object? condition = null) =>
            new { rollup = new { sourceFieldId = source, function, aggregateFieldId = aggregate, condition }, showInList = true };

        private static object When(long field, string op, object? value = null) => new { all = new[] { new { field, op, value } } };

        /// <summary>設計器現在存不進去的定義，直接寫進資料庫（同既存的定義）。</summary>
        private void Store(long id, Func<RollupConfig, RollupConfig> change) => Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == id);
            field.Config = field.Config with { Rollup = change(field.Config.Rollup!) };
            return db.SaveChanges();
        });

        /// <summary>
        /// 出廠「採購查詢」讀得到執行紀錄、讀不到庫存與請購單號以外的來源：品項上既存的可用量、合計加總、以單號為條件的筆數，以及引用它們的公式，
        /// 單筆、列表、匯出都看不到；純筆數與建議量加總照常。系統管理員看得到來源，值照樣算。
        /// </summary>
        [Fact]
        public async Task ExistingRollups_HiddenFromViewer_InRecordListAndExport()
        {
            await OpenAsync();
            var item = await ItemAsync("螺絲包", 200, 500, opening: 37);
            var l = await IdsAsync(RunLine);
            var ids = new Dictionary<string, long>
            {
                ["檢查次數"] = await FieldAsync(ItemModule, "rollup", "檢查次數", Rollup(l["品項"], "count")),
                ["建議量加總"] = await FieldAsync(ItemModule, "rollup", "建議量加總", Rollup(l["品項"], "sum", l["建議量（庫存單位）"])),
                ["可用量加總"] = await FieldAsync(ItemModule, "rollup", "可用量加總", Rollup(l["品項"], "sum", l["最低量"])),
                ["合計加總"] = await FieldAsync(ItemModule, "rollup", "合計加總", Rollup(l["品項"], "sum", l["最低量"])),
                ["同單號筆數"] = await FieldAsync(ItemModule, "rollup", "同單號筆數", Rollup(l["品項"], "count")),
            };
            ids["可用量加總兩倍"] = await FieldAsync(ItemModule, "formula", "可用量加總兩倍",
                new { formula = $"{{{ids["可用量加總"]}}} * 2", resultType = "number", scale = 0, showInList = true });
            Store(ids["可用量加總"], r => r with { AggregateFieldId = l["可用量"] });
            Store(ids["合計加總"], r => r with { AggregateFieldId = l["供給合計"] });
            Store(ids["同單號筆數"], r => r with { Condition = JsonSerializer.SerializeToElement(When(l["請購單號"], "contains", "PR-")) });
            await RunAsync();

            var admin = (await Rig.GetAsync(item)).GetProperty("values");
            JsonElement? Value(JsonElement values, string label) => values.TryGetProperty($"f_{ids[label]}", out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
            Value(admin, "可用量加總")!.Value.GetDecimal().Should().Be(37m);
            Value(admin, "可用量加總兩倍")!.Value.GetDecimal().Should().Be(74m);
            Value(admin, "同單號筆數")!.Value.GetDecimal().Should().Be(1m);

            await MembersAsync("採購查詢", Reader);
            var group = await GroupAsync("看品項", Reader);
            await GrantAsync(ItemModule, group, ["read", "printExport"]);
            var c = App.AsUser(Reader);
            var log = await JsonOf(await c.GetAsync($"{Base}/modules/{Run}/records/paged?currentPage=1&pagesSize=10"));
            log.GetProperty("items").GetArrayLength().Should().Be(1, "讀得到執行紀錄，才證明擋的是欄位");
            var record = (await R.OkAsync(await c.GetAsync($"{Base}/records/{item}"), HttpStatusCode.OK)).GetProperty("values");
            var listed = (await R.OkAsync(await c.GetAsync($"{Base}/modules/{ItemModule}/records/paged?currentPage=1&pagesSize=50"), HttpStatusCode.OK))
                .GetProperty("items").EnumerateArray().Single(r => R.Id(r) == item).GetProperty("values");
            var csv = await OkAsync(await c.GetAsync($"{Base}/modules/{ItemModule}/export?format=csv"));
            foreach (var (name, values) in new[] { ("單筆", record), ("列表", listed) })
            {
                foreach (var label in Leaks) Value(values, label).Should().BeNull($"{name}：{label}");
                Value(values, "檢查次數")!.Value.GetDecimal().Should().Be(1m, name);
                Value(values, "建議量加總")!.Value.GetDecimal().Should().Be(500m, name);
            }
            var header = csv.Split('\n')[0];
            foreach (var label in Leaks) header.Should().NotContain(label);
            foreach (var label in Open) header.Should().Contain(label);
        }

        /// <summary>設計器：以受遮罩欄位當彙總的加總對象或條件（新增與修改）、帶值的來源，都回同一個說得出是哪個欄位的 400；不帶這些欄位的照常。</summary>
        [Fact]
        public async Task Designer_RejectsFieldsReferringToMaskedFields()
        {
            await OpenAsync();
            var (h, l) = (await IdsAsync(Run), await IdsAsync(RunLine));
            foreach (var label in new[] { "可用量", "未進貨採購量", "未轉請購量", "供給合計" })
            {
                var res = await PostFieldAsync(ItemModule, "rollup", "加總", Rollup(l["品項"], "sum", l[label]));
                R.Text(await res.Content.ReadAsStringAsync()).Should().Contain($"「{label}」");
                await RejectedAsync(res, HttpStatusCode.BadRequest, Masked);
            }
            await RejectedAsync(await PostFieldAsync(ItemModule, "rollup", "條件", Rollup(l["品項"], "count", null, When(l["請購單號"], "contains", "PR-"))), HttpStatusCode.BadRequest, Masked);
            await RejectedAsync(await PostFieldAsync(ItemModule, "rollup", "條件", Rollup(l["品項"], "count", null, When(l["可用量"], "lt", 10))), HttpStatusCode.BadRequest, Masked);

            var note = await FieldAsync(Pr, "text", "帶入", new { });
            await RejectedAsync(await PostFieldAsync(Pr, "reference", "最近檢查",
                new { refTarget = new { kind = "module", key = Run }, fill = new { mode = "default", map = new[] { new { from = h["請購單號"], to = note } } } }), HttpStatusCode.BadRequest, Masked);

            var fine = await R.OkAsync(await PostFieldAsync(ItemModule, "rollup", "建議量加總", Rollup(l["品項"], "sum", l["建議量（庫存單位）"], When(l["最低量"], "gt", 0))));
            await RejectedAsync(await Admin.PutAsJsonAsync($"{Base}/fields/{R.Id(fine)}", new
            {
                type = "rollup", label = new Dictionary<string, string> { ["zh-TW"] = "改成可用量" }, blockId = fine.GetProperty("blockId").GetInt64(), config = Rollup(l["品項"], "sum", l["可用量"]),
            }), HttpStatusCode.BadRequest, Masked);

            // 停用期間存著的舊定義，重新啟用也要擋
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/fields/{R.Id(fine)}/status", new { status = "inactive" }));
            Store(R.Id(fine), r => r with { AggregateFieldId = l["可用量"] });
            await RejectedAsync(await Admin.PutAsJsonAsync($"{Base}/fields/{R.Id(fine)}/status", new { status = "active" }), HttpStatusCode.BadRequest, Masked);
        }

        /// <summary>設計器：檢查（加總、條件、訊息佔位）、任務規則、表單規則、自動動作取值都不能引用受遮罩欄位，觸發與否或訊息會透露數量與單號。</summary>
        [Fact]
        public async Task Designer_RejectsChecksRulesAndEventsOnMaskedFields()
        {
            await OpenAsync();
            var (h, l) = (await IdsAsync(Run), await IdsAsync(RunLine));
            Dictionary<string, string> Text(string s) => new() { ["zh-TW"] = s };
            object Check(string function, long? field, object? where, string message) => new
            {
                key = "t-check", name = Text("檢查"), moduleKey = RunLine, active = true,
                definition = new { groupBy = new[] { l["品項"] }, function, fieldId = field, where, assert = new { op = "gte", limit = new { @const = 0 } }, message = Text(message) },
            };
            foreach (var body in new[]
                     {
                         Check("sum", l["可用量"], null, "不足"),
                         Check("count", null, When(l["供給合計"], "lt", 10), "不足"),
                         Check("count", null, null, "單號 {f:" + l["請購單號"] + "}"),
                     })
                await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/checks", body), HttpStatusCode.BadRequest, Masked);

            await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Run}/task-rules", new
            {
                key = "t-task", name = Text("派工"), active = true, repeat = "once", trigger = new { on = "manual" }, when = When(h["請購單號"], "isNotEmpty"),
                tasks = new[] { new { code = "a", title = Text("處理"), assigneeFieldId = h["備註"], dueOffsetDays = 0 } },
            }), HttpStatusCode.BadRequest, Masked);

            await RejectedAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{RunLine}/rules", new
            {
                rules = new[] { new { kind = "visibility", condition = When(l["可用量"], "lt", 10), targets = new[] { $"field:{l["最低量"]}" }, active = true } },
            }), HttpStatusCode.BadRequest, Masked);

            var keys = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/events"))).GetRawText())!.AsArray().Select(e => (string)e!["key"]!).ToList();
            JsonObject? copy = null;
            foreach (var key in keys)
            {
                var e = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/events/{key}"))).GetRawText())!.AsObject();
                if (e["definition"]!["effects"]!.AsArray().SelectMany(x => x!["set"]?.AsArray() ?? []).FirstOrDefault(s => s!["from"] is JsonObject) is not { } set) continue;
                set["from"] = new JsonObject { ["side"] = "source", ["viaFieldId"] = l["品項"], ["fieldId"] = h["請購單號"] };
                (copy = e)["key"] = "t-event";
                break;
            }
            copy.Should().NotBeNull();
            await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/events", copy), HttpStatusCode.BadRequest, Masked);
        }
    }
}
