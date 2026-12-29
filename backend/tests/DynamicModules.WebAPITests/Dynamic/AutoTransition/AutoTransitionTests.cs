using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.WorkflowService.Auto;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.TraceTotalRig;

namespace DynamicModules.WebAPITests.Dynamic.AutoTransition;

/// <summary>s2e 設計 §9.3 T-B2：依履約量自動轉移的執行、攔截、冪等與歷程（與業務無關的夾具）。</summary>
[Trait("Category", "Postgres")]
public class AutoTransitionTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly AutoTransitionRig _rig = new(app);
    private TraceTotalRig T => _rig.Trace;

    private static async Task<(string? Code, string? Message)> ConflictOf(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        var json = JsonDocument.Parse(body).RootElement;
        return (json.TryGetProperty("code", out var c) ? c.GetString() : null, json.TryGetProperty("message", out var m) ? m.GetString() : null);
    }

    /// <summary>回應省略 null 屬性：沒有或是 null 都算沒有值。</summary>
    private static bool Absent(JsonElement e, string name) => !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task TB2_1_2_3_PostedToFull_MovesToDone_CancelMovesBack_WithHistoryCause()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 10, 5);

        // 一列足量、一列不足 → 停在 open
        var first = await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 10));
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);

        // 兩列都足量 → 同一交易轉 done，歷程一筆 autoTransition、觸發是那張來源單、使用者是過帳者
        var second = await T.ShipOkAsync(r, r.Posted, (h.Lines[1], 5));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        var row = (await _rig.StatusHistoryAsync(a, h.Id)).First();
        row.GetProperty("cause").GetString().Should().Be("autoTransition");
        row.GetProperty("operationId").GetString().Should().NotBeNullOrEmpty();
        row.GetProperty("changedUserId").GetString().Should().Be("admin");
        var trigger = row.GetProperty("trigger");
        trigger.GetProperty("readable").GetBoolean().Should().BeTrue();
        trigger.GetProperty("recordId").GetInt64().Should().Be(second);
        trigger.GetProperty("moduleKey").GetString().Should().Be(r.Ship);

        // 取消一張來源（作廢）→ 退回 open（狀態機沒有 done → open 這條，照樣退回）
        await OkAsync(await T.SetAsync(second, new Dictionary<string, object?> { [r.ShipStatus] = $"opt_{r.Void}" }));
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);
        // 再過帳一張 → 回 done
        await T.ShipOkAsync(r, r.Posted, (h.Lines[1], 5));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        // 只轉來源表頭狀態（過帳 → 草稿）同樣退回
        await OkAsync(await T.SetAsync(first, new Dictionary<string, object?> { [r.ShipStatus] = $"opt_{r.Draft}" }));
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);

        // 一般寫入的歷程三欄都是 null
        await OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtTitle] = "T2" }));
        var plain = (await _rig.HistoryAsync(h.Id)).First(x => x.TryGetProperty("fieldKey", out var k) && k.GetString() == r.TgtTitle);
        Absent(plain, "cause").Should().BeTrue();
        Absent(plain, "operationId").Should().BeTrue();
        Absent(plain, "trigger").Should().BeTrue();
    }

    [Fact]
    public async Task TB2_2_HeaderWithoutLines_DoesNotMove()
    {
        var a = await _rig.SetupAsync();
        var h = await T.TargetAsync(a.R);
        await OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [a.R.TgtTitle] = "空" }));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.R.Open);
    }

    [Fact]
    public async Task TB2_4_AddLineOrRaiseQty_MovesBack_BaselineTrigger_IsHeaderItself()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 3);
        // 沒有 Active 來源：人工記基準量足量 → 轉 done，觸發是表頭自己
        await OkAsync(await T.SetLinesAsync(h.Id, r.TgtLine, (h.Lines[0], new Dictionary<string, object?> { [r.Got] = 3 })));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        (await _rig.StatusHistoryAsync(a, h.Id)).First().GetProperty("trigger").GetProperty("recordId").GetInt64().Should().Be(h.Id);
        // 調高數量 → 退回
        await OkAsync(await T.SetLinesAsync(h.Id, r.TgtLine, (h.Lines[0], new Dictionary<string, object?> { [r.Qty] = 4 })));
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);
        await OkAsync(await T.SetLinesAsync(h.Id, r.TgtLine, (h.Lines[0], new Dictionary<string, object?> { [r.Got] = 4 })));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        // 新增一列（未足量）→ 退回
        var record = await T.GetAsync(h.Id);
        var res = await T.Admin.PutAsJsonAsync($"{Base}/records/{h.Id}", new
        {
            values = new { }, rowVersion = Rv(record),
            details = new Dictionary<string, object[]> { [r.TgtLine] = [new { values = new Dictionary<string, object> { [r.TgtLineTitle] = "L2", [r.Qty] = 1 } }] }
        });
        await OkAsync(res);
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);
    }

    [Fact]
    public async Task TB2_8_HeaderUnderApproval_SourcePost_409_WholeRollback()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        T.Db(db => db.Set<ApprovalInstance>().Add(new ApprovalInstance
        {
            RecordId = h.Id, ModuleId = a.TgtModuleId, FromOptionId = r.Open, ToOptionId = r.Closed, Status = ApprovalInstanceStatus.Pending,
            TitleSnapshot = "T", SubmittedTime = DateTime.Now, RowVersion = "x", OperationId = Guid.NewGuid().ToString()
        }));
        var res = await T.ShipAsync(r, r.Posted, (h.Lines[0], 2));
        (await StatusBodyAsync(res, HttpStatusCode.Conflict)).Should().Contain("正在簽核");
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);
        (await T.SavedAsync(r, h.Id, h.Lines[0], r.Got) ?? 0).Should().Be(0);
    }

    [Fact]
    public async Task TB2_4_ReopenFromClosed_StillFull_ReturnsToDone()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 2));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        await OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtStatus] = $"opt_{r.Closed}" }));
        // 重開回 open，同一交易評估，仍足量 → 直接回 done
        await OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtStatus] = $"opt_{r.Open}" }));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
    }

    [Theory]
    [InlineData(AutoTransitionRule.Any, AutoTransitionRule.Gt)]
    public async Task TB2_5_MatchAny_OpGt_ConstantZero(string match, string op)
    {
        var a = await _rig.SetupAsync(match, op, 0);
        var r = a.R;
        var h = await T.TargetAsync(r, 10, 5);
        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 1));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done, "至少一列 > 0");
    }

    [Fact]
    public async Task TB2_6_AlreadyMatching_NoExtraHistory()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 2));
        var before = (await _rig.StatusHistoryAsync(a, h.Id)).Length;
        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 0));   // 再過帳一張 0，已相符 → 不寫
        await OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtTitle] = "X" }));
        (await _rig.StatusHistoryAsync(a, h.Id)).Length.Should().Be(before);
    }

    [Fact]
    public async Task TB2_7_ManualBothDirections_409_EvenAdmin_AndPermittedListExcludesAuto()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        var (code, message) = await ConflictOf(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtStatus] = $"opt_{a.Done}" }));
        code.Should().Be("AutoTransitionManual");
        message.Should().Contain("開立 → 完成");

        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 2));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        // 反向在狀態機裡沒有轉移，仍是 409 不是 400
        (code, _) = await ConflictOf(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtStatus] = $"opt_{r.Open}" }));
        code.Should().Be("AutoTransitionManual");
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);

        // 可執行清單（schema）不含這兩條
        var schema = await JsonOf(await T.Admin.GetAsync($"{Base}/modules/{r.Tgt}/schema"));
        var transitions = schema.GetProperty("workflow").GetProperty("transitions").EnumerateArray()
            .Select(t => (t.GetProperty("from").GetString(), t.GetProperty("to").GetString())).ToList();
        transitions.Should().NotContain(($"opt_{r.Open}", $"opt_{a.Done}"));
        transitions.Should().NotContain(($"opt_{a.Done}", $"opt_{r.Open}"));
        transitions.Should().Contain(($"opt_{a.Done}", $"opt_{r.Closed}"));
    }

    /// <summary>另一個模組：建立記錄時事件 update 效果經參照把 tgt 狀態改成 state（真正的事件入口，不直接呼叫 handler）。</summary>
    private async Task<(string Module, Func<long, Task<HttpResponseMessage>> Fire)> ChainedTargetStatusAsync(AutoTransitionRig.Auto a, long state)
    {
        var module = await CreateModule(T.Admin);
        var toTgt = await AddField(T.Admin, module, "reference", new { refTarget = new { kind = "module", key = a.R.Tgt } });
        await Activate(T.Admin, module);
        var title = await TitleKey(T.Admin, module);
        var ev = await T.Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "經參照改狀態" },
            sourceModuleKey = module, active = true,
            definition = new
            {
                trigger = new { on = "create" },
                effects = new[] { new { code = "push", kind = "update", targetModuleKey = a.R.Tgt, via = toTgt.Id, set = new object[] { new { to = a.StatusFieldId, @const = $"opt_{state}" } } } }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        return (module, id => T.Admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object?> { [title] = "連鎖", [toTgt.Key] = id } }));
    }

    [Fact]
    public async Task TB2_7_ViaEventUpdateEffect_BothDirections_409AutoTransitionManual_NoResidue()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        var (forwardModule, forward) = await ChainedTargetStatusAsync(a, a.Done);
        var (code, _) = await ConflictOf(await forward(h.Id));
        code.Should().Be("AutoTransitionManual");
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);
        T.Query(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(x => x.ModuleId == db.Set<Module>().Single(m => m.Key == forwardModule).Id)).Should().Be(0, "觸發寫入整筆回滾");

        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 2));
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        var (backModule, back) = await ChainedTargetStatusAsync(a, r.Open);
        (code, _) = await ConflictOf(await back(h.Id));
        code.Should().Be("AutoTransitionManual");
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        T.Query(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(x => x.ModuleId == db.Set<Module>().Single(m => m.Key == backModule).Id)).Should().Be(0);
    }

    [Fact]
    public async Task TB2_History_SameRequestTwoHeaders_EachTriggerIsItsOwnSource()   // 審查 7
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        // 條件改看作業（job）計入的 done：同一次匯入寫兩張作業，各自指向不同表頭
        T.Db(db =>
        {
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == a.TgtModuleId);
            wf.Transitions = [.. wf.Transitions.Select(t => t.Auto is { } rule ? t with { Auto = rule with { FieldId = r.DoneId } } : t)];
            var jobId = db.Set<Module>().Single(m => m.Key == r.Job).Id;
            var labels = new Dictionary<string, string> { [r.JobTitle] = "作業名稱", [r.JobTrace] = "追溯明細", [r.JobAmount] = "作業數量" };
            foreach (var f in db.Set<Field>().Where(f => f.ModuleId == jobId).ToList())
                if (labels.TryGetValue(f.Key, out var label)) f.LabelI18n = new Domain.ValueObjects.I18nText(new Dictionary<string, string> { ["zh-TW"] = label });
        });
        var h1 = await T.TargetAsync(r, 1);
        var h2 = await T.TargetAsync(r, 1);
        await OkAsync(await T.SetLinesAsync(h1.Id, r.TgtLine, (h1.Lines[0], new Dictionary<string, object?> { [r.TgtLineTitle] = "甲列" })));
        await OkAsync(await T.SetLinesAsync(h2.Id, r.TgtLine, (h2.Lines[0], new Dictionary<string, object?> { [r.TgtLineTitle] = "乙列" })));

        var csv = System.Text.Encoding.UTF8.GetBytes("作業名稱,追溯明細,作業數量\nJ-甲,甲列,1\nJ-乙,乙列,1\n");
        var file = new ByteArrayContent(csv);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/csv");
        var res = await T.Admin.PostAsync($"{Base}/modules/{r.Job}/import?commit=true", new MultipartFormDataContent { { file, "file", "import.csv" } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var jobs = T.Query(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>()
            .Where(x => x.ModuleId == db.Set<Module>().Single(m => m.Key == r.Job).Id).ToDictionary(x => x.Title, x => x.Id));
        foreach (var (head, job) in new[] { (h1.Id, jobs["J-甲"]), (h2.Id, jobs["J-乙"]) })
        {
            (await _rig.StateAsync(a, head)).Should().Be(a.Done);
            (await _rig.StatusHistoryAsync(a, head)).First().GetProperty("trigger").GetProperty("recordId").GetInt64().Should().Be(job, $"表頭 {head}");
        }
    }

    [Fact]
    public async Task TB2_7_16_SystemIdentityWithoutGrant_409_GrantOnlyCoversRecordAndDirection_AndRestores()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h1 = await T.TargetAsync(r, 2);
        var h2 = await T.TargetAsync(r, 2);
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var handler = sp.GetRequiredService<MediatR.IRequestHandler<UpdateRecordRequest, Application.Common.ServiceResult>>();
        var system = sp.GetRequiredService<ISystemIdentity>();
        var grant = sp.GetRequiredService<AutoTransitionGrant>();
        async Task<Application.Common.ServiceResult> Write(long id, long state)
        {
            var rv = Rv(await T.GetAsync(id));
            using var _ = system.Enter(null);
            return await handler.Handle(new UpdateRecordRequest(id,
                new Dictionary<string, JsonElement?> { [r.TgtStatus] = JsonSerializer.SerializeToElement($"opt_{state}") }, rv, null,
                new HashSet<string> { r.TgtStatus }), CancellationToken.None);
        }

        // 系統身分（事件 update 效果、外掛走的路徑）沒有授權 → 409
        (await Write(h1.Id, a.Done)).IsConflict.Should().BeTrue();
        using (grant.Enter(h1.Id, r.Open, a.Done))
        {
            (await Write(h2.Id, a.Done)).IsConflict.Should().BeTrue("授權只認記錄");
            var undefined = await Write(h1.Id, r.Closed);   // open → closed 是定義的手動轉移：授權不略過一般驗證（照常允許）
            undefined.IsConflict.Should().BeFalse();
        }
        // 授權離開即還原
        grant.Allows(h1.Id, r.Open, a.Done).Should().BeFalse();
    }

    /// <summary>T-B2(10)(16)：實際執行器的生命週期——寫入失敗、成功、例外離開後同 scope 重試必拒；一般歷程三欄為空、巢狀來由還原外層。</summary>
    [Fact]
    public async Task TB2_10_16_Executor_FailThenSucceed_GrantAndCauseRestored_RetryRejected()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var executor = sp.GetRequiredService<AutoTransitionExecutor>();
        var grant = sp.GetRequiredService<AutoTransitionGrant>();
        var cause = sp.GetRequiredService<Application.Dynamic.RecordService.HistoryCause>();
        var system = sp.GetRequiredService<ISystemIdentity>();
        var handler = sp.GetRequiredService<MediatR.IRequestHandler<UpdateRecordRequest, Application.Common.ServiceResult>>();
        var module = (await sp.GetRequiredService<Domain.Repositories.Dynamic.IModuleRepository>().GetByIdAsync(a.TgtModuleId, includeChildren: true, CancellationToken.None))!;
        AutoLineValues full = (_, lines, _) => Task.FromResult<Dictionary<long, decimal>?>(lines.ToDictionary(l => l.Id, _ => 2m));
        async Task<Application.Common.ServiceResult> Retry(long state)
        {
            var rv = Rv(await T.GetAsync(h.Id));
            using var _ = system.Enter(null);
            return await handler.Handle(new UpdateRecordRequest(h.Id,
                new Dictionary<string, JsonElement?> { [r.TgtStatus] = JsonSerializer.SerializeToElement($"opt_{state}") }, rv, null,
                new HashSet<string> { r.TgtStatus }), CancellationToken.None);
        }
        var outer = new Application.Dynamic.RecordService.HistoryCauseInfo("appReopen", "op-outer", null);
        var info = new Application.Dynamic.RecordService.HistoryCauseInfo("autoTransition", "op-auto-1", h.Lines[0]);

        // 寫入失敗（表頭簽核中）：丟例外，授權與來由都還原，同 scope 以系統身分重試仍被擋
        var pending = new ApprovalInstance
        {
            RecordId = h.Id, ModuleId = a.TgtModuleId, FromOptionId = r.Open, ToOptionId = r.Closed, Status = ApprovalInstanceStatus.Pending,
            TitleSnapshot = "T", SubmittedTime = DateTime.Now, RowVersion = "x", OperationId = Guid.NewGuid().ToString()
        };
        T.Db(db => db.Set<ApprovalInstance>().Add(pending));
        using (cause.Enter(outer))
        {
            await FluentActions.Awaiting(() => executor.ApplyAsync(module, h.Id, full, info, CancellationToken.None))
                .Should().ThrowAsync<AutoTransitionFailedException>().WithMessage("此記錄目前不可修改");   // 這個 scope 沒有使用者身分，看不到原因（vg1 M1）
            cause.Current.Should().Be(outer, "巢狀來由離開後還原外層");
        }
        cause.Current.Should().BeNull();
        grant.Allows(h.Id, r.Open, a.Done).Should().BeFalse();
        T.Db(db => db.Set<ApprovalInstance>().Remove(db.Set<ApprovalInstance>().Single(x => x.Id == pending.Id)));
        (await Retry(a.Done)).Code.Should().Be("AutoTransitionManual");
        (await _rig.StateAsync(a, h.Id)).Should().Be(r.Open);

        // 成功：只寫狀態、歷程帶來由；離開後同記錄反方向重試必拒
        AutoTransitionWrite? write;
        using (cause.Enter(outer))
        {
            write = await executor.ApplyAsync(module, h.Id, full, info, CancellationToken.None);
            cause.Current.Should().Be(outer);
        }
        write.Should().Be(new AutoTransitionWrite(h.Id, a.TgtModuleId, r.Open, a.Done));
        grant.Allows(h.Id, r.Open, a.Done).Should().BeFalse();
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        var row = (await _rig.StatusHistoryAsync(a, h.Id)).First();
        row.GetProperty("cause").GetString().Should().Be("autoTransition");
        row.GetProperty("operationId").GetString().Should().Be("op-auto-1");
        (await Retry(r.Open)).Code.Should().Be("AutoTransitionManual");
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        // 已相符再跑一次：不寫
        (await executor.ApplyAsync(module, h.Id, full, info, CancellationToken.None)).Should().BeNull();

        // 一般寫入的歷程：來由、操作代號、觸發單據三欄為空
        await OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtTitle] = "改名" }));
        var plain = (await _rig.HistoryAsync(h.Id)).First(x => x.TryGetProperty("fieldKey", out var k) && k.GetString() == r.TgtTitle);
        Absent(plain, "cause").Should().BeTrue();
        Absent(plain, "operationId").Should().BeTrue();
        Absent(plain, "trigger").Should().BeTrue();
    }

    /// <summary>T-B2(6)：帶 Idempotency-Key 重送同一個過帳請求，回放不重算、不多記歷程。</summary>
    [Fact]
    public async Task TB2_6_IdempotencyKeyResend_ReplaysWithoutExtraTransitionOrHistory()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var h = await T.TargetAsync(r, 2);
        var ship = await T.ShipOkAsync(r, r.Draft, (h.Lines[0], 2));
        var rv = Rv(await T.GetAsync(ship));
        async Task<HttpResponseMessage> PostAsync()
        {
            var req = new HttpRequestMessage(HttpMethod.Put, $"{Base}/records/{ship}")
            {
                Content = JsonContent.Create(new { values = new Dictionary<string, object> { [r.ShipStatus] = $"opt_{r.Posted}" }, rowVersion = rv })
            };
            req.Headers.Add("Idempotency-Key", "auto-post-once-" + ship);
            return await T.Admin.SendAsync(req);
        }
        await OkAsync(await PostAsync());
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        var before = await _rig.HistoryAsync(h.Id);

        var replay = await PostAsync();
        replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        replay.Headers.GetValues("Idempotent-Replay").Should().Equal("true");
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        (await _rig.HistoryAsync(h.Id)).Length.Should().Be(before.Length);
        (await _rig.StatusHistoryAsync(a, h.Id)).Count(x => x.GetProperty("cause").GetString() == "autoTransition").Should().Be(1);
    }

    /// <summary>匯入只能新增、經起始狀態驗證：直接匯入「完成」狀態沿用既有的 400，一筆都不新增（不要求 409）。</summary>
    [Fact]
    public async Task TB2_ImportInDoneState_400_NothingCreated()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        T.Db(db =>
        {
            var labels = new Dictionary<string, string> { [r.TgtTitle] = "單據名稱", [r.TgtStatus] = "單據狀態" };
            foreach (var f in db.Set<Field>().Where(f => f.ModuleId == a.TgtModuleId).ToList())
                if (labels.TryGetValue(f.Key, out var label)) f.LabelI18n = new Domain.ValueObjects.I18nText(new Dictionary<string, string> { ["zh-TW"] = label });
        });
        int Count() => T.Query(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(x => x.ModuleId == a.TgtModuleId));
        var before = Count();

        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("單據名稱,單據狀態\nIMP-1,完成\n"));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/csv");
        var res = await T.Admin.PostAsync($"{Base}/modules/{r.Tgt}/import?commit=true", new MultipartFormDataContent { { file, "file", "import.csv" } });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        Count().Should().Be(before);
    }
}
