using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 轉換的表頭一致欄位 header.same（s2g2 設計 C-18、T-G18 第 2、3 步的平台版）：目標表頭的一致欄位必須等於原單；
/// 原單有未刪除、未取消的下游時不能改來源欄位（409 HeaderSameLocked）。格式 19 以下帶 header.same 整份拒絕。
/// 內建出貨單、進貨單過帳後唯讀，改不到原單，所以 409 這一支用測試套件（原單可編輯）驗。
/// </summary>
public partial class IntegrationConversionTests
{
    private static string SameConversion() =>
        P.ConversionJson().Replace("\"to\": \"t-doc.memo\" } ]", "\"to\": \"t-doc.memo\" } ], \"same\": [\"t-doc.memo\"]");

    [Fact]
    public async Task HeaderSame_Format19Rejected()
    {
        await ImportOkAsync(P.PartnerPackage());
        var body = await RejectedAsync(P.OwnerPackage(formatVersion: 19, conversions: $"[ {SameConversion()} ]"));
        body.Should().Contain("header.same");
    }

    [Fact]
    public async Task HeaderSame_TargetMismatch400_SourceChangeLocked409_FreeAfterTargetDeleted()   // T-G18 第 2、3 步（平台）
    {
        await SetupAsync(P.OwnerPackage(formatVersion: 20, conversions: $"[ {SameConversion()} ]"));
        var s = await NewSourceAsync();
        var target = await ConvertOkAsync(s, 2);
        var tHead = await FieldsByLabel(_admin, P.TDoc);
        var pHead = await FieldsByLabel(_admin, P.PDoc);

        async Task<HttpResponseMessage> SetAsync(long id, string key, string value)
        {
            var current = await GetAsync(id);
            return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
            {
                values = new Dictionary<string, object> { [key] = value }, rowVersion = current.GetProperty("rowVersion").GetString()
            });
        }

        var mismatch = await SetAsync(target, tHead["memo"], "別的備註");
        var body = SalesRig.Text(await mismatch.Content.ReadAsStringAsync());
        mismatch.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("必須和原單相同");

        var locked = await SetAsync(s.Id, pHead["memo"], "改了備註");
        body = SalesRig.Text(await locked.Content.ReadAsStringAsync());
        locked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("已經有下游").And.Contain("HeaderSameLocked");

        var rowVersion = (await GetAsync(target)).GetProperty("rowVersion").GetString();
        (await _admin.DeleteAsync($"{Base}/records/{target}?rowVersion={rowVersion}")).IsSuccessStatusCode.Should().BeTrue();
        (await SetAsync(s.Id, pHead["memo"], "改了備註")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
