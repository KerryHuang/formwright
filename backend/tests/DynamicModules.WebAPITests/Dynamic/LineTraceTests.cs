using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 明細追溯 lineTrace（pb1 設計 D-16 的關係值、D-17、TD-05；驗收 PB1-12、PB1-13；Review Focus 4）：
/// 轉換寫入追溯欄位、顯示「來源表頭 #列次 · 列標題」、讀者看不到來源時隱藏、使用者送的值丟掉、設計器不能建或改、
/// 帳本走參照索引且和整數追溯同一結果、寫入時重驗數量也照同一條件。夾具沿用 <see cref="ConversionQuantityRig"/>。
/// </summary>
[Trait("Category", "Postgres")]
public class LineTraceTests : IClassFixture<TestApp>
{
    private const string DesignerLocked = "明細追溯欄位只能由應用程式套件或整合宣告，設計器不能新增或改成明細追溯";
    private const string MustReadOnly = "明細追溯欄位必須是唯讀";

    private readonly TestApp _app;
    private readonly ConversionQuantityRig _rig;

    public LineTraceTests(TestApp app)
    {
        _app = app;
        _rig = new ConversionQuantityRig(app);
    }

    private HttpClient Admin => _rig.Admin;

    private static string FromKey(ConversionQuantityRig.Chain c) => $"f_{c.DstLineFromId}";

    private static JsonElement RowOf(JsonElement record, ConversionQuantityRig.Chain c, int index) =>
        record.GetProperty("details").GetProperty(c.DstLine).EnumerateArray().OrderBy(r => r.GetProperty("id").GetInt64()).ElementAt(index);

