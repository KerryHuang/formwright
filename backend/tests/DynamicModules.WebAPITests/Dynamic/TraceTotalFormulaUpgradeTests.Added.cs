using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 這一版才新增的欄位也要有「升級前的值」可比（ac2r 第三輪審查 M1）：用新的定義套升級前的資料算，不能當 0——
/// 當 0 時，原本就超出的資料會被看成這次才變差，整次升級被擋。
/// </summary>
public partial class TraceTotalFormulaUpgradeTests
{
    private const string Seen = "field:equip.seen", Extra = "field:jline.extra", Total = "field:job.total", Limit = "check:ttf-limit";

    /// <summary>新的履約欄位 equip.seen（上限 cap），加總 jline 的 <paramref name="sum"/>。</summary>
    private static Action<JsonObject> SeenOf(string sum, string? max = "cap") => p =>
    {
        var bound = max is null ? "" : $$""", "max": { "field": "{{max}}" }""";
        Fields(p, "equip").Add(JsonNode.Parse(Field("seen", "decimal", $$"""{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none"{{bound}} } }""")));
        p["traceTotals"]!.AsArray().Add(JsonNode.Parse($$"""{ "target": "equip.seen", "module": "jline", "trace": "jline.equip", "sum": "jline.{{sum}}" }"""));
    };

    private static Action<JsonObject> ExtraFormula(string formula) => p =>
        Fields(p, "jline").Add(JsonNode.Parse(Field("extra", "formula", $$"""{ "formula": "{{formula}}", "resultType": "number", "scale": 6 }""")));

    private static void JobTotal(JsonObject p) => Fields(p, "job").Add(JsonNode.Parse(Field("total", "rollup",
        """{ "rollup": { "sourceField": "jline.job", "function": "sum", "aggregateField": "jline.hours" } }""")));

    private static Action<JsonObject> Where(string where) => p => p["checks"]![0]!["where"] = JsonNode.Parse(where);

    /// <summary>原本就超出（累計 2、上限 1）：值沒變就放行，新欄位照實填上；公式真的把累計變大才擋。</summary>
    [Theory]
    [InlineData("hours", "{days} * 1 + 0", 1, true)]
    [InlineData("hours", "{days} * 3", 1, false)]
    [InlineData("hours", "{days} * 8", 10, false)]
    [InlineData("hours", "{days} * 8", 16, true)]
    [InlineData("extra", "{days} * 1 + 0", 1, true)]
    [InlineData("extra", "{days} * 3", 1, false)]
    public async Task New_total_is_compared_with_what_it_would_have_been_before_the_upgrade(string sum, string formula, int cap, bool allowed)
    {
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1"));
        var equip = await EquipAsync(cap: cap);
        await JobAsync(equip, 2);
        // extra：被加總的公式本身也是這一版才加的，引用公式有改的 hours
        var extra = sum == "extra";
        var next = extra ? Variant("1.1.0", formula, ExtraFormula("{hours}"), SeenOf(sum)) : Variant("1.1.0", formula, SeenOf(sum));
        var res = await UpgradeAsync(next, extra ? [Hours, Extra, Seen] : [Hours, Seen]);
        res.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        if (!allowed) { await ShouldBeUntouchedAsync("* 1", equip, 2, 2); return; }
        (await NumberAsync(equip, "equip", "seen")).Should().Be(await UsedAsync(equip));
    }

    /// <summary>既有的履約欄位算出 0 時不寫值，記錄裡沒有這個鍵；它不是新欄位，升級後真的超出上限仍要擋。</summary>
    [Fact]
    public async Task Existing_total_without_a_stored_value_is_not_treated_as_new()
    {
        await OpenVariantAsync(Variant("1.0.0", "{days} * 0"));
        var equip = await EquipAsync(cap: 10);
        await JobAsync(equip, 2);
        var key = await Key("equip", "used");
        Read(db =>
        {
            var row = db.Set<Record>().Single(r => r.Id == equip);
            var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
            values.Remove(key);
            row.ValuesJson = values.ToJsonString();
            db.SaveForTests();
            return 0;
        });
        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 8", Bound("max", "cap")), Hours, Used);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await HoursAsync()).Should().Equal(0);
    }

    /// <summary>
    /// 結果檢查用到這一版新增的欄位（加總欄位、條件；公式、履約、彙總）：既有違規沒有變差就放行，變差才擋。
    /// </summary>
    [Theory]
    [InlineData("sum-formula", "{days} * 1 + 0", true)]
    [InlineData("sum-formula", "{days} * 3", false)]
    [InlineData("where-formula", "{days} * 1 + 0", true)]
    [InlineData("where-formula", "{days} * 3", false)]
    [InlineData("sum-total", "{days} * 1 + 0", true)]
    [InlineData("sum-total", "{days} * 3", false)]
    [InlineData("where-total", "{days} * 1 + 0", true)]
    [InlineData("where-total", "{days} * 3", false)]
    [InlineData("sum-rollup", "{days} * 1 + 0", true)]
    [InlineData("sum-rollup", "{days} * 3", false)]
    public async Task Check_that_reads_a_new_field_blocks_only_when_it_gets_worse(string kind, string formula, bool allowed)
    {
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1"));
        var equip = await EquipAsync();
        await JobAsync(equip, 2);
        const string one = """{ "const": 1 }""";
        var (changes, items) = kind switch
        {
            "sum-formula" => (new[] { ExtraFormula("{hours}"), Check("lte", one, field: "jline.extra") }, new[] { Extra }),
            "where-formula" => ([ExtraFormula("{hours}"), Check("lte", one), Where("""{ "field": "jline.extra", "op": "gt", "value": 0 }""")], [Extra]),
            "sum-total" => ([SeenOf("hours", null), Check("lte", one, "equip", "equip.serial", "equip.seen")], [Seen]),
            "where-total" => ([SeenOf("hours", null), Check("lte", one, "equip", "equip.serial", "equip.used"),
                Where("""{ "field": "equip.seen", "op": "gt", "value": 0 }""")], [Seen]),
            _ => (new Action<JsonObject>[] { JobTotal, Check("lte", one, "job", "job.no", "job.total") }, new[] { Total })
        };
        var res = await UpgradeAsync(Variant("1.1.0", formula, changes), [Hours, .. items, Limit]);
        res.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        if (!allowed) await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }

