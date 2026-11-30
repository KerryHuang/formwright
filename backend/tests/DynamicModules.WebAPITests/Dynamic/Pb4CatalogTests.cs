using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb4 內建目錄（D-01、D-13、D-14）：新積木包與範本的名稱、種類，舊的品質檢驗範本不在目錄；設計案範本不提供更新；
/// 設備保養、品質管理、設計案、生產依序全部新建群組時不撞名。
/// </summary>
public class Pb4CatalogTests : IDisposable
{
    private const string Apps = Base + "/apps";

    /// <summary>移除的品質檢驗範本 id。拆開寫：TD-04 第一道 grep 只該抓到殘留的引用，不抓這個「確認已不存在」的斷言。</summary>
    private const string OldTemplateId = "quality-" + "inspection";

    private static readonly string[] Locales = ["zh-TW", "en-US", "th", "vi"];
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public Pb4CatalogTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static async Task<JsonElement> Ok(HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.OK)
    {
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    [Fact]
    public async Task Catalog_NamesAndKinds()
    {
        // PB4-01、PB4-24 後端
        var listed = (await Ok(await _admin.GetAsync($"{Apps}/packages"))).EnumerateArray()
            .ToDictionary(p => p.GetProperty("id").GetString()!, p => p.GetProperty("kind").GetString());
        listed.Keys.Should().Contain(["maintenance", "quality", "design-case", "event-registration"]).And.NotContain(OldTemplateId);
        listed["design-case"].Should().Be("template");
        listed["event-registration"].Should().Be("template");

        // 清單不列共用主檔，名稱從目錄的內建清單驗
        var builtIns = _app.Services.GetRequiredService<AppCatalog>().BuiltIns.ToDictionary(p => p.Manifest.Id);
        foreach (var (id, icon, names) in new (string, string, string[])[]
                 {
                     ("equipment", "precision_manufacturing", ["設備", "Equipment", "อุปกรณ์", "Thiết bị"]),
                     ("maintenance", "build", ["設備保養", "Maintenance", "การบำรุงรักษาอุปกรณ์", "Bảo trì thiết bị"]),
                     ("quality", "report_problem", ["品質管理", "Quality", "การจัดการคุณภาพ", "Quản lý chất lượng"]),
                     ("design-case", "design_services", ["設計案", "Design cases", "โครงการออกแบบ", "Dự án thiết kế"])
                 })
        {
            var manifest = builtIns[id].Manifest;
            Locales.Select(manifest.Name.Resolve).Should().Equal(names, id);
            manifest.Icon.Should().Be(icon, id);
        }

        // 使用者不用專有名詞：英文名稱、描述不含 MES、CRM 縮寫
        foreach (var (id, package) in builtIns)
        {
            var english = package.Manifest.Name.Resolve("en-US") + " " + package.Manifest.Description?.Resolve("en-US");
            english.Should().NotMatchRegex(@"\b(MES|CRM)\b", id);
        }
    }

    [Fact]
    public async Task DesignCase_NoUpgrade()
    {
        // PB4-18
        await Ok(await _admin.PostAsJsonAsync($"{Apps}/packages/design-case/open", new { }), HttpStatusCode.Created);

        var res = await _admin.PostAsJsonAsync($"{Apps}/design-case/upgrade/preview", new { });
        var body = SalesRig.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("範本開啟後屬於你，不提供更新");
    }

    [Fact]
    public async Task EventRegistration_FormatAndReportNames()
    {
        // PB4-22、PB4-21 後端（#124）：活動報名升到格式 13，內建報表名稱四語
        var package = _app.Services.GetRequiredService<AppCatalog>().BuiltIns.Single(p => p.Manifest.Id == "event-registration");
        package.Manifest.Version.Should().Be("1.1.0");
        package.FormatVersion.Should().Be(13, "內建積木包沒有用到格式 14 的欄位，不跟著升格式（超轉容許設計 D-10）");

        foreach (var id in new[] { "event-registration", "quality" })
            await Ok(await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { }), HttpStatusCode.Created);
        _admin.DefaultRequestHeaders.Add("X-Locale", "en-US");

        var reports = (await Ok(await _admin.GetAsync($"{Base}/reports"))).EnumerateArray().Select(r => r.GetProperty("name")).ToList();
        reports.Select(n => n.GetProperty("en-US").GetString()).Should().Contain(["Inspection results", "Event registrations"]);
        var events = reports.Single(n => n.GetProperty("zh-TW").GetString() == "活動報名統計");
        Locales.Select(l => events.GetProperty(l).GetString()).Should()
            .Equal("活動報名統計", "Event registrations", "สถิติการลงทะเบียนกิจกรรม", "Thống kê đăng ký sự kiện");
    }

    [Fact]
    public async Task OpenAllNew_GroupNames_NoClash()
    {
        // PB4-23：測試種子群組（品保等）先改名、改代號，模擬空資料庫（預覽依代號建議對應既有群組；MIS 是管理員群組，代號不動）
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            foreach (var g in db.Set<PermissionGroup>().ToList())
            {
                g.NameI18n = new I18nText(new Dictionary<string, string> { ["zh-TW"] = "種子-" + g.Key });
                if (g.Key != "mis") g.Key = "seed-" + g.Key;
            }
            db.SaveForTests();
        }

        var names = new List<string>();
        foreach (var id in new[] { "maintenance", "quality", "design-case", "production" })
        {
            var preview = await Ok(await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/preview", new { }));
            static List<JsonElement> Groups(JsonElement owner) => [.. owner.GetProperty("groups").EnumerateArray()];
            static Dictionary<string, object> Create(IEnumerable<JsonElement> groups) =>
                groups.ToDictionary(g => g.GetProperty("code").GetString()!, _ => (object)new { mode = "create" });
            var masters = preview.GetProperty("masters").EnumerateArray().ToList();
            // 設備主檔的管理員群組一起列；往來對象、品項主檔的管理員群組不在本案例的清單
            var shown = masters.Where(m => m.GetProperty("id").GetString() == "equipment").SelectMany(Groups).Concat(Groups(preview)).ToList();
            shown.Should().OnlyContain(g => g.GetProperty("suggestion").GetString() == "create", id);
            names.AddRange(shown.Select(g => g.GetProperty("name").GetProperty("zh-TW").GetString()!));

            var open = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new
            {
                groupMap = Create(Groups(preview)),
                masters = masters.ToDictionary(m => m.GetProperty("id").GetString()!, m => (object)Create(Groups(m)))
            });
            var body = SalesRig.Text(await open.Content.ReadAsStringAsync());
            open.StatusCode.Should().Be(HttpStatusCode.Created, body);
            body.Should().NotContain("已有同名的群組");
        }

        names.Should().Equal("設備管理員", "設備保養人員", "設備報修人員",
            "品質管理人員", "品質管理回報", "品質管理查詢",
            "設計案業務", "設計案主管", "設計案設計人員",
            "生產查詢", "現場", "品保", "生管");
    }
}
