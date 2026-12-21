using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 套件格式 8 的簽核流程隨應用程式開啟（簽核設計 §14.4、§17.4 第 1、3 步、§17.5 審查第 1 項）：流程建成版本 1、轉移帶需簽核設定、
/// 略過的群組由備援頂替並逐條列出、前置檢查與整批回滾；匯出目前版本、往返到空資料庫（§17.4 第 11 步）、匯出失敗的情況（計畫 U7）。
/// 套件與組織在測試內定義：群組 purchaseLead → 進銷存管理組（ops01）、board → 業務主管（manager01）、buyers → 採購組（buyer01）。
/// </summary>
[Trait("Category", "Postgres")]
public class AppFormat8Tests : IDisposable
{
    private const string AppId = "t8", PoKey = "t8-po", Large = "t8-po-large", Mid = "t8-po-mid";

    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private const string Perm = """{ "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": true }""";

    private const string DefaultFlows = """
            [ { "code": "t8-po-large", "name": { "zh-TW": "採購單（大額）" }, "active": true,
                "module": "po", "to": "confirmed", "priority": 1, "shape": "sequence",
                "when": { "all": [ { "field": "po.total", "op": "gte", "value": 100000 } ] },
                "rejectTo": "draft",
                "fallbackApprovers": { "source": "group", "groups": ["purchaseLead"] },
                "stages": [
                  { "code": "lead", "name": { "zh-TW": "採購主管" }, "approvers": { "source": "group", "groups": ["purchaseLead"] },
                    "mode": "any", "dueHours": 24, "onEmpty": "fallback" },
                  { "code": "board", "name": { "zh-TW": "董事會" }, "approvers": { "source": "group", "groups": ["board", "buyers"] },
                    "mode": "all", "dueHours": 48, "onEmpty": "skip" } ] },
              { "code": "t8-po-mid", "name": { "zh-TW": "採購單（一萬以上）" }, "active": true,
                "module": "po", "to": "confirmed", "priority": 2, "shape": "sequence",
                "when": { "all": [ { "field": "po.total", "op": "gte", "value": 10000 } ] },
                "stages": [
                  { "code": "lead", "name": { "zh-TW": "採購主管" }, "approvers": { "source": "group", "groups": ["purchaseLead"] },
                    "mode": "any", "editableFields": ["po.memo"] } ] } ]
            """;

    /// <summary>採購單：草稿 → 已確認 需簽核（direct）；大額（≥ 100000）兩關、一萬以上一關，以下直接確認。</summary>
    private static string Package(int formatVersion = 8, string? flows = null, string? events = null)
    {
        flows ??= DefaultFlows;
        var approval = formatVersion >= 8 ? """, "approval": { "required": true, "noMatch": "direct" }""" : "";
        var editable = formatVersion >= 8 ? """, "editable": true""" : "";
        var flowSection = formatVersion >= 8 ? $$""", "approvalFlows": {{flows}}""" : "";
        return $$"""
            {
              "format": "formwright-app", "formatVersion": {{formatVersion}},
              "manifest": { "id": "t8", "version": "1.0.0", "name": { "zh-TW": "簽核套件測試" } },
              "groups": [
                { "code": "purchaseLead", "name": { "zh-TW": "採購主管" } },
                { "code": "board", "name": { "zh-TW": "董事會" } },
                { "code": "buyers", "name": { "zh-TW": "採購人員" } }
              ],
              "modules": [
                { "code": "po", "key": "t8-po", "name": { "zh-TW": "採購單" }, "kind": "standalone", "titleField": "title",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                    { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                    { "code": "total", "type": "decimal", "label": { "zh-TW": "總額" }, "config": { "scale": 0 } },
                    { "code": "memo", "type": "text", "label": { "zh-TW": "備註" }, "config": {} },
                    { "code": "owner", "type": "user", "label": { "zh-TW": "負責人" }, "config": {} },
                    { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                      "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "confirmed", "label": { "zh-TW": "已確認" } },
                                   { "code": "cancelled", "label": { "zh-TW": "已取消" } } ] }
                  ] } ],
                  "permissions": [ { "group": "purchaseLead", "scope": "all", "privileges": {{Perm}} },
                                   { "group": "board", "scope": "all", "privileges": {{Perm}} },
                                   { "group": "buyers", "scope": "all", "privileges": {{Perm}} } ] },
                { "code": "note", "key": "t8-note", "name": { "zh-TW": "採購備忘" }, "kind": "standalone", "titleField": "subject",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "內容" }, "fields": [
                    { "code": "subject", "type": "text", "label": { "zh-TW": "主旨" }, "config": { "required": true } },
                    { "code": "po", "type": "reference", "label": { "zh-TW": "採購單" }, "config": { "refTarget": { "kind": "module", "key": "po" } } }
                  ] } ],
                  "permissions": [] }
              ],
              "workflows": [
                { "module": "po", "statusField": "status", "initial": "draft",
                  "states": [ { "option": "draft" }, { "option": "confirmed", "readOnly": true }, { "option": "cancelled"{{editable}} } ],
                  "transitions": [
                    { "from": "draft", "to": "confirmed", "groups": []{{approval}} },
                    { "from": "draft", "to": "cancelled", "groups": [] },
                    { "from": "confirmed", "to": "cancelled", "groups": [] },
                    { "from": "cancelled", "to": "draft", "groups": [] } ] }
              ]{{flowSection}}{{(events is null ? "" : $", \"events\": {events}")}}
            }
            """;
    }

    private object Body(params string[] skipped) => Body(skipped, null);

    private object Body(string[] skipped, string[]? excludeFields)
    {
        var map = new Dictionary<string, string> { ["purchaseLead"] = "ops-manager", ["board"] = "sales-manager", ["buyers"] = "purchasing" };
        var groupMap = map.ToDictionary(kv => kv.Key, kv => skipped.Contains(kv.Key)
            ? (object)new { mode = "skip" }
            : new { mode = "map", groupId = _rig.GroupId(kv.Value) });
        return new { groupMap, excludeFields = excludeFields ?? [] };
    }

    private async Task<JsonElement> ImportOpenAsync(string? json = null, params string[] skipped)
    {
        await _rig.ImportAsync(json ?? Package());
        return await _rig.OpenOkAsync(AppId, Body(skipped));
    }

    private async Task<JsonElement> PreviewAsync(object body)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/packages/{AppId}/preview", body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<List<JsonElement>> FlowsAsync()
    {
        var res = await _rig.Admin.GetAsync($"{Base}/approval-flows?module={PoKey}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().ToList();
    }

    /// <summary>格式 8 的 stages 開啟時轉成流程圖（流程圖設計 §13 第 5 點）、匯出也一律是流程圖：依序取簽核節點。</summary>
    private static List<JsonElement> Steps(JsonElement definition) =>
        definition.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("kind").GetString() == "approval").ToList();

