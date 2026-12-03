using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Amendments;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// 修正輪 1：同一事件先以一個效果改內容、再以另一個效果進入變更 → 400（檢查看整個請求的寫入日誌，不只單次 handler 輸入）；
    /// 沒有被擋時快照會是改過的值。
    /// </summary>
    [Fact]
    public async Task EventEffects_EditThenEnter_400()
    {
        await SetupAmendAsync(A.Package(withStatusEvent: true, reasonRequired: false));
        var doc = await ConfirmedDocAsync("SO-8b", ("b", 10));
        var note = FieldIdOf("am-doc.note");
        Db(db =>
        {
            var ev = db.Set<ModuleEvent>().Single(e => e.Key == "am-ref-to-changing");
            var touch = ev.Definition.Effects[0];
            var edit = touch with { Code = "edit-note", Set = [new EventSet(note, null, null, JsonSerializer.SerializeToElement("事件改的"), false)] };
            ev.Definition = ev.Definition with { Effects = [edit, touch] };
            return 0;
        });
        var refId = await CreateAsync(A.Ref, new() { ["name"] = "R1", ["doc"] = doc.Id });
        var res = await UpdateAsync(refId, new() { ["action"] = "changing" }, A.Ref);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        (await ErrorCodeAsync(res)).Should().Be("AmendEditWithTransition");
        (await StatusLabelAsync(doc.Id)).Should().Be("已確認");
        Amendments(doc.Id).Should().BeEmpty();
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
        var closed = Amendments(id).Single();
        closed.ClosedTime.Should().NotBeNull();
        closed.ClosedToOptionId.Should().Be(confirmed);
        AmendmentDiffData.Parse(closed.DiffJson!).IsEmpty.Should().BeTrue();
    }

    // ---- Task 5：變更中豁免事實鎖、歷程 ----

    private async Task<(long Id, List<long> Lines)> AmendingDocAsync(string no, params (string Kind, decimal Qty)[] lines)
    {
        var doc = await ConfirmedDocAsync(no, lines);
        var res = await EnterAsync(doc.Id);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return doc;
    }

    [Fact]
    public async Task Confirmed_WithFacts_EditNote_409()   // T-F6 第 1 步
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-10", ("a", 10));
        (await EditAsync(doc.Id, new() { ["note"] = "改" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Amending_EditHeaderLinesAddRow_Ok()   // T-F2 第 2 步、T-F6 第 2 步
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-11", ("a", 10), ("b", 5));
        var res = await EditAsync(doc.Id, new() { ["note"] = "客戶改量" },
            new LineEdit(doc.Lines[0], new() { ["qty"] = 12, ["due"] = "2030-02-01" }),
            new LineEdit(null, new() { ["name"] = "L3", ["kind"] = await OptionAsync(A.Line, "kind", "甲"), ["qty"] = 3, ["price"] = 100 }));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await LineValueAsync(doc.Id, doc.Lines[0], "qty"))!.Value.GetDecimal().Should().Be(12);
        LineIds(await RecordAsync(doc.Id)).Should().HaveCount(3);
    }

    [Fact]
    public async Task Amending_QtyChange_RecomputesAmountAndTotal()   // T-F6 第 3 步
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-12", ("a", 10), ("b", 5));
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["qty"] = 12 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await LineValueAsync(doc.Id, doc.Lines[0], "amount"))!.Value.GetDecimal().Should().Be(1200);
        var total = (await RecordAsync(doc.Id)).GetProperty("values").GetProperty(await KeyAsync(A.Doc, "total")).GetDecimal();
        total.Should().Be(1700);
    }

    [Fact]
    public async Task Amending_GetRecord_NotFrozen()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-13", ("a", 10));
        (await RecordAsync(doc.Id)).GetProperty("frozenByEffects").GetBoolean().Should().BeFalse();
        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RecordAsync(doc.Id)).GetProperty("frozenByEffects").GetBoolean().Should().BeTrue();
    }

    private async Task<HttpResponseMessage> UploadAsync(long recordId, long fieldId)
    {
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        return await Admin.PostAsync($"{Base}/records/{recordId}/attachments/{fieldId}", new MultipartFormDataContent { { file, "file", "a.txt" } });
    }

    [Fact]
    public async Task Amending_Attachment_UploadAndDelete_Ok_ThenConfirmed_409()   // T-F8b 第 1、2 步
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-14", ("a", 10));
        var files = FieldIdOf("am-doc.files");
        var up = await UploadAsync(doc.Id, files);
        up.StatusCode.Should().Be(HttpStatusCode.Created, await up.Content.ReadAsStringAsync());
        (await RecordAsync(doc.Id)).GetProperty("values").GetProperty($"f_{files}").GetArrayLength().Should().Be(1);
        var removed = await EditAsync(doc.Id, new() { ["files"] = Array.Empty<object>() });
        removed.StatusCode.Should().Be(HttpStatusCode.OK, await removed.Content.ReadAsStringAsync());

        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await UploadAsync(doc.Id, files);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await again.Content.ReadAsStringAsync()).Should().Contain("已記帳的單據不能再增減附件");
    }

    [Fact]
    public async Task LedgerModuleRecord_Attachment_StillBlocked()   // T-F8b 第 3 步
    {
        // 記帳類模組整筆不能改、進不了變更狀態；以受控夾具把它的記錄放進 amending 狀態，驗證豁免沒有放寬 ledgerGate
        var module = await CreateModule(Admin);
        var rev = await AddField(Admin, module, "reference", new { refTarget = new { kind = "module", key = module }, readOnly = true });
        var qty = await AddField(Admin, module, "decimal");
        var files = await AddField(Admin, module, "attachment");
        var status = await AddField(Admin, module, "enum");
        async Task<long> Option(string label) =>
            (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
                new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        long draft = await Option("草稿"), changing = await Option("變更中");
        await Activate(Admin, module);
        App.GrantBusinessGroups(module);
        (await Admin.PutAsJsonAsync($"{Base}/modules/{module}/ledger",
            new { reversalFieldId = rev.Id, negate = new[] { qty.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var title = await TitleKey(Admin, module);
        var created = await JsonOf(await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object> { [title] = "帳", [qty.Key] = 5 } }));
        var id = created.GetProperty("id").GetInt64();
        Db(db =>
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;
            var wf = new Workflow
            {
                ModuleId = moduleId, StatusFieldId = status.Id, InitialOptionId = draft,
                States = [new WorkflowState(draft), new WorkflowState(changing, Editable: true, Amending: new AmendingFlag())],
            };
            wf.StampCreated("admin", DateTime.Now);
            db.Set<Workflow>().Add(wf);
            var record = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id);
            var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(record.ValuesJson)!;
            values[$"f_{status.Id}"] = $"opt_{changing}";
            record.ValuesJson = JsonSerializer.Serialize(values);
            return db.SaveChanges();
        });
        var res = await UploadAsync(id, files.Id);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("已記帳的單據不能再增減附件");
    }

    [Fact]
    public async Task Amending_DeleteLines()   // T-F11
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-15", ("a", 10), ("a", 4), ("b", 5));
        var jobs = Rows(A.Job);
        jobs.Should().HaveCount(2);

        // 有 am-job 的列 → 409
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], Delete: true))).StatusCode.Should().Be(HttpStatusCode.Conflict);

        // am-job 已取消的列 → 仍 409（下游記錄還在）
        var jobOfSecond = jobs.Single(j => j.Values.GetProperty($"f_{FieldIdOf("am-job.docLine")}").GetInt64() == doc.Lines[1]).Id;
        (await SetStatusAsync(A.Job, jobOfSecond, "已取消")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[1], Delete: true))).StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 沒有下游的列 → 200
        var ok = await EditAsync(doc.Id, null, new LineEdit(doc.Lines[2], Delete: true));
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        LineIds(await RecordAsync(doc.Id)).Should().Equal(doc.Lines[0], doc.Lines[1]);
    }

    [Fact]
    public async Task Amending_DeleteWholeRecord_409()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-16", ("a", 10));
        var rv = (await RecordAsync(doc.Id)).GetProperty("rowVersion").GetString();
        (await Admin.DeleteAsync($"{Base}/records/{doc.Id}?rowVersion={rv}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Amending_HistoryRowsCarryAmendmentId()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-17", ("a", 10));
        var amendmentId = Amendments(doc.Id).Single().Id;
        (await EditAsync(doc.Id, new() { ["note"] = "改" }, new LineEdit(doc.Lines[0], new() { ["qty"] = 11 }))).StatusCode.Should().Be(HttpStatusCode.OK);

        var noteField = FieldIdOf("am-doc.note");
        var statusField = FieldIdOf("am-doc.status");
        var qtyField = FieldIdOf("am-line.qty");
        var rows = Db(db => db.Set<RecordHistory>().AsNoTracking().Where(h => h.RecordId == doc.Id || h.RecordId == doc.Lines[0]).ToList());
        rows.Single(h => h.RecordId == doc.Id && h.FieldId == noteField).AmendmentId.Should().Be(amendmentId);
        rows.Single(h => h.RecordId == doc.Lines[0] && h.FieldId == qtyField && h.Operation == RecordHistoryOperation.Update).AmendmentId.Should().Be(amendmentId);
        var changingValue = $"\"opt_{OptionIdOf("am-doc.changing")}\"";
        rows.Single(h => h.RecordId == doc.Id && h.FieldId == statusField && h.NewValue == changingValue).AmendmentId.Should().BeNull("進入那次的狀態變更不屬於變更內容");
    }

    // ---- Task 6：再確認、差異、變更紀錄 API ----

    private async Task<JsonElement> AmendmentsApiAsync(long id, HttpClient? as_ = null)
    {
        var res = await (as_ ?? Admin).GetAsync($"{Base}/records/{id}/amendments");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    [Fact]
    public async Task Reconfirm_DiffHasHeaderModifiedAdded_CountOne()   // T-F2 第 3 步
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-20", ("a", 10), ("b", 5));
        (await EditAsync(doc.Id, new() { ["note"] = "客戶改量" },
            new LineEdit(doc.Lines[0], new() { ["qty"] = 12, ["due"] = "2030-02-01" }),
            new LineEdit(null, new() { ["name"] = "L3", ["kind"] = await OptionAsync(A.Line, "kind", "乙"), ["qty"] = 3, ["price"] = 100 })))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await TransitAsync(doc.Id, "已確認");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var a = Amendments(doc.Id).Single();
        a.ClosedTime.Should().NotBeNull();
        a.ClosedToOptionId.Should().Be(OptionIdOf("am-doc.confirmed"));
        a.ClosedByCancel.Should().BeFalse();
        var diff = AmendmentDiffData.Parse(a.DiffJson!);
        diff.Header.Select(h => h.Key).Should().Equal(await KeyAsync(A.Doc, "note"));
        var lines = diff.Details[A.Line];
        lines.Modified.Should().ContainSingle().Which.Fields.Select(f => f.Key)
            .Should().BeEquivalentTo(await KeyAsync(A.Line, "qty"), await KeyAsync(A.Line, "due"), await KeyAsync(A.Line, "amount"));
        lines.Added.Should().ContainSingle().Which.Seq.Should().Be(3);
        lines.Removed.Should().BeEmpty();

        var record = await RecordAsync(doc.Id);
        record.GetProperty("amendmentCount").GetInt32().Should().Be(1);
        record.TryGetProperty("amendment", out _).Should().BeFalse("沒有未結束的變更（null 不輸出）");

        var api = (await AmendmentsApiAsync(doc.Id)).EnumerateArray().Single();
        api.GetProperty("seq").GetInt32().Should().Be(1);
        api.GetProperty("closedTo").GetString().Should().Be("已確認");
        var header = api.GetProperty("diff").GetProperty("header").EnumerateArray().Single();
        header.GetProperty("fieldLabel").GetString().Should().Be("note");
        header.GetProperty("newText").GetString().Should().Be("客戶改量");
        api.GetProperty("diff").GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("kind").GetString()).Should().BeEquivalentTo("modified", "added");
    }

    [Fact]
    public async Task Reconfirm_WithEditsInSameRequest_DiffIncludesThem()   // Review Focus 1
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-21", ("b", 5));
        var res = await TransitAsync(doc.Id, "已確認", extra: new() { ["note"] = "同請求改" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        AmendmentDiffData.Parse(Amendments(doc.Id).Single().DiffJson!).Header.Should().ContainSingle(h => h.Key == $"f_{FieldIdOf("am-doc.note")}");
    }

    [Fact]
    public async Task Reconfirm_NoChanges_ClosesWithEmptyDiff()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-22", ("a", 10));
        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        var a = Amendments(doc.Id).Single();
        a.ClosedTime.Should().NotBeNull();
        AmendmentDiffData.Parse(a.DiffJson!).IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task SecondAmendment_SeqTwo_SnapshotFromReentry()   // Review Focus 3
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-23", ("b", 5));
        (await EditAsync(doc.Id, new() { ["note"] = "第一次" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        var firstDiff = Amendments(doc.Id).Single().DiffJson;

        (await EnterAsync(doc.Id, "第二次")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, new() { ["note"] = "第二次改" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);

        var all = Amendments(doc.Id);
        all.Select(x => x.Seq).Should().Equal(1, 2);
        all[0].DiffJson.Should().Be(firstDiff);
        var change = AmendmentDiffData.Parse(all[1].DiffJson!).Header.Single();
        change.Old!.Value.GetString().Should().Be("第一次");
        change.New!.Value.GetString().Should().Be("第二次改");
    }

    [Fact]
    public async Task Amending_ToCancelled_ClosesAsCancelled()   // Review Focus 4 前半
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-24", ("b", 5));
        var res = await TransitAsync(doc.Id, "已取消");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var a = Amendments(doc.Id).Single();
        a.ClosedByCancel.Should().BeTrue();
        a.ClosedToOptionId.Should().Be(OptionIdOf("am-doc.cancelled"));
        a.DiffJson.Should().NotBeNull();
    }

    [Fact]
    public async Task Amending_MissingAmendmentRow_Reconfirm409_NothingChanges()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-25", ("a", 10));
        var jobsBefore = Rows(A.Job).Select(r => r.Values.GetRawText()).ToList();
        Db(db => db.Set<RecordAmendment>().Where(x => x.RecordId == doc.Id).ExecuteDelete());
        var historyBefore = Db(db => db.Set<RecordHistory>().Count(h => h.RecordId == doc.Id));

        var res = await TransitAsync(doc.Id, "已確認");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        (await ErrorCodeAsync(res)).Should().Be("AmendmentMissing");
        (await StatusLabelAsync(doc.Id)).Should().Be("變更中");
        Rows(A.Job).Select(r => r.Values.GetRawText()).Should().Equal(jobsBefore);
        Db(db => db.Set<RecordHistory>().Count(h => h.RecordId == doc.Id)).Should().Be(historyBefore);
    }

    [Theory]
    [InlineData("confirmed", false)]
    [InlineData("cancelled", true)]
    public async Task EventEffectLeavesAmending_ClosesAmendment(string action, bool byCancel)
    {
        await SetupAmendAsync(A.Package(withStatusEvent: true, reasonRequired: false));
        var doc = await AmendingDocAsync("SO-26", ("b", 5));
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["qty"] = 6 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        var refId = await CreateAsync(A.Ref, new() { ["name"] = "R1", ["doc"] = doc.Id });
        var res = await UpdateAsync(refId, new() { ["action"] = action }, A.Ref);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var a = Amendments(doc.Id).Single();
        a.ClosedTime.Should().NotBeNull();
        a.ClosedToOptionId.Should().Be(OptionIdOf($"am-doc.{action}"));
        a.ClosedByCancel.Should().Be(byCancel);
        if (!byCancel) (await EnterAsync(doc.Id, "再改一次")).StatusCode.Should().Be(HttpStatusCode.OK, "舊的紀錄已結束，可再進入變更");
    }

    [Fact]
    public async Task Amending_GetRecord_ShowsOpenAmendment()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-27", ("a", 10));
        var a = (await RecordAsync(doc.Id)).GetProperty("amendment");
        a.GetProperty("seq").GetInt32().Should().Be(1);
        a.GetProperty("reason").GetString().Should().Be("客戶改量");
        a.GetProperty("openedUserName").GetString().Should().NotBeNullOrEmpty();
        (await RecordAsync(doc.Id)).GetProperty("amendmentCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Amendments_PricingHidden_Masked()   // T-F8
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-28", ("b", 5));
        (await EditAsync(doc.Id, new() { ["note"] = "改價" }, new LineEdit(doc.Lines[0], new() { ["price"] = 120 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        Db(db =>
        {
            // 所有群組都拿掉這兩個模組的價格權限（sales01 可能同時在多個群組）；admin 是系統管理員不受影響
            var codes = db.Set<Module>().Where(m => m.Key == A.Doc || m.Key == A.Line).Select(m => m.ProgramCode).ToList();
            foreach (var row in db.Set<GroupProgramPrivilege>().Where(x => codes.Contains(x.ProgramCode))) row.CanAmt = false;
            return 0;
        });

        var api = (await AmendmentsApiAsync(doc.Id, App.AsUser("sales01"))).EnumerateArray().Single().GetProperty("diff");
        api.GetProperty("header").EnumerateArray().Single().GetProperty("newText").GetString().Should().Be("改價");
        var fields = api.GetProperty("lines").EnumerateArray().Single().GetProperty("fields").EnumerateArray().ToList();
        var price = fields.Single(f => f.GetProperty("fieldKey").GetString() == $"f_{FieldIdOf("am-line.price")}");
        price.GetProperty("masked").GetBoolean().Should().BeTrue();
        price.TryGetProperty("oldText", out _).Should().BeFalse();
        price.TryGetProperty("newText", out _).Should().BeFalse();

        // 管理員看得到金額
        var adminPrice = (await AmendmentsApiAsync(doc.Id)).EnumerateArray().Single().GetProperty("diff").GetProperty("lines").EnumerateArray().Single()
            .GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("fieldKey").GetString() == $"f_{FieldIdOf("am-line.price")}");
        adminPrice.GetProperty("masked").GetBoolean().Should().BeFalse();
        adminPrice.GetProperty("newText").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Amendments_UnreadableRecord_404()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-29", ("a", 10));
        (await App.AsUser(null).GetAsync($"{Base}/records/{doc.Id}/amendments")).StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Unauthorized);
        (await Admin.GetAsync($"{Base}/records/999999999/amendments")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task History_RowsInAmendment_HaveAmendmentSeq()
    {
        await SetupAmendAsync();
        var doc = await AmendingDocAsync("SO-30", ("a", 10));
        (await EditAsync(doc.Id, new() { ["note"] = "改" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var history = await JsonOf(await Admin.GetAsync($"{Base}/records/{doc.Id}/history?pagesSize=100"));
        var items = history.GetProperty("items").EnumerateArray().ToList();
        var noteKey = await KeyAsync(A.Doc, "note");
        items.Single(h => h.TryGetProperty("fieldKey", out var k) && k.GetString() == noteKey)
            .GetProperty("amendmentSeq").GetInt32().Should().Be(1);
    }

    // ---- Task 9：調和失敗整筆回滾（T-F18）----

    private async Task<decimal> JobQtyAsync(long jobId)
    {
        var qty = (await FieldsByLabel(Admin, A.Job))["qty"];
        return Rows(A.Job).Single(r => r.Id == jobId).Values.GetProperty(qty).GetDecimal();
    }

    [Fact]
    public async Task ReconcileCancelBlocked_WholeReconfirmRollsBack()   // T-F18
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-31", ("a", 10));
        var job = Rows(A.Job).Single().Id;
        // 目標的 draft → cancelled 轉移拿掉：歸零取消寫不進去
        var (draft, cancelled) = (OptionIdOf("am-job.draft"), OptionIdOf("am-job.cancelled"));
        Db(db =>
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == A.Job).Id;
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == moduleId);
            wf.Transitions = wf.Transitions.Where(t => !(t.From == draft && t.To == cancelled)).ToList();
            return 0;
        });
        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["qty"] = 0 }))).StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await TransitAsync(doc.Id, "已確認");
        res.IsSuccessStatusCode.Should().BeFalse(await res.Content.ReadAsStringAsync());
        (await StatusLabelAsync(doc.Id)).Should().Be("變更中");
        Amendments(doc.Id).Single().ClosedTime.Should().BeNull();
        var status = (await FieldsByLabel(Admin, A.Job))["status"];
        Rows(A.Job).Single(r => r.Id == job).Values.GetProperty(status).GetString().Should().Be($"opt_{draft}");
    }

    /// <summary>修正輪 1：文字欄位照字串比較（"001" 和 "1" 不同），只有數值欄位用數值比較。</summary>
    [Fact]
    public async Task Reconcile_TextField_ComparedAsString()
    {
        await SetupAmendAsync();
        var lf = await FieldsByLabel(Admin, A.Line);
        var doc = await DocAsync("SO-33", ("a", 10));
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["name"] = "001" }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(A.Doc, doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        var name = FieldIdOf("am-job.name");
        Db(db =>
        {
            var ev = db.Set<ModuleEvent>().Single(e => e.Key == A.Event);
            ev.Definition = ev.Definition with { Amend = ev.Definition.Amend! with { SetFieldIds = [.. ev.Definition.Amend.SetFieldIds, name] } };
            return 0;
        });
        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["name"] = "1" }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await TransitAsync(doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        var jobName = (await FieldsByLabel(Admin, A.Job))["name"];
        Rows(A.Job).Single().Values.GetProperty(jobName).GetString().Should().Be("1");
    }

    [Fact]
    public async Task ReconcileEvalError_RollsBack_NoPartialUpdate()   // T-F18
    {
        await SetupAmendAsync();
        var doc = await ConfirmedDocAsync("SO-32", ("a", 10), ("a", 10));
        var jobs = Rows(A.Job).Select(r => r.Id).ToList();
        jobs.Should().HaveCount(2);
        var due = FieldIdOf("am-job.due");
        Db(db =>
        {
            var ev = db.Set<ModuleEvent>().Single(e => e.Key == A.Event);
            var fx = ev.Definition.Effects[0];
            var set = fx.Set!.Select(x => x.To == due ? new EventSet(due, null, new EventFormula("line", "qty *"), null, false) : x).ToList();
            ev.Definition = ev.Definition with { Effects = [fx with { Set = set }] };
            return 0;
        });
        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["qty"] = 12 }), new LineEdit(doc.Lines[1], new() { ["qty"] = 12 })))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await TransitAsync(doc.Id, "已確認");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        (await JsonOf(res)).GetProperty("message").GetString().Should().StartWith("公式不正確");
        foreach (var job in jobs) (await JobQtyAsync(job)).Should().Be(10);
        Amendments(doc.Id).Single().ClosedTime.Should().BeNull();
    }

    // ---- 修正輪 2 Y1：開啟時平台拿掉的變更旗標，升級比對不算客戶修改 ----

    /// <summary>進入「變更中」的轉移只給 aSkip 群組，開啟時不對應 → 轉移略過、變更旗標拿掉。</summary>
    private static string SkippedEntryPackage(string version) => A.Package(version: version)
        .Replace("\"groups\": [ { \"code\": \"aPlanner\"", "\"groups\": [ { \"code\": \"aSkip\", \"name\": { \"zh-TW\": \"乙群組\" } }, { \"code\": \"aPlanner\"")
        .Replace("{ \"from\": \"confirmed\", \"to\": \"changing\", \"groups\": [] }", "{ \"from\": \"confirmed\", \"to\": \"changing\", \"groups\": [\"aSkip\"] }");

    [Fact]
    public async Task Upgrade_AmendingDroppedAtOpen_UnchangedPackage_NoDiff()
    {
        var p = SkippedEntryPackage("1.0.0");
        p.Should().Contain("[\"aSkip\"]");
        await SetupAmendAsync(p);
        Db(db => db.Set<Module>().AsNoTracking().Include(m => m.Workflow).Single(m => m.Key == A.Doc).Workflow!.States)
            .Should().OnlyContain(s => s.Amending == null, "進入轉移略過，變更旗標不套用");
        (await ImportAsync(SkippedEntryPackage("1.1.0"))).IsSuccessStatusCode.Should().BeTrue();
        var res = await Admin.PostAsJsonAsync($"{Apps}/{A.Id}/upgrade/preview", new { });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        (await JsonOf(res)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())
            .Should().NotContain("state:am-doc.changing", "平台自行拿掉的旗標不是客戶修改，原封不動升級不報差異");
    }

    [Fact]
    public async Task Upgrade_UnchangedPackage_AmendNotifyGroupsNotCustomerChange()
    {
        // 通知群組在現況是客戶群組、在套件是群組代號：比對前要同轉移一樣換成客戶群組 id，否則每次升級都誤報客戶修改
        await SetupAmendAsync();
        (await ImportAsync(A.Package(version: "1.1.0"))).IsSuccessStatusCode.Should().BeTrue();
        var res = await Admin.PostAsJsonAsync($"{Apps}/{A.Id}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().BeEmpty();
    }

    // ---- 修正輪 2 代做 #1 收窄：「值為 0 不建立」只用在變更再確認 ----

    [Fact]
    public async Task FirstConfirm_ZeroQtyLine_StillCreates_AsBeforeS2f()
    {
        await SetupAmendAsync();
        await ConfirmedDocAsync("SO-Z1", ("a", 10), ("a", 0));
        Rows(A.Job).Should().HaveCount(2, "首次確認照 s2f 之前：每列各建一張，歸零列也建");
        Facts(A.Event).Should().Be(2);
    }
}
