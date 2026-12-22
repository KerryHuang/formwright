using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using S = DynamicModules.WebAPITests.Dynamic.AppTestPackagesS4p2;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 審查 P1-03：表頭自動轉移的條件欄位不能是入帳後仍可補的註記（補註記會讓已記帳的單自動轉移）。
/// 自動轉移只能由積木包定義，所以兩個方向都經套件：先引用再標（開啟後在設計器標）、先標再引用（同一份套件裡兩者都有，開啟整筆不套）。
/// 用 s4p2 的測試積木包（鐵則 3、4：和任何應用程式無關）。
/// </summary>
public class AnnotationPackageGuardTests : PartnerEventTestKit
{
    private const string Go = "\"code\": \"go\", \"type\": \"integer\", \"label\": { \"zh-TW\": \"go\" }, \"config\": { ";

    private static string Package(bool flagGo) =>
        S.Package(formatVersion: 39, workflow: S.AutoWorkflow).Replace(Go, Go + (flagGo ? "\"editableAfterBooking\": true " : ""));

    [Fact]
    public async Task P1_03_ReferencedThenFlagged_DesignerRejects()
    {
        Package(true).Should().Contain("\"editableAfterBooking\": true", "替換真的命中");
        await ImportOkAsync(Package(false));
        await OpenAsync(S.Id);

        var key = (await FieldsByLabel(Admin, S.Plan))["go"];
        var go = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{S.Plan}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == key);
        var res = await Admin.PutAsJsonAsync($"{Base}/fields/{go.GetProperty("id").GetInt64()}", new
        {
            type = "integer", label = new Dictionary<string, string> { ["zh-TW"] = "go" },
            config = new { editableAfterBooking = true }, blockId = go.GetProperty("blockId").GetInt64()
        });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("「go」被自動轉移的條件引用，不能設為入帳後仍可補");
    }

    [Fact]
    public async Task P1_03_FlaggedAndReferencedInOnePackage_OpenRejectedAndRolledBack()
    {
        await ImportOkAsync(Package(true));
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/{S.Id}/open", new { groupMap = new Dictionary<string, object>() });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("被自動轉移的條件引用");
        (await Admin.GetAsync($"{Base}/modules/{S.Plan}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "整筆回滾，模組沒建");
    }
}
