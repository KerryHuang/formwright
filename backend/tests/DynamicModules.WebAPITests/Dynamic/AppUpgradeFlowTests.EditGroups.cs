using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 狀態的可修改群組在套件的開啟、匯出、升級（gr1 §5.3～§5.6；T-GR16、T-GR17、T-GR19）。lead 對到 ops-manager，wh 依案例對到 warehouse 或略過。
/// </summary>
public partial class AppUpgradeFlowTests
{
    /// <summary>V1 改成格式 38：簽核流程先換成格式 9 起的 graph 寫法（同 Format9WithNotify）。</summary>
    private static void Format38(JsonObject p)
    {
        Format9WithNotify(p);
        p["formatVersion"] = 38;
    }

    private static Action<JsonObject> EditGroups(params (string State, string[] Groups)[] states) => p =>
    {
        Format38(p);
        foreach (var (state, groups) in states)
            Wf(p)["states"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["option"] == state)["editGroups"] = new JsonArray([.. groups.Select(g => (JsonNode)g)]);
    };

    /// <summary>T-GR17：開啟時群組全部略過 → 空清單（只有系統管理員能改）並警告；部分略過只留對應到的並警告；沒寫的狀態維持不限。</summary>
    [Fact]
    public async Task EditGroups_Open_AllSkippedBecomesEmpty_PartialKeepsMapped_BothWarn()
    {
        var v1 = V1();
        EditGroups(("sent", ["wh"]), ("check", ["wh", "lead"]))(v1);
        await _rig.ImportAsync(v1.ToJsonString());
        var opened = await _rig.OpenOkAsync(Id, new
        {
            groupMap = new Dictionary<string, object>
            {
                ["lead"] = new { mode = "map", groupId = _rig.GroupId("ops-manager") },
                ["sales"] = new { mode = "map", groupId = _rig.GroupId("sales-manager") },
                ["wh"] = new { mode = "skip" }
            }
        });

        var wf = WorkflowOf();
        wf.EditGroupsOf(Option("sent")).Should().NotBeNull().And.BeEmpty("全部略過不能退回「全部人」");
        wf.EditGroupsOf(Option("check")).Should().Equal(_rig.GroupId("ops-manager"));
        wf.EditGroupsOf(Option("draft")).Should().BeNull();
        var warnings = opened.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()!).ToList();
        warnings.Should().Contain(x => x.Contains("deal") && x.Contains("sent") && x.Contains("只有系統管理員能改"), string.Join("\n", warnings));
        warnings.Should().Contain(x => x.Contains("deal") && x.Contains("check") && !x.Contains("只有系統管理員能改"), string.Join("\n", warnings));
    }

    /// <summary>
    /// T-GR16：匯出把群組 Id 轉回群組代號，整份仍是合法套件；刪掉應用程式後拿匯出檔重新匯入、開啟，清單照原樣回來（往返）。
    /// </summary>
    [Fact]
    public async Task EditGroups_Export_WritesGroupCodes_AndRoundTrips()
    {
        await OpenAsync(EditGroups(("sent", ["lead"])));
        var res = await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/{Id}/export");
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var exported = JsonNode.Parse(text)!;
        var codes = exported["groups"]!.AsArray().Select(g => (string)g!["code"]!).ToHashSet();
        var states = exported["workflows"]!.AsArray().Single()!["states"]!.AsArray().OfType<JsonObject>().ToList();
        var sent = states.Single(s => (string?)s["option"] == "sent")["editGroups"]!.AsArray().Select(g => (string)g!).ToList();
        sent.Should().ContainSingle().Which.Should().BeOneOf(codes);
        states.Where(s => (string?)s["option"] != "sent").Should().OnlyContain(s => !s.ContainsKey("editGroups"));
        var parsed = AppJson.Parse(text);
        parsed.Errors.Should().BeEmpty();
        AppPackageValidator.Validate(parsed.V2!).Errors.Should().BeEmpty();

        // 往返：刪掉應用程式，拿匯出檔重新匯入、開啟
        await _rig.CloseOkAsync(Id);
        await _rig.DeleteAppOkAsync(Id);
        // 刪掉應用程式後套件檔仍在：同版號再匯入會 409，改成下一個版號當新版匯入
        exported["manifest"]!["version"] = "1.0.1";
        var reimported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import",
            new StringContent(exported.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        reimported.IsSuccessStatusCode.Should().BeTrue(await reimported.Content.ReadAsStringAsync());
        var map = codes.ToDictionary(c => c, c => c switch
        {
            "lead" => (object)new { mode = "map", groupId = _rig.GroupId("ops-manager") },
            "sales" => new { mode = "map", groupId = _rig.GroupId("sales-manager") },
            "wh" => new { mode = "map", groupId = _rig.GroupId("warehouse") },
            _ => new { mode = "map", groupId = _rig.GroupId(c.Replace('_', '-')) },   // 匯出的代號是群組 Key（連字號換成底線）
        });
        await _rig.OpenOkAsync(Id, new { groupMap = map });
        WorkflowOf().EditGroupsOf(Option("sent")).Should().Equal(_rig.GroupId("ops-manager"));
    }

    /// <summary>
    /// P2-02：群組被刪光（同交易從清單移除）後狀態的清單是空的，這樣的套件無法再開啟（套件不收空清單、也不能退回「全部人」），
    /// 所以整份拒絕匯出（400），列出要先到狀態流程重選群組的狀態；警告端點同樣拒絕。
    /// </summary>
    [Fact]
    public async Task EditGroups_Export_EmptyListIsRejected()
    {
        await OpenAsync(EditGroups(("sent", ["lead"])));
        var ops = _rig.GroupId("ops-manager");
        var wfId = WorkflowOf().Id;
        _rig.Db(db =>
        {
            var wf = db.Set<DynamicModules.Domain.Entities.Dynamic.Workflow>().Single(w => w.Id == wfId);
            wf.States = [.. wf.States.Select(s => s.EditGroupIds is { } ids ? s with { EditGroupIds = [.. ids.Where(g => g != ops)] } : s)];
        });
        foreach (var path in new[] { "export", "export/warnings" })
        {
            var res = await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/{Id}/{path}");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("案件").And.Contain("已送出").And.Contain("狀態流程");
            body.Should().NotContain("草稿", "只列空清單的狀態");
        }
    }

    /// <summary>T-GR19：新版替既有狀態加可修改群組只列出（stateEditGroups，不可勾）；新版新增的狀態帶清單照常套用並對應群組。</summary>
    [Fact]
    public async Task EditGroups_Upgrade_ExistingStateListedOnly_NewStateApplied()
    {
        await OpenAsync(Format38);
        await NewVersionAsync(p =>
        {
            EditGroups(("sent", ["lead"]))(p);
            AddOption(p, "hold", "暫緩");
            Wf(p)["states"]!.AsArray().Add(JsonNode.Parse("""{ "option": "hold", "editGroups": ["lead", "wh"] }"""));
            Wf(p)["transitions"]!.AsArray().Add(JsonNode.Parse("""{ "from": "draft", "to": "hold", "groups": ["sales"] }"""));
        }, Format38);
        var preview = await PreviewAsync();
        var sent = Item(preview, "state:deal.sent");
        Reason(sent).Should().Be("stateEditGroups", sent.ToString());
        sent.GetProperty("applicable").GetBoolean().Should().BeFalse();
        Item(preview, "state:deal.hold").GetProperty("applicable").GetBoolean().Should().BeTrue();

        await ApplyOkAsync(preview, Defaults(preview));
        var wf = WorkflowOf();
        wf.EditGroupsOf(Option("sent")).Should().BeNull("既有狀態的清單是客戶的授權決定，不自動套用");
        wf.EditGroupsOf(Option("hold")).Should().BeEquivalentTo([_rig.GroupId("ops-manager"), _rig.GroupId("warehouse")]);
    }
}
