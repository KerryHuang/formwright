using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 變更狀態的生命週期（s2f 設計 §4，驗收 T-F2～T-F8、T-F11、T-F28）：進入（原因、快照、不支援變更的連動擋下、並行）、
/// 變更中豁免事實鎖、再確認算差異。雙跑（變更紀錄表的部分唯一索引與並行）。
/// </summary>
[Trait("Category", "Postgres")]
public class AmendmentTests : AmendTestKit
{
    // ---- Task 4：進入變更狀態 ----

    [Fact]
    public async Task Enter_WithReason_SeqOneSnapshotAllLines()   // T-F2 第 1 步
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-1", ("a", 10), ("b", 5));
        Rows(A.Job).Should().HaveCount(1);
        var res = await EnterAsync(doc.Id, "客戶改量");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var a = Amendments(doc.Id).Should().ContainSingle().Subject;
        a.Seq.Should().Be(1);
        a.Reason.Should().Be("客戶改量");
        a.ClosedTime.Should().BeNull();
        a.StateOptionId.Should().Be(OptionIdOf("am-doc.changing"));
        var snapshot = AmendmentSnapshot.Parse(a.SnapshotJson);
        snapshot.Details[A.Line].Select(r => r.Id).Should().Equal(doc.Lines);
        var amountKey = await KeyAsync(A.Line, "amount");
        snapshot.Details[A.Line][0].Values[amountKey]!.Value.GetDecimal().Should().Be(1000);
        snapshot.Header[await KeyAsync(A.Doc, "no")]!.Value.GetString().Should().Be("SO-1");
        (await StatusLabelAsync(doc.Id)).Should().Be("變更中");
    }

    [Fact]
    public async Task Enter_ReasonRequired_Blank_400()   // T-F3 第 1 步
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-2", ("a", 10));
        var res = await EnterAsync(doc.Id, "  ");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        (await ErrorCodeAsync(res)).Should().Be("AmendReasonRequired");
        body.Should().Contain("請填寫變更原因");
        Amendments(doc.Id).Should().BeEmpty();
        (await StatusLabelAsync(doc.Id)).Should().Be("已確認");
    }

    [Fact]
    public async Task Enter_ReasonTooLong_400()
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-2b", ("a", 10));
        var res = await EnterAsync(doc.Id, new string('長', RecordAmendment.MaxReasonLength + 1));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain($"變更原因最多 {RecordAmendment.MaxReasonLength} 字");
    }

    [Fact]
    public async Task Enter_AmendingTrue_BlankReason_Ok()   // T-F3 第 2 步
    {
        await SetupAmendAsync(A.Package(reasonRequired: false));
        var doc = await ConfirmedDocAsync("SO-3", ("a", 10));
        var res = await EnterAsync(doc.Id, null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Amendments(doc.Id).Should().ContainSingle().Which.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Enter_WithOtherFieldChange_400()   // T-F4
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-4", ("a", 10));
        var res = await TransitAsync(doc.Id, "變更中", "改備註", new() { ["note"] = "順手改" });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        (await ErrorCodeAsync(res)).Should().Be("AmendEditWithTransition");
        body.Should().Contain("進入變更時不能同時修改內容，請先進入變更再修改");
        Amendments(doc.Id).Should().BeEmpty();

        // 送回與保存值相同的值不算改動（note 沒填過 → null）。用沒有事實的單：有事實的單帶了狀態以外的鍵，事實鎖本來就擋（既有行為）
        var plain = await ConfirmedDocAsync("SO-4b", ("b", 10));
        var same = await TransitAsync(plain.Id, "變更中", "改備註", new() { ["note"] = null, ["no"] = "SO-4b" });
        same.StatusCode.Should().Be(HttpStatusCode.OK, await same.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Enter_WithFactsOfEventWithoutAmend_409()   // T-F5
    {
        await SetupAmendAsync(A.Package(withAmend: false));
        var doc = await ConfirmedDocAsync("SO-5", ("a", 10));
        var res = await EnterAsync(doc.Id);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        (await ErrorCodeAsync(res)).Should().Be("AmendNotSupported");
        body.Should().Contain("這筆記錄已經有「確認建作業」的連動，連動不支援變更，只能取消重開");
        (await StatusLabelAsync(doc.Id)).Should().Be("已確認");
        Amendments(doc.Id).Should().BeEmpty();
    }

    [Fact]
    public async Task Enter_NoFacts_EventWithoutAmend_Ok()
    {
        // 只有乙類列：事件沒有建任何 am-job，沒有事實 → 不受 T-F5 限制
        await SetupAmendAsync(A.Package(withAmend: false));
        var doc = await ConfirmedDocAsync("SO-5b", ("b", 10));
        Facts(A.Event).Should().Be(0);
        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AmendingToAnotherAmending_409_StateUnchanged()
    {
        await SetupAmendAsync(A.Package(withSecondAmending: true));
        var doc = await ConfirmedDocAsync("SO-6", ("a", 10));
        (await EnterAsync(doc.Id, "第一個原因")).StatusCode.Should().Be(HttpStatusCode.OK);
        var first = Amendments(doc.Id).Single();

        var res = await TransitAsync(doc.Id, "變更中二", "第二個原因");
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await ErrorCodeAsync(res)).Should().Be("AmendAlreadyOpen");
        (await StatusLabelAsync(doc.Id)).Should().Be("變更中");
        var still = Amendments(doc.Id).Should().ContainSingle().Subject;
        still.Id.Should().Be(first.Id);
        still.Reason.Should().Be("第一個原因");
        still.ClosedTime.Should().BeNull();
    }

    [Fact]
    public async Task EventEffectEntersAmending_ReasonRequired_400()
    {
        await SetupAmendAsync(A.Package(withStatusEvent: true));
        var doc = await ConfirmedDocAsync("SO-7", ("a", 10));
        var refId = await CreateAsync(A.Ref, new() { ["name"] = "R1", ["doc"] = doc.Id });
        var res = await UpdateAsync(refId, new() { ["action"] = "changing" }, A.Ref);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        (await ErrorCodeAsync(res)).Should().Be("AmendReasonRequired");
        (await StatusLabelAsync(doc.Id)).Should().Be("已確認");
        Amendments(doc.Id).Should().BeEmpty();
        var actionKey = await KeyAsync(A.Ref, "action");
        var values = (await RecordAsync(refId)).GetProperty("values");
        (values.TryGetProperty(actionKey, out var action) && action.ValueKind == JsonValueKind.String ? action.GetString() : null)
            .Should().BeNull("am-ref 的寫入一起回滾");
    }

    [Fact]
    public async Task EventEffectEntersAmending_ReasonOptional_Opens()
    {
        await SetupAmendAsync(A.Package(withStatusEvent: true, reasonRequired: false));
        var doc = await ConfirmedDocAsync("SO-8", ("a", 10));
        var refId = await CreateAsync(A.Ref, new() { ["name"] = "R1", ["doc"] = doc.Id });
        var res = await UpdateAsync(refId, new() { ["action"] = "changing" }, A.Ref);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await StatusLabelAsync(doc.Id)).Should().Be("變更中");
        var a = Amendments(doc.Id).Should().ContainSingle().Subject;
        a.ClosedTime.Should().BeNull();
        a.Reason.Should().BeNull();
    }

    [Fact]
    public async Task Enter_Concurrent_OneWins()   // T-F7
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-9", ("a", 10));
        var rv = (await RecordAsync(doc.Id)).GetProperty("rowVersion").GetString();
        var second = App.AsUser();
        var results = await Task.WhenAll(
            TransitAsync(doc.Id, "變更中", "甲", rowVersion: rv),
            TransitAsync(doc.Id, "變更中", "乙", rowVersion: rv, as_: second));
        results.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict],
            string.Join(" | ", await Task.WhenAll(results.Select(r => r.Content.ReadAsStringAsync()))));
        Amendments(doc.Id).Should().ContainSingle(a => a.ClosedTime == null);
    }

    [Fact]
    public async Task EmptySystem_TempModule_EnterAndReconfirm()   // T-F28
    {
        var key = await CreateModule(Admin);
        var title = await TitleKey(Admin, key);
        var status = await AddField(Admin, key, "enum");
        async Task<long> Option(string label) =>
            (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
                new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        long draft = await Option("草稿"), confirmed = await Option("已確認"), changing = await Option("變更中");
        await Activate(Admin, key);
        App.GrantBusinessGroups(key);
        var wf = await Admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = confirmed }, new { optionId = changing, editable = true, amending = true } },
            transitions = new[]
            {
                new { from = draft, to = confirmed, groupIds = Array.Empty<long>() },
                new { from = confirmed, to = changing, groupIds = Array.Empty<long>() },
                new { from = changing, to = confirmed, groupIds = Array.Empty<long>() },
            },
        });
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await wf.Content.ReadAsStringAsync());

        var created = await JsonOf(await Admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new { values = new Dictionary<string, object> { [title] = "暫存單" } }));
        var id = created.GetProperty("id").GetInt64();
        async Task<HttpResponseMessage> To(long option, string? reason = null)
        {
            var rv = (await RecordAsync(id)).GetProperty("rowVersion").GetString();
            return await Admin.PutAsJsonAsync($"{Base}/records/{id}",
                new { values = new Dictionary<string, object> { [$"f_{status.Id}"] = $"opt_{option}" }, rowVersion = rv, amendReason = reason });
        }
        (await To(confirmed)).StatusCode.Should().Be(HttpStatusCode.OK);
        var enter = await To(changing, "空系統也能變更");
        enter.StatusCode.Should().Be(HttpStatusCode.OK, await enter.Content.ReadAsStringAsync());
        Amendments(id).Should().ContainSingle().Which.Reason.Should().Be("空系統也能變更");
        (await To(confirmed)).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
