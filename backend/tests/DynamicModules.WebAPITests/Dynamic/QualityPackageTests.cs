using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb4 品質管理 quality（D-06～D-10、D-14 的品質部分）：品質異常從生產搬入、檢驗三模組從品質檢驗範本併入；
/// 工令、訂單是品質管理對生產、銷售的整合欄位（只開品質管理時不存在，整合不代授權限，夥伴關閉後值保留）；
/// 回報群組選不到「重大」、看不到不良率、只看本群組的單；檢驗紀錄參照品項主檔；品質檢驗範本從目錄移除。
/// 群組對照（開啟輔助在 <see cref="SalesRig.OpenAsync"/>）：品質管理人員 qa→qa、回報 reporter→floor、查詢 viewer→planner。
/// </summary>
public class QualityPackageTests : IDisposable
{
    private const string Quality = R.Quality, InspItem = "quality-insp-item", Inspection = "quality-insp", InspLine = "quality-insp-line";

    /// <summary>移除的品質檢驗範本 id。拆開寫：TD-04 第一道 grep 只該抓到殘留的引用，不抓這個「確認已不存在」的斷言。</summary>
    private const string OldTemplateId = "quality-" + "inspection";
    private readonly TestApp _app = new();
    private readonly SalesRig _rig;

    public QualityPackageTests() => _rig = new SalesRig(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;

    private async Task<List<string?>> LabelsAsync(string moduleKey) =>
        [.. (await _rig.FieldsAsync(moduleKey)).Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString())];

