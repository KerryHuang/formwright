using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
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

            var note = await FieldAsync(Pr, "textarea", "帶入", new { });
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

            var owner = await FieldAsync(Run, "user", "處理人", new { });
            await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Run}/task-rules", new
            {
                key = "t-task", name = Text("派工"), active = true, repeat = "once", trigger = new { on = "manual" }, when = When(h["請購單號"], "isNotEmpty"),
                tasks = new[] { new { code = "a", title = Text("處理"), assigneeFieldId = owner, dueOffsetDays = 0 } },
            }), HttpStatusCode.BadRequest, Masked);

            await RejectedAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{RunLine}/rules", new
            {
                rules = new[] { new { kind = "visibility", condition = When(l["可用量"], "lt", 10), targets = new[] { $"field:{l["最低量"]}" }, active = true } },
            }), HttpStatusCode.BadRequest, Masked);

            await RejectedAsync(await PostEventAsync(await SetAsync(new { lookup = new { moduleKey = Run, match = new[] { new { fieldId = h["檢查單號"], @const = "RC-0001" } }, valueFieldId = h["請購單號"], asSystem = false } })),
                HttpStatusCode.BadRequest, Masked);
        }

        private Task<HttpResponseMessage> PostEventAsync(object set, object? when = null) => Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "t-event", name = new Dictionary<string, string> { ["zh-TW"] = "自動動作" }, sourceModuleKey = Po, active = true,
            definition = new { trigger = new { on = "create" }, when, effects = new[] { new { code = "a", kind = "create", targetModuleKey = Pr, set = new[] { set } } } },
        });

        /// <summary>寫到請購單「備註」的一個設定值，來源由 <paramref name="source"/> 給。</summary>
        private async Task<JsonObject> SetAsync(object source)
        {
            var set = JsonSerializer.SerializeToNode(source)!.AsObject();
            set["to"] = (await IdsAsync(Pr))["備註"];
            return set;
        }

        /// <summary>設計器的其他引用：轉換依參照到的執行紀錄分組、查表、帶值鏈都回遮罩的 400；選取限制只收下拉與布林，遮罩欄位本來就選不進去。</summary>
        [Fact]
        public async Task Designer_RejectsGroupingLookupAndChainOnMaskedFields()
        {
            await OpenAsync();
            var (h, l) = (await IdsAsync(Run), await IdsAsync(RunLine));
            var toRun = new { refTarget = new { kind = "module", key = Run } };

            var via = await FieldAsync(PrLine, "reference", "檢查", toRun);
            var conversion = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/conversions/pur-pr-to-po"))).GetRawText())!.AsObject();
            async Task<HttpResponseMessage> GroupByAsync(long field, long to)
            {
                var body = conversion.DeepClone();
                body["definition"]!["lines"]!["groupBy"] = JsonSerializer.SerializeToNode(new[] { new { viaFieldId = via, fieldId = field, to } });
                return await Admin.PutAsJsonAsync($"{Base}/conversions/pur-pr-to-po", body);
            }
            // 分組只收單行文字。採購的表頭單號是多行，別的積木包可以宣告成單行，這裡直接改成那種設定
            var note = await FieldAsync(Po, "text", "檢查單號", new { });
            Db(db =>
            {
                db.Set<Field>().Single(x => x.Id == h["請購單號"]).Type = FieldType.Text;
                return db.SaveForTests();
            });
            await RejectedAsync(await GroupByAsync(h["請購單號"], note), HttpStatusCode.BadRequest, Masked);
            Db(db =>
            {
                db.Set<Field>().Single(x => x.Id == h["請購單號"]).Type = FieldType.Textarea;
                return db.SaveForTests();
            });

            var lines = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{RunLine}"))).GetProperty("id").GetInt64();
            // 欄位自己的查表只有積木包能宣告；設計器能設的是帶值鏈裡的查表
            object Lookup(long value) => new { moduleId = lines, match = new[] { new { fieldId = l["品項"], eqSpecial = "$self" } }, valueFieldId = value };
            (await PostFieldAsync(ItemModule, "decimal", "查表", new { lookup = Lookup(l["供給合計"]) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            object Table(long value) => new { defaultChain = new[] { new { lookup = Lookup(value) } } };
            await RejectedAsync(await PostFieldAsync(ItemModule, "decimal", "查合計", Table(l["供給合計"])), HttpStatusCode.BadRequest, Masked);
            await FieldAsync(ItemModule, "decimal", "查建議量", Table(l["建議量（庫存單位）"]));

            var last = await FieldAsync(Pr, "reference", "最近檢查", toRun);
            object Chain(long field) => new { defaultChain = new[] { new { refFieldId = last, parent = false, fieldId = field } } };
            await RejectedAsync(await PostFieldAsync(Pr, "textarea", "帶單號", Chain(h["請購單號"])), HttpStatusCode.BadRequest, Masked);
            await FieldAsync(Pr, "textarea", "帶備註", Chain(h["備註"]));

            (await PostFieldAsync(Pr, "reference", "限制", new { refTarget = new { kind = "module", key = Run }, refGuard = new[] { new { fieldId = h["請購單號"], optionIds = new[] { 1L } } } }))
                .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        /// <summary>
        /// 結構本來就壞掉的定義（清單裡有 null、少了必要的鍵、欄位 Id 大到放不下）照舊回 400：遮罩檢查只看結構已經驗過的定義，不能變成 500。
        /// </summary>
        [Fact]
        public async Task Designer_MalformedDefinitions_BadRequest_NotServerError()
        {
            await OpenAsync();
            var (h, l) = (await IdsAsync(Run), await IdsAsync(RunLine));
            Dictionary<string, string> Text(string s) => new() { ["zh-TW"] = s };
            var huge = JsonNode.Parse("""{ "field": 99999999999999999999, "op": "isEmpty" }""");
            var owner = await FieldAsync(Run, "user", "處理人", new { });
            object Rule(object? when) => new
            {
                key = "t-task", name = Text("派工"), active = true, repeat = "once", trigger = new { on = "manual" }, when,
                tasks = new[] { new { code = "a", title = Text("處理"), assigneeFieldId = owner, dueOffsetDays = 0 } },
            };
            object Check(object? where) => new
            {
                key = "t-check", name = Text("檢查"), moduleKey = RunLine, active = true,
                definition = new { groupBy = new[] { l["品項"] }, function = "count", where, assert = new { op = "gte", limit = new { @const = 0 } }, message = Text("不足") },
            };
            var cases = new Dictionary<string, HttpResponseMessage>
            {
                ["取值鏈有 null"] = await PostEventAsync(await SetAsync(new { chain = new object?[] { null } })),
                ["查表沒有條件"] = await PostEventAsync(await SetAsync(new { lookup = new { moduleKey = Run, valueFieldId = h["備註"], asSystem = false } })),
                ["查表條件有 null"] = await PostEventAsync(await SetAsync(new { lookup = new { moduleKey = Run, match = new object?[] { null }, valueFieldId = h["備註"], asSystem = false } })),
                ["自動動作條件"] = await PostEventAsync(await SetAsync(new { @const = "x" }), huge),
                ["檢查條件"] = await Admin.PostAsJsonAsync($"{Base}/checks", Check(huge)),
                ["任務規則條件"] = await Admin.PostAsJsonAsync($"{Base}/modules/{Run}/task-rules", Rule(huge)),
                ["表單規則條件"] = await Admin.PutAsJsonAsync($"{Base}/modules/{RunLine}/rules",
                    new { rules = new[] { new { kind = "visibility", condition = huge, targets = new[] { $"field:{l["最低量"]}" }, active = true } } }),
                ["彙總條件"] = await PostFieldAsync(ItemModule, "rollup", "筆數", Rollup(l["品項"], "count", null, huge)),
            };
            var conversion = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/conversions/pur-pr-to-po"))).GetRawText())!;
            conversion["definition"]!["lines"]!["groupBy"] = new JsonArray((JsonNode?)null);
            cases["分組有 null"] = await Admin.PutAsJsonAsync($"{Base}/conversions/pur-pr-to-po", conversion);
            foreach (var (what, res) in cases) res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{what}：{R.Text(await res.Content.ReadAsStringAsync())}");
        }

        /// <summary>執行紀錄的宣告對不到時（不知道哪些欄位該遮），有加總對象或條件的彙總一律隱藏，純筆數照常。</summary>
        [Fact]
        public async Task ExistingRollups_DeclarationLost_AllAggregatesHidden()
        {
            await OpenAsync();
            var item = await ItemAsync("螺絲包", 200, 500);
            var l = await IdsAsync(RunLine);
            var count = await FieldAsync(ItemModule, "rollup", "檢查次數", Rollup(l["品項"], "count"));
            var sum = await FieldAsync(ItemModule, "rollup", "建議量加總", Rollup(l["品項"], "sum", l["建議量（庫存單位）"]));
            var some = await FieldAsync(ItemModule, "rollup", "有建議次數", Rollup(l["品項"], "count", null, When(l["建議量（庫存單位）"], "gt", 0)));
            await RunAsync();
            await MembersAsync("採購查詢", Reader);
            await GrantAsync(ItemModule, await GroupAsync("看品項", Reader), ["read"]);
            async Task<List<bool>> SeenAsync()
            {
                var values = (await R.OkAsync(await App.AsUser(Reader).GetAsync($"{Base}/records/{item}"), HttpStatusCode.OK)).GetProperty("values");
                return [.. new[] { count, sum, some }.Select(id => values.TryGetProperty($"f_{id}", out var v) && v.ValueKind != JsonValueKind.Null)];
            }
            (await SeenAsync()).Should().Equal(true, true, true);
            Db(db =>
            {
                var app = db.Set<App>().Single(a => a.Key == "purchase");
                app.PlansJson = app.PlansJson!.Replace("reorder-line.total", "reorder-line.gone", StringComparison.Ordinal);
                return db.SaveForTests();
            });
            (await SeenAsync()).Should().Equal(true, false, false);
        }
    }
}
