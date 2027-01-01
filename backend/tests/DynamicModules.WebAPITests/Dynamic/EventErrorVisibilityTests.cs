using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;
using S = DynamicModules.WebAPITests.Dynamic.AppTestPackagesS4p2;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// vg1 U4：事件以系統身分寫目標單據，擋下的理由會原樣回給觸發的人：照他看不看得到目標那筆、那些欄位與來源記錄決定說到哪裡；
/// 說不出來就用整筆通用訊息。執行與擋下的結果不受影響。單位「甲」0 位、「乙」3 位；品項 X 的基準單位是甲、另有換算單位乙，品項 Y 只有甲。
/// </summary>
[Trait("Category", "Postgres")]
public class EventErrorVisibilityTests : PartnerEventTestKit
{
    private const string Generic = "有欄位和本單目前的資料不符，無法存檔，請聯絡系統管理員";
    private long _a, _b, _x;
    private HttpClient Sales => App.AsUser("sales01");

    private async Task OpenLookupAsync()
    {
        await L.ImportBothAsync(Admin);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _x = await CreateAsync(L.Thing, new() { ["name"] = "X", ["baseMeasure"] = _a, ["price"] = 10 },
            new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 24, ["active"] = true }] });
    }

    private async Task<long> FieldAsync(string module, string label) => long.Parse((await KeyAsync(module, label))[2..]);

    private FieldConfig ConfigOf(long id) => Db(db => db.Set<Field>().Single(f => f.Id == id).Config);

    private void Configure(long id, Func<FieldConfig, FieldConfig> change) => Db(db =>
    {
        var field = db.Set<Field>().Single(f => f.Id == id);
        return field.Config = change(field.Config);
    });

    /// <summary>流水（log）加上一種存檔檢查：候選（單位要在品項的換算單位裡）、位數（數量照單位）、上層（品項的基準單位要等於單位）。</summary>
    private async Task AddCheckAsync(string check)
    {
        var (thing, measure, qty) = (await FieldAsync(L.Log, "thing"), await FieldAsync(L.Log, "measure"), await FieldAsync(L.Log, "qty"));
        switch (check)
        {
            case "candidate":
                var lineThing = await FieldAsync(L.Line, "thing");
                var lookup = ConfigOf(await FieldAsync(L.Line, "measure")).Lookup!;
                Configure(measure, c => c with
                {
                    Lookup = lookup with
                    {
                        Match = lookup.Match.Select(m => m.EqFieldId == lineThing ? m with { EqFieldId = thing } : m).ToList(),
                        Baseline = lookup.Baseline! with { RefFieldId = thing }
                    }
                });
                break;
            case "scale":
                var places = await FieldAsync(L.Measure, "places");
                Configure(qty, c => c with { ScaleFrom = new ScaleFromConfig(places, false, [measure], false) });
                break;
            default:
                var baseMeasure = await FieldAsync(L.Thing, "baseMeasure");
                Configure(thing, c => c with { ParentFilter = new ParentFilterConfig(measure, baseMeasure) });
                break;
        }
    }

    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var effect in new[] { "create", "update" })
            foreach (var check in new[] { "candidate", "scale", "parent" })
                foreach (var hide in new[] { "none", "field", "source", "module", "record" })
                    if (!(effect == "create" && hide == "record")) data.Add(effect, check, hide);   // 新增時目標還不存在，只看模組與欄位
        return data;
    }

    /// <summary>
    /// 建立與回寫、三種檢查：看得到的人照舊收到欄名與標題；看不到出錯的欄位、看不到目標模組或那一筆的人只收到整筆通用訊息；
    /// 只有來源（單位的名稱，上層過濾時是單位欄位）看不到時，欄位照說、來源不說。都只有一則錯誤，掛在整筆。
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task U4R3_Effect_errors_say_only_what_the_operator_sees(string effect, string check, string hide)
    {
        await OpenLookupAsync();
        var y = await CreateAsync(L.Thing, new() { ["name"] = "Y", ["baseMeasure"] = _a, ["price"] = 20 });
        Func<Task<HttpResponseMessage>> act;
        if (effect == "create")
        {
            var doc = await CreateAsync(L.Doc, new() { ["no"] = "D1" }, new() { [L.Line] = [new() { ["thing"] = _x, ["measure"] = _b, ["qty"] = 1.25m }] });
            if (check == "candidate") VisibilityTestKit.SetValue(App, Rows(L.ThingAlt).Single().Id, await KeyAsync(L.ThingAlt, "active"), false);
            if (check == "scale") VisibilityTestKit.SetValue(App, _b, await KeyAsync(L.Measure, "places"), 0);
            act = () => SetStatusAsync(L.Doc, doc, "posted", Sales);
        }
        else
        {
            var log = await CreateAsync(L.Log, new() { ["docNo"] = "既有", ["thing"] = _x, ["measure"] = check == "parent" ? _a : _b, ["qty"] = 1.25m });
            var (label, value) = check switch { "candidate" => ("thing", y), "scale" => ("measure", _a), _ => ("measure", _b) };
            var touch = await VisibilityTestKit.UpdateEventAsync(App, Admin, L.Log, await FieldAsync(L.Log, label), value);
            act = () => touch(Sales, log);
        }
        await AddCheckAsync(check);
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        if (hide != "module") Grant(L.Log);
        var failing = check switch { "candidate" => "measure", "scale" => "qty", _ => "thing" };
        if (hide == "field") VisibilityTestKit.HideField(App, await FieldAsync(L.Log, failing), "sales");
        if (hide == "source")
            VisibilityTestKit.HideField(App, check == "parent" ? await FieldAsync(L.Log, "measure") : await FieldAsync(L.Measure, "name"), "sales");
        if (hide == "record")
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(App, L.Log, group);
        var before = Rows(L.Log).Count;

        var res = await act();

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        Rows(L.Log).Should().HaveCount(before, "照樣擋下");
        var error = JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject().Should().ContainSingle(body).Subject;
        error.Name.Should().Be("_record");
        var message = error.Value.EnumerateArray().Should().ContainSingle().Subject.GetString()!;
        var measureTitle = effect == "create" || check == "candidate" ? "乙" : "甲";
        message.Should().EndWith((check, hide) switch
        {
            (_, "field" or "module" or "record") => Generic,
            ("candidate", "none") => "「乙」不在 measure 可選的範圍內",
            ("candidate", _) => "目前的值不在 measure 可選的範圍內",
            ("scale", "none") => $"小數最多 0 位（依「{measureTitle}」的設定）",
            ("scale", _) => "小數最多 0 位",
            (_, "none") => "thing必須屬於本單的measure",
            _ => "thing和本單目前的資料不符"
        }, body);
        if (hide is "field" or "module" or "record")
            message[(message.IndexOf("失敗：", StringComparison.Ordinal) + 3)..].Should().Be(Generic, "事件與效果名稱之後只有通用訊息，不帶欄名、標題與 id");
    }

    /// <summary>事件改表頭，擋下的原因在明細：表頭位數變小、表頭的上層改了。看不到明細欄位的人不知道是哪一欄，看不到表頭欄位的人只收到通用訊息。</summary>
    [Theory]
    [InlineData("narrowed", "none")]
    [InlineData("narrowed", "line")]
    [InlineData("narrowed", "header")]
    [InlineData("narrowed", "record")]
    [InlineData("filter", "none")]
    [InlineData("filter", "line")]
    [InlineData("filter", "header")]
    [InlineData("filter", "record")]
    public async Task U4R3_Effect_errors_about_lines_say_only_what_the_operator_sees(string kase, string hide)
    {
        await OpenLookupAsync();
        long header, line;
        object value;
        long doc;
        if (kase == "narrowed")
        {
            (header, line, value) = (await FieldAsync(L.Doc, "places"), await FieldAsync(L.Line, "price2"), 0);
            doc = await CreateAsync(L.Doc, new() { ["no"] = "D1", ["places"] = 2 }, new() { [L.Line] = [new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1, ["price2"] = 1.25m }] });
        }
        else
        {
            var head = await AddField(Admin, L.Doc, "reference", new { refTarget = new { kind = "module", key = L.Measure } });
            (header, line, value) = (head.Id, await FieldAsync(L.Line, "thing"), _b);
            doc = await CreateAsync(L.Doc, new() { ["no"] = "D1", ["欄位"] = _a }, new() { [L.Line] = [new() { ["thing"] = _x, ["measure"] = _a, ["qty"] = 1 }] });
            var baseMeasure = await FieldAsync(L.Thing, "baseMeasure");
            Configure(line, c => c with { ParentFilter = new ParentFilterConfig(head.Id, baseMeasure, ParentFilterConfig.HeaderScope) });
        }
        var touch = await VisibilityTestKit.UpdateEventAsync(App, Admin, L.Doc, header, value);
        Grant(L.Doc, L.Line, L.Thing, L.ThingAlt, L.Measure);
        if (hide is "line" or "header") VisibilityTestKit.HideField(App, hide == "line" ? line : header, "sales");
        if (hide == "record")
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(App, L.Doc, group);

        var res = await touch(Sales, doc);

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var message = JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty("_record").EnumerateArray().Should().ContainSingle(body).Subject.GetString()!;
        var lineName = kase == "narrowed" ? "price2" : "thing";
        var headerName = kase == "narrowed" ? "places" : "本單的欄位";
        message.Contains(lineName).Should().Be(hide == "none" || kase == "filter" && hide == "header", message);
        // 位數變小掛在表頭欄位上：看不到它就整則通用；上層過濾掛在明細，看不到明細欄位才整則通用
        message.Contains(headerName).Should().Be(hide == "none" || kase == "narrowed" && hide == "line", message);
        if (hide == "record" || hide == (kase == "narrowed" ? "header" : "line")) message.Should().EndWith(Generic);
    }

    /// <summary>事件同步來源自己的明細（K-05）：帶進來的工時超過列上「seq」決定的位數。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("hours")]
    [InlineData("seq")]
    public async Task U4R3_Synced_line_errors_say_only_what_the_operator_sees(string hide)
    {
        await ImportOkAsync(S.Package());
        await OpenAsync(S.Id);
        var part = await CreateAsync(S.Part, new() { ["name"] = "甲" });
        var plan = await CreateAsync(S.Plan, new() { ["part"] = part, ["label"] = "V1", ["from"] = "2026-01-01", ["baseQty"] = 1 },
            new() { [S.PlanStep] = [new() { ["seq"] = 1, ["name"] = "切", ["hours"] = 1.25m }] });
        (await SetStatusAsync(S.Plan, plan, "生效")).StatusCode.Should().Be(HttpStatusCode.OK);
        var job = await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-12-05", ["qty"] = 2 });
        var (hours, seq) = (await FieldAsync(S.JobStep, "hours"), await FieldAsync(S.JobStep, "seq"));
        Configure(hours, c => c with { ScaleFrom = new ScaleFromConfig(seq, false, null, false) });
        Grant(S.Part, S.Plan, S.PlanStep, S.Job, S.JobStep);
        if (hide != "none") VisibilityTestKit.HideField(App, hide == "hours" ? hours : seq, "sales");
        var record = await RecordAsync(job);

        var res = await Sales.PutAsJsonAsync($"{Base}/records/{job}", new
        {
            values = new Dictionary<string, object> { [await KeyAsync(S.Job, "qty")] = 1 }, rowVersion = record.GetProperty("rowVersion").GetString()
        });

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var message = JsonDocument.Parse(body).RootElement.GetProperty("errors").GetProperty("_record").EnumerateArray().Should().ContainSingle(body).Subject.GetString()!;
        message.Should().EndWith(hide switch { "none" => "小數最多 1 位（依「seq」的設定）", "hours" => Generic, _ => "小數最多 1 位" }, body);
        message.Contains("hours").Should().Be(hide != "hours");
    }
}
