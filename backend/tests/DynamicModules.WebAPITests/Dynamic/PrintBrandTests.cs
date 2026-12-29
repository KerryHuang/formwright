using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>列印範本的 {{_logo}} 與 {{_siteName}}（階段 5 設計 §11.2、T-V40d）：只有引擎自己產生的那一個 img 會輸出。</summary>
public class PrintBrandTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public PrintBrandTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static readonly Dictionary<string, string> Name = new() { ["zh-TW"] = "報價單" };

    private async Task<(string Module, string Title, long RecordId)> MakeWorld(string title = "Q-001")
    {
        var module = await CreateModule(_admin);
        await Activate(_admin, module);
        var key = await TitleKey(_admin, module);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = new Dictionary<string, object> { [key] = title } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (module, key, (await JsonOf(created)).GetProperty("id").GetInt64());
    }

    private async Task<string> PrintBody(string module, long recordId, string body)
    {
        var key = "t" + Guid.NewGuid().ToString("N")[..8];
        var saved = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/print-templates", new { key, name = Name, body, active = true });
        saved.StatusCode.Should().Be(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        return await Print(recordId, key);
    }

    private async Task<string> Print(long recordId, string key)
    {
        var res = await _admin.GetAsync($"{Base}/records/{recordId}/print/{key}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var html = await res.Content.ReadAsStringAsync();
        return html[(html.IndexOf("<body>", StringComparison.Ordinal) + 6)..html.IndexOf("</body>", StringComparison.Ordinal)].Trim();
    }

    private async Task SetBrand(string? siteName = "示範科技", bool logo = true)
    {
        (await _admin.PutAsJsonAsync($"{Base}/system/theme", new { mode = "system", style = "signature", siteName })).EnsureSuccessStatusCode();
        if (!logo) return;
        var file = new ByteArrayContent(LogoBytes.Png());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        (await _admin.PostAsync($"{Base}/system/brand/logo?variant=light", new MultipartFormDataContent { { file, "file", "logo.png" } })).EnsureSuccessStatusCode();
    }

    private const string Image = "<img src=\"/api/v3/dynamic/brand/logo\\?variant=light&amp;v=[0-9a-f]+\" alt=\"([^\"]*)\" style=\"max-height:48px;max-width:100%\">";

    [Fact]
    public async Task TV40d_LogoAndSiteName_Configured_OutputsTrustedImage()
    {
        await SetBrand();
        var w = await MakeWorld();
        var html = await PrintBody(w.Module, w.RecordId, "<div>{{_logo}}</div><p>{{ _siteName }}</p>");
        html.Should().MatchRegex($"^<div>{Image}</div><p>示範科技</p>$");
        Regex.Match(html, Image).Groups[1].Value.Should().Be("示範科技");
    }

    [Fact]
    public async Task TV40d_NothingConfigured_OutputsEmpty()
    {
        var w = await MakeWorld();
        (await PrintBody(w.Module, w.RecordId, "<div>[{{_logo}}]</div><p>[{{_siteName}}]</p>")).Should().Be("<div>[]</div><p>[]</p>");
    }

    /// <summary>T-V40d：放在屬性裡不會展開成標籤，屬性值也不留下內部記號。</summary>
    [Fact]
    public async Task TV40d_LogoInsideAttribute_IsNotExpanded()
    {
        await SetBrand();
        var w = await MakeWorld();
        foreach (var body in new[] { "<a href=\"https://x.example/{{_logo}}\">a</a>", "<div class=\"{{_logo}}\">a</div>", "<p style=\"color:{{_logo}}\">a</p>", "<td title='{{_logo}}'>a</td>" })
        {
            var html = await PrintBody(w.Module, w.RecordId, body);
            html.Should().NotContain("<img", body).And.NotContain("brand/logo", body).And.NotContain("fwlogo", body);
            html.Should().Contain(">a<", body);
        }
    }

    /// <summary>使用者在範本自己寫的 img 一律不放行：照抄引擎的寫法也不行，存檔繞過驗證直接寫資料庫也不行。</summary>
    [Fact]
    public async Task HandWrittenImg_IsNeverAllowed()
    {
        await SetBrand();
        var w = await MakeWorld();
        const string own = "<img src=\"/api/v3/dynamic/brand/logo?variant=light\" alt=\"x\" style=\"max-height:48px;max-width:100%\">";
        foreach (var body in new[] { own + "<p>a</p>", "<img src=\"https://attacker.example/p.png\"><p>a</p>", "<IMG SRC=x onerror=alert(1)><p>a</p>", "<img {{_logo}} src=x><p>a</p>" })
        {
            var html = await PrintBody(w.Module, w.RecordId, body);
            html.Should().NotContainEquivalentOf("<img", body).And.NotContain("attacker.example").And.NotContain("onerror");
        }

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var moduleId = db.Set<Module>().Single(m => m.Key == w.Module).Id;
            db.Set<PrintTemplate>().First(t => t.ModuleId == moduleId).Body = own + "<p>b</p>";
            db.SaveChanges();
        }
        var list = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Module}/print-templates/definitions"));
        var key = list.EnumerateArray().Single(t => t.GetProperty("body").GetString()!.Contains("<p>b</p>")).GetProperty("key").GetString()!;
        (await Print(w.RecordId, key)).Should().NotContain("<img").And.Contain("<p>b</p>");
    }

    /// <summary>欄位值與公司名稱裡的標籤一律跳脫；值寫成佔位符也不會再展開。</summary>
    [Fact]
    public async Task ValuesAndSiteName_AreEncoded()
    {
        await SetBrand("\"><script>x</script>");
        var w = await MakeWorld("<img src=x>{{_logo}}");
        var html = await PrintBody(w.Module, w.RecordId, "<p>{{_title}}</p><p>{{_siteName}}</p>");
        html.Should().NotContain("<img").And.NotContain("<script").And.Contain("&lt;img src=x&gt;{{_logo}}");

        var logo = await PrintBody(w.Module, w.RecordId, "<div>{{_logo}}</div>");
        logo.Should().MatchRegex($"^<div>{Image}</div>$").And.NotContain("<script");
    }

    /// <summary>
    /// 直接開這個網址時標頭與文件自己的 CSP 同時生效，預覽（srcdoc）只有後者：有 Logo 時兩處是同一份政策，只多放行同站的圖。
    /// 沒有輸出 Logo（範本沒用到，或沒設）時兩處都和沒有這個功能時一樣。
    /// </summary>
    [Fact]
    public async Task Csp_HeaderAndDocumentAgree_SelfImagesOnlyWhenTheLogoIsPrinted()
    {
        var w = await MakeWorld();
        foreach (var (key, body) in new[] { ("plain-doc", "<p>x</p>"), ("logo-doc", "<p>{{_logo}}</p>") })
            (await _admin.PostAsJsonAsync($"{Base}/modules/{w.Module}/print-templates", new { key, name = Name, body, active = true })).EnsureSuccessStatusCode();
        async Task<(string Header, string Meta)> Csp(string key)
        {
            var res = await _admin.GetAsync($"{Base}/records/{w.RecordId}/print/{key}");
            var html = await res.Content.ReadAsStringAsync();
            return (res.Headers.GetValues("Content-Security-Policy").Single(), Regex.Match(html, "http-equiv=\"Content-Security-Policy\" content=\"([^\"]*)\"").Groups[1].Value);
        }
        var before = ("default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'", "default-src 'none'; style-src 'unsafe-inline'; img-src data:");
        (await Csp("plain-doc")).Should().Be(before);
        (await Csp("logo-doc")).Should().Be(before, "沒設 Logo，不必放行");

        await SetBrand();
        (await Csp("plain-doc")).Should().Be(before);
        var (header, meta) = await Csp("logo-doc");
        header.Should().Be("default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; base-uri 'none'; form-action 'none'");
        meta.Should().Be(header);
    }

    /// <summary>公司名稱與 Logo 是全站的值，放在明細迴圈裡每一列都印得出來；其他系統值照舊只看所在的列。</summary>
    [Fact]
    public async Task BrandValues_WorkInsideDetailLoops()
    {
        await SetBrand();
        var parent = await CreateModule(_admin);
        await Activate(_admin, parent);
        var child = await CreateModule(_admin);
        await AddField(_admin, child, "reference", new { refTarget = new { kind = "module", key = parent }, relation = "detail" });
        await Activate(_admin, child);
        var (parentTitle, childTitle) = (await TitleKey(_admin, parent), await TitleKey(_admin, child));
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{parent}/records", new
        {
            values = new Dictionary<string, object> { [parentTitle] = "H" },
            details = new Dictionary<string, object[]>
            {
                [child] = [new { values = new Dictionary<string, object> { [childTitle] = "a" } }, new { values = new Dictionary<string, object> { [childTitle] = "b" } }],
            },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        var html = await PrintBody(parent, id, $"{{{{#each {child}}}}}<div>{{{{_index}}}} {{{{{childTitle}}}}} {{{{_siteName}}}} {{{{_logo}}}}</div>{{{{/each}}}}");
        html.Should().MatchRegex($"^<div>1 a 示範科技 {Image}</div><div>2 b 示範科技 {Image}</div>$");
    }
}
