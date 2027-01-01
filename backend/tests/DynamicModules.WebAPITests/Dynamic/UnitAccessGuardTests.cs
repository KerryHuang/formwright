using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1 修正輪 A2～A4：權限不足的使用者不能經查表、候選、位數訊息改寫或探查資料。甲 0 位、乙 3 位。</summary>
[Trait("Category", "Postgres")]
public class UnitAccessGuardTests : PartnerEventTestKit
{
    private long _a, _b, _x;
    private HttpClient Sales => App.AsUser("sales01");

    private async Task SetupAsync()
    {
        await L.ImportBothAsync(Admin);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a, ["price"] = 10 },
            new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 24, ["active"] = true }] });
    }

    private async Task<Dictionary<string, object?>> ValuesAsync(string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, module);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value);
    }

    private async Task<object> DocBodyAsync(Dictionary<string, object?> line) => new
    {
        values = await ValuesAsync(L.Doc, new() { ["no"] = "D1" }),
        details = new Dictionary<string, object> { [L.Line] = new[] { new { values = await ValuesAsync(L.Line, line) } } }
    };

    private async Task<long> NewDocAsync(HttpClient client, Dictionary<string, object?> line)
    {
        var res = await client.PostAsJsonAsync($"{Base}/modules/{L.Doc}/records", await DocBodyAsync(line));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> SaveLineAsync(HttpClient client, long id, Dictionary<string, object?> line, params string[] manual)
    {
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        return await client.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.Line, line), manualKeys = manual } }
            }
        });
    }

    private async Task ReadOnlyForSalesAsync(string module, string field)
    {
        var fieldKey = await KeyAsync(module, field);
        Db(db =>
        {
            var id = db.Set<Field>().Single(f => f.Key == fieldKey).Id;
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales");
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = id, Access = FieldAccess.ReadOnly });
            return db.SaveForTests();
        });
    }

    private async Task<string> LineNumberAsync(string field) =>
        Rows(L.Line).Last().Values.GetProperty(await KeyAsync(L.Line, field)).ToString();

    [Fact]
    public async Task A2_ForgedReadOnlyUnit_Update_KeepsStoredFactorAndPrice()
    {
        await SetupAsync();
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        await ReadOnlyForSalesAsync(L.Line, "measure");
        var res = await SaveLineAsync(Sales, id, new() { ["measure"] = _b, ["qty"] = 2 });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await LineNumberAsync("measure")).Should().Be(_a.ToString());
        decimal.Parse(await LineNumberAsync("factor")).Should().Be(1);
        decimal.Parse(await LineNumberAsync("price")).Should().Be(10);
    }

    [Fact]
    public async Task A2_ForgedReadOnlyUnit_CreateAndPreview_UsesServerDefault()
    {
        await SetupAsync();
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        await ReadOnlyForSalesAsync(L.Line, "measure");
        var preview = await Sales.PostAsJsonAsync($"{Base}/modules/{L.Line}/rows/preview",
            new { values = await ValuesAsync(L.Line, new() { ["thing"] = _x, ["measure"] = _b }), header = new Dictionary<string, object>() });
        var previewBody = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, previewBody);
        var factorKey = await KeyAsync(L.Line, "factor");
        var values = JsonDocument.Parse(previewBody).RootElement.GetProperty("patch");
        values.TryGetProperty(factorKey, out var factor).Should().BeTrue(previewBody);
        factor.ValueKind.Should().Be(JsonValueKind.Number, previewBody);
        factor.GetDecimal().Should().Be(1, previewBody);
        await NewDocAsync(Sales, new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1 });
        // 唯讀欄位的偽造值（乙、換算 24）不得影響換算率
        decimal.Parse(await LineNumberAsync("factor")).Should().Be(1);
    }

    /// <summary>不可寫的單價列進 manualKeys（又沒送值）不能擋掉換品項時的帶價（N1）。</summary>
    [Fact]
    public async Task N1_ForgedManualKeys_OnReadOnlyPrice_StillFilled()
    {
        await SetupAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        await ReadOnlyForSalesAsync(L.Line, "price");
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        var price = await KeyAsync(L.Line, "price");
        var values = await ValuesAsync(L.Line, new() { ["thing"] = y });

        var preview = await Sales.PostAsJsonAsync($"{Base}/modules/{L.Line}/rows/preview", new
        {
            values, previous = row.GetProperty("values"), headerValues = new Dictionary<string, object>(),
            recordId = row.GetProperty("id").GetInt64(), manualKeys = new[] { price }
        });
        var previewBody = await preview.Content.ReadAsStringAsync();
        preview.StatusCode.Should().Be(HttpStatusCode.OK, previewBody);
        var patch = JsonDocument.Parse(previewBody).RootElement.GetProperty("patch");
        patch.TryGetProperty(price, out var shown).Should().BeTrue(previewBody);
        shown.GetDecimal().Should().Be(20, previewBody);

        var res = await Sales.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values, manualKeys = new[] { price } } }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        decimal.Parse(await LineNumberAsync("price")).Should().Be(20);
    }

    [Fact]
    public async Task A3_LookupCandidates_UnreadableParent_Empty()
    {
        await SetupAsync();
        Grant(L.Doc, L.Line, L.Measure);
        var key = await KeyAsync(L.Line, "measure");
        var res = await Sales.GetAsync($"{Base}/modules/{L.Measure}/records/light?sourceModule={L.Line}&sourceField={key}&parentValue={_x}");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("甲").And.NotContain("乙");
    }

    /// <summary>
    /// 候選模式：值沒改、查表條件改了而重驗時（新參照值驗證不會先擋），讀不到目標模組、或那筆記錄在資料範圍外的人
    /// 看不到它的標題（#277 M1）。
    /// </summary>
    [Theory]
    [InlineData("allVisible", true)]
    [InlineData("noRead", false)]
    [InlineData("outOfScope", false)]
    public async Task LookupNotCandidate_TitleOnlyWhenReadable(string access, bool showsTitle)
    {
        await SetupAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt);
        if (access != "noRead") Grant(L.Measure);
        if (access == "outOfScope")
            Db(db =>
            {
                var moduleId = db.Set<Module>().Single(m => m.Key == L.Measure).Id;
                foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                    db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = group.Id, Scope = DataScope.Own });
                return 0;
            });

        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        // 單位當成手填的值保留原值（帶值鏈不重算），查表條件（品項）改了才會重驗它
        var res = await Sales.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.Line, new() { ["thing"] = y, ["measure"] = _b }),
                    manualKeys = new[] { await KeyAsync(L.Line, "measure") } } }
            }
        });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("可選的範圍內");
        if (showsTitle) body.Should().Contain("乙");
        else body.Should().NotContain("乙");
    }

    /// <summary>
    /// 第二輪 M2：候選驗證照真實值擋，錯誤只說讀者看得到的。看不到本筆欄位：不帶欄位鍵、名稱、標題與 id；看得到欄位但看不到目標：不帶標題與 id。
    /// 明細列（查表條件改了重驗隱藏的單位）與表頭（明細列改了重驗隱藏的銷售單位）各一條路徑。
    /// </summary>
    [Theory]
    [InlineData("line", "fieldHidden")]
    [InlineData("line", "fieldHiddenNoRead")]
    [InlineData("line", "noRead")]
    [InlineData("line", "outOfScope")]
    [InlineData("line", "titleHidden")]
    [InlineData("line", "visible")]
    [InlineData("header", "fieldHidden")]
    [InlineData("header", "fieldHiddenNoRead")]
    [InlineData("header", "noRead")]
    [InlineData("header", "outOfScope")]
    [InlineData("header", "titleHidden")]
    [InlineData("header", "visible")]
    public async Task U4R2_LookupNotCandidate_says_only_what_the_reader_sees(string path, string access)
    {
        await SetupAsync();
        var (module, label) = path == "line" ? (L.Line, "measure") : (L.Thing, "sellMeasure");
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt);
        if (access is not ("noRead" or "fieldHiddenNoRead")) Grant(L.Measure);
        if (access == "outOfScope")
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(App, L.Measure, group);
        var key = await KeyAsync(module, label);

        HttpResponseMessage res;
        if (path == "line")
        {
            var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
            var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1 });
            // 看不到的單位改品項時會照預設鏈重帶；拿掉預設鏈，才會留著不在候選裡的舊值
            if (access.StartsWith("fieldHidden"))
                VisibilityTestKit.Db(App, db =>
                {
                    var fieldId = long.Parse(key[2..]);
                    var field = db.Set<Field>().Single(f => f.Id == fieldId);
                    field.Config = field.Config with { DefaultChain = null };
                });
            await HideAsync();
            var record = await RecordAsync(id);
            var row = record.GetProperty("details").GetProperty(L.Line)[0];
            res = await Sales.PutAsJsonAsync($"{Base}/records/{id}", new
            {
                values = new Dictionary<string, object?>(), rowVersion = record.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object>
                {
                    [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                        values = await ValuesAsync(L.Line, access.StartsWith("fieldHidden") ? new() { ["thing"] = y } : new() { ["thing"] = y, ["measure"] = _b }),
                        manualKeys = new[] { key } } }
                }
            });
        }
        else
        {
            VisibilityTestKit.SetValue(App, _x, key, _b);
            await HideAsync();
            var record = await RecordAsync(_x);
            var row = record.GetProperty("details").GetProperty(L.ThingAlt)[0];
            res = await Sales.PutAsJsonAsync($"{Base}/records/{_x}", new
            {
                values = new Dictionary<string, object?>(), rowVersion = record.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object>
                {
                    [L.ThingAlt] = new[] { new Dictionary<string, object?> { ["id"] = row.GetProperty("id").GetInt64(), ["rowVersion"] = row.GetProperty("rowVersion").GetString(),
                        ["_delete"] = true, ["values"] = new Dictionary<string, object?>() } }
                }
            });
        }

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var errors = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject().ToList();
        errors.Should().ContainSingle(body);
        var message = errors[0].Value[0].GetString()!;
        if (access.StartsWith("fieldHidden"))
        {
            errors[0].Name.Should().EndWith("_record").And.NotContain(key);
            message.Should().Be("有欄位和本單目前的資料不符，無法存檔，請聯絡系統管理員");
            return;
        }
        errors[0].Name.Should().EndWith(key);
        message.Should().Be(access == "visible" ? $"「乙」不在 {label} 可選的範圍內" : $"目前的值不在 {label} 可選的範圍內");

        async Task HideAsync()
        {
            if (access.StartsWith("fieldHidden")) VisibilityTestKit.HideField(App, long.Parse(key[2..]), "sales");
            if (access == "titleHidden") VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(L.Measure, "name"))[2..]), "sales");
        }
    }

    /// <summary>
    /// 同一條規則套在位數檢查：own＝同一筆的位數來源變小、要重驗看不到的數量；source＝位數來源是看不到的表頭欄位；child＝表頭位數變小、超過的是看不到的明細欄位。
    /// 照樣擋，但看不到的欄位不帶鍵、名稱與位數。
    /// </summary>
    [Theory]
    [InlineData("own", false)]
    [InlineData("own", true)]
    [InlineData("source", false)]
    [InlineData("source", true)]
    [InlineData("child", false)]
    [InlineData("child", true)]
    public async Task U4R2_Scale_errors_name_only_visible_fields(string kase, bool hide)
    {
        const string Generic = "有欄位和本單目前的資料不符，無法存檔，請聯絡系統管理員";
        await SetupAsync();
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure, L.Log);
        var (module, label) = kase switch { "own" => (L.Log, "qty2"), "source" => (L.Doc, "places"), _ => (L.Line, "price2") };
        var key = await KeyAsync(module, label);
        HttpResponseMessage res;
        if (kase == "own")
        {
            var log = await CreateAsync(L.Log, new() { ["docNo"] = "甲", ["places2"] = 2, ["qty2"] = 1.25m });
            Hide();
            res = await SaveHeaderAsync(log, L.Log, new() { ["places2"] = 0 });
        }
        else
        {
            var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
            VisibilityTestKit.SetValue(App, id, await KeyAsync(L.Doc, "places"), kase == "source" ? 0 : 2);
            if (kase == "child") VisibilityTestKit.SetValue(App, Rows(L.Line).Last().Id, key, 1.25m);
            Hide();
            res = kase == "source" ? await SaveLineAsync(Sales, id, new() { ["price2"] = 1.5m }) : await SaveHeaderAsync(id, L.Doc, new() { ["places"] = 0 });
        }
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        if (hide) body.Should().NotContain(key).And.NotContain(label);
        switch (kase, hide)
        {
            case ("own", true): body.Should().Contain(Generic).And.NotContain("小數"); break;
            case ("source", true): body.Should().Contain("小數最多 0 位").And.NotContain("設定"); break;
            case ("child", true): body.Should().Contain("已有明細超過 0 位小數").And.Contain(await KeyAsync(L.Doc, "places")); break;
            case ("source", false): body.Should().Contain("小數最多 0 位（依「places」的設定）"); break;
            case ("child", false): body.Should().Contain("已有明細的「price2」超過 0 位小數"); break;
            default: body.Should().Contain(key).And.Contain("小數最多 0 位"); break;
        }

        void Hide()
        {
            if (hide) VisibilityTestKit.HideField(App, long.Parse(key[2..]), "sales");
        }
        async Task<HttpResponseMessage> SaveHeaderAsync(long id, string of, Dictionary<string, object?> values) => await Sales.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            rowVersion = (await RecordAsync(id)).GetProperty("rowVersion").GetString(), values = await ValuesAsync(of, values)
        });
    }

    /// <summary>
    /// 位數經參照取得時，訊息附的來源標題要沿途都看得到：每一層參照欄位、中繼的記錄（讀取權、資料範圍）與終點的標題。
    /// 數量（qty）經單位一層；基準數量（baseQty）經品項、再經品項的基準單位兩層。看不到只說位數，位數照算。
    /// </summary>
    [Theory]
    [InlineData("none", true, true)]
    [InlineData("line.measure", false, true)]
    [InlineData("line.thing", true, false)]
    [InlineData("thing.baseMeasure", true, false)]
    [InlineData("thing scope", true, false)]
    [InlineData("thing module", true, false)]
    [InlineData("measure.name", false, false)]
    [InlineData("measure scope", false, false)]
    public async Task U4R3_Scale_source_title_needs_every_step_of_the_way_visible(string hide, bool direct, bool nested)
    {
        await SetupAsync();
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.ThingAlt, L.Measure);
        if (hide != "thing module") Grant(L.Thing);
        var (module, rest) = hide switch { "line.measure" or "line.thing" => (L.Line, hide[5..]), "thing.baseMeasure" => (L.Thing, "baseMeasure"), "measure.name" => (L.Measure, "name"), _ => ("", "") };
        if (module != "") VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(module, rest))[2..]), "sales");
        if (hide.EndsWith(" scope"))
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(App, hide == "thing scope" ? L.Thing : L.Measure, group);

        var res = await SaveLineAsync(Sales, id, new() { ["qty"] = 1.5m });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var errors = JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject().ToDictionary(e => e.Name, e => e.Value[0].GetString());
        const string Named = "小數最多 0 位（依「甲」的設定）", Plain = "小數最多 0 位";
        errors[$"details.{L.Line}[0].{await KeyAsync(L.Line, "qty")}"].Should().Be(direct ? Named : Plain);
        errors[$"details.{L.Line}[0].{await KeyAsync(L.Line, "baseQty")}"].Should().Be(nested ? Named : Plain);
    }

    /// <summary>同上，第一層參照在表頭（$parent.參照）：表頭那個欄位看不到就不附標題。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("header")]
    [InlineData("name")]
    public async Task U4R3_Scale_source_through_the_header_needs_the_header_reference_visible(string hide)
    {
        await SetupAsync();
        var head = await AddField(Admin, L.Doc, "reference", new { refTarget = new { kind = "module", key = L.Measure } });
        var (places, price) = (long.Parse((await KeyAsync(L.Measure, "places"))[2..]), long.Parse((await KeyAsync(L.Line, "price2"))[2..]));
        VisibilityTestKit.Db(App, db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == price);
            field.Config = field.Config with { ScaleFrom = new ScaleFromConfig(places, true, [head.Id], false) };
        });
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        VisibilityTestKit.SetValue(App, id, head.Key, _a);
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        if (hide == "header") VisibilityTestKit.HideField(App, head.Id, "sales");
        if (hide == "name") VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(L.Measure, "name"))[2..]), "sales");

        var res = await SaveLineAsync(Sales, id, new() { ["price2"] = 1.5m });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty($"details.{L.Line}[0].f_{price}")[0].GetString()
            .Should().Be(hide == "none" ? "小數最多 0 位（依「甲」的設定）" : "小數最多 0 位");
    }

    /// <summary>
    /// 候選錯誤的標題：目標是明細時和參照標題同一個判準，要有明細模組自己的讀取權與範圍，只看得到它的表頭不夠。
    /// 把單位主檔改接成「費率」的明細來驗。
    /// </summary>
    [Theory]
    [InlineData("full")]
    [InlineData("noRead")]
    [InlineData("ownScope")]
    public async Task U4R3_Candidate_error_names_a_line_only_with_its_own_grant(string own)
    {
        await SetupAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1 });
        var rate = await CreateAsync(L.Rate, new() { ["note"] = "費率一" });
        var parent = await KeyAsync(L.Measure, "parentMeasure");
        VisibilityTestKit.Db(App, db =>
        {
            var fieldId = long.Parse(parent[2..]);
            var field = db.Set<Field>().Single(f => f.Id == fieldId);
            field.Config = field.Config with { Relation = ReferenceRelation.Detail, RefTarget = field.Config.RefTarget! with { Key = L.Rate } };
        });
        foreach (var measure in new[] { _a, _b })
        {
            VisibilityTestKit.SetValue(App, measure, parent, rate);
            VisibilityTestKit.Db(App, db => db.Set<RecordIndex>().Add(new RecordIndex { RecordId = measure, FieldId = long.Parse(parent[2..]), RefKey = rate.ToString() }));
        }
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Rate);
        if (own != "noRead") Grant(L.Measure);
        if (own == "ownScope")
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(App, L.Measure, group);

        var res = await SaveLineAsync(Sales, id, new() { ["thing"] = y, ["measure"] = _b }, await KeyAsync(L.Line, "measure"));   // 手動值，改品項時才不會照預設鏈重帶

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("不在 measure 可選的範圍內");
        body.Contains("「乙」").Should().Be(own == "full", body);
    }

    [Fact]
    public async Task A4_ScaleMessage_UnreadableSource_NoTitle()
    {
        await SetupAsync();
        var id = await NewDocAsync(Admin, new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 });
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt);
        var res = await SaveLineAsync(Sales, id, new() { ["qty"] = 1.5m });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("0").And.NotContain("甲");
    }
}
