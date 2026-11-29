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
    private const string ValueSettingLocked = "明細追溯欄位的值只能由轉換寫入";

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

    [Theory]
    // 預設值：參照欄位一律不收（請求驗證的通用規則先擋，訊息是通用那句）
    [InlineData("defaultValue", "1", "參照欄位不能設定預設值")]
    [InlineData("parentDefaultFieldId", "1", ValueSettingLocked)]
    [InlineData("parentFilter", """{ "sourceFieldId": 1, "targetFieldId": 2 }""", ValueSettingLocked)]
    public async Task Designer_LineTraceAddDefaultValue_Rejected(string key, string value, string message)
    {
        // 審查 T6 建議 9：設計器替既有明細追溯欄位加會寫值的設定也要擋（同套件端 lineTrace 禁止鍵，共用 FieldRules.LineTraceValueSettings；D-17：值只能由轉換寫入）
        var c = await _rig.SetupAsync(lineTrace: true);
        var field = await FieldAsync(c.DstLine, c.DstLineFromId);
        var config = JsonNode.Parse(field.GetProperty("config").GetRawText())!;
        config[key] = JsonNode.Parse(value);
        (await BadRequestAsync(await UpdateFieldAsync(field, config))).Should().Contain(message);
        var after = (await FieldAsync(c.DstLine, c.DstLineFromId)).GetProperty("config");
        (after.TryGetProperty(key, out var stored) && stored.ValueKind != JsonValueKind.Null).Should().BeFalse("沒存進去");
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

    private const string TemplateLocked = "範本不支援明細追溯";

    /// <summary>匯出目標單據（含目標明細）成範本，換掉範本代號。</summary>
    private async Task<JsonObject> ExportTemplateAsync(ConversionQuantityRig.Chain c)
    {
        var res = await Admin.GetAsync($"{Base}/modules/{c.Dst}/export-template");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var node = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();
        node["key"] = "tpl-" + Guid.NewGuid().ToString("N")[..8];
        return node;
    }

    private static JsonArray LineFieldsOf(JsonObject template, ConversionQuantityRig.Chain c) =>
        template["modules"]!.AsArray().Single(m => (string?)m!["key"] == c.DstLine)!["blocks"]![0]!["fields"]!.AsArray();

    private Task<HttpResponseMessage> ImportTemplateAsync(JsonObject template) =>
        Admin.PostAsync($"{Base}/templates/import", new StringContent(template.ToJsonString(), Encoding.UTF8, "application/json"));

    [Theory]
    [InlineData("lineTrace")]
    [InlineData("LineTrace")]
    public async Task ImportTemplate_WithLineTrace_Rejected(string relation)
    {
        // 審查 M1：範本匯入端點不能帶進設計器建不出來的明細追溯欄位（大小寫照關係值的解析，不分大小寫，審查 S2）
        var c = await _rig.SetupAsync(lineTrace: true);
        var template = await ExportTemplateAsync(c);
        LineFieldsOf(template, c).Add(JsonNode.Parse($$"""
            { "code": "trace2", "type": "reference", "label": { "zh-TW": "追溯" },
              "config": { "readOnly": true, "relation": "{{relation}}", "refTarget": { "kind": "module", "key": "{{c.SrcLine}}" } } }
            """));
        (await BadRequestAsync(await ImportTemplateAsync(template))).Should().Contain(TemplateLocked);
    }

    [Fact]
    public async Task ImportTemplate_WithLineTrace_MessageFollowsLocale()
    {
        // 審查 T6 建議 10：「範本不支援明細追溯」走訊息表，依 X-Locale 回四語
        var c = await _rig.SetupAsync(lineTrace: true);
        var template = await ExportTemplateAsync(c);
        LineFieldsOf(template, c).Add(JsonNode.Parse($$"""
            { "code": "trace2", "type": "reference", "label": { "zh-TW": "追溯" },
              "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "{{c.SrcLine}}" } } }
            """));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/templates/import")
        {
            Content = new StringContent(template.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Locale", "en-US");
        var body = await BadRequestAsync(await Admin.SendAsync(req));
        body.Should().Contain("Templates do not support line trace").And.Contain(".trace2.config.relation").And.NotContain(TemplateLocked);
    }

    [Fact]
    public async Task ImportTemplate_NullModule_Returns400()
    {
        // 審查 T6 必修 1：前段驗證已報 null 項目時不再走明細追溯檢查（原本列舉 null 模組丟例外變 500）
        var c = await _rig.SetupAsync(lineTrace: true);
        var template = await ExportTemplateAsync(c);
        template["modules"]!.AsArray().Add(null);
        await BadRequestAsync(await ImportTemplateAsync(template));
        var blocks = template["modules"]!.AsArray()[0]!["blocks"]!.AsArray();
        template["modules"]!.AsArray().RemoveAt(template["modules"]!.AsArray().Count - 1);
        blocks.Add(null);
        await BadRequestAsync(await ImportTemplateAsync(template));
    }

    [Fact]
    public async Task ExportTemplate_LineTraceFieldOmittedWithWarning()
    {
        // 範本匯出不帶明細追溯欄位（範本格式表達不了，D-17），記在 warnings；剩下的範本可以再匯入
        var c = await _rig.SetupAsync(lineTrace: true);
        var template = await ExportTemplateAsync(c);
        template.ToJsonString().Should().NotContain("lineTrace");
        template["warnings"]!.AsArray().Select(w => (string?)w).Should().Contain(w => w!.Contains("明細追溯"));
        var imported = await ImportTemplateAsync(template);
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Conversion_CopyToLineTraceField_Rejected()
    {
        // 審查 S1：轉換的複製目的欄位不能是明細追溯（只有轉換的追溯欄位寫得進去，D-17）
        var c = await _rig.SetupAsync(lineTrace: true);
        var other = await _rig.AddLineTraceFieldAsync(c);
        var res = await Admin.PostAsJsonAsync($"{Base}/conversions", new
        {
            key = "cv-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "轉換" },
            sourceModuleKey = c.Src, targetModuleKey = c.Dst, active = true,
            definition = new
            {
                sourceStates = Array.Empty<long>(),
                header = new { sourceFieldId = c.DstFromId, copy = Array.Empty<object>() },
                lines = new
                {
                    sourceModuleKey = c.SrcLine, targetModuleKey = c.DstLine, sourceLineFieldId = c.DstLineFromId,
                    quantity = new { from = c.LineQtyId, to = c.DstQtyId }, copy = new[] { new { from = c.LineTitleId, to = other } }
                }
            }
        });
        var body = await JsonOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.GetRawText());
        body.GetProperty("errors").GetProperty("definition.lines.copy")[0].GetString().Should().Contain("追溯欄位");
    }

    [Fact]
    public async Task Event_SetLineTraceField_Rejected()
    {
        // 審查 S1：自動動作的 set 目的欄位不能是明細追溯（事件目標不能是明細模組，所以追溯欄位放在獨立模組上；來源同型別的明細追溯）
        var c = await _rig.SetupAsync(lineTrace: true);
        var from = await _rig.AddLineTraceFieldAsync(c, c.Src);
        var to = await _rig.AddLineTraceFieldAsync(c, c.Dst);
        var res = await Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "事件" },
            sourceModuleKey = c.Src, active = true,
            definition = new
            {
                trigger = new { on = "create" },
                effects = new[]
                {
                    new
                    {
                        code = "mk", kind = "create", targetModuleKey = c.Dst,
                        set = new object[] { new { to, from = new { side = "header", fieldId = from } } }
                    }
                }
            }
        });
        var body = await JsonOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.GetRawText());
        body.GetProperty("errors").GetProperty("definition.effects[0].set[0].to")[0].GetString().Should().Contain("明細追溯");
    }

    [Fact]
    public async Task LineTrace_SourceOutOfReaderScope_Hidden()
    {
        // 審查 S5(a)：讀者有來源模組權限，但來源單在他的資料範圍外
        var c = await _rig.SetupAsync(lineTrace: true);
        _rig.ScopeSourceToOwn(c, ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0501", 4);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));

        var info = await KeeperReferenceAsync(c, target);
        info.GetProperty("state").GetString().Should().Be("restricted");
        info.GetRawText().Should().NotContain("PO-0501").And.NotContain("六角螺絲");
    }

    [Fact]
    public async Task LineTrace_SourceTitleHidden_Hidden()
    {
        // 審查 S5(b)：來源表頭的標題欄位對讀者隱藏
        var c = await _rig.SetupAsync(lineTrace: true, sourceTitleHiddenGroup: ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0502", 4);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));

        var info = await KeeperReferenceAsync(c, target);
        info.GetProperty("state").GetString().Should().Be("restricted");
        info.GetRawText().Should().NotContain("PO-0502").And.NotContain("六角螺絲");
    }

    [Fact]
    public async Task LineTrace_LineSeqHidden_FallsBackToLineId()
    {
        // 審查 S5(c)：看不到列次欄位時退回列 Id，不洩漏自動編號
        var c = await _rig.SetupAsync(lineTrace: true, lineSeqHiddenGroup: ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0503", 4);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));

        (await KeeperReferenceAsync(c, target)).GetProperty("title").GetString().Should().Be($"PO-0503 #{s.LineId} · 六角螺絲");
        RowOf(await _rig.GetAsync(target), c, 0).GetProperty("references").GetProperty(FromKey(c))
            .GetProperty("title").GetString().Should().Be("PO-0503 #1 · 六角螺絲");
    }

    private async Task<JsonElement> KeeperReferenceAsync(ConversionQuantityRig.Chain c, long target)
    {
        var res = await _rig.Keeper.GetAsync($"{Base}/records/{target}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return RowOf(await JsonOf(res), c, 0).GetProperty("references").GetProperty(FromKey(c));
    }

    [Fact]
    public async Task ListByRefKeys_MultipleKeysAndEmpty()
    {
        // 審查 S5(e)：多鍵（含重複與不存在的鍵）一次查；空集合回空；已刪除的目標明細不算
        var c = await _rig.SetupAsync(lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var a = await _rig.NewSourceAsync(c, "PO-0601", 10);
        var b = await _rig.NewSourceAsync(c, "PO-0602", 10);
        var ta = await _rig.ConvertAsync(a, key, (a.LineId, 4));
        var tb = await _rig.ConvertAsync(b, key, (b.LineId, 5));
        var tb2 = await _rig.ConvertAsync(b, key, (b.LineId, 1));
        await _rig.DeleteRecordAsync(tb2);

        using var scope = _app.Services.CreateScope();
        var records = scope.ServiceProvider.GetRequiredService<IRecordRepository>();
        var rows = await records.ListByRefKeysAsync(c.DstLineFromId, [a.LineId.ToString(), b.LineId.ToString(), a.LineId.ToString(), "999999999"], default);
        rows.Select(r => r.Id).Should().Equal((await _rig.TargetLineIdsAsync(c, ta)).Concat(await _rig.TargetLineIdsAsync(c, tb)).Order());
        (await records.ListByRefKeysAsync(c.DstLineFromId, [], default)).Should().BeEmpty();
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
    public async Task Format12_LineTraceOtherCase_Rejected()
    {
        // 審查 S2：關係值不分大小寫解析（和 ReferenceRelationConverter 一致），"LineTrace" 不能繞過格式 13 閘門
        var json = Package(formatVersion: 12).Replace("\"relation\": \"lineTrace\"", "\"relation\": \"LineTrace\"");
        json.Should().Contain("LineTrace");
        (await BadRequestAsync(await ImportAsync(json))).Should().Contain("formatVersion 13 才支援 lineTrace");
    }

    [Theory]
    [InlineData("\"defaultValue\": 1")]
    [InlineData("\"parentDefaultField\": \"quote.customer\"")]
    [InlineData("\"fill\": { \"mode\": \"onPick\", \"map\": [] }")]
    [InlineData("\"refGuard\": { \"field\": \"quote-line.item\", \"in\": [] }")]
    [InlineData("\"parentFilter\": { \"sourceField\": \"quote.customer\", \"targetField\": \"quote-line.item\" }")]
    public async Task Format13_LineTraceWithValueSetting_Rejected(string setting)
    {
        // 審查 S3：明細追溯欄位不能帶會寫值或限制取值的設定（值只能由轉換寫入）
        var json = Package().Replace("\"relation\": \"lineTrace\",", $"\"relation\": \"lineTrace\", {setting},");
        json.Should().Contain(setting);
        (await BadRequestAsync(await ImportAsync(json))).Should().Contain("lineTrace 欄位不能設定");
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
