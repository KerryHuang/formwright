using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Mcp;

/// <summary>mcp2b：高風險工具清單（多選代碼政策）與實際級別（MCP 設計 §6.4）。</summary>
public class McpHighRiskPolicyTests
{
    private static readonly McpToolDescriptor Delete = McpToolCatalog.Find("delete_record")!;

    [Fact]
    public void Factory_DeleteApproveRejectAndFloor_OptionsOnlyWriteTools()
    {
        PolicyCatalog.McpHighRiskTools.Kind.Should().Be(PolicyKind.CodeSet);
        // mcp3d：地板（刪欄位、刪模組）一律在出廠值與實際清單裡，依目錄順序
        PolicyCatalog.McpHighRiskTools.Factory.Should().Be("delete_field,delete_module,delete_record,approve,reject");
        PolicyCatalog.McpHighRiskTools.Required.Should().Equal("delete_field", "delete_module");
        PolicyCatalog.McpHighRiskTools.Options.Should().Equal(McpToolCatalog.HighRiskOptions);
        // 唯讀工具不能選
        McpToolCatalog.HighRiskOptions.Should().NotContain(["whoami", "query_records", "get_record"]);
        McpToolCatalog.HighRiskOptions.Should().Contain(["create_record", "update_record", "delete_record", "approve", "reject"]);
        // mcp3b 多 12 個設計寫入、mcp3c 多 1 個整份定義建立（一般寫入，管理員可勾成高風險）、mcp3d 多 2 個地板；整份定義的預覽是唯讀、不能選
        McpToolCatalog.HighRiskOptions.Should().HaveCount(26);
        McpToolCatalog.HighRiskOptions.Should().Contain(["delete_field", "delete_module"]);
        McpToolCatalog.HighRiskOptions.Should().Contain(["update_field", "save_rules", "save_report", "create_modules_from_definition"]);
        McpToolCatalog.HighRiskOptions.Should().NotContain("preview_module_definition");
        PolicyCatalog.McpHighRiskTools.Normalize(PolicyCatalog.McpHighRiskTools.Factory, McpToolCatalog.HighRiskOptions)
            .Should().Be("delete_field,delete_module,delete_record,approve,reject");
    }

    [Fact]
    public void Normalize_ReadToolOrUnknown_Invalid()
    {
        var def = PolicyCatalog.McpHighRiskTools;
        def.Normalize("delete_record,query_records", McpToolCatalog.HighRiskOptions).Should().BeNull();
        def.Normalize("drop_database", McpToolCatalog.HighRiskOptions).Should().BeNull();
    }

    [Fact]
    public void Normalize_FloorRequired_SortedByOptionOrder()
    {
        var def = PolicyCatalog.McpHighRiskTools;
        // mcp3d：地板不能移出，其餘（含出廠的刪除記錄與簽核）都能移出
        def.Normalize("", McpToolCatalog.HighRiskOptions).Should().BeNull();
        def.Normalize("reject, create_record", McpToolCatalog.HighRiskOptions).Should().BeNull();
        def.Normalize("delete_module,reject, create_record,delete_field", McpToolCatalog.HighRiskOptions)
            .Should().Be("create_record,delete_field,delete_module,reject");
        def.Normalize("delete_field,delete_module", McpToolCatalog.HighRiskOptions).Should().Be("delete_field,delete_module");
    }

    /// <summary>
    /// AC-29（T-09）：mcp3 之前存的合法值（只有刪除記錄與簽核）讀取時補上地板，不是壞值；寫入照舊要求含地板。
    /// </summary>
    [Fact]
    public void NormalizeStored_PreMcp3Value_FloorAdded()
    {
        var def = PolicyCatalog.McpHighRiskTools;
        def.NormalizeStored("delete_record,approve,reject", McpToolCatalog.HighRiskOptions)
            .Should().Be("delete_field,delete_module,delete_record,approve,reject");
        def.NormalizeStored("", McpToolCatalog.HighRiskOptions).Should().Be("delete_field,delete_module");
        def.Normalize("delete_record,approve,reject", McpToolCatalog.HighRiskOptions).Should().BeNull();
        def.NormalizeStored("delete_record,query_records", McpToolCatalog.HighRiskOptions).Should().BeNull();
    }