    /// <summary>
    /// 期間已鎖的設備，累計照樣寫回，但不補算新公式（升級後是空白）；推算升級前的值時也要留空白。
    /// 檢查只算 extra 大於 0 的設備：照算的話升級前會多算已鎖的那台（2＋3＝5），沒鎖的那台從 3 變成 4 就看不出變差。
    /// </summary>
    [Fact]
    public async Task Locked_rows_do_not_count_on_either_side()
    {
        static void EquipLocks(JsonObject p)
        {
            Locks(p);
            Fields(p, "equip").Add(JsonNode.Parse(Field("bought", "date")));
            p["periodLocks"]![0]!["members"]!.AsArray().Add(JsonNode.Parse("""{ "module": "equip", "dateField": "bought", "openStates": [] }"""));
        }
        static void Doubled(JsonObject p) => Fields(p, "equip").Add(JsonNode.Parse(Field("extra", "formula", """{ "formula": "{cap} * 2", "resultType": "number", "scale": 6 }""")));
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", EquipLocks), "closer");
        var (locked, open) = (await EquipAsync(cap: 1, bought: "2026-01-10"), await EquipAsync(cap: 1, bought: "2026-02-10"));
        await JobAsync(locked, 2);
        await JobAsync(open, 3);
        await LockThroughAsync("2026-01-31");
        var res = await UpgradeAsync(Variant("1.1.0", "{days} * 1 + 1", EquipLocks, Doubled,
                Check("lte", """{ "const": 1 }""", "equip", "equip.status", "equip.used"), Where("""{ "field": "equip.extra", "op": "gt", "value": 0 }""")),
            Hours, "field:equip.extra", Limit);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("工時 4 不合上限 1", "已鎖的那台沒有 extra，不在組裡");
        await ShouldBeUntouchedAsync("* 1", open, 3, 2, 3);
    }

    /// <summary>新公式引用表頭時，升級前的值要帶得到表頭，不然會當成空白。</summary>
    [Theory]
    [InlineData("{days} * 1 + 0", true)]
    [InlineData("{days} * 3", false)]
    public async Task New_formula_that_reads_the_header_is_compared_too(string formula, bool allowed)
    {
        static void Weight(JsonObject p) => Fields(p, "job").Add(JsonNode.Parse(Field("weight", "integer", """{ "defaultValue": 2 }""")));
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Weight));
        var equip = await EquipAsync();
        await JobAsync(equip, 2);
        var res = await UpgradeAsync(Variant("1.1.0", formula, Weight, ExtraFormula("{hours} * {$parent.weight}"), Check("lte", """{ "const": 1 }""", field: "jline.extra")),
            Hours, Extra, Limit);
        res.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        if (!allowed) await ShouldBeUntouchedAsync("* 1", equip, 2, 2);
    }

    private async Task<decimal> NumberAsync(long id, string module, string code) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values").GetProperty(await Key(module, code)).GetDecimal();

    // ── S1：升級後的檢查在寫入鎖內跑，查詢數不能隨筆數增加 ──

    private sealed class ReaderCount : DbCommandInterceptor
    {
        public int Count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Checking_a_batch_reads_headers_and_limits_in_bulk()
    {
        // 上限經參照讀設備；工單有取消類狀態，每一列都要看表頭
        static void Cancellable(JsonObject p)
        {
            Fields(p, "job").Add(JsonNode.Parse(Field("state", "enum", """{ "required": true, "defaultValue": "opt_open" }""",
                """{ "code": "open", "label": { "zh-TW": "open" } }, { "code": "void", "label": { "zh-TW": "void" } }""")));
            p["workflows"] = JsonNode.Parse("""
                [ { "module": "job", "statusField": "state", "initial": "open", "states": [ { "option": "open" }, { "option": "void", "readOnly": true, "cancelled": true } ],
                    "transitions": [ { "from": "open", "to": "void", "groups": [] } ] } ]
                """);
        }
        var reads = new ReaderCount();
        _app.Interceptors.Add(reads);
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Cancellable, Check("lte", """{ "via": "jline.equip", "field": "equip.cap" }""")));
        for (var i = 0; i < 6; i++) await JobAsync(await EquipAsync(cap: 10), 2);

        async Task<int> CountAsync(int rows)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Domain.Data.DynamicDbContext>();
            var module = db.Set<Module>().Single(m => m.Key == "ttf-jline").Id;
            var batch = db.Set<Record>().Where(r => r.ModuleId == module).OrderBy(r => r.Id).Take(rows).ToList()
                .Select((r, i) => new JournalEntry(i + 1, r.Id, module, JournalKind.Modified, r.ValuesJson, false, r.ValuesJson, false, true, r.OwnerUserId)).ToList();
            batch.Should().HaveCount(rows);
            var start = reads.Count;
            (await scope.ServiceProvider.GetRequiredService<CheckStage>().WorsenedAsync(batch, default)).Should().BeNull();
            return reads.Count - start;
        }
        var two = await CountAsync(2);
        two.Should().BePositive("攔截器要真的數得到查詢");
        (await CountAsync(6)).Should().Be(two);
    }
}
