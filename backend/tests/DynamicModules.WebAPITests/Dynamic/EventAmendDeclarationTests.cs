using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 事件的變更調和宣告 amend（s2f 設計 §6.1、§9.1，驗收 T-F27b）：套件讀寫原樣保留、舊格式拒絕、
/// 設計器建立時驗證（效果形狀、set 子集、追溯欄位、狀態、歸零取消、通知群組）、設計器保存不帶 amend 時保留。
/// </summary>
public class EventAmendDeclarationTests : AmendTestKit
{
    private async Task<JsonObject> EventJsonAsync()
    {
        var node = JsonNode.Parse(await Admin.GetStringAsync($"{Base}/events/{A.Event}"))!;
        var ev = (node is JsonArray arr ? arr[0] : node)!.DeepClone().AsObject();
        ev.Remove("warnings");
        ev.Remove("integrationApp");
        return ev;
    }

    /// <summary>以現有事件為底另建一個新事件（新 key），<paramref name="change"/> 改它的定義；回應 body。</summary>
    private async Task<(HttpStatusCode Status, string Body)> CreateVariantAsync(Action<JsonObject> change)
    {
        var ev = await EventJsonAsync();
        ev["key"] = "am-variant";
        change(ev["definition"]!.AsObject());
        var res = await Admin.PostAsJsonAsync($"{Base}/events", ev);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private static JsonObject AmendOf(JsonObject def) => def["amend"]!.AsObject();

    [Fact]
    public async Task Package_WithAmend_InstallsAndExportsSame()
    {
        await SetupAmendAsync();
        var amend = EventOf(A.Event).Definition.Amend;
        amend.Should().NotBeNull();
        amend!.UpdateWhenStates.Should().Equal(OptionIdOf("am-job.draft"));
        amend.SetFieldIds.Should().Equal(FieldIdOf("am-job.qty"), FieldIdOf("am-job.due"));
        amend.CancelWhenZero.Should().Be(new EventAmendCancel(FieldIdOf("am-line.qty"), OptionIdOf("am-job.cancelled")));
        amend.NotifyGroupIds.Should().ContainSingle();

        var exported = JsonNode.Parse(await Admin.GetStringAsync($"{Apps}/{A.Id}/export"))!;
        var package = exported["package"] ?? exported;
        package["formatVersion"]!.GetValue<int>().Should().Be(AppPackageData.CurrentFormatVersion);
        var ev = package["events"]!.AsArray().Single(e => e!["code"]!.GetValue<string>() == A.Event)!;
        var a = ev["amend"]!;
        a["updateWhen"]!["states"]!.AsArray().Select(s => s!.GetValue<string>()).Should().Equal("draft");
        a["set"]!.AsArray().Select(s => s!.GetValue<string>()).Should().Equal("am-job.qty", "am-job.due");
        a["cancelWhenZero"]!["field"]!.GetValue<string>().Should().Be("am-line.qty");
        a["cancelWhenZero"]!["to"]!.GetValue<string>().Should().Be("cancelled");
        // 匯出時群組代號換成系統群組的 key（同轉移、報表分享），且列在匯出的 groups 裡
        var notify = a["notify"]!["groups"]!.AsArray().Select(s => s!.GetValue<string>()).Should().ContainSingle().Subject;
        package["groups"]!.AsArray().Select(g => g!["code"]!.GetValue<string>()).Should().Contain(notify);
    }

    [Fact]
    public async Task Format17_WithAmend_Rejected()
    {
        var body = await RejectedAsync(A.Package(formatVersion: 17).Replace("\"amending\": { \"reasonRequired\": true }", "\"readOnly\": false"));
        body.Should().Contain($"events[{A.Event}]: formatVersion 18 才支援 amend");
    }

    // ---- 修正輪 1：必修 6（缺必填鍵）、7（語意驗證匯入就擋）、8（舊格式 null 新鍵）----

    private static string AmendNull(string package) =>
        System.Text.RegularExpressions.Regex.Replace(package, @"""amend"": \{.*?""notify"": \{ ""groups"": \[""aPlanner""\] \} \}", @"""amend"": null",
            System.Text.RegularExpressions.RegexOptions.Singleline);

    [Fact]
    public async Task Package_AmendMissingStates_400()
    {
        var body = await RejectedAsync(A.Package().Replace("\"updateWhen\": { \"states\": [\"draft\"] }", "\"updateWhen\": {}"));
        body.Should().Contain($"events[{A.Event}].amend.updateWhen.states: 必填");
    }

    [Fact]
    public async Task Package_AmendMissingSet_400()
    {
        var body = await RejectedAsync(A.Package().Replace("\"set\": [\"am-job.qty\", \"am-job.due\"],", ""));
        body.Should().Contain($"events[{A.Event}].amend.set: 必填");
    }

    [Fact]
    public async Task Package_AmendSetStatusField_RejectedOnImport()
    {
        var body = await RejectedAsync(A.Package().Replace("\"set\": [\"am-job.qty\", \"am-job.due\"]", "\"set\": [\"am-job.qty\", \"am-job.status\"]"));
        body.Should().Contain("不在這個效果的設定裡，或是追溯、狀態欄位");
    }

    [Fact]
    public async Task Package_AmendCancelToNormalState_RejectedOnImport()
    {
        var body = await RejectedAsync(A.Package().Replace("\"cancelWhenZero\": { \"field\": \"am-line.qty\", \"to\": \"cancelled\" }",
            "\"cancelWhenZero\": { \"field\": \"am-line.qty\", \"to\": \"released\" }"));
        body.Should().Contain("歸零取消的目標狀態必須是取消類狀態");
    }

    [Fact]
    public async Task Package_AmendCancelFieldOfOtherModule_RejectedOnImport()
    {
        // 修正輪 2 R2：am-job.qty 是數字欄位，但不屬於 each（am-line）；建立事件時會被擋，匯入就要擋
        var body = await RejectedAsync(A.Package().Replace("\"cancelWhenZero\": { \"field\": \"am-line.qty\", \"to\": \"cancelled\" }",
            "\"cancelWhenZero\": { \"field\": \"am-job.qty\", \"to\": \"cancelled\" }"));
        body.Should().Contain("歸零取消依據的欄位必須是來源明細的數字欄位");
    }

    [Fact]
    public async Task Package_AmendCancelFieldOfOtherModule_PartnerTarget_RejectedOnImport()
    {
        // 修正輪 3 R2 收尾：目標是夥伴模組（不在本套件）時，歸零欄位屬於 each 的前綴檢查照樣先做
        var body = await RejectedAsync(A.Package()
            .Replace("\"kind\": \"create\", \"target\": \"am-job\", \"each\": \"am-line\"", "\"kind\": \"create\", \"target\": \"other-app/job\", \"each\": \"am-line\"")
            .Replace("\"cancelWhenZero\": { \"field\": \"am-line.qty\", \"to\": \"cancelled\" }", "\"cancelWhenZero\": { \"field\": \"am-job.qty\", \"to\": \"cancelled\" }"));
        body.Should().Contain("歸零取消依據的欄位必須是來源明細的數字欄位");
    }

    [Fact]
    public async Task Package_AmendSemanticError_English_KeepsPathPrefix()
    {
        // 修正輪 2 代做 #2：可翻譯的錯誤仍帶「events[代號].amend: 」路徑前綴（ErrorRefs 保留路徑包裝）
        var p = A.Package().Replace("\"cancelWhenZero\": { \"field\": \"am-line.qty\", \"to\": \"cancelled\" }",
            "\"cancelWhenZero\": { \"field\": \"am-job.qty\", \"to\": \"cancelled\" }");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Apps}/packages/import") { Content = new StringContent(p, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Locale", "en-US");
        var res = await Admin.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain($"events[{A.Event}].amend: The field for cancel-on-zero");
    }

    [Fact]
    public async Task Format17_NullAmending_Rejected()
    {
        var body = await RejectedAsync(A.Package(withAmend: false, formatVersion: 17).Replace("\"amending\": { \"reasonRequired\": true }", "\"amending\": null"));
        body.Should().Contain("formatVersion 18 才支援 amending");
    }

    [Fact]
    public async Task Format17_NullAmend_Rejected()
    {
        var p = AmendNull(A.Package(formatVersion: 17).Replace("\"amending\": { \"reasonRequired\": true }", "\"readOnly\": false"));
        p.Should().Contain("\"amend\": null");
        var body = await RejectedAsync(p);
        body.Should().Contain("formatVersion 18 才支援 amend");
    }

    [Fact]
    public async Task Amend_OnUpdateEffect_400()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(def => def["effects"]![0]!["kind"] = "update");
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("變更調和只能用在只有一個逐列新增（create＋each）效果的事件");
    }

    [Fact]
    public async Task Amend_SetNotInEffect_400()
    {
        await SetupAmendAsync();
        var name = FieldIdOf("am-job.name");
        var (status, body) = await CreateVariantAsync(def =>
        {
            var set = def["effects"]![0]!["set"]!.AsArray();
            set.Remove(set.Single(s => s!["to"]!.GetValue<long>() == name));
            AmendOf(def)["setFieldIds"]!.AsArray().Add(name);
        });
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("不在這個效果的設定裡，或是追溯、狀態欄位");
    }

    [Fact]
    public async Task Amend_SetIsRowField_400()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(def => AmendOf(def)["setFieldIds"]!.AsArray().Add(FieldIdOf("am-job.docLine")));
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("不在這個效果的設定裡，或是追溯、狀態欄位");
    }

    [Fact]
    public async Task Amend_UpdateWhenCancelledState_400()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(def => AmendOf(def)["updateWhenStates"] = new JsonArray(OptionIdOf("am-job.cancelled")));
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("自動調整的狀態必須是目標狀態流程的一般狀態");
    }

    [Fact]
    public async Task Amend_CancelToNotCancelledState_400()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(def => AmendOf(def)["cancelWhenZero"]!["toState"] = OptionIdOf("am-job.released"));
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("歸零取消的目標狀態必須是取消類狀態");
    }

    [Fact]
    public async Task Amend_CancelFieldNotNumber_400()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(def => AmendOf(def)["cancelWhenZero"]!["fieldId"] = FieldIdOf("am-line.name"));
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("歸零取消依據的欄位必須是來源明細的數字欄位");
    }

    [Fact]
    public async Task Amend_UnknownGroup_400()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(def => AmendOf(def)["notifyGroupIds"] = new JsonArray(999999L));
        status.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("通知群組「999999」不存在");
    }

    [Fact]
    public async Task Amend_Valid_Created()
    {
        await SetupAmendAsync();
        var (status, body) = await CreateVariantAsync(_ => { });
        status.Should().Be(HttpStatusCode.Created, body);
        EventOf("am-variant").Definition.Amend.Should().BeEquivalentTo(EventOf(A.Event).Definition.Amend);
    }

    [Fact]
    public async Task EditorSave_WithoutAmend_KeepsStored_DifferentAmend_400()
    {
        await SetupAmendAsync();
        var before = EventOf(A.Event).Definition.Amend;
        var ev = await EventJsonAsync();
        ev["definition"]!.AsObject().Remove("amend");
        var res = await Admin.PutAsJsonAsync($"{Base}/events/{A.Event}", ev);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        EventOf(A.Event).Definition.Amend.Should().BeEquivalentTo(before);

        ev = await EventJsonAsync();
        AmendOf(ev["definition"]!.AsObject())["setFieldIds"] = new JsonArray(FieldIdOf("am-job.qty"));
        res = await Admin.PutAsJsonAsync($"{Base}/events/{A.Event}", ev);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("由積木包定義，不能在設計器修改");
    }

}