    [Fact]
    public void Normalize_CodeSetWithFloor_FloorCannotBeRemoved()
    {
        // 用測試登記驗機制（正式目錄的地板見 Normalize_FloorRequired_SortedByOptionOrder）
        var def = new PolicyDefinition("test.codeSet", "test", PolicyKind.CodeSet, PolicyScope.System, "a,b",
            Options: ["a", "b", "c"], Required: ["a"]);
        def.Normalize("b", def.Options).Should().BeNull();
        def.Normalize("", def.Options).Should().BeNull();
        def.Normalize("c,a", def.Options).Should().Be("a,c");
        def.Normalize("a", def.Options).Should().Be("a");
    }

    /// <summary>
    /// mcp3 設計 T-09：讀取已存的值時，只缺地板項目（之後才加進地板）補上地板、當成合法；缺地板之外還有別的問題照舊不合法；
    /// 寫入用的 <see cref="PolicyDefinition.Normalize"/> 不變，仍要求含地板。
    /// </summary>
    [Fact]
    public void NormalizeStored_OnlyFloorMissing_FloorAdded_OtherProblemsStillInvalid()
    {
        var def = new PolicyDefinition("test.codeSet", "test", PolicyKind.CodeSet, PolicyScope.System, "a,b",
            Options: ["a", "b", "c", "d"], Required: ["c", "d"]);
        def.NormalizeStored("b", def.Options).Should().Be("b,c,d");
        def.NormalizeStored("", def.Options).Should().Be("c,d");
        def.NormalizeStored("d,a", def.Options).Should().Be("a,c,d");
        def.NormalizeStored("a,c,d", def.Options).Should().Be("a,c,d");
        // 有不認得的項目：不因補地板就放行
        def.NormalizeStored("a,zzz", def.Options).Should().BeNull();
        def.NormalizeStored(null, def.Options).Should().BeNull();
        // 寫入照舊要求含地板
        def.Normalize("b", def.Options).Should().BeNull();
        // 沒有地板的多選代碼與其他型別：和 Normalize 相同
        var plain = new PolicyDefinition("test.plain", "test", PolicyKind.CodeSet, PolicyScope.System, "", Options: ["a"]);
        plain.NormalizeStored("zzz", plain.Options).Should().BeNull();
        PolicyCatalog.McpConfirmTtlSeconds.NormalizeStored("abc").Should().BeNull();
    }

    [Fact]
    public void WithoutElicitation_FactoryCode_TwoOptions()
    {
        var def = PolicyCatalog.McpHighRiskWithoutElicitation;
        (def.Kind, def.Factory, def.Scope).Should().Be((PolicyKind.Choice, "code", PolicyScope.System));
        def.Options.Should().Equal("code", "reject");
        def.Normalize("reject", def.Options).Should().Be("reject");
        def.Normalize("allow", def.Options).Should().BeNull();
    }

    [Fact]
    public void EffectiveRisk_FollowsList()
    {
        McpToolCatalog.EffectiveRisk(Delete, ["delete_record"]).Should().Be(McpRisk.HighRisk);
        // 移出清單：改成一般寫入
        McpToolCatalog.EffectiveRisk(Delete, []).Should().Be(McpRisk.Write);
        // 一般寫入工具加進清單：高風險
        McpToolCatalog.EffectiveRisk(McpToolCatalog.Find("create_record")!, ["create_record"]).Should().Be(McpRisk.HighRisk);
        // 唯讀一律唯讀（就算清單裡有，政策驗證也不會讓它進來）
        McpToolCatalog.EffectiveRisk(McpToolCatalog.Find("query_records")!, ["query_records"]).Should().Be(McpRisk.Read);
        // mcp3d 地板：清單裡沒有也一律高風險
        McpToolCatalog.EffectiveRisk(McpToolCatalog.Find("delete_field")!, []).Should().Be(McpRisk.HighRisk);
        McpToolCatalog.EffectiveRisk(McpToolCatalog.Find("delete_module")!, ["delete_record"]).Should().Be(McpRisk.HighRisk);
    }

    [Fact]
    public void EffectiveRisk_FloorAlwaysHigh_TestToolsKeepDeclared()
    {
        var floor = new McpToolDescriptor("purge_everything", "mcp.purge", McpScopes.BusinessWrite, McpRisk.HighRisk, HighRiskFloor: true);
        McpToolCatalog.EffectiveRisk(floor, []).Should().Be(McpRisk.HighRisk);
        var testTool = new McpToolDescriptor("fake_danger", "mcp.fake", McpScopes.BusinessWrite, McpRisk.HighRisk);
        McpToolCatalog.EffectiveRisk(testTool, []).Should().Be(McpRisk.HighRisk);
    }
}