    private static JsonNode StepNode(JsonNode definition, int i) =>
        definition["nodes"]!.AsArray().Where(n => (string?)n!["kind"] == "approval").ElementAt(i)!;

    private long Option(string code) => _rig.Db(db => db.Set<AppOption>().Single(o => o.Name == $"po.{code}").OptionId);

    private void AssertNothingCreated(int existingFlows = 0)
    {
        _rig.Db(db => db.Set<App>().Any(a => a.Key == AppId)).Should().BeFalse("App 列回滾");
        _rig.Db(db => db.Set<Module>().Any(m => m.Key == PoKey)).Should().BeFalse("模組回滾");
        _rig.Db(db => db.Set<ApprovalFlow>().Count()).Should().Be(existingFlows, "流程回滾");
    }

    private async Task<(long Id, string RowVersion)> NewPoAsync(decimal total)
    {
        var created = await _rig.CreateRecordAsync(_rig.Admin, PoKey, new Dictionary<string, object>
        {
            [_rig.FieldKey(AppId, "po.title")] = $"PO-{total}", [_rig.FieldKey(AppId, "po.total")] = total
        });
        return (created.GetProperty("id").GetInt64(), created.GetProperty("rowVersion").GetString()!);
    }

    private async Task<HttpResponseMessage> SubmitAsync(decimal total)
    {
        var (id, rv) = await NewPoAsync(total);
        return await _rig.Admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit", new { to = Option("confirmed"), recordRowVersion = rv });
    }