    private static async Task<string> BadRequestAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    private async Task<JsonElement> FieldAsync(string moduleKey, long fieldId) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/modules/{moduleKey}"))).GetProperty("blocks").EnumerateArray()
        .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("id").GetInt64() == fieldId);

    private Task<HttpResponseMessage> UpdateFieldAsync(JsonElement field, JsonNode config) =>
        Admin.PutAsJsonAsync($"{Base}/fields/{field.GetProperty("id").GetInt64()}", new
        {
            type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "來源明細" }, config,
            blockId = field.GetProperty("blockId").GetInt64()
        });

    private async Task<long> BlockIdAsync(string moduleKey) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/modules/{moduleKey}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();

    [Fact]
    public async Task LineTrace_DisplayShowsHeaderSeqAndTitle()
    {
        // PB1-12
        var c = await _rig.SetupAsync(lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0107", 4);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));

        var row = RowOf(await _rig.GetAsync(target), c, 0);
        row.GetProperty("values").GetProperty(FromKey(c)).GetInt64().Should().Be(s.LineId);
        var info = row.GetProperty("references").GetProperty(FromKey(c));
        info.GetProperty("title").GetString().Should().Be("PO-0107 #1 · 六角螺絲");
        info.GetProperty("state").GetString().Should().Be("ok");

        var config = (await FieldAsync(c.DstLine, c.DstLineFromId)).GetProperty("config");
        config.GetProperty("readOnly").GetBoolean().Should().BeTrue();
        config.GetProperty("relation").GetString().Should().Be("lineTrace");
    }

    [Fact]
    public async Task LineTrace_ReaderWithoutSourceRead_Hidden()
    {
        // PB1-13：倉管對來源表頭與明細沒有權限，但讀得到目標
        var c = await _rig.SetupAsync(sourceDeniedGroup: ConversionQuantityRig.WarehouseGroup, lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0107", 4);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));

        var res = await _rig.Keeper.GetAsync($"{Base}/records/{target}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var info = RowOf(await JsonOf(res), c, 0).GetProperty("references").GetProperty(FromKey(c));
        info.GetProperty("state").GetString().Should().Be("restricted");
        info.GetRawText().Should().NotContain("PO-0107").And.NotContain("六角螺絲");
        (info.TryGetProperty("title", out var title) ? title.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task LineTrace_UserSuppliedValue_Ignored()
    {
        // Review Focus 4：改既有列、新增列都帶別張單的來源列，照唯讀規則丟掉
        var c = await _rig.SetupAsync(lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var mine = await _rig.NewSourceAsync(c, "PO-0201", 10);
        var other = await _rig.NewSourceAsync(c, "PO-0202", 10);
        var target = await _rig.ConvertAsync(mine, key, (mine.LineId, 4));

        var record = await _rig.GetAsync(target);
        var row = RowOf(record, c, 0);
        var res = await _rig.Sales.PutAsJsonAsync($"{Base}/records/{target}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [c.DstLine] =
                [
                    new
                    {
                        id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object> { [FromKey(c)] = other.LineId, [c.DstQty] = 5 }
                    },
                    new { values = new Dictionary<string, object> { [c.DstLineTitle] = "自己加的", [c.DstQty] = 3, [FromKey(c)] = other.LineId } }
                ]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var after = await _rig.GetAsync(target);
        RowOf(after, c, 0).GetProperty("values").GetProperty(FromKey(c)).GetInt64().Should().Be(mine.LineId);
        var added = RowOf(after, c, 1).GetProperty("values");
        (added.TryGetProperty(FromKey(c), out var v) ? v.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
        (await _rig.RemainingAsync(other)).Should().Be(10);
        (await _rig.RemainingAsync(mine)).Should().Be(5);
    }

    [Fact]
    public async Task Designer_AddLineTraceField_Rejected()
    {
        var c = await _rig.SetupAsync();
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{c.DstLine}/fields", new
        {
            blockId = await BlockIdAsync(c.DstLine), type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "來源明細" },
            config = new { readOnly = true, relation = "lineTrace", refTarget = new { kind = "module", key = c.SrcLine } }
        });
        (await BadRequestAsync(res)).Should().Contain(DesignerLocked);
    }

    [Fact]
    public async Task Designer_ChangeFieldToLineTrace_Rejected()
    {
        var c = await _rig.SetupAsync();
        var lookup = await AddField(Admin, c.DstLine, "reference", new { refTarget = new { kind = "module", key = c.Src }, readOnly = true });
        var field = await FieldAsync(c.DstLine, lookup.Id);
        var config = JsonNode.Parse(field.GetProperty("config").GetRawText())!;
        config["relation"] = "lineTrace";
        (await BadRequestAsync(await UpdateFieldAsync(field, config))).Should().Contain(DesignerLocked);
        config["refTarget"] = new JsonObject { ["kind"] = "module", ["key"] = c.SrcLine };
        (await BadRequestAsync(await UpdateFieldAsync(field, config))).Should().Contain(DesignerLocked);
    }

    [Fact]
    public async Task Designer_ChangeLineTraceTarget_Rejected()
    {
        var c = await _rig.SetupAsync(lineTrace: true);
        var field = await FieldAsync(c.DstLine, c.DstLineFromId);
        JsonNode Config() => JsonNode.Parse(field.GetProperty("config").GetRawText())!;

        var retarget = Config();
        retarget["refTarget"] = new JsonObject { ["kind"] = "module", ["key"] = c.Src };
        await BadRequestAsync(await UpdateFieldAsync(field, retarget));

        var editable = Config();
        editable["readOnly"] = false;
        (await BadRequestAsync(await UpdateFieldAsync(field, editable))).Should().Contain(MustReadOnly);

        var lookup = Config();
        lookup["relation"] = "lookup";
        await BadRequestAsync(await UpdateFieldAsync(field, lookup));

        // 設計器可以檢視、改標籤（設定不變）
        var same = await UpdateFieldAsync(field, Config());
        same.StatusCode.Should().Be(HttpStatusCode.OK, await same.Content.ReadAsStringAsync());
        var after = (await FieldAsync(c.DstLine, c.DstLineFromId)).GetProperty("config");
        after.GetProperty("relation").GetString().Should().Be("lineTrace");
        after.GetProperty("refTarget").GetProperty("key").GetString().Should().Be(c.SrcLine);
    }

    [Fact]
    public async Task Reference_ToDetailModuleWithoutLineTrace_StillRejected()
    {
        var c = await _rig.SetupAsync();
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{c.DstLine}/fields", new
        {
            blockId = await BlockIdAsync(c.DstLine), type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "來源明細" },
            config = new { readOnly = true, refTarget = new { kind = "module", key = c.SrcLine } }
        });
        await BadRequestAsync(res);
    }

    [Fact]
    public async Task Conversion_LineTraceSourceLineField_Valid()
    {
        // 設計器建轉換時，追溯欄位可以是指向來源明細的明細追溯（DefineAsync 斷言 201）；指向別的模組的參照仍不行
        var c = await _rig.SetupAsync(lineTrace: true);
        await _rig.DefineAsync(c);

        var plain = await _rig.SetupAsync();
        var lookup = await AddField(Admin, plain.DstLine, "reference", new { refTarget = new { kind = "module", key = plain.Src }, readOnly = true });
        var res = await Admin.PostAsJsonAsync($"{Base}/conversions", new
        {
            key = "cv-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "轉換" },
            sourceModuleKey = plain.Src, targetModuleKey = plain.Dst, active = true,
            definition = new
            {
                sourceStates = Array.Empty<long>(),
                header = new { sourceFieldId = plain.DstFromId, copy = Array.Empty<object>() },
                lines = new
                {
                    sourceModuleKey = plain.SrcLine, targetModuleKey = plain.DstLine, sourceLineFieldId = lookup.Id,
                    quantity = new { from = plain.LineQtyId, to = plain.DstQtyId }, copy = Array.Empty<object>()
                }
            }
        });
        (await BadRequestAsync(res)).Should().Contain("sourceLineFieldId");
    }

    [Fact]
    public async Task Convert_WritesLineTrace_Succeeds()
    {
        // 轉換寫入 lineTrace 不被參照驗證擋；剩餘量走參照索引，超轉照樣擋
        var c = await _rig.SetupAsync(lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0301", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 4));
        await _rig.ConvertAsync(s, key, (s.LineId, 6));
        (await _rig.RemainingAsync(s)).Should().Be(0);
        var over = await Admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert",
            new { lines = new[] { new { sourceLineId = s.LineId, quantity = 1 } } });
        over.StatusCode.Should().NotBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Ledger_LineTracePath_EqualsIntegerPath()
    {
        // 同一串操作在整數追溯與明細追溯兩條路徑上，剩餘量與數量重驗的結果都一樣
        var chains = new[] { await _rig.SetupAsync(), await _rig.SetupAsync(lineTrace: true) };
        var results = new List<List<string>>();
        foreach (var c in chains)
        {
            var log = new List<string>();
            var key = await _rig.DefineAsync(c);
            var s = await _rig.NewSourceAsync(c, "PO-0401", 10);
            var t1 = await _rig.ConvertAsync(s, key, (s.LineId, 4));
            var t2 = await _rig.ConvertAsync(s, key, (s.LineId, 3));
            log.Add($"converted:{await _rig.RemainingAsync(s)}");
            await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, t1, c.Void));
            log.Add($"cancelled:{await _rig.RemainingAsync(s)}");
            await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, t2, 0, 8));
            log.Add($"raised:{await _rig.RemainingAsync(s)}");
            log.Add($"over:{(int)(await _rig.SetTargetQtyAsync(_rig.Sales, c, t2, 0, 11)).StatusCode}");
            log.Add($"below:{(int)(await _rig.SetSourceQtyAsync(c, s, 7)).StatusCode}");
            log.Add($"revert:{(int)(await _rig.SetStatusAsync(c, t1, c.Draft)).StatusCode}");
            log.Add($"final:{await _rig.RemainingAsync(s)}");
            results.Add(log);

            // 同一條路徑：依表頭算與依列算一致
            using var scope = _app.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var ledger = sp.GetRequiredService<ConversionLedger>();
            var modules = sp.GetRequiredService<IModuleRepository>();
            var conversion = (await sp.GetRequiredService<IConversionRepository>().GetByKeyAsync(key, default))!;
            var target = (await modules.GetByKeyAsync(c.Dst, includeChildren: true, default))!;
            var targetLine = (await modules.GetByKeyAsync(c.DstLine, includeChildren: true, default))!;
            ConversionLedger.IsLineTrace(conversion, targetLine).Should().Be(c == chains[1]);
            var byHeader = await ledger.ConvertedAsync(conversion, target, targetLine, s.Id, default);
            var byLines = await ledger.ConvertedForLinesAsync(conversion, target, targetLine, [s.LineId], default);
            byLines.Should().BeEquivalentTo(byHeader);
            byHeader.Should().BeEquivalentTo(new Dictionary<long, decimal> { [s.LineId] = 8 });
        }
        results[1].Should().Equal(results[0]);
        results[0].Should().Equal("converted:3", "cancelled:7", "raised:2", "over:409", "below:409", "revert:409", "final:2");
    }
}

