using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using T = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTolerance;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 逐列容許比例（s2f 設計 §8，驗收 T-F21～T-F23、T-F26、T-F27a 的欄位部分）：toleranceField、defaultChain 的宣告、驗證、依賴保護、範圍守衛，
/// 帶值求值，與轉換、履約守衛讀逐列比例。
/// </summary>
public class LineToleranceTests : PartnerEventTestKit
{
    private async Task SetupAsync(decimal? conversionPercent = 0, bool withCopy = false)
    {
        await ImportOkAsync(T.OwnerPackage(withCopy: withCopy));
        await ImportOkAsync(T.PartnerPackage(conversionPercent));
        await OpenAsync(T.Owner);
        await OpenAsync(T.Partner);
        await SetIntegrationAsync(T.Partner, T.Integration, true);
        Grant(T.Party, T.Thing, T.Doc, T.Line, T.Out, T.OutLine);
        if (withCopy) Grant("tl-copy", "tl-copy-line");
    }

    private async Task<long> FieldIdAsync(string module, string label) => long.Parse((await FieldsByLabel(Admin, module))[label][2..]);

    private async Task<HttpResponseMessage> AddFieldAsync(string module, string type, object config)
    {
        var block = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        return await Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new
        {
            blockId = block, type, label = new Dictionary<string, string> { ["zh-TW"] = "新欄" }, config,
        });
    }

    private static async Task<string> BadAsync(HttpResponseMessage res)
    {
        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    // ---- Task 11：宣告、驗證、依賴保護、範圍守衛 ----

    [Fact]
    public async Task ToleranceField_NotPercent_400()   // T-F26a 第 1 步
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Line, "decimal", new { scale = 3, toleranceFieldId = await FieldIdAsync(T.Line, "qty") }));
        body.Should().Contain("容許比例欄位必須是同一個模組的百分比欄位");
        var ok = await AddFieldAsync(T.Line, "decimal", new { scale = 3, toleranceFieldId = await FieldIdAsync(T.Line, "pct") });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ToleranceField_OtherModule_400()
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Line, "decimal", new { scale = 3, toleranceFieldId = await FieldIdAsync(T.Party, "pct") }));
        body.Should().Contain("容許比例欄位必須是同一個模組的百分比欄位");
    }

    private static object Link(long refFieldId, long fieldId, bool parent = false) => new { refFieldId, parent, fieldId };

    [Fact]
    public async Task DefaultChain_ParentOnHeaderModule_400()   // T-F26a 第 2 步
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Doc, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Doc, "party"), await FieldIdAsync(T.Party, "pct"), parent: true) } }));
        body.Should().Contain("「$parent」只能用在明細模組");
    }

    [Fact]
    public async Task DefaultChain_TypeMismatch_400()   // T-F26a 第 3 步
    {
        await SetupAsync();
        var body = await BadAsync(await AddFieldAsync(T.Line, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Line, "thing"), await FieldIdAsync(T.Thing, "name")) } }));
        body.Should().Contain("的型別與本欄位不相容");
    }

    [Fact]
    public async Task DefaultChain_RefNotReference_400()
    {
        await SetupAsync();
        var notRef = await BadAsync(await AddFieldAsync(T.Line, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Line, "qty"), await FieldIdAsync(T.Thing, "pct")) } }));
        notRef.Should().Contain("必須是本模組的參照欄位");
        var otherTarget = await BadAsync(await AddFieldAsync(T.Line, "percent",
            new { scale = 2, defaultChain = new[] { Link(await FieldIdAsync(T.Line, "thing"), await FieldIdAsync(T.Party, "pct")) } }));
        otherTarget.Should().Contain("必須屬於參照的目標模組");
        var ok = await AddFieldAsync(T.Line, "percent", new
        {
            scale = 2,
            defaultChain = new[]
            {
                Link(await FieldIdAsync(T.Doc, "party"), await FieldIdAsync(T.Party, "pct"), parent: true),
                Link(await FieldIdAsync(T.Line, "thing"), await FieldIdAsync(T.Thing, "pct")),
            }
        });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    /// <summary>s2g5 fix2 N1：asSystem 只有積木包能宣告；設計器新增欄位帶 asSystem，不論是否唯讀都 400（唯讀規則見 ProductionLotTests.N1N7）。</summary>
    [Fact]
    public async Task DefaultChain_AsSystem_DesignerLocked()
    {
        await SetupAsync();
        var link = new { refFieldId = await FieldIdAsync(T.Line, "thing"), parent = false, fieldId = await FieldIdAsync(T.Thing, "pct"), asSystem = true };
        (await BadAsync(await AddFieldAsync(T.Line, "percent", new { scale = 2, defaultChain = new[] { link } })))
            .Should().Contain("這個設定由積木包宣告，設計器不能修改");
        (await BadAsync(await AddFieldAsync(T.Line, "percent", new { scale = 2, readOnly = true, defaultChain = new[] { link } })))
            .Should().Contain("這個設定由積木包宣告，設計器不能修改");
        var plain = await AddFieldAsync(T.Line, "percent", new { scale = 2, readOnly = true, defaultChain = new[] { link with { asSystem = false } } });
        plain.StatusCode.Should().Be(HttpStatusCode.Created, await plain.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DisableOrDelete_ReferencedField_Blocked()   // T-F26a 第 4 步
    {
        await SetupAsync();
        foreach (var (module, label) in new[] { (T.Line, "pct"), (T.Party, "pct"), (T.Thing, "pct"), (T.Line, "thing") })
        {
            var res = await Admin.PutAsJsonAsync($"{Base}/fields/{await FieldIdAsync(module, label)}/status", new { status = "Inactive" });
            (await BadAsync(res)).Should().Contain("容許比例設定引用", $"{module}.{label}");
        }
        (await Admin.GetStringAsync($"{Base}/fields/{await FieldIdAsync(T.Line, "pct")}/delete-check")).Should().Contain("toleranceField");
        (await Admin.GetStringAsync($"{Base}/fields/{await FieldIdAsync(T.Party, "pct")}/delete-check")).Should().Contain("defaultChain");
    }

    [Fact]
    public async Task Format17_WithToleranceField_Rejected()   // T-F27a
    {
        var json = AppTestPackagesTraceTotal.Swap(T.OwnerPackage(formatVersion: 17),
            """, "defaultChain": [ { "ref": "$parent.party", "field": "party.pct" }, { "ref": "thing", "field": "thing.pct" } ]""", "");
        (await RejectedAsync(json)).Should().Contain("formatVersion 18 才支援 config.toleranceField");
    }

    [Fact]
    public async Task Format17_WithDefaultChain_Rejected()   // T-F27a
    {
        var json = AppTestPackagesTraceTotal.Swap(T.OwnerPackage(formatVersion: 17), """, "toleranceField": "pct" """.TrimEnd(), "");
        (await RejectedAsync(json)).Should().Contain("formatVersion 18 才支援 config.defaultChain");
    }

    private async Task<HttpResponseMessage> PostAsync(string module, Dictionary<string, object?> byLabel, string? child = null,
        Dictionary<string, object?>? line = null)
    {
        var f = await FieldsByLabel(Admin, module);
        var body = new Dictionary<string, object?> { ["values"] = byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value) };
        if (child is not null && line is not null)
        {
            var cf = await FieldsByLabel(Admin, child);
            body["details"] = new Dictionary<string, object[]> { [child] = [new { values = line.ToDictionary(kv => cf[kv.Key], kv => kv.Value) }] };
        }
        return await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", body);
    }

    [Fact]
    public async Task TolerancePercent_OutOfRange_400()
    {
        await SetupAsync();
        (await BadAsync(await PostAsync(T.Doc, new() { ["no"] = "D-1" }, T.Line, new() { ["qty"] = 10, ["pct"] = 100.5m })))
            .Should().Contain("必須介於 0 到 100，小數最多兩位");
        (await BadAsync(await PostAsync(T.Party, new() { ["name"] = "甲", ["pct"] = -1 }))).Should().Contain("必須介於 0 到 100");
        (await PostAsync(T.Doc, new() { ["no"] = "D-2" }, T.Line, new() { ["qty"] = 10, ["pct"] = 5.555m })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        foreach (var ok in new[] { 100m, 0m, 5.25m })
        {
            var res = await PostAsync(T.Doc, new() { ["no"] = $"D-{ok}" }, T.Line, new() { ["qty"] = 10, ["pct"] = ok });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        }
        (await PostAsync(T.Thing, new() { ["name"] = "乙", ["pct"] = 100 })).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Package_RoundTrip_KeepsToleranceAndChain()
    {
        await SetupAsync();
        var exported = JsonNode.Parse(await Admin.GetStringAsync($"{Apps}/{T.Owner}/export"))!;
        var package = exported["package"] ?? exported;
        var line = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "line")!;
        var fields = line["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).ToDictionary(f => (string)f!["code"]!, f => f!);
        ((string?)fields["qty"]["config"]!["toleranceField"]).Should().Be("pct");
        var chain = fields["pct"]["config"]!["defaultChain"]!.AsArray();
        chain.Select(c => ((string?)c!["ref"], (string?)c!["field"])).Should().Equal(("$parent.party", "party.pct"), ("thing", "thing.pct"));
    }

    // ---- Task 12：defaultChain 求值（T-F21a～c） ----

    private async Task<long> PartyAsync(decimal? pct, string name = "甲") =>
        await CreateAsync(T.Party, new() { ["name"] = name, ["pct"] = pct });

    private async Task<long> ThingAsync(decimal? pct, string name = "品") =>
        await CreateAsync(T.Thing, new() { ["name"] = name, ["pct"] = pct });

    /// <summary>單據一張；每列（物品、數量、手填比例或不填）。回（表頭 Id、列 Id 依建立順序）。</summary>
    private async Task<(long Id, List<long> Lines)> DocAsync(long? party, params (long Thing, decimal Qty)[] lines)
    {
        var header = new Dictionary<string, object?> { ["no"] = $"D-{Guid.NewGuid():N}"[..10] };
        if (party is { } p) header["party"] = p;
        var rows = lines.Select(l => new Dictionary<string, object?> { ["thing"] = l.Thing, ["qty"] = l.Qty }).ToList();
        var id = await CreateAsync(T.Doc, header, new() { [T.Line] = rows });
        var ids = (await RecordAsync(id)).GetProperty("details").GetProperty(T.Line).EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).ToList();
        return (id, ids);
    }

    private async Task<decimal?> LinePctAsync(long lineId)
    {
        var key = await KeyAsync(T.Line, "pct");
        var values = Rows(T.Line).Single(r => r.Id == lineId).Values;
        return values.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    /// <summary>改單據：表頭值（依標籤）與一列明細的值（依標籤）。</summary>
    private async Task<HttpResponseMessage> EditDocAsync(long docId, Dictionary<string, object?> header, long? lineId = null,
        Dictionary<string, object?>? line = null, HttpClient? as_ = null)
    {
        var record = await RecordAsync(docId);
        var hf = await FieldsByLabel(Admin, T.Doc);
        var body = new Dictionary<string, object?>
        {
            ["values"] = header.ToDictionary(kv => hf[kv.Key], kv => kv.Value),
            ["rowVersion"] = record.GetProperty("rowVersion").GetString(),
        };
        if (lineId is { } lid && line is not null)
        {
            var lf = await FieldsByLabel(Admin, T.Line);
            var rv = record.GetProperty("details").GetProperty(T.Line).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == lid)
                .GetProperty("rowVersion").GetString();
            body["details"] = new Dictionary<string, object[]>
            {
                [T.Line] = [new { id = lid, rowVersion = rv, values = line.ToDictionary(kv => lf[kv.Key], kv => kv.Value) }],
            };
        }
        return await (as_ ?? Admin).PutAsJsonAsync($"{Base}/records/{docId}", body);
    }

    private static async Task OkAsync(HttpResponseMessage res) =>
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

    [Fact]
    public async Task NewLine_PartyFive_ThingTen_TakesFive()   // T-F21a 步驟 1
    {
        await SetupAsync();
        var (_, lines) = await DocAsync(await PartyAsync(5), (await ThingAsync(10), 10));
        (await LinePctAsync(lines[0])).Should().Be(5);
    }

    [Fact]
    public async Task NewLine_PartyEmpty_TakesThingTen()   // T-F21a 步驟 2
    {
        await SetupAsync();
        var thing = await ThingAsync(10);
        var (_, lines) = await DocAsync(await PartyAsync(null), (thing, 10));
        (await LinePctAsync(lines[0])).Should().Be(10);
        var (_, noParty) = await DocAsync(null, (thing, 10));
        (await LinePctAsync(noParty[0])).Should().Be(10);
    }

    [Fact]
    public async Task NewLine_BothEmpty_Blank()   // T-F21a 步驟 3（上限用轉換比例在 Task 13 的 LineBlank_ConversionTen_Convert110_Ok 驗）
    {
        await SetupAsync();
        var (_, lines) = await DocAsync(await PartyAsync(null), (await ThingAsync(null), 10));
        (await LinePctAsync(lines[0])).Should().BeNull();
    }

    [Fact]
    public async Task ChangeThing_Reevaluates()   // T-F21b 步驟 1
    {
        await SetupAsync();
        var (doc, lines) = await DocAsync(null, (await ThingAsync(10, "甲品"), 10));
        await OkAsync(await EditDocAsync(doc, new(), lines[0], new() { ["thing"] = await ThingAsync(3, "乙品") }));
        (await LinePctAsync(lines[0])).Should().Be(3);
    }

    [Fact]
    public async Task ChangeThing_WithManualPctSameRequest_KeepsManual()   // T-F21b 步驟 2
    {
        await SetupAsync();
        var (doc, lines) = await DocAsync(null, (await ThingAsync(10, "甲品"), 10));
        await OkAsync(await EditDocAsync(doc, new(), lines[0], new() { ["thing"] = await ThingAsync(3, "乙品"), ["pct"] = 7 }));
        (await LinePctAsync(lines[0])).Should().Be(7);
    }

    [Fact]
    public async Task ChangeParty_AllLinesReevaluated()   // T-F21c 步驟 1
    {
        await SetupAsync();
        var thing = await ThingAsync(10);
        var (doc, lines) = await DocAsync(await PartyAsync(5, "甲"), (thing, 10), (thing, 20));
        lines.Should().HaveCount(2);
        await OkAsync(await EditDocAsync(doc, new() { ["party"] = await PartyAsync(8, "乙") }));
        foreach (var line in lines) (await LinePctAsync(line)).Should().Be(8);
        await OkAsync(await EditDocAsync(doc, new() { ["party"] = await PartyAsync(null, "丙") }));
        foreach (var line in lines) (await LinePctAsync(line)).Should().Be(10, "客戶沒有比例時退回品項");
    }

    [Fact]
    public async Task ChangeMaster_ExistingLinesUnchanged()   // T-F21c 步驟 2
    {
        await SetupAsync();
        var party = await PartyAsync(5);
        var thing = await ThingAsync(10);
        var (doc, lines) = await DocAsync(party, (thing, 10));
        await OkAsync(await UpdateAsync(party, new() { ["pct"] = 9 }, T.Party));
        await OkAsync(await UpdateAsync(thing, new() { ["pct"] = 2 }, T.Thing));
        await OkAsync(await EditDocAsync(doc, new() { ["note"] = "改備註" }));
        (await LinePctAsync(lines[0])).Should().Be(5);
    }

    [Fact]
    public async Task ConvertedLine_EvaluatedOnCreate()   // §8.1「含轉換建出的列」
    {
        await SetupAsync(withCopy: true);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(4), 10));
        var res = await Admin.PostAsJsonAsync($"{Base}/records/{doc}/conversions/tl-doc-to-copy/convert",
            new { lines = new[] { new { sourceLineId = lines[0], quantity = 10 } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var key = await KeyAsync("tl-copy-line", "pct");
        Rows("tl-copy-line").Single().Values.GetProperty(key).GetDecimal().Should().Be(4);
    }

    [Fact]
    public async Task NoReadOnParty_TreatedEmpty()   // §8.1：看不到來源當成空值
    {
        await SetupAsync();
        var party = await PartyAsync(5);
        var thing = await ThingAsync(10);
        var (doc, _) = await DocAsync(party, (thing, 10));
        Db(db =>
        {
            var code = db.Set<DynamicModules.Domain.Entities.Dynamic.Module>().Single(m => m.Key == T.Party).ProgramCode;
            db.Set<DynamicModules.Domain.Entities.Dynamic.GroupProgramPrivilege>().RemoveRange(
                db.Set<DynamicModules.Domain.Entities.Dynamic.GroupProgramPrivilege>().Where(x => x.ProgramCode == code));
            return 0;
        });
        var sales = App.AsUser("sales01");
        var record = await RecordAsync(doc);
        var lf = await FieldsByLabel(Admin, T.Line);
        var res = await sales.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [T.Line] = [new { values = new Dictionary<string, object> { [lf["thing"]] = thing, [lf["qty"]] = 5 } }] },
        });
        await OkAsync(res);
        var added = Rows(T.Line).Max(r => r.Id);
        (await LinePctAsync(added)).Should().Be(10);
    }

    /// <summary>修正輪 1：來源記錄在操作者的讀取範圍外（Own、他人擁有）當成空值；自己擁有的照常帶入。</summary>
    [Theory]
    [InlineData("admin", null)]
    [InlineData("sales01", 10)]
    public async Task OwnScopeOnThing_OthersRecordTreatedEmpty(string thingOwner, int? expected)
    {
        await SetupAsync();
        var thing = await ThingAsync(10);
        var (doc, lines) = await DocAsync(await PartyAsync(null, "甲"), (thing, 10));
        Db(db =>
        {
            db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == thing).OwnerUserId = thingOwner;
            var moduleId = db.Set<DynamicModules.Domain.Entities.Dynamic.Module>().Single(m => m.Key == T.Thing).Id;
            foreach (var g in db.Set<DynamicModules.Domain.Entities.Dynamic.PermissionGroup>().Select(g => g.Id).ToList())
                db.Set<DynamicModules.Domain.Entities.Dynamic.ModuleDataScope>().Add(new() { ModuleId = moduleId, GroupId = g, Scope = DynamicModules.Domain.Entities.Dynamic.DataScope.Own });
            return 0;
        });
        // 業務改表頭客戶（新客戶沒有比例）→ 退回列上既有品項的比例
        await OkAsync(await EditDocAsync(doc, new() { ["party"] = await PartyAsync(null, "乙") }, as_: App.AsUser("sales01")));
        (await LinePctAsync(lines[0])).Should().Be(expected);
    }

    // ---- Task 13：有效容許比例與前後比例守衛（T-F10、T-F22a、T-F22b、T-F23、T-F26b） ----

    private async Task<HttpResponseMessage> ConvertAsync(long doc, long line, decimal qty) =>
        await Admin.PostAsJsonAsync($"{Base}/records/{doc}/conversions/{T.Conversion}/convert",
            new { lines = new[] { new { sourceLineId = line, quantity = qty } } });

    /// <summary>轉出並過帳，回出單 Id。</summary>
    private async Task<long> ShipAsync(long doc, long line, decimal qty)
    {
        var res = await ConvertAsync(doc, line, qty);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        await OkAsync(await SetStatusAsync(T.Out, id, "已過帳"));
        return id;
    }

    private async Task<decimal?> LineNumberAsync(long lineId, string label)
    {
        var key = await KeyAsync(T.Line, label);
        var values = Rows(T.Line).Single(r => r.Id == lineId).Values;
        return values.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    private static async Task RejectedAsync(HttpResponseMessage res, HttpStatusCode code = HttpStatusCode.Conflict) =>
        res.StatusCode.Should().Be(code, await res.Content.ReadAsStringAsync());

    [Fact]
    public async Task LinePct5_ConversionZero_Convert105_ThenOneMore409()   // T-F22a（平台版）
    {
        await SetupAsync(0);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(5), 100));
        await ShipAsync(doc, lines[0], 105);
        (await LineNumberAsync(lines[0], "done")).Should().Be(105);
        (await ConvertAsync(doc, lines[0], 1)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LineBlank_ConversionTen_Convert110_Ok()   // T-F22b
    {
        await SetupAsync(10);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(null), 100));
        (await LinePctAsync(lines[0])).Should().BeNull();
        await ShipAsync(doc, lines[0], 110);
        (await ConvertAsync(doc, lines[0], 1)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Done105_Pct5_LowerTo3_Blocked_RaiseTo8_Ok()   // T-F23
    {
        await SetupAsync(0);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(5), 100));
        await ShipAsync(doc, lines[0], 105);
        await RejectedAsync(await EditDocAsync(doc, new(), lines[0], new() { ["pct"] = 3 }));
        (await LinePctAsync(lines[0])).Should().Be(5);
        await OkAsync(await EditDocAsync(doc, new(), lines[0], new() { ["pct"] = 8 }));
        (await LinePctAsync(lines[0])).Should().Be(8);
    }

    [Fact]
    public async Task Done10_Pct5_Qty9_6_Ok_9_5_409()   // T-F10 第 1、2 步
    {
        await SetupAsync(0);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(5), 10));
        await ShipAsync(doc, lines[0], 10);
        await OkAsync(await EditDocAsync(doc, new(), lines[0], new() { ["qty"] = 9.6m }));
        await RejectedAsync(await EditDocAsync(doc, new(), lines[0], new() { ["qty"] = 9.5m }));
        (await LineNumberAsync(lines[0], "qty")).Should().Be(9.6m);
    }

    [Fact]
    public async Task ManualDone_NoConversion_LinePct5_105Ok_106Blocked()   // T-F26b（平台版：手記履約、沒有轉換）
    {
        await SetupAsync(0);
        await SetIntegrationAsync(T.Partner, T.Integration, false);   // 沒有夥伴的出單：履約只靠手記
        var (doc, lines) = await DocAsync(null, (await ThingAsync(5), 100));
        await OkAsync(await EditDocAsync(doc, new(), lines[0], new() { ["done"] = 105 }));
        (await LineNumberAsync(lines[0], "done")).Should().Be(105);
        await RejectedAsync(await EditDocAsync(doc, new(), lines[0], new() { ["done"] = 106 }));
    }

    [Fact]
    public async Task OverBefore_NotWorse_Allowed()   // 政策調嚴不溯及既有資料
    {
        await SetupAsync(0);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(5), 100));
        await ShipAsync(doc, lines[0], 105);
        // 模擬舊資料：比例直接改成 0（不經守衛），已轉 105 超過上限 100
        var pctKey = await KeyAsync(T.Line, "pct");
        Db(db =>
        {
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == lines[0]);
            var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
            values[pctKey] = 0;
            row.ValuesJson = values.ToJsonString();
            return 0;
        });
        await OkAsync(await EditDocAsync(doc, new(), lines[0], new() { ["note"] = "只改備註" }));
        await OkAsync(await EditDocAsync(doc, new() { ["note"] = "表頭備註" }));
    }

    [Fact]
    public async Task Availability_PerLineTolerance()
    {
        await SetupAsync(0);
        var (doc, lines) = await DocAsync(null, (await ThingAsync(5), 100), (await ThingAsync(null, "空品"), 50));
        var list = (await JsonOf(await Admin.GetAsync($"{Base}/records/{doc}/conversions"))).EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == T.Conversion).GetProperty("lines").EnumerateArray()
            .ToDictionary(l => l.GetProperty("lineId").GetInt64());
        list[lines[0]].GetProperty("tolerancePercent").GetDecimal().Should().Be(5);
        list[lines[0]].GetProperty("maxQuantity").GetDecimal().Should().Be(105);
        list[lines[1]].GetProperty("tolerancePercent").GetDecimal().Should().Be(0);
        list[lines[1]].GetProperty("maxQuantity").GetDecimal().Should().Be(50);
    }

    [Fact]
    public async Task Schema_ToleranceFallbackPercent()
    {
        await SetupAsync(10);
        var schema = await JsonOf(await Admin.GetAsync($"{Base}/modules/{T.Doc}/schema"));
        var pctKey = await KeyAsync(T.Line, "pct");
        var fields = schema.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("moduleKey").GetString() == T.Line)
            .GetProperty("fields").EnumerateArray().ToList();
        fields.Single(f => f.GetProperty("key").GetString() == pctKey).GetProperty("toleranceFallbackPercent").GetDecimal().Should().Be(10);
        var noteKey = await KeyAsync(T.Line, "note");
        fields.Single(f => f.GetProperty("key").GetString() == noteKey).TryGetProperty("toleranceFallbackPercent", out _)
            .Should().BeFalse();
    }
}
