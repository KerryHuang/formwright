using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#128：匯出套件時缺繁中的名稱照補值匯出，警告列出是哪些（依請求語系）；繁中齊全時沒有這類警告。</summary>
[Trait("Category", "Postgres")]
public sealed class AppExportNameFillApiTests : IDisposable
{
    private const string AppId = "t11";
    private const string Apps = SharedMasterRig.Apps;

    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static JsonObject Package(int formatVersion = 10) => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "量值名稱測試" } },
          "modules": [
            { "code": "doc", "key": "t11-doc", "name": { "zh-TW": "文件" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "主要" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                  "options": [ { "code": "open", "label": { "zh-TW": "進行中" } }, { "code": "done", "label": { "zh-TW": "完成" } } ] }
              ] } ],
              "permissions": [] }
          ],
          "reports": [ { "code": "byStatus", "name": "狀態分布", "shareWith": [], "definition":
            { "version": 1, "mainModule": "doc", "child": null, "columns": [],
              "groups": [ { "field": { "source": "main", "field": "doc.status", "via": null }, "bucket": null } ],
              "measures": [ { "id": "n", "kind": "countMain", "field": null, "condition": null } ],
              "filters": [], "primaryDateField": null, "dateRange": null, "sort": [], "viz": "donut" } } ]
        }
        """)!.AsObject();

    private static long ReportId(SharedMasterRig rig) => rig.Db(db =>
    {
        var appId = db.Set<App>().Single(a => a.Key == AppId).Id;
        return db.Set<AppReport>().Single(r => r.AppId == appId).ReportId;
    });

    private async Task OpenAsync()
    {
        await _rig.ImportAsync(Package().ToJsonString());
        await _rig.OpenOkAsync(AppId, new { groupMap = new { } });
    }

    /// <summary>必填語系改成越南文後，建只有越南文名稱的報表（改既有報表的名稱）與欄位。</summary>
    private async Task VietnameseOnlyNamesAsync()
    {
        (await _rig.Admin.PutAsJsonAsync($"{Base}/system/policies/locale.requiredText", new { value = new[] { "vi" } })).EnsureSuccessStatusCode();
        var id = ReportId(_rig);
        var current = await JsonOf(await _rig.Admin.GetAsync($"{Base}/reports/{id}"));
        var put = await _rig.Admin.PutAsJsonAsync($"{Base}/reports/{id}",
            new { name = new Dictionary<string, string> { ["vi"] = "Phân bố trạng thái" }, definition = current.GetProperty("definition") });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var block = _rig.Db(db => db.Set<Block>().Single().Id);
        var field = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/t11-doc/fields",
            new { blockId = block, type = "text", label = new Dictionary<string, string> { ["vi"] = "Ghi chú" }, config = new { } });
        field.StatusCode.Should().Be(HttpStatusCode.Created, await field.Content.ReadAsStringAsync() + _rig.LastError());
    }

    [Fact]
    public async Task VietnameseOnlyNames_ExportSucceeds_WarningsListThem_AndReimports()
    {
        await OpenAsync();
        await VietnameseOnlyNamesAsync();

        var (exported, warnings) = await _rig.ExportAsync(AppId);

        warnings.Should().Contain("以下報表名稱缺繁體中文，匯出的積木包已用其他語系的文字補上：Phân bố trạng thái");
        warnings.Should().Contain("以下欄位名稱缺繁體中文，匯出的積木包已用其他語系的文字補上：文件 / Ghi chú");
        warnings.Count(w => w.Contains("缺繁體中文")).Should().Be(2);
        exported.GetProperty("reports")[0].GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("Phân bố trạng thái");

        using var other = new SharedMasterRig();
        await other.ImportAsync(exported.GetRawText());
        await other.OpenOkAsync(AppId, new { groupMap = new { } });
    }

    [Fact]
    public async Task Warnings_FollowRequestLocale()
    {
        await OpenAsync();
        await VietnameseOnlyNamesAsync();
        _rig.Admin.DefaultRequestHeaders.Remove("X-Locale");
        _rig.Admin.DefaultRequestHeaders.Add("X-Locale", "en-US");

        var (_, warnings) = await _rig.ExportAsync(AppId);

        warnings.Should().Contain("These report names have no Traditional Chinese. The exported package filled it in with text from another language: Phân bố trạng thái");
    }

    /// <summary>#199：略過設定的警告（含巢狀原因）依請求語系；回應清單與下載對話框用的是同一份。</summary>
    [Fact]
    public async Task SkippedSettingWarnings_FollowRequestLocale()
    {
        await OpenAsync();
        var status = _rig.Db(db => db.Set<Field>().AsEnumerable().Single(f => f.LabelI18n.Resolve("zh-TW") == "狀態").Id);
        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{status}/status", new { status = "Inactive" })).EnsureSuccessStatusCode();
        _rig.Admin.DefaultRequestHeaders.Remove("X-Locale");
        _rig.Admin.DefaultRequestHeaders.Add("X-Locale", "en-US");

        var list = await JsonOf(await _rig.Admin.GetAsync($"{Apps}/{AppId}/export/warnings"));

        list.GetProperty("otherWarnings").EnumerateArray().Select(w => w.GetString())
            .Should().Equal("Report \"狀態分布\" was not exported (The report refers to a field that is outside the block pack or inactive)");
    }

    [Fact]
    public async Task ManyLongNames_HeaderCarriesOnlyTheCount_AndTheListIsComplete()
    {
        await OpenAsync();
        await VietnameseOnlyNamesAsync();
        var block = _rig.Db(db => db.Set<Block>().Single().Id);
        // 非 ASCII 的長名稱：全部編碼塞進標頭會超過一般 proxy 的回應標頭上限（約 16 KB）
        var names = Enumerable.Range(0, 30).Select(i => new string('ệ', 98) + i.ToString("00")).ToList();
        foreach (var name in names)
        {
            var field = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/t11-doc/fields",
                new { blockId = block, type = "text", label = new Dictionary<string, string> { ["vi"] = name }, config = new { } });
            field.StatusCode.Should().Be(HttpStatusCode.Created, await field.Content.ReadAsStringAsync() + _rig.LastError());
        }

        var res = await _rig.Admin.GetAsync($"{Apps}/{AppId}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Headers.Concat(res.Content.Headers).Sum(h => h.Key.Length + h.Value.Sum(v => v.Length)).Should().BeLessThan(4096);

        var list = await JsonOf(await _rig.Admin.GetAsync($"{Apps}/{AppId}/export/warnings"));
        var warnings = list.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        res.Headers.GetValues("X-Export-Warning-Count").Single().Should().Be(warnings.Count.ToString());
        var fills = list.GetProperty("nameFills").EnumerateArray().ToDictionary(
            g => g.GetProperty("kind").GetString()!, g => g.GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToList());
        fills.Keys.Should().BeEquivalentTo("Report", "Field");
        fills["Report"].Should().Equal("Phân bố trạng thái");
        fills["Field"].Should().BeEquivalentTo(names.Append("Ghi chú").Select(n => $"文件 / {n}"));
    }

    [Fact]
    public async Task WarningList_HasTheSamePermissionAsExport()
    {
        await OpenAsync();

        foreach (var client in new[] { _rig.App.AsUser("planner01"), _rig.App.AsUser(null) })
        {
            var export = await client.GetAsync($"{Apps}/{AppId}/export");
            var list = await client.GetAsync($"{Apps}/{AppId}/export/warnings");
            export.IsSuccessStatusCode.Should().BeFalse();
            list.StatusCode.Should().Be(export.StatusCode);
        }
        (await _rig.Admin.GetAsync($"{Apps}/no-such-app/export/warnings")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OtherWarnings_ListEverythingButTheNameFills()
    {
        await OpenAsync();
        await VietnameseOnlyNamesAsync();
        // 報表分組用到的欄位停用：報表匯不出（略過的設定），同時還有越南文欄位名稱要補值
        var status = _rig.Db(db => db.Set<Field>().AsEnumerable().Single(f => f.LabelI18n.Resolve("zh-TW") == "狀態").Id);
        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{status}/status", new { status = "Inactive" })).EnsureSuccessStatusCode();

        var list = await JsonOf(await _rig.Admin.GetAsync($"{Apps}/{AppId}/export/warnings"));

        var all = list.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        var others = list.GetProperty("otherWarnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        others.Should().Contain(w => w.Contains("Phân bố trạng thái") && w.Contains("未匯出"));
        others.Should().NotContain(w => w.Contains("缺繁體中文"));
        all.Should().BeEquivalentTo(others.Append("以下欄位名稱缺繁體中文，匯出的積木包已用其他語系的文字補上：文件 / Ghi chú"));
    }

    [Fact]
    public async Task CompleteTraditionalChinese_NoNameWarnings()
    {
        await OpenAsync();

        var (_, warnings) = await _rig.ExportAsync(AppId);

        warnings.Should().NotContain(w => w.Contains("缺繁體中文"));
        var list = await JsonOf(await _rig.Admin.GetAsync($"{Apps}/{AppId}/export/warnings"));
        list.GetProperty("nameFills").GetArrayLength().Should().Be(0);
    }
}
