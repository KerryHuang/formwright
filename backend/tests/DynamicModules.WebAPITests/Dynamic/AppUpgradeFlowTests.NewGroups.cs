using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeFlowTests
{
    private static void AddFlowGroup(JsonObject p, string code, string name) =>
        p["groups"]!.AsArray().Add(new JsonObject { ["code"] = code, ["name"] = new JsonObject { ["zh-TW"] = name } });

    private long GroupNamed(string name) => _rig.Db(db => db.Set<PermissionGroup>().AsEnumerable().Single(g => g.NameI18n.Resolve("zh-TW") == name).Id);

    private int FlowGroupCount() => _rig.Db(db => db.Set<PermissionGroup>().Count());

    /// <summary>#95 S9：新簽核流程的候選群組、備援簽核人與通知收件群組都算用到，建起來並寫進定義；沒勾的流程用的群組不建。</summary>
    [Fact]
    public async Task NewFlow_CandidateFallbackAndNotifyGroups_AreCreatedAndReferenced_S9()
    {
        await OpenAsync(Format9WithNotify);
        static JsonNode NewFlow(string code, int priority, string candidate, string fallback, string notify) => JsonNode.Parse($$"""
            { "code": "{{code}}", "name": { "zh-TW": "{{code}}" }, "active": true, "module": "deal", "to": "won", "priority": {{priority}}, "shape": "graph",
              "fallbackApprovers": { "source": "group", "groups": ["{{fallback}}"] },
              "nodes": [ { "id": "start", "kind": "start" },
                         { "id": "pick", "kind": "approval", "name": { "zh-TW": "指定" },
                           "approvers": { "source": "initiatorPick", "candidateGroups": ["{{candidate}}"], "min": 1, "max": 1 }, "mode": "any" },
                         { "id": "tell", "kind": "notify", "name": { "zh-TW": "知會" }, "recipients": [ { "kind": "group", "groups": ["{{notify}}"] } ],
                           "template": { "title": { "zh-TW": "{title}" } } },
                         { "id": "end", "kind": "end" } ],
              "edges": [ { "id": "e1", "from": "start", "to": "pick" }, { "id": "e2", "from": "pick", "to": "tell" }, { "id": "e3", "from": "tell", "to": "end" } ] }
            """)!;
        await NewVersionAsync(p =>
        {
            AddFlowGroup(p, "cand", "候選組");
            AddFlowGroup(p, "fb", "備援組");
            AddFlowGroup(p, "info", "知會組");
            AddFlowGroup(p, "other", "沒勾組");
            p["approvalFlows"]!.AsArray().Add(NewFlow("uf-picked", 2, "cand", "fb", "info"));
            p["approvalFlows"]!.AsArray().Add(NewFlow("uf-unpicked", 3, "other", "other", "other"));
        }, Format9WithNotify);
        var before = FlowGroupCount();
        var preview = await PreviewAsync();

        await ApplyOkAsync(preview, [.. DependsOn(Item(preview, "approvalFlow:uf-picked")), "approvalFlow:uf-picked"]);

        FlowGroupCount().Should().Be(before + 3);
        var d = DefinitionOf("uf-picked");
        Step(d).Approvers.CandidateGroupIds.Should().Equal(GroupNamed("候選組"));
        d.FallbackApprovers!.GroupIds.Should().Equal(GroupNamed("備援組"));
        d.Nodes!.Single(n => n.Id == "tell").Recipients![0].GroupIds.Should().Equal(GroupNamed("知會組"));
    }

    /// <summary>#95 S9：既有流程勾了節點與連線變更，新增的通知節點用到的群組也建起來。</summary>
    [Fact]
    public async Task ExistingFlowGainsNotifyNode_ItsNewGroupIsCreated_S9()
    {
        await OpenAsync(Format9WithNotify);
        await NewVersionAsync(p =>
        {
            AddFlowGroup(p, "info", "知會組");
            var flow = Flow(p, "uf-check");
            flow["nodes"]!.AsArray().Add(JsonNode.Parse("""
                { "id": "tell2", "kind": "notify", "name": { "zh-TW": "再知會" }, "recipients": [ { "kind": "group", "groups": ["info"] } ],
                  "template": { "title": { "zh-TW": "{title}" } } }
                """));
            flow["edges"]!.AsArray().Single(e => (string?)e!["id"] == "e3")!["to"] = "tell2";
            flow["edges"]!.AsArray().Add(JsonNode.Parse("""{ "id": "e4", "from": "tell2", "to": "end" }"""));
        }, Format9WithNotify);
        var before = FlowGroupCount();
        var preview = await PreviewAsync();

        await ApplyOkAsync(preview, ["approvalFlow:uf-check"]);

        FlowGroupCount().Should().Be(before + 1);
        DefinitionOf("uf-check").Nodes!.Single(n => n.Id == "tell2").Recipients![0].GroupIds.Should().Equal(GroupNamed("知會組"));
    }

    /// <summary>#166：既有通知節點的收件群組改成這次才建立的群組，預覽把將建立的群組當成有效（暫代 id），流程可勾；套用後指向新群組。</summary>
    [Fact]
    public async Task ExistingNotifyNodeRetargetedToNewGroup_FlowApplicable_166()
    {
        await OpenAsync(Format9WithNotify);
        await NewVersionAsync(p =>
        {
            AddFlowGroup(p, "info", "知會組");
            Flow(p, "uf-check")["nodes"]![2]!["recipients"]![0]!["groups"] = new JsonArray("info");
        }, Format9WithNotify);
        var preview = await PreviewAsync();

        var item = Item(preview, "approvalFlow:uf-check");
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        await ApplyOkAsync(preview, [.. DependsOn(item), "approvalFlow:uf-check"]);

        DefinitionOf("uf-check").Nodes!.Single(n => n.Id == "tell").Recipients![0].GroupIds.Should().Equal(GroupNamed("知會組"));
    }
}
