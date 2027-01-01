using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;
using N = DynamicModules.WebAPITests.Dynamic.AppUpgradeIntegrationNotifyTests;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 空清單與沒有宣告通知，在變更歷程看得出差別（#586，第三輪必修 4）：不能自動調整時，空清單提示「通知對象群組沒有成員」，沒有宣告的不提示。
/// 新版只拿掉通知、其他都沒變，更新後就不該再提示。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class IntegrationNotifyHistoryTests : AmendTestKit
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OnlyNotifyRemoved_StopsTheNoRecipientHint_586(bool upgraded, bool hinted)
    {
        var source = JsonNode.Parse(A.Package())!;
        source["events"] = new JsonArray();
        await SetupAmendAsync(source.ToJsonString());
        await ImportOkAsync(JobPackage("1.0.0", notify: true));
        var map = new[] { "gx", "gy", "idle" }.ToDictionary(c => c, _ => (object)new { mode = "create" });
        var opened = await Admin.PostAsJsonAsync($"{Apps}/packages/{N.Job}/open", new { groupMap = map });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        (await Admin.PutAsJsonAsync($"{Apps}/{N.Job}/integrations/fromSrc", new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        Grant("nt-job-doc");
        if (upgraded) await UpgradeAsync(JobPackage("1.1.0", notify: false));

        var doc = await ConfirmedDocAsync("SO-N1", ("a", 10));
        // 有人改過目標，變更就不能自動調整
        var touched = await UpdateAsync(Rows("nt-job-doc").Single().Id, new() { ["數量"] = 3 }, "nt-job-doc");
        touched.StatusCode.Should().Be(HttpStatusCode.OK, await touched.Content.ReadAsStringAsync());
        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["qty"] = 12 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        var done = await TransitAsync(doc.Id, "已確認");
        done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());

        AmendmentDiffData.Parse(Amendments(doc.Id).Single().DiffJson!).NotifyGroupsEmpty.Should().Be(hinted);
        Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == N.Event)).Definition.Amend!.NotifyGroupIds.Should().Match(g => hinted == (g != null));
    }

    private async Task UpgradeAsync(string package)
    {
        (await ImportAsync(package)).IsSuccessStatusCode.Should().BeTrue();
        var preview = await JsonOf(await Admin.PostAsJsonAsync($"{Apps}/{N.Job}/upgrade/preview", new { }));
        var res = await Admin.PostAsJsonAsync($"{Apps}/{N.Job}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "integration:fromSrc" } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>借用通知測試的作業套件，來源換成有「變更中」狀態的單據。</summary>
    private static string JobPackage(string version, bool notify)
    {
        var job = JsonNode.Parse(N.JobPackage(version, [])
            .Replace($"{N.Src}/doc", $"{A.Id}/{A.Doc}", StringComparison.Ordinal).Replace($"{N.Src}/line", $"{A.Id}/{A.Line}", StringComparison.Ordinal))!;
        var integration = job["integrations"]![0]!;
        integration["with"] = new JsonArray(new JsonObject { ["id"] = A.Id, ["modules"] = new JsonArray(A.Doc, A.Line) });
        integration["fields"]![0]!["config"]!["refTarget"] = new JsonObject { ["kind"] = "module", ["app"] = A.Id, ["key"] = A.Line };
        integration["events"]![0]!["trigger"]!["from"] = new JsonArray("draft", "changing");
        if (!notify) integration["events"]![0]!["amend"]!.AsObject().Remove("notify");
        return job.ToJsonString();
    }
}