/// <summary>套件宣告 lineTrace（格式 13，pb1 設計 TD-01、D-17）：舊格式拒絕、要唯讀、目標要是本套件的明細模組；開啟後轉換照常可用。</summary>
[Trait("Category", "Postgres")]
public class LineTracePackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string IntegerTrace = """{ "code": "fromLine", "type": "integer", "label": { "zh-TW": "fromLine" }, "config": { "readOnly": true } }""";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public LineTracePackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(int formatVersion = 13, bool readOnly = true, string target = "quote-line")
    {
        var json = AppTestPackagesV3.Sales(formatVersion: formatVersion);
        json.Should().Contain(IntegerTrace);
        return json.Replace(IntegerTrace, $$"""
            { "code": "fromLine", "type": "reference", "label": { "zh-TW": "fromLine" },
              "config": { "readOnly": {{(readOnly ? "true" : "false")}}, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "{{target}}" } } }
            """);
    }

    private Task<HttpResponseMessage> ImportAsync(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<string> BadRequestAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    [Fact]
    public async Task Format12_WithLineTrace_Rejected()
    {
        (await BadRequestAsync(await ImportAsync(Package(formatVersion: 12)))).Should().Contain("formatVersion 13 才支援 lineTrace");
    }

    [Fact]
    public async Task Format13_LineTraceNotReadOnly_Rejected()
    {
        (await BadRequestAsync(await ImportAsync(Package(readOnly: false)))).Should().Contain("lineTrace 欄位必須唯讀");
    }

    [Fact]
    public async Task Format13_LineTraceTargetNotDetail_Rejected()
    {
        (await BadRequestAsync(await ImportAsync(Package(target: "quote")))).Should().Contain("lineTrace 的目標必須是本套件的明細模組");
    }

    [Fact]
    public async Task Format13_LineTrace_InstallsAndConverts()
    {
        // 來源明細模組排在最後：明細追溯欄位要等目標模組成為明細模組後才建（安裝順序）
        var package = JsonNode.Parse(Package())!.AsObject();
        var modules = package["modules"]!.AsArray();
        var quoteLine = modules.Single(m => (string?)m!["code"] == "quote-line")!;
        modules.Remove(quoteLine);
        modules.Add(quoteLine);
        var imported = await ImportAsync(package.ToJsonString());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/sales-flow/open",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "create" }, ["lead"] = new { mode = "create" } } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var lineModule = db.Set<Module>().Single(m => m.Key == "sales-flow-order-line");
            var field = db.Set<Field>().AsEnumerable().Single(f => f.ModuleId == lineModule.Id && f.LabelI18n.Resolve("zh-TW") == "fromLine");
            field.Config.Relation.Should().Be(ReferenceRelation.LineTrace);
            field.Config.RefTarget!.Key.Should().Be("sales-flow-quote-line");
            db.Set<Conversion>().Any(x => x.Key == "sales-quote-to-order").Should().BeTrue();
        }

        var q = await FieldsByLabel(_admin, "sales-flow-quote");
        var ql = await FieldsByLabel(_admin, "sales-flow-quote-line");
        var ol = await FieldsByLabel(_admin, "sales-flow-order-line");
        var customer = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/sales-flow-customer/records",
            new { values = new Dictionary<string, object> { [(await FieldsByLabel(_admin, "sales-flow-customer"))["name"]] = "甲公司" } }));
        var created = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/sales-flow-quote/records", new
        {
            values = new Dictionary<string, object> { [q["customer"]] = customer.GetProperty("id").GetInt64() },
            details = new Dictionary<string, object[]>
            {
                ["sales-flow-quote-line"] = [new { values = new Dictionary<string, object> { [ql["item"]] = "螺絲", [ql["qty"]] = 10 } }]
            }
        }));
        var id = created.GetProperty("id").GetInt64();
        var lineId = created.GetProperty("details").GetProperty("sales-flow-quote-line")[0].GetProperty("id").GetInt64();
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/sales-flow-quote"));
        var approved = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("key").GetString() == q["status"]).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已核准").GetProperty("id").GetInt64();
        var approve = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [q["status"]] = $"opt_{approved}" }, rowVersion = created.GetProperty("rowVersion").GetString()
        });
        approve.StatusCode.Should().Be(HttpStatusCode.OK, await approve.Content.ReadAsStringAsync());

        var converted = await _admin.PostAsJsonAsync($"{Base}/records/{id}/conversions/sales-quote-to-order/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = 4 } } });
        converted.StatusCode.Should().Be(HttpStatusCode.Created, await converted.Content.ReadAsStringAsync());
        var order = await JsonOf(await _admin.GetAsync($"{Base}/records/{(await JsonOf(converted)).GetProperty("id").GetInt64()}"));
        var row = order.GetProperty("details").GetProperty("sales-flow-order-line")[0];
        row.GetProperty("values").GetProperty(ol["fromLine"]).GetInt64().Should().Be(lineId);
        row.GetProperty("references").GetProperty(ol["fromLine"]).GetProperty("title").GetString()
            .Should().Be($"{created.GetProperty("title").GetString()} #{lineId} · 螺絲");
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}/conversions")))[0].GetProperty("lines")[0]
            .GetProperty("remaining").GetDecimal().Should().Be(6);
    }
}
