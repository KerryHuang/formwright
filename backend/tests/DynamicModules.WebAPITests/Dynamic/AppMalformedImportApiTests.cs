using System.Net;
using System.Text;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 格式錯誤的積木包與範本檔走完整個匯入端點都回 400 並指出位置，不是 500（#551）。
/// 各種位置的掃描在 AppMalformedFileTests；這裡抽幾種確認端點後段（上限、摘要、稽核、寫入）沒有另外拋例外。
/// </summary>
public class AppMalformedImportApiTests : IDisposable
{
    private const string Template = """
        { "formatVersion": 1, "key": "tpl", "name": { "zh-TW": "範本" }, "modules": [
          { "code": "emp", "key": "tpl-emp", "name": { "zh-TW": "員工" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "fields": [
              { "code": "title", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ],
            "rules": [], "views": [],
            "permissions": [ { "group": "sales", "privileges": { "query": true } } ] } ] }
        """;

    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Theory]
    [InlineData("""{ "code": "shipAddress", "type": "text",""", """{ "type": "text",""", "contributions[")]
    [InlineData("""{ "code": "phone", "type": "phone", "label": { "zh-TW": "電話" }, "config": {} }""", "null", "fields[2]")]
    [InlineData("\"field\": \"bp/partner.role\", ", "", "refGuard")]
    public async Task AMalformedPackage_IsA400WithThePosition(string from, string to, string position)
    {
        await _rig.ImportAsync(SharedMasterPackages.Bp);
        await _rig.ImportAsync(SharedMasterPackages.Ct);
        var package = SharedMasterPackages.Stock.Contains(from) ? SharedMasterPackages.Stock : SharedMasterPackages.Crm;
        package.Should().Contain(from);
        await ShouldBe400Async(package.Replace(from, to), position);
    }

    [Theory]
    [InlineData("\"code\": \"emp\", ", "", "modules[0]")]
    [InlineData("\"group\": \"sales\", ", "", "permissions[0]")]
    public async Task AMalformedTemplate_IsA400WithThePosition(string from, string to, string position)
    {
        Template.Should().Contain(from);
        await ShouldBe400Async(Template.Replace(from, to), position);
    }

    private async Task ShouldBe400Async(string json, string position)
    {
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(position);
    }
}