    private async Task<JsonElement> CurrentAsync(long recordId)
    {
        var res = await _rig.Admin.GetAsync($"{Base}/records/{recordId}/approval");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task ApproveAsync(string user, long recordId)
    {
        var current = (await CurrentAsync(recordId)).GetProperty("current");
        var task = current.GetProperty("stages").EnumerateArray().SelectMany(s => s.GetProperty("tasks").EnumerateArray())
            .First(t => t.GetProperty("status").GetString() == ApprovalTaskStatus.Open && t.GetProperty("assigneeUserId").GetString() == user);
        var res = await _rig.App.AsUser(user).PostAsJsonAsync($"{Base}/approval-tasks/{task.GetProperty("id").GetInt64()}/approve",
            new { rowVersion = current.GetProperty("rowVersion").GetString() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
    }

    [Fact]
    public async Task OpenApp_CreatesFlowsAtVersion1_AndTransitionApproval()
    {
        var opened = await ImportOpenAsync();
        opened.GetProperty("formatVersion").GetInt32().Should().Be(8);
        opened.GetProperty("approvalSubstitutions").EnumerateArray().Should().BeEmpty();

        var flows = await FlowsAsync();
        flows.Select(f => f.GetProperty("key").GetString()).Should().Equal(Large, Mid);
        flows.Select(f => f.GetProperty("version").GetInt32()).Should().Equal(1, 1);
        flows.Select(f => f.GetProperty("priority").GetInt32()).Should().Equal(1, 2);
        flows[0].GetProperty("toOptionId").GetInt64().Should().Be(Option("confirmed"));
        var large = flows[0].GetProperty("definition");
        large.GetProperty("rejectTo").GetInt64().Should().Be(Option("draft"));
        Steps(large)[0].GetProperty("approvers").GetProperty("groupIds")[0].GetInt64().Should().Be(_rig.GroupId("ops-manager"));
        Steps(large)[0].GetProperty("dueHours").GetInt32().Should().Be(24);
        Steps(flows[1].GetProperty("definition"))[0].GetProperty("editableFields")[0].GetInt64()
            .Should().Be(_rig.FieldId(AppId, "po.memo"));

        var wf = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{PoKey}/workflow"));
        var draftToConfirmed = wf.GetProperty("transitions").EnumerateArray()
            .Single(t => t.GetProperty("from").GetInt64() == Option("draft") && t.GetProperty("to").GetInt64() == Option("confirmed"));
        draftToConfirmed.GetProperty("approval").GetProperty("required").GetBoolean().Should().BeTrue();
        draftToConfirmed.GetProperty("approval").GetProperty("noMatch").GetString().Should().Be("direct");
        wf.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("optionId").GetInt64() == Option("cancelled"))
            .GetProperty("editable").GetBoolean().Should().BeTrue();
        wf.GetProperty("lockedStates").EnumerateArray().Select(s => s.GetInt64()).Should().Contain(Option("confirmed"));
    }

    [Fact]
    public async Task OpenApp_SmallDirect_LargeUsesFirstFlow()
    {
        await ImportOpenAsync();
        var small = await SubmitAsync(5000);
        small.StatusCode.Should().Be(HttpStatusCode.OK, await small.Content.ReadAsStringAsync());
        _rig.Db(db => db.Set<ApprovalInstance>().Count()).Should().Be(0, "沒有流程符合、入口是 direct：直接確認");

        var large = await SubmitAsync(150000);
        large.StatusCode.Should().Be(HttpStatusCode.Created, await large.Content.ReadAsStringAsync());
        var flowId = _rig.Db(db => db.Set<ApprovalFlow>().Single(f => f.Key == Large).Id);
        _rig.Db(db => db.Set<ApprovalInstance>().Single().FlowId).Should().Be(flowId);
    }

    /// <summary>#164：英文介面的簽核頂替與群組略過警告是英文。</summary>
    [Fact]
    public async Task Preview_SkippedGroup_EnglishUi_EnglishWarnings()
    {
        await _rig.ImportAsync(Package());
        _rig.Admin.DefaultRequestHeaders.Add("X-Locale", "en-US");
        // board 不列進 groupMap：除了簽核頂替，還會有「群組沒有對應」的警告（mode: skip 不出這句）
        var groupMap = new Dictionary<string, object>
        {
            ["purchaseLead"] = new { mode = "map", groupId = _rig.GroupId("ops-manager") },
            ["buyers"] = new { mode = "map", groupId = _rig.GroupId("purchasing") },
        };
        var preview = await PreviewAsync(new { groupMap });
        var warnings = preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();

        // 頂替只放結構化清單，不再同時寫進 warnings（px1 T-08）
        preview.GetProperty("approvalSubstitutions").EnumerateArray().Should().NotBeEmpty();
        warnings.Should().NotContain(w => w.StartsWith("Approval flow \""));
        warnings.Should().Contain("Group \"board\" is not mapped and was skipped (no one gets its permissions)");
    }

    [Fact]
    public async Task Preview_SkippedGroup_ListsSubstitutions_OpenKeepsFlow()
    {
        await _rig.ImportAsync(Package());
        var preview = await PreviewAsync(Body("board"));
        var substitution = preview.GetProperty("approvalSubstitutions").EnumerateArray().Single();
        substitution.GetProperty("flow").GetString().Should().Be(Large);
        substitution.GetProperty("stage").GetString().Should().Be("board");
        substitution.GetProperty("group").GetString().Should().Be("board");
        substitution.GetProperty("kind").GetString().Should().Be("approvers");
        substitution.GetProperty("replacedBy").GetString().Should().Be("flowFallback");
        substitution.GetProperty("moduleKey").GetString().Should().Be(PoKey);
        preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().NotContain(w => w!.StartsWith("簽核流程「"), "頂替只放結構化清單");

        var opened = await _rig.OpenOkAsync(AppId, Body("board"));
        opened.GetProperty("approvalSubstitutions").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("moduleKey").GetString().Should().Be(PoKey);
        opened.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().NotContain(w => w!.StartsWith("簽核流程「"));
        var flows = await FlowsAsync();
        flows.Should().HaveCount(2, "流程一律保留");
        var board = Steps(flows[0].GetProperty("definition"))[1].GetProperty("approvers");
        board.GetProperty("unmatchedGroups").EnumerateArray().Select(g => g.GetString()).Should().Equal("董事會");
        board.GetProperty("groupIds").EnumerateArray().Select(g => g.GetInt64()).Should().Equal(_rig.GroupId("purchasing"));

        // 會簽仍要湊滿原本的票數：第 2 關是 buyer01 與一位備援簽核人（ops01），只有 buyer01 同意不算完成
        var submitted = await SubmitAsync(150000);
        submitted.StatusCode.Should().Be(HttpStatusCode.Created, await submitted.Content.ReadAsStringAsync());
        var recordId = _rig.Db(db => db.Set<ApprovalInstance>().Single().RecordId);
        await ApproveAsync("ops01", recordId);
        var stage2 = (await CurrentAsync(recordId)).GetProperty("current").GetProperty("stages")[1].GetProperty("tasks").EnumerateArray().ToList();
        stage2.Select(t => t.GetProperty("assigneeUserId").GetString()).Should().BeEquivalentTo(["buyer01", "ops01"]);
        await ApproveAsync("buyer01", recordId);
        _rig.Db(db => db.Set<ApprovalInstance>().Single().Status).Should().Be(ApprovalInstanceStatus.Pending, "備援席位還沒同意");
        await ApproveAsync("ops01", recordId);
        _rig.Db(db => db.Set<ApprovalInstance>().Single().Status).Should().Be(ApprovalInstanceStatus.Approved);
    }

    [Fact]
    public async Task Substitutions_ModuleKeyIsFinalKey_InPreviewAndOpen()
    {
        // px1c AC-25／26：略過 purchaseLead（兩個流程都用到）；模組改鍵後，預覽與開啟的 moduleKey 都是最終鍵
        const string renamed = "t8-po-renamed";
        await _rig.ImportAsync(Package());
        var map = new Dictionary<string, string> { ["purchaseLead"] = "ops-manager", ["board"] = "sales-manager", ["buyers"] = "purchasing" };
        var groupMap = map.ToDictionary(kv => kv.Key, kv => kv.Key == "purchaseLead"
            ? (object)new { mode = "skip" }
            : new { mode = "map", groupId = _rig.GroupId(kv.Value) });
        var body = new { groupMap, excludeFields = Array.Empty<string>(), moduleKeys = new Dictionary<string, string> { ["po"] = renamed } };

        var preview = await PreviewAsync(body);
        var planned = preview.GetProperty("approvalSubstitutions").EnumerateArray().ToList();
        planned.Should().NotBeEmpty().And.OnlyContain(x => x.GetProperty("moduleKey").GetString() == renamed);
        planned.Select(x => x.GetProperty("flow").GetString()).Distinct().Should().BeEquivalentTo([Large, Mid]);
        preview.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().NotContain(w => w!.StartsWith("簽核流程「"));

        var opened = await _rig.OpenOkAsync(AppId, body);
        var applied = opened.GetProperty("approvalSubstitutions").EnumerateArray().ToList();
        applied.Should().HaveCount(planned.Count).And.OnlyContain(x => x.GetProperty("moduleKey").GetString() == renamed);
        _rig.Db(db => db.Set<Module>().Any(m => m.Key == renamed)).Should().BeTrue("moduleKey 對得到實際建立的模組");
    }

    /// <summary>流程 A 的第 1 關只有 board 一個群組；第 2 關 userField 的候選群組只有 board。</summary>
    private const string SingleGroupFlows = """
        [ { "code": "t8-po-large", "name": { "zh-TW": "採購單（大額）" }, "active": true,
            "module": "po", "to": "confirmed", "priority": 1, "shape": "sequence",
            "when": { "all": [ { "field": "po.total", "op": "gte", "value": 100000 } ] },
            "rejectTo": "draft",
            "fallbackApprovers": { "source": "group", "groups": ["purchaseLead"] },
            "stages": [
              { "code": "board", "name": { "zh-TW": "董事會" }, "approvers": { "source": "group", "groups": ["board"] },
                "mode": "any", "onEmpty": "skip" },
              { "code": "owner", "name": { "zh-TW": "負責人" }, "approvers": { "source": "userField", "field": "po.owner", "candidateGroups": ["board"] },
                "mode": "any" } ] } ]
        """;

    [Fact]
    public async Task Open_SkipOnlyGroupOfStage_KeepsFlow_FallbackApproves()
    {
        // 審查 M1：一關的群組全部被略過，預覽與開啟要一致：流程保留、該關整個交給備援（§14.4），不是開啟才 400
        await _rig.ImportAsync(Package(flows: SingleGroupFlows));
        var preview = await PreviewAsync(Body("board"));
        preview.GetProperty("canOpen").GetBoolean().Should().BeTrue();
        preview.GetProperty("approvalSubstitutions").EnumerateArray().Select(x => x.GetProperty("kind").GetString())
            .Should().Equal("approvers", "candidates");

        await _rig.OpenOkAsync(AppId, Body("board"));
        var stages = Steps((await FlowsAsync()).Single().GetProperty("definition"));
        stages[0].GetProperty("approvers").GetProperty("unmatchedGroups").EnumerateArray().Select(g => g.GetString()).Should().Equal("董事會");
        stages[0].GetProperty("onEmpty").GetString().Should().Be("fallback");
        stages[1].GetProperty("approvers").GetProperty("candidatesUnmatched").GetBoolean().Should().BeTrue();

        var submitted = await SubmitAsync(150000);
        submitted.StatusCode.Should().Be(HttpStatusCode.Created, await submitted.Content.ReadAsStringAsync());
        var recordId = _rig.Db(db => db.Set<ApprovalInstance>().Single().RecordId);
        var first = (await CurrentAsync(recordId)).GetProperty("current").GetProperty("stages")[0].GetProperty("tasks").EnumerateArray()
            .Select(t => t.GetProperty("assigneeUserId").GetString()).ToList();
        first.Should().Equal(["ops01"], "第 1 關整個由流程的備援簽核人頂替");
        await ApproveAsync("ops01", recordId);
        await ApproveAsync("ops01", recordId);
        _rig.Db(db => db.Set<ApprovalInstance>().Single().Status).Should().Be(ApprovalInstanceStatus.Approved);
    }

    [Fact]
    public async Task Preview_SkippedRejectTransition_ErrorMatchesOpen()
    {
        // 審查 S1：退回用的轉移（草稿 → 已取消）只開給 buyers，略過 buyers 後這條轉移不建，流程退回不了：預覽就要擋，與開啟一致
        var flows = SingleGroupFlows.Replace("\"rejectTo\": \"draft\"", "\"rejectTo\": \"cancelled\"");
        var json = Package(flows: flows).Replace("""{ "from": "draft", "to": "cancelled", "groups": [] }""", """{ "from": "draft", "to": "cancelled", "groups": ["buyers"] }""");
        await _rig.ImportAsync(json);
        var preview = await PreviewAsync(Body("buyers"));
        preview.GetProperty("canOpen").GetBoolean().Should().BeFalse();
        const string error = "groupMap.buyers: 略過後「草稿 → 已取消」沒有任何群組，簽核流程「採購單（大額）」無法退回，請對應這個群組";
        preview.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(error);
        var res = await _rig.OpenAsync(AppId, Body("buyers"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(error);
        AssertNothingCreated();

        await _rig.OpenOkAsync(AppId, Body());
    }

    [Fact]
    public async Task Import_StagesOverSystemPolicy_400()
    {
        // 審查 N2：匯入時就依系統層生效值檢查
        (await _rig.Admin.PutAsJsonAsync($"{Base}/system/policies/approval.maxStages", new { value = 1 })).EnsureSuccessStatusCode();
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(Package(), System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("approvalFlows[t8-po-large].stages: 關卡必須有 1 到 1 關");
    }

    [Fact]
    public async Task Import_FlowsOverDesignPolicy_400()
    {
        (await _rig.Admin.PutAsJsonAsync($"{Base}/system/policies/design.maxApprovalFlowsPerPackage", new { value = 1 })).EnsureSuccessStatusCode();
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(Package(), System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("approvalFlows: 最多 1 個");
    }

    [Fact]
    public async Task Open_FlowsLimitLoweredAfterImport_400AndNothingCreated()
    {
        await _rig.ImportAsync(Package());
        (await _rig.Admin.PutAsJsonAsync($"{Base}/system/policies/design.maxApprovalFlowsPerPackage", new { value = 1 })).EnsureSuccessStatusCode();
        var res = await _rig.OpenAsync(AppId, Body());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("approvalFlows: 最多 1 個");
        AssertNothingCreated();
    }

    /// <summary>格式 9：並行兩條分支都只有通知採購人員（buyers）的節點，之後採購主管核准。</summary>
    private const string ParallelNotifyFlow = """
        [ { "code": "t8-po-notify", "name": { "zh-TW": "採購單（知會）" }, "active": true,
            "module": "po", "to": "confirmed", "priority": 1, "shape": "graph",
            "nodes": [
              { "id": "start", "kind": "start" },
              { "id": "split", "kind": "fork", "name": { "zh-TW": "同時知會" } },
              { "id": "n1", "kind": "notify", "name": { "zh-TW": "知會一" }, "recipients": [ { "kind": "group", "groups": ["buyers"] } ],
                "template": { "title": { "zh-TW": "{title}" } } },
              { "id": "n2", "kind": "notify", "name": { "zh-TW": "知會二" }, "recipients": [ { "kind": "group", "groups": ["buyers"] } ],
                "template": { "title": { "zh-TW": "{title}" } } },
              { "id": "merge", "kind": "join", "mode": "all", "forkId": "split" },
              { "id": "lead", "kind": "approval", "name": { "zh-TW": "採購主管" }, "approvers": { "source": "group", "groups": ["purchaseLead"] }, "mode": "any" },
              { "id": "end", "kind": "end" } ],
            "edges": [
              { "id": "e1", "from": "start", "to": "split" }, { "id": "e2", "from": "split", "to": "n1" }, { "id": "e3", "from": "split", "to": "n2" },
              { "id": "e4", "from": "n1", "to": "merge" }, { "id": "e5", "from": "n2", "to": "merge" },
              { "id": "e6", "from": "merge", "to": "lead" }, { "id": "e7", "from": "lead", "to": "end" } ] } ]
        """;

    [Fact]
    public async Task Preview_NotifyGroupSkipped_GraphBroken_PreviewErrorMatchesOpen()
    {
        // 審查 🟡1：略過收件人群組後兩個通知節點都拿掉會變成兩條 split→merge，第二個保留、沒有收件人；預覽就列出，與開啟一致
        await _rig.ImportAsync(Package(9, ParallelNotifyFlow));
        var preview = await PreviewAsync(Body("buyers"));
        preview.GetProperty("canOpen").GetBoolean().Should().BeFalse(preview.GetRawText());
        const string error = "approvalFlows[t8-po-notify].nodes.n2.recipients: 通知收件人設定必須有 1 到 20 項（略過群組後）";
        preview.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(error);
        var res = await _rig.OpenAsync(AppId, Body("buyers"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(error);
        AssertNothingCreated();

        await _rig.OpenOkAsync(AppId, Body());
    }

    [Fact]
    public async Task Open_SkippedGroup_OnEmptySkip_StoredAsFallback()
    {
        await ImportOpenAsync(null, "board");
        var stage = Steps((await FlowsAsync())[0].GetProperty("definition"))[1];
        stage.GetProperty("onEmpty").GetString().Should().Be("fallback", "略過群組不能變成少簽");
    }

    [Fact]
    public async Task Open_ExcludeFieldUsedByFlow_400()
    {
        await _rig.ImportAsync(Package());
        var res = await _rig.OpenAsync(AppId, Body([], ["po.total"]));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("「總額」是簽核流程「採購單（大額）」需要的欄位，不能排除");
        AssertNothingCreated();
        (await JsonOf(await _rig.Admin.GetAsync(SharedMasterRig.Apps))).EnumerateArray().Should().NotContain(a => a.GetProperty("key").GetString() == AppId);

        var status = await _rig.OpenAsync(AppId, Body([], ["po.status"]));
        status.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await status.Content.ReadAsStringAsync()).Should().Contain("「狀態」是簽核流程");
    }

    [Fact]
    public async Task Open_FlowCodeTaken_Rejected()
    {
        // 先在另一個模組手動建一個同代碼的流程
        var other = await CreateModule(_rig.Admin);
        var status = await AddField(_rig.Admin, other, "enum");
        async Task<long> Opt(string label) =>
            (await JsonOf(await _rig.Admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
                new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        var draft = await Opt("草稿");
        var done = await Opt("完成");
        await Activate(_rig.Admin, other);
        (await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{other}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = done } },
            transitions = new[] { new { from = draft, to = done, groupIds = Array.Empty<long>() } }
        })).EnsureSuccessStatusCode();
        var created = await _rig.Admin.PostAsJsonAsync($"{Base}/approval-flows?module={other}", new
        {
            key = Mid, name = new Dictionary<string, string> { ["zh-TW"] = "既有流程" }, toOptionId = done, priority = 1, active = true,
            definition = new
            {
                shape = "sequence",
                stages = new[] { new { code = "mgr", name = new Dictionary<string, string> { ["zh-TW"] = "主管" },
                    approvers = new { source = "manager", level = 1 }, mode = "any", editableFields = Array.Empty<long>(), onEmpty = "fallback" } }
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        await _rig.ImportAsync(Package());
        (await PreviewAsync(Body())).GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Contain($"approvalFlows.{Mid}: 流程代碼已被使用");
        (await _rig.OpenAsync(AppId, Body())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        AssertNothingCreated(existingFlows: 1);
    }

    [Fact]
    public async Task Open_StagesOverSystemPolicy_PreviewErrorAndNothingCreated()
    {
        await _rig.ImportAsync(Package());
        (await _rig.Admin.PutAsJsonAsync($"{Base}/system/policies/approval.maxStages", new { value = 1 })).EnsureSuccessStatusCode();
        (await PreviewAsync(Body())).GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("approvalFlows[t8-po-large].stages: 關卡必須有 1 到 1 關");
        (await _rig.OpenAsync(AppId, Body())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        AssertNothingCreated();
    }

    [Fact]
    public async Task Open_DesignerValidationFails_RollsBackEverything()
    {
        // 事件以 update 把採購單狀態直接設成需簽核的「已確認」（§5.3）：V8 不解析事件，由第二趟存狀態機擋下
        const string events = """
            [ { "code": "t8-note-confirms", "name": { "zh-TW": "備忘確認採購單" }, "active": true, "source": "note",
                "trigger": { "on": "create" }, "when": null,
                "effects": [ { "code": "confirm", "kind": "update", "target": "po", "via": "note.po",
                               "set": [ { "to": "po.status", "const": "opt_confirmed" } ] } ] } ]
            """;
        await _rig.ImportAsync(Package(events: events));
        var res = await _rig.OpenAsync(AppId, Body());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errors = (await JsonOf(res)).GetProperty("errors");
        errors.EnumerateObject().Select(e => e.Name).Should().Contain(k => k.StartsWith("po.workflow"), errors.GetRawText());
        AssertNothingCreated();
        _rig.Db(db => db.Set<ModuleEvent>().Any(e => e.Key == "t8-note-confirms")).Should().BeFalse("事件回滾");
    }

    [Fact]
    public async Task Import_Format8_ThenOpen_Works()
    {
        await ImportOpenAsync();
        _rig.Db(db => db.Set<App>().Single(a => a.Key == AppId).FormatVersion).Should().Be(8);
    }

    [Fact]
    public async Task Import_FutureFormat_Rejected()
    {
        var json = Package().Replace("\"formatVersion\": 8", $"\"formatVersion\": {AppPackageData.CurrentFormatVersion + 1}");
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("較新版本");
    }

    [Fact]
    public async Task Open_Format7PackageWithoutApproval_Unchanged()
    {
        var opened = await ImportOpenAsync(Package(formatVersion: 7));
        opened.GetProperty("formatVersion").GetInt32().Should().Be(7);
        _rig.Db(db => db.Set<ApprovalFlow>().Count()).Should().Be(0);
        var wf = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{PoKey}/workflow"));
        wf.GetProperty("transitions").EnumerateArray().Select(t => t.TryGetProperty("approval", out var a) ? a.ValueKind : JsonValueKind.Null)
            .Should().OnlyContain(k => k == JsonValueKind.Null);
    }

    // ---- 匯出（§14.4、計畫 J10、U7） ----

    /// <summary>開啟套件的群組對應到的既有群組，匯出時以群組 Key 當代號（ops-manager → ops_manager）。</summary>
    private static readonly Dictionary<string, string> ExportedGroups = new()
    {
        ["ops_manager"] = "ops-manager", ["sales_manager"] = "sales-manager", ["purchasing"] = "purchasing"
    };

    private static object BodyIn(SharedMasterRig rig) => new
    {
        groupMap = ExportedGroups.ToDictionary(kv => kv.Key, kv => (object)new { mode = "map", groupId = rig.GroupId(kv.Value) }),
        excludeFields = Array.Empty<string>()
    };

    private async Task<HttpResponseMessage> ExportRawAsync() => await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/{AppId}/export");

    /// <summary>以設計器的 PUT 改流程定義（取目前的回應，改 definition 後存回）。</summary>
    private async Task UpdateFlowAsync(string key, Action<JsonNode> change)
    {
        var flow = JsonNode.Parse((await JsonOf(await _rig.Admin.GetAsync($"{Base}/approval-flows/{key}"))).GetRawText())!;
        var definition = flow["definition"]!;
        change(definition);
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/approval-flows/{key}", new JsonObject
        {
            ["key"] = key, ["name"] = flow["name"]!.DeepClone(), ["toOptionId"] = flow["toOptionId"]!.DeepClone(),
            ["priority"] = flow["priority"]!.DeepClone(), ["active"] = flow["active"]!.DeepClone(), ["definition"] = definition.DeepClone()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Export_WritesFormat9_FlowsTransitionsEditable()
    {
        await ImportOpenAsync();
        var (package, _) = await _rig.ExportAsync(AppId);
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var flows = package.GetProperty("approvalFlows").EnumerateArray().ToList();
        flows.Select(f => f.GetProperty("code").GetString()).Should().Equal(Large, Mid);
        var large = flows[0];
        large.GetProperty("shape").GetString().Should().Be("graph", "格式 9 一律匯出流程圖");
        large.TryGetProperty("stages", out _).Should().BeFalse();
        large.GetProperty("module").GetString().Should().Be("po");
        large.GetProperty("to").GetString().Should().Be("confirmed");
        large.GetProperty("rejectTo").GetString().Should().Be("draft");
        large.GetProperty("when").GetProperty("all")[0].GetProperty("field").GetString().Should().Be("po.total");
        large.GetProperty("fallbackApprovers").GetProperty("groups").EnumerateArray().Select(g => g.GetString()).Should().Equal("ops_manager");
        Steps(large)[1].GetProperty("approvers").GetProperty("groups").EnumerateArray().Select(g => g.GetString())
            .Should().Equal("sales_manager", "purchasing");
        Steps(large)[1].GetProperty("onEmpty").GetString().Should().Be("skip");
        Steps(flows[1])[0].GetProperty("editableFields").EnumerateArray().Select(f => f.GetString()).Should().Equal("po.memo");
        package.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("code").GetString())
            .Should().Contain(["ops_manager", "sales_manager", "purchasing"]);

        var wf = JsonNode.Parse(package.GetRawText())!["workflows"]![0]!;
        var transitions = wf["transitions"]!.AsArray();
        var approval = transitions.Single(t => (string?)t!["from"] == "draft" && (string?)t!["to"] == "confirmed")!["approval"]!;
        ((bool)approval["required"]!).Should().BeTrue();
        ((string?)approval["noMatch"]).Should().Be("direct");
        transitions.Count(t => t!["approval"] is not null).Should().Be(1);
        var states = wf["states"]!.AsArray();
        ((bool?)states.Single(st => (string?)st!["option"] == "cancelled")!["editable"]).Should().BeTrue();
        states.Where(st => (string?)st!["option"] != "cancelled").Should().OnlyContain(st => st!["editable"] == null, "沒標可編輯的狀態不多寫屬性");
    }

    [Fact]
    public async Task Export_SkipsFlowWithoutPublishedVersion()
    {
        // 流程圖設計 §10.8：只有草稿的流程（沒有已發布版本）不進套件
        await ImportOpenAsync();
        _rig.Db(db =>
        {
            var large = db.Set<ApprovalFlow>().Single(f => f.Key == Large);
            db.Add(new ApprovalFlow
            {
                Key = "t8-po-draft-only", NameI18n = new(), ModuleId = large.ModuleId, ToOptionId = large.ToOptionId, Priority = 9, Active = true,
                DraftJson = """{"rev":"seed-rev","definition":{"shape":"graph"},"layout":null}""", CreatedUserId = "admin", CreatedTime = new DateTime(2026, 11, 4, 9, 0, 0)
            });
        });

        var (package, _) = await _rig.ExportAsync(AppId);

        package.GetProperty("approvalFlows").EnumerateArray().Select(f => f.GetProperty("code").GetString()).Should().Equal(Large, Mid);
    }

    /// <summary>第三個流程掛在沒有需簽核轉移進入的「已取消」上（設計器允許、套件只警告，主控裁決 S2），而且是停用的。</summary>
    private const string SpareFlow = """
        { "code": "t8-po-spare", "name": { "zh-TW": "採購單取消（備用）" }, "active": false,
          "module": "po", "to": "cancelled", "priority": 1, "shape": "sequence",
          "stages": [ { "code": "lead", "name": { "zh-TW": "採購主管" }, "approvers": { "source": "manager", "level": 1 }, "mode": "any" } ] }
        """;

    private const string SpareWarning = "approvalFlows[t8-po-spare].to: 狀態「已取消」沒有需簽核的轉移進入，這個流程不會被用到";

    [Fact]
    public async Task ExportThenImportIntoEmptyDb_FlowsAndApprovalSurvive()
    {
        var flows = DefaultFlows.TrimEnd();
        await ImportOpenAsync(Package(flows: flows[..^1] + ", " + SpareFlow + " ]"));
        var (package, warnings) = await _rig.ExportAsync(AppId);
        warnings.Should().NotContain(w => w.Contains("簽核"));
        var original = await FlowsAsync();

        // 換一個資料庫：匯入、開啟，流程（版本 1）、需簽核設定、可編輯狀態都一樣；備用流程照開並列出警告（複審 N-b）
        using var other = new SharedMasterRig();
        await other.ImportAsync(package.GetRawText());
        var preview = await JsonOf(await other.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/packages/{AppId}/preview", BodyIn(other)));
        preview.GetProperty("canOpen").GetBoolean().Should().BeTrue(preview.GetRawText());
        var opened = await other.OpenOkAsync(AppId, BodyIn(other));
        opened.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Contain(SpareWarning);
        opened.GetProperty("approvalSubstitutions").EnumerateArray().Should().BeEmpty();

        var res = await other.Admin.GetAsync($"{Base}/approval-flows?module={PoKey}");
        var reopened = (await JsonOf(res)).EnumerateArray().ToList();
        reopened.Select(f => f.GetProperty("key").GetString()).Should().Equal(original.Select(f => f.GetProperty("key").GetString()));
        reopened.Select(f => f.GetProperty("version").GetInt32()).Should().OnlyContain(v => v == 1);
        reopened.Select(f => f.GetProperty("active").GetBoolean()).Should().Equal(original.Select(f => f.GetProperty("active").GetBoolean()));
        long OtherOption(string code) => other.Db(db => db.Set<AppOption>().Single(o => o.Name == $"po.{code}").OptionId);
        foreach (var (a, b) in original.Zip(reopened))
        {
            b.GetProperty("priority").GetInt32().Should().Be(a.GetProperty("priority").GetInt32());
            var stagesA = Steps(a.GetProperty("definition"));
            var stagesB = Steps(b.GetProperty("definition"));
            foreach (var name in new[] { "id", "name", "mode", "dueHours", "onEmpty" })
                stagesB.Select(x => x.TryGetProperty(name, out var v) ? v.GetRawText() : null)
                    .Should().Equal(stagesA.Select(x => x.TryGetProperty(name, out var v) ? v.GetRawText() : null), name);
        }
        reopened[0].GetProperty("toOptionId").GetInt64().Should().Be(OtherOption("confirmed"));
        reopened[0].GetProperty("definition").GetProperty("rejectTo").GetInt64().Should().Be(OtherOption("draft"));
        Steps(reopened[0].GetProperty("definition"))[1].GetProperty("approvers").GetProperty("groupIds").EnumerateArray()
            .Select(g => g.GetInt64()).Should().Equal(other.GroupId("sales-manager"), other.GroupId("purchasing"));
        reopened[2].GetProperty("toOptionId").GetInt64().Should().Be(OtherOption("cancelled"));

        var wf = await JsonOf(await other.Admin.GetAsync($"{Base}/modules/{PoKey}/workflow"));
        var approvals = wf.GetProperty("transitions").EnumerateArray().Where(t => t.TryGetProperty("approval", out var x) && x.ValueKind == JsonValueKind.Object).ToList();
        approvals.Should().ContainSingle();
        approvals[0].GetProperty("to").GetInt64().Should().Be(OtherOption("confirmed"));
        approvals[0].GetProperty("approval").GetProperty("noMatch").GetString().Should().Be("direct");
        wf.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("optionId").GetInt64() == OtherOption("cancelled"))
            .GetProperty("editable").GetBoolean().Should().BeTrue();

        // 送出 150000 走同一個流程（優先序 1 的大額）
        var created = await other.CreateRecordAsync(other.Admin, PoKey, new Dictionary<string, object>
        {
            [other.FieldKey(AppId, "po.title")] = "PO-RT", [other.FieldKey(AppId, "po.total")] = 150000m
        });
        var submit = await other.Admin.PostAsJsonAsync($"{Base}/records/{created.GetProperty("id").GetInt64()}/approval/submit",
            new { to = OtherOption("confirmed"), recordRowVersion = created.GetProperty("rowVersion").GetString() });
        submit.StatusCode.Should().Be(HttpStatusCode.Created, await submit.Content.ReadAsStringAsync());
        var flowId = other.Db(db => db.Set<ApprovalFlow>().Single(f => f.Key == Large).Id);
        other.Db(db => db.Set<ApprovalInstance>().Single().FlowId).Should().Be(flowId);

        // 審查 N1：新庫再匯出一次，流程與狀態機的每個屬性（條件、備援、可編輯欄位、群組代號）都和第一次相同
        var (again, _) = await other.ExportAsync(AppId);
        foreach (var section in new[] { "approvalFlows", "workflows" })
            again.GetProperty(section).GetRawText().Should().Be(package.GetProperty(section).GetRawText(), section);
    }

    [Fact]
    public async Task Export_WorkflowNotExported_409()
    {
        // 審查 N3：狀態機引用停用的選項而不匯出時，簽核設定不能單獨匯出（計畫 U7）
        await ImportOpenAsync();
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/options/{Option("cancelled")}",
            new { label = new Dictionary<string, string> { ["zh-TW"] = "已取消" }, color = (string?)null, active = false });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var export = await ExportRawAsync();
        export.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await export.Content.ReadAsStringAsync()).Should().Contain("模組「採購單」的狀態流程未匯出，簽核設定無法單獨匯出");
    }

    [Fact]
    public async Task Export_ExportsCurrentVersionOnly()
    {
        await ImportOpenAsync();
        (await SubmitAsync(150000)).StatusCode.Should().Be(HttpStatusCode.Created);
        await UpdateFlowAsync(Large, d => StepNode(d, 0)["dueHours"] = 72);
        (await FlowsAsync())[0].GetProperty("version").GetInt32().Should().Be(2, "用過的流程改定義產生新版本");

        var (package, _) = await _rig.ExportAsync(AppId);
        Steps(package.GetProperty("approvalFlows")[0])[0].GetProperty("dueHours").GetInt32().Should().Be(72);

        using var other = new SharedMasterRig();
        await other.ImportAsync(package.GetRawText());
        await other.OpenOkAsync(AppId, BodyIn(other));
        var flow = (await JsonOf(await other.Admin.GetAsync($"{Base}/approval-flows/{Large}")));
        flow.GetProperty("version").GetInt32().Should().Be(1);
        Steps(flow.GetProperty("definition"))[0].GetProperty("dueHours").GetInt32().Should().Be(72);
    }

    [Fact]
    public async Task Export_UsersSource_409_NamesFlowAndStage()
    {
        await ImportOpenAsync();
        await UpdateFlowAsync(Large, d => StepNode(d, 0)["approvers"] = new JsonObject
        {
            ["source"] = "users", ["userIds"] = new JsonArray("buyer01")
        });
        var res = await ExportRawAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("簽核流程「採購單（大額）」節點「採購主管」指定了具體使用者，帳號屬於這個資料庫，積木包不收");
    }

    [Fact]
    public async Task Export_GraphFlowWithNotify_ExportsAndReopensInEmptyDb()
    {
        // 流程圖設計 §13 第 5 點、U24 移除：流程圖照常匯出成格式 9 的 nodes／edges；通知收件人群組寫代號、範本佔位符寫限定欄位名
        await ImportOpenAsync();
        var titleId = _rig.FieldId(AppId, "po.title");
        await UpdateFlowAsync(Large, d =>
        {
            d["nodes"]!.AsArray().Add(new JsonObject
            {
                ["id"] = "tell", ["kind"] = "notify", ["name"] = new JsonObject { ["zh-TW"] = "知會主管" },
                ["recipients"] = new JsonArray(
                    new JsonObject { ["kind"] = "group", ["groupIds"] = new JsonArray(_rig.GroupId("ops-manager")) },
                    new JsonObject { ["kind"] = "initiator" }),
                ["template"] = new JsonObject
                {
                    ["title"] = new JsonObject { ["zh-TW"] = $"{{f:{titleId}}} 已過採購主管" }, ["body"] = new JsonObject { ["zh-TW"] = "" }
                }
            });
            var edges = d["edges"]!.AsArray();
            edges.Single(e => (string?)e!["from"] == "lead")!["to"] = "tell";
            edges.Add(new JsonObject { ["id"] = "e9", ["from"] = "tell", ["to"] = "board" });
        });

        var (package, _) = await _rig.ExportAsync(AppId);

        var large = package.GetProperty("approvalFlows")[0];
        large.GetProperty("shape").GetString().Should().Be("graph");
        var tell = large.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "tell");
        tell.GetProperty("recipients")[0].GetProperty("groups").EnumerateArray().Select(g => g.GetString()).Should().Equal("ops_manager");
        tell.GetProperty("recipients")[1].GetProperty("kind").GetString().Should().Be("initiator");
        tell.GetProperty("template").GetProperty("title").GetProperty("zh-TW").GetString().Should().Be("{f:po.title} 已過採購主管");
        large.TryGetProperty("layout", out _).Should().BeFalse("版面不進套件");

        using var other = new SharedMasterRig();
        await other.ImportAsync(package.GetRawText());
        await other.OpenOkAsync(AppId, BodyIn(other));
        var reopened = await JsonOf(await other.Admin.GetAsync($"{Base}/approval-flows/{Large}"));
        var node = reopened.GetProperty("definition").GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "tell");
        node.GetProperty("recipients")[0].GetProperty("groupIds")[0].GetInt64().Should().Be(other.GroupId("ops-manager"));
        node.GetProperty("template").GetProperty("title").GetProperty("zh-TW").GetString()
            .Should().Be($"{{f:{other.FieldId(AppId, "po.title")}}} 已過採購主管");

        var (again, _) = await other.ExportAsync(AppId);
        again.GetProperty("approvalFlows").GetRawText().Should().Be(package.GetProperty("approvalFlows").GetRawText());
    }

    [Fact]
    public async Task Export_UnmatchedUnits_409()
    {
        await ImportOpenAsync(null, "board");
        var res = await ExportRawAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await res.Content.ReadAsStringAsync()).Should()
            .Contain("簽核流程「採購單（大額）」節點「董事會」有開啟積木包時略過的群組，請先在設計器移除或補上群組");
    }

    [Fact]
    public async Task Export_WithoutApproval_StillWorks()
    {
        await ImportOpenAsync(Package(formatVersion: 7));
        var (package, _) = await _rig.ExportAsync(AppId);
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        if (package.TryGetProperty("approvalFlows", out var flows)) flows.EnumerateArray().Should().BeEmpty();
        JsonNode.Parse(package.GetRawText())!["workflows"]![0]!["transitions"]!.AsArray()
            .Should().OnlyContain(t => t!["approval"] == null);
    }
    // ---- 生命週期：關閉、重新開啟、刪除（§17.4 第 10 步、套件設計 §6.3–§6.5） ----

    private async Task<(long RecordId, long TaskId, string RowVersion)> PendingLargeAsync()
    {
        await ImportOpenAsync();
        (await SubmitAsync(150000)).StatusCode.Should().Be(HttpStatusCode.Created);
        var recordId = _rig.Db(db => db.Set<ApprovalInstance>().Single().RecordId);
        var current = (await CurrentAsync(recordId)).GetProperty("current");
        var task = current.GetProperty("stages")[0].GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("assigneeUserId").GetString() == "ops01");
        return (recordId, task.GetProperty("id").GetInt64(), current.GetProperty("rowVersion").GetString()!);
    }

    [Fact]
    public async Task CloseApp_PendingTask_ListedReadOnly_Approve409()
    {
        var (recordId, taskId, rowVersion) = await PendingLargeAsync();
        await _rig.CloseOkAsync(AppId);

        var todo = await JsonOf(await _rig.App.AsUser("ops01").GetAsync($"{Base}/approval-tasks?box=todo"));
        var item = todo.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("recordId").GetInt64() == recordId);
        item.GetProperty("moduleClosed").GetBoolean().Should().BeTrue("關閉後待辦仍列出、但唯讀");
        var res = await _rig.App.AsUser("ops01").PostAsJsonAsync($"{Base}/approval-tasks/{taskId}/approve", new { rowVersion });
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        _rig.Db(db => db.Set<ApprovalInstance>().Single().Status).Should().Be(ApprovalInstanceStatus.Pending);
    }

    [Fact]
    public async Task ReopenApp_ApproveContinues()
    {
        var (recordId, _, _) = await PendingLargeAsync();
        await _rig.CloseOkAsync(AppId);
        await _rig.ReopenOkAsync(AppId);

        await ApproveAsync("ops01", recordId);
        var stages = (await CurrentAsync(recordId)).GetProperty("current").GetProperty("stages");
        stages[1].GetProperty("tasks").EnumerateArray().Where(t => t.GetProperty("status").GetString() == ApprovalTaskStatus.Open)
            .Select(t => t.GetProperty("assigneeUserId").GetString()).Should().Contain("buyer01", "推進到第 2 關");
        _rig.Db(db => db.Set<ApprovalInstance>().Single().Status).Should().Be(ApprovalInstanceStatus.Pending);
    }

    [Fact]
    public async Task DeleteApp_RemovesFlowsAndVersions()
    {
        await ImportOpenAsync();
        var moduleId = _rig.Db(db => db.Set<Module>().Single(m => m.Key == PoKey).Id);
        var flowIds = _rig.Db(db => db.Set<ApprovalFlow>().Where(f => f.ModuleId == moduleId).Select(f => f.Id).ToList());
        flowIds.Should().HaveCount(2);
        await _rig.CloseOkAsync(AppId);
        await _rig.DeleteAppOkAsync(AppId);

        (await _rig.Admin.GetAsync($"{Base}/approval-flows/{Large}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        _rig.Db(db => db.Set<ApprovalFlow>().Any(f => f.ModuleId == moduleId)).Should().BeFalse();
        _rig.Db(db => db.Set<ApprovalFlowVersion>().Any(v => flowIds.Contains(v.FlowId))).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteApp_PurgesInstancesOfSoftDeletedRecords()
    {
        // 核准後的記錄停在唯讀的「已確認」不能刪（此狀態的單據不可刪除），所以照計畫改用「實例已撤回的記錄」：
        // 第 1 關同意（留下任務與動作）後撤回，記錄回到草稿再軟刪除
        var (recordId, _, _) = await PendingLargeAsync();
        await ApproveAsync("ops01", recordId);
        var current = (await CurrentAsync(recordId)).GetProperty("current");
        var withdrawn = await _rig.Admin.PostAsJsonAsync($"{Base}/approval-instances/{current.GetProperty("id").GetInt64()}/withdraw",
            new { rowVersion = current.GetProperty("rowVersion").GetString() });
        withdrawn.StatusCode.Should().Be(HttpStatusCode.OK, await withdrawn.Content.ReadAsStringAsync());
        _rig.Db(db => db.Set<ApprovalAction>().Count()).Should().BeGreaterThan(0);

        var record = await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{recordId}"));
        var deleted = await _rig.Admin.DeleteAsync($"{Base}/records/{recordId}?rowVersion={Uri.EscapeDataString(record.GetProperty("rowVersion").GetString()!)}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        await _rig.CloseOkAsync(AppId);
        await _rig.DeleteAppOkAsync(AppId);

        _rig.Db(db => db.Set<ApprovalInstance>().Count()).Should().Be(0);
        _rig.Db(db => db.Set<ApprovalTask>().Count()).Should().Be(0);
        _rig.Db(db => db.Set<ApprovalAction>().Count()).Should().Be(0);
        _rig.Db(db => db.Set<ApprovalStageRun>().Count()).Should().Be(0);
        _rig.Db(db => db.Set<ApprovalInstanceFlow>().Count()).Should().Be(0);
    }
}