    private async Task<int> CountAsync(string moduleKey) =>
        (await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{moduleKey}/records/paged?currentPage=1&pagesSize=50"), HttpStatusCode.OK))
            .GetProperty("totalCount").GetInt32();

    private static async Task<List<long>> ListIdsAsync(HttpClient c, string moduleKey) =>
        [.. (await R.OkAsync(await c.GetAsync($"{Base}/modules/{moduleKey}/records/paged?currentPage=1&pagesSize=50"), HttpStatusCode.OK))
            .GetProperty("items").EnumerateArray().Select(R.Id)];

    /// <summary>品質異常：發現日期今天（預設）、異常類型、嚴重度；<paramref name="extra"/> 以欄位標籤給其他值。</summary>
    private async Task<HttpResponseMessage> IssueAsync(HttpClient c, string kind = "外觀", string severity = "一般", Dictionary<string, object>? extra = null)
    {
        var k = await _rig.KeysAsync(Quality);
        var values = new Dictionary<string, object>
        {
            [k["異常類型"]] = await _rig.OptionAsync(Quality, "異常類型", kind),
            [k["嚴重度"]] = await _rig.OptionAsync(Quality, "嚴重度", severity)
        };
        foreach (var (label, value) in extra ?? []) values[k[label]] = value;
        return await c.PostAsJsonAsync($"{Base}/modules/{Quality}/records", new { values });
    }

    /// <summary>檢驗紀錄：檢驗類型、結果；<paramref name="extra"/> 以欄位標籤給其他值，<paramref name="lines"/> 是明細的判定。</summary>
    private async Task<HttpResponseMessage> InspectionAsync(string type, string result, Dictionary<string, object>? extra = null, long? lineItem = null, params string[] lines)
    {
        var k = await _rig.KeysAsync(Inspection);
        var values = new Dictionary<string, object>
        {
            [k["檢驗類型"]] = await _rig.OptionAsync(Inspection, "檢驗類型", type),
            [k["結果"]] = await _rig.OptionAsync(Inspection, "結果", result)
        };
        foreach (var (label, value) in extra ?? []) values[k[label]] = value;
        object? details = null;
        if (lines.Length > 0)
        {
            var l = await _rig.KeysAsync(InspLine);
            var rows = new List<object>();
            foreach (var j in lines)
                rows.Add(new { values = new Dictionary<string, object> { [l["檢驗項目"]] = lineItem!.Value, [l["判定"]] = await _rig.OptionAsync(InspLine, "判定", j) } });
            details = new Dictionary<string, object[]> { [InspLine] = [.. rows] };
        }
        return await Admin.PostAsJsonAsync($"{Base}/modules/{Inspection}/records", new { values, details });
    }

    private async Task<long> InspItemAsync(string name = "外觀", string judge = "目視", string? unit = null)
    {
        var k = await _rig.KeysAsync(InspItem);
        var values = new Dictionary<string, object> { [k["名稱"]] = name, [k["判定方式"]] = await _rig.OptionAsync(InspItem, "判定方式", judge) };
        if (unit is not null) values[k["單位"]] = unit;
        return R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{InspItem}/records", new { values })));
    }

    private static async Task<string> TextOf(HttpResponseMessage res) => R.Text(await res.Content.ReadAsStringAsync());

    // ---- 只開品質管理（PB4-08，鐵則 4）----

    [Fact]
    public async Task QualityOnly_NoWorkOrderOrOrder()
    {
        // PB4-08
        await _rig.OpenAsync("quality");

        (await LabelsAsync(Quality)).Should().NotContain(["工令", "訂單"], "整合欄位在夥伴開啟後才建");
        _rig.IntegrationStatusOf("quality", "fromProduction").Should().Be(IntegrationStatus.Waiting);
        _rig.IntegrationStatusOf("quality", "fromSales").Should().Be(IntegrationStatus.Waiting);

        var a100 = await _rig.A100Async();
        await R.OkAsync(await IssueAsync(Admin, extra: new() { ["品項"] = a100 }));

        var item = await InspItemAsync();
        var i1 = await R.OkAsync(await InspectionAsync("進料", "合格", new() { ["品項"] = a100 }, item, "合格"));
        var k = await _rig.KeysAsync(Inspection);
        (await _rig.GetAsync(R.Id(i1))).GetProperty("values").GetProperty(k["不合格項數"]).GetDecimal().Should().Be(0m);
    }

    [Fact]
    public async Task WithProductionAndSales_FieldsAndReverseTabs()
    {
        // PB4-09、PB4-10 後端；PB4-08 的對照組（同一種讀法讀得到兩個欄位）
        await _rig.OpenAsync("sales");
        await _rig.OpenAsync("production");
        await _rig.OpenAsync("quality");
        _rig.IntegrationStatusOf("quality", "fromProduction").Should().Be(IntegrationStatus.Active);
        _rig.IntegrationStatusOf("quality", "fromSales").Should().Be(IntegrationStatus.Active);
        (await LabelsAsync(Quality)).Should().Contain(["工令", "訂單"]);

        var order = await _rig.ConfirmedOrderAsync();
        var wo = R.Id(await R.OkAsync(await _rig.CreateWorkorderAsync(Admin)));
        var issue = await R.OkAsync(await IssueAsync(Admin, "尺寸", extra: new() { ["工令"] = wo, ["訂單"] = order }));

        var k = await _rig.KeysAsync(Quality);
        var values = (await _rig.GetAsync(R.Id(issue))).GetProperty("values");
        values.GetProperty(k["工令"]).GetInt64().Should().Be(wo);
        values.GetProperty(k["訂單"]).GetInt64().Should().Be(order);
        // PB4-09：工令顯示 WO-A 的單號（參照標題是工令號）
        var woNo = (await _rig.GetAsync(wo)).GetProperty("values").GetProperty((await _rig.KeysAsync(R.Workorder))["工令號"]).GetString();
        woNo.Should().StartWith("WO-");
        var woRef = (await _rig.GetAsync(R.Id(issue))).GetProperty("references").GetProperty(k["工令"]);
        woRef.GetProperty("state").GetString().Should().NotBe("restricted");
        woRef.GetProperty("title").GetString().Should().Be(woNo);
        (await _rig.RelatedTabsAsync(wo)).Should().Contain(("品質異常", "工令"));
        (await _rig.RelatedTabsAsync(order)).Should().Contain(("品質異常", "訂單"));
        var related = await R.OkAsync(await Admin.GetAsync($"{Base}/records/{wo}/related"), HttpStatusCode.OK);
        var tab = related.EnumerateArray().Single(t => t.GetProperty("moduleName").GetProperty("zh-TW").GetString() == "品質異常");
        var list = await R.OkAsync(await Admin.GetAsync(
            $"{Base}/records/{wo}/related/{tab.GetProperty("fieldId").GetInt64()}/paged?page=1&size=20"), HttpStatusCode.OK);
        list.GetProperty("items").EnumerateArray().Select(R.Id).Should().Equal(R.Id(issue));
    }

    [Fact]
    public async Task QualityFirst_ThenProduction_WorkOrderFieldAndReverseTab()
    {
        // 設計開關組合「只開品質管理 → 再開生產」：整合由等待轉啟用時才建工令欄位，工令頁出現反向分頁
        await _rig.OpenAsync("quality");
        _rig.IntegrationStatusOf("quality", "fromProduction").Should().Be(IntegrationStatus.Waiting);
        (await LabelsAsync(Quality)).Should().NotContain("工令");

        await _rig.OpenAsync("production");

        _rig.IntegrationStatusOf("quality", "fromProduction").Should().Be(IntegrationStatus.Active);
        _rig.IntegrationStatusOf("quality", "fromSales").Should().Be(IntegrationStatus.Waiting, "銷售沒開");
        var labels = await LabelsAsync(Quality);
        labels.Should().Contain("工令").And.NotContain("訂單");

        var wo = R.Id(await R.OkAsync(await _rig.CreateWorkorderAsync(Admin)));
        var issue = R.Id(await R.OkAsync(await IssueAsync(Admin, "尺寸", extra: new() { ["工令"] = wo })));
        var k = await _rig.KeysAsync(Quality);
        (await _rig.GetAsync(issue)).GetProperty("values").GetProperty(k["工令"]).GetInt64().Should().Be(wo);
        (await _rig.RelatedTabsAsync(wo)).Should().Contain(("品質異常", "工令"));
        var related = await R.OkAsync(await Admin.GetAsync($"{Base}/records/{wo}/related"), HttpStatusCode.OK);
        var tab = related.EnumerateArray().Single(t => t.GetProperty("moduleName").GetProperty("zh-TW").GetString() == "品質異常");
        var list = await R.OkAsync(await Admin.GetAsync(
            $"{Base}/records/{wo}/related/{tab.GetProperty("fieldId").GetInt64()}/paged?page=1&size=20"), HttpStatusCode.OK);
        list.GetProperty("items").EnumerateArray().Select(R.Id).Should().Equal(issue);
    }

    // ---- 整合不代授權限、夥伴關閉（Review Focus 3）----

    [Fact]
    public async Task QualityOnlyUser_WorkOrderNotGranted()
    {
        // Review Focus 3：designer01 只在品質管理 qa 對到的群組（design），不在任何生產群組
        await _rig.OpenAsync("production");
        await _rig.OpenAsync("quality", ("qa", "design"), ("reporter", "floor"), ("viewer", "planner"));
        var w1 = R.Id(await R.OkAsync(await _rig.CreateWorkorderAsync(Admin)));
        var q4 = R.Id(await R.OkAsync(await IssueAsync(Admin, extra: new() { ["工令"] = w1 })));
        var u = _app.AsUser("designer01");
        var k = await _rig.KeysAsync(Quality);

        var read = await R.OkAsync(await u.GetAsync($"{Base}/records/{q4}"), HttpStatusCode.OK);
        var info = read.GetProperty("references").GetProperty(k["工令"]);
        info.GetProperty("state").GetString().Should().Be("restricted");
        info.GetRawText().Should().NotContain("WO-");

        var before = await CountAsync(Quality);
        var res = await IssueAsync(u, extra: new() { ["工令"] = w1 });
        var body = await R.OkAsync(res, HttpStatusCode.BadRequest);
        body.GetProperty("errors").EnumerateObject().Single().Name.Should().EndWith(k["工令"], "擋在工令欄位");
        (await CountAsync(Quality)).Should().Be(before);
    }

    [Fact]
    public async Task ProductionClosed_WorkOrderKept()
    {
        // PB4-11
        await _rig.OpenAsync("production");
        await _rig.OpenAsync("quality");
        var w1 = R.Id(await R.OkAsync(await _rig.CreateWorkorderAsync(Admin)));
        var q2 = R.Id(await R.OkAsync(await IssueAsync(Admin, extra: new() { ["工令"] = w1 })));
        var k = await _rig.KeysAsync(Quality);

        await _rig.CloseAsync("production");

        _rig.IntegrationStatusOf("quality", "fromProduction").Should().Be(IntegrationStatus.Suspended);
        (await _rig.GetAsync(q2)).GetProperty("values").GetProperty(k["工令"]).GetInt64().Should().Be(w1);
    }

    // ---- 選項與權限（D-08、D-09）----

    [Fact]
    public async Task Cause_NotFilteredByKind()
    {
        // PB4-12 後端：依異常類型篩不良原因的規則 pb2 已刪；選項沿用 pb2 D-12 的通用用語
        await _rig.OpenAsync("quality");

        var export = JsonNode.Parse(await (await Admin.GetAsync($"{R.Apps}/quality/export")).Content.ReadAsStringAsync())!;
        var module = export["modules"]!.AsArray().Single(m => (string)m!["code"]! == "quality")!;
        module["rules"]!.AsArray().Select(r => (string)r!["kind"]!).Should().NotContain("optionFilter");
        JsonNode Field(string code) => module["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string)f!["code"]! == code)!;
        Field("cause")["options"]!.AsArray().Select(o => (string)o!["code"]!).Should()
            .Equal("man", "machine", "cause-material", "method", "environment", "cause-other");
        Field("kind")["options"]!.AsArray().Select(o => (string)o!["code"]!).Should()
            .Equal("appearance", "dimension", "function", "material", "other");
        (await _rig.FieldsAsync(Quality)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "不良原因")
            .GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetProperty("zh-TW").GetString())
            .Should().Equal("人員", "設備", "材料", "方法", "環境", "其他");
    }

    [Fact]
    public async Task Reporter_CannotPickCritical_DefectRateHidden()
    {
        // PB4-13：floor01 只在 reporter（對到 floor），qa01 只在 qa
        await _rig.OpenAsync("quality");
        var r = _app.AsUser("floor01");
        var a = _app.AsUser("qa01");
        var k = await _rig.KeysAsync(Quality);
        var before = await CountAsync(Quality);

        var critical = await IssueAsync(r, severity: "重大");
        var errors = await R.OkAsync(critical, HttpStatusCode.BadRequest);
        errors.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().ContainSingle().Which.Should().EndWith(k["嚴重度"]);
        (await CountAsync(Quality)).Should().Be(before);

        var normal = R.Id(await R.OkAsync(await IssueAsync(r)));
        var read = await R.OkAsync(await r.GetAsync($"{Base}/records/{normal}"), HttpStatusCode.OK);
        read.GetProperty("values").TryGetProperty(k["不良率"], out _).Should().BeFalse("不良率對回報群組隱藏");

        await R.OkAsync(await IssueAsync(a, severity: "重大"));
    }

    [Fact]
    public async Task Viewer_ReadsIssue_CannotAddOrEdit()
    {
        // D-08：品質管理查詢（viewer 對到生管 planner：planner01）唯讀
        await _rig.OpenAsync("quality");
        var v = _app.AsUser("planner01");
        var k = await _rig.KeysAsync(Quality);
        var q = R.Id(await R.OkAsync(await IssueAsync(Admin)));

        var read = await R.OkAsync(await v.GetAsync($"{Base}/records/{q}"), HttpStatusCode.OK);
        R.Id(read).Should().Be(q);
        (await ListIdsAsync(v, Quality)).Should().Contain(q);

        var before = await CountAsync(Quality);
        (await IssueAsync(v)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CountAsync(Quality)).Should().Be(before);

        var severity = (await _rig.GetAsync(q)).GetProperty("values").GetProperty(k["嚴重度"]).GetString();
        (await _rig.PutAsync(v, q, new() { [k["嚴重度"]] = await _rig.OptionAsync(Quality, "嚴重度", "重大") }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _rig.GetAsync(q)).GetProperty("values").GetProperty(k["嚴重度"]).GetString().Should().Be(severity, "值不變");
    }

    [Fact]
    public async Task Reporter_SeesOwnGroupOnly()
    {
        // PB4-14：reporter 對到 G1（maint：maint01），開啟後替 G2（design：designer01）加一列相同的品質異常權限
        await _rig.OpenAsync("quality", ("qa", "qa"), ("reporter", "maint"), ("viewer", "planner"));
        var current = JsonNode.Parse(await (await Admin.GetAsync($"{Base}/modules/{Quality}/permissions")).Content.ReadAsStringAsync())!.AsObject();
        var g1 = _rig.Db(db => db.Set<Domain.Entities.Dynamic.PermissionGroup>().Single(g => g.Key == "maint").Id);
        var g2 = _rig.Db(db => db.Set<Domain.Entities.Dynamic.PermissionGroup>().Single(g => g.Key == "design").Id);
        var groups = current["groups"]!.AsArray();
        // 權限 API 列出所有群組（沒授權的整列 false），換掉 G2 那一列
        var row = groups.Single(g => (long)g!["groupId"]! == g1)!.DeepClone();
        row["groupId"] = g2;
        groups.Remove(groups.Single(g => (long)g!["groupId"]! == g2));
        groups.Add(row);
        var saved = await Admin.PutAsJsonAsync($"{Base}/modules/{Quality}/permissions", new JsonObject
        {
            ["groups"] = groups.DeepClone(), ["users"] = current["users"]!.DeepClone(),
            ["fields"] = current["fields"]!.DeepClone(), ["options"] = current["options"]!.DeepClone()
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var r1 = _app.AsUser("maint01");
        var r2 = _app.AsUser("designer01");

        var q3 = R.Id(await R.OkAsync(await IssueAsync(r1)));

        (await ListIdsAsync(r2, Quality)).Should().NotContain(q3);
        (await r2.GetAsync($"{Base}/records/{q3}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListIdsAsync(r1, Quality)).Should().Contain(q3);
    }

    // ---- 檢驗（D-06、D-10；從品質檢驗範本搬入）----

    [Fact]
    public async Task Inspection_FailWithoutResolution_Rejected()
    {
        // PB4-15 後端
        await _rig.OpenAsync("quality");
        var k = await _rig.KeysAsync(Inspection);

        var res = await InspectionAsync("成品", "不合格");
        var body = await R.OkAsync(res, HttpStatusCode.BadRequest);
        body.GetProperty("errors").GetProperty(k["處置說明"]).EnumerateArray().Select(e => e.GetString())
            .Should().Equal("結果是不合格或特採時，處置說明必填");
        body.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().ContainSingle();

        await R.OkAsync(await InspectionAsync("成品", "不合格", new() { ["處置說明"] = "整批重工" }));
    }

    [Theory]
    [InlineData("特採", false)]
    [InlineData("合格", true)]
    public async Task Inspection_ResolutionRequired_ByResult(string result, bool saves)
    {
        // 從 BuiltInAppsRuntimeTests.QualityInspection_RequiresDispositionWhenRejected 搬來（不合格由上一個案例涵蓋）
        await _rig.OpenAsync("quality");
        var k = await _rig.KeysAsync(Inspection);

        var res = await InspectionAsync("進料", result);
        if (saves) { await R.OkAsync(res); return; }
        (await R.OkAsync(res, HttpStatusCode.BadRequest)).GetProperty("errors").TryGetProperty(k["處置說明"], out _).Should().BeTrue("錯誤落在處置說明欄位");
        await R.OkAsync(await InspectionAsync("進料", result, new() { ["處置說明"] = "退回供應商" }));
    }

    [Fact]
    public async Task InspItem_NumericRequiresUnit()
    {
        // 從 BuiltInAppsRuntimeTests.QualityInspection_NumericItemRequiresUnit 搬來
        await _rig.OpenAsync("quality");
        var k = await _rig.KeysAsync(InspItem);

        var numeric = await Admin.PostAsJsonAsync($"{Base}/modules/{InspItem}/records", new
        {
            values = new Dictionary<string, object> { [k["名稱"]] = "外徑", [k["判定方式"]] = await _rig.OptionAsync(InspItem, "判定方式", "數值") }
        });
        numeric.StatusCode.Should().Be(HttpStatusCode.BadRequest, await TextOf(numeric));
        (await R.OkAsync(numeric, HttpStatusCode.BadRequest)).GetProperty("errors").GetProperty(k["單位"])[0].GetString()
            .Should().Be("判定方式是數值時，單位必填");
        await InspItemAsync("外觀", "目視");
    }

    [Fact]
    public async Task Open_And_Export_KeepRequiredRuleMessages()
    {
        // #181 RRM-10：開啟寫進資料庫、匯出帶回與套件原文相同的四語訊息
        await _rig.OpenAsync("quality");
        foreach (var (module, zh) in new[] { (Inspection, "結果是不合格或特採時，處置說明必填"), (InspItem, "判定方式是數值時，單位必填") })
        {
            var rules = await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{module}/rules"), HttpStatusCode.OK);
            var message = rules.EnumerateArray()
                .Where(r => r.GetProperty("kind").GetString() == "required" && r.TryGetProperty("message", out _))
                .Should().ContainSingle().Subject.GetProperty("message");
            message.GetProperty("zh-TW").GetString().Should().Be(zh);
            message.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("zh-TW", "en-US", "th", "vi");
        }

        var export = JsonNode.Parse(await (await Admin.GetAsync($"{R.Apps}/quality/export")).Content.ReadAsStringAsync())!;
        var source = JsonNode.Parse(await File.ReadAllTextAsync(SourcePackagePath()))!;
        List<string> Messages(JsonNode package) => [.. package["modules"]!.AsArray()
            .SelectMany(m => m!["rules"]?.AsArray().ToList() ?? [])
            .Where(r => (string)r!["kind"]! == "required" && r["message"] is not null)
            .Select(r => JsonSerializer.Serialize(r!["message"]!.AsObject().OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => (string)p.Value!)))
            .Order(StringComparer.Ordinal)];
        Messages(source).Should().HaveCount(2);
        Messages(export).Should().Equal(Messages(source));
    }

    private static string SourcePackagePath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "apps", "quality.app.json"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new FileNotFoundException("找不到 apps/quality.app.json"), "apps", "quality.app.json");
    }

    [Fact]
    public async Task Inspection_ItemFilter()
    {
        // PB4-16 後端
        await _rig.OpenAsync("quality");
        (await LabelsAsync(Inspection)).Should().Contain(["品項", "批號或單號"]).And.NotContain("檢驗對象");
        var a100 = await _rig.A100Async();
        var other = await ItemAsync(Admin, "墊片", no: "B-200");
        var k = await _rig.KeysAsync(Inspection);
        var hit = R.Id(await R.OkAsync(await InspectionAsync("進料", "合格", new() { ["品項"] = a100, ["批號或單號"] = "L-0611" })));
        var miss = R.Id(await R.OkAsync(await InspectionAsync("進料", "合格", new() { ["品項"] = other })));

        (await _rig.GetAsync(hit)).GetProperty("values").GetProperty(k["批號或單號"]).GetString().Should().Be("L-0611");
        var itemField = (await _rig.FieldsAsync(Inspection)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "品項").GetProperty("id").GetInt64();
        var filter = JsonSerializer.Serialize(new { all = new[] { new { field = itemField, op = "eq", value = a100 } } });
        var list = await R.OkAsync(await Admin.GetAsync(
            $"{Base}/modules/{Inspection}/records/paged?currentPage=1&pagesSize=20&filter={Uri.EscapeDataString(filter)}"), HttpStatusCode.OK);
        list.GetProperty("items").EnumerateArray().Select(R.Id).Should().Contain(hit).And.NotContain(miss);
    }

    [Fact]
    public async Task InspectionReport_CountsByTypeAndResult()
    {
        // 從 BuiltInAppsRuntimeTests.QualityInspection_ReportCountsByTypeAndResult 搬來：不合格項數彙總明細、內建報表「檢驗結果統計」
        await _rig.OpenAsync("quality");
        var item = await InspItemAsync();
        var k = await _rig.KeysAsync(Inspection);
        var failed = R.Id(await R.OkAsync(await InspectionAsync("進料", "不合格", new() { ["處置說明"] = "退貨" }, item, "不合格", "合格", "不合格")));
        await R.OkAsync(await InspectionAsync("進料", "合格", null, item, "合格"));

        (await _rig.GetAsync(failed)).GetProperty("values").GetProperty(k["不合格項數"]).GetDecimal().Should().Be(2m, "彙總明細不合格列數");
        var reports = await JsonOf(await Admin.GetAsync($"{Base}/reports"));
        var report = reports.EnumerateArray().Single(r => r.GetProperty("name").GetProperty("zh-TW").GetString() == "檢驗結果統計");
        report.GetProperty("name").GetProperty("en-US").GetString().Should().Be("Inspection results", "D-14 報表名稱四語");
        var run = await JsonOf(await Admin.PostAsJsonAsync($"{Base}/reports/{report.GetProperty("id").GetInt64()}/run", new { }));
        var counts = run.GetProperty("groups").EnumerateArray().ToDictionary(
            g => string.Join("/", g.GetProperty("groupLabels").EnumerateArray().Select(l => l.GetString())),
            g => g.GetProperty("values").GetProperty("n").GetDecimal());
        counts.Should().BeEquivalentTo(new Dictionary<string, decimal> { ["進料/合格"] = 1m, ["進料/不合格"] = 1m });
    }

    // ---- 品質檢驗範本移除（PB4-24 的品質檢驗部分）----

    [Fact]
    public async Task OldQualityInspection_NotInCatalog()
    {
        var packages = await R.OkAsync(await Admin.GetAsync($"{R.Apps}/packages"), HttpStatusCode.OK);
        packages.EnumerateArray().Select(p => p.GetProperty("id").GetString()).Should().NotContain(OldTemplateId).And.Contain("quality");

        var preview = await Admin.PostAsJsonAsync($"{R.Apps}/packages/{OldTemplateId}/preview", new { groupMap = new Dictionary<string, object>() });
        preview.StatusCode.Should().Be(HttpStatusCode.NotFound, await preview.Content.ReadAsStringAsync());
    }
}
