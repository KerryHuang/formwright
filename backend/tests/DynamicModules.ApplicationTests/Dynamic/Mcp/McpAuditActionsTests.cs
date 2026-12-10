using System.Text.Json;
using DynamicModules.Application.Common.Audit;
using DynamicModules.ApplicationTests.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>mcp1a 判斷 17：稽核目錄的 mcp 分組的代碼清單；工具代碼與正式工具清單一致。</summary>
public class McpAuditActionsTests
{
    private static readonly string[] Tools =
    [
        "mcp.whoami", "mcp.listModules", "mcp.describeModule", "mcp.queryRecords", "mcp.getRecord", "mcp.getRecordHistory",
        "mcp.listReports", "mcp.runReport", "mcp.listMyTasks", "mcp.getTask", "mcp.listApprovalTasks", "mcp.getRecordApproval",
        "mcp.listNotifications",
        // mcp3a 設計讀取
        "mcp.listDesignModules", "mcp.describeModuleDesign", "mcp.describeReport", "mcp.listGroups", "mcp.listApps",
        // mcp3c 整份定義的預覽（唯讀）
        "mcp.previewModuleDefinition",
    ];

    private static readonly string[] WriteTools =
    [
        "mcp.createRecord", "mcp.updateRecord", "mcp.createTask", "mcp.updateTask", "mcp.addTaskComment", "mcp.submitApproval",
        "mcp.withdrawApproval", "mcp.markNotificationsRead",
        // mcp3b 逐項設計寫入
        "mcp.updateModule", "mcp.addBlock", "mcp.updateBlock", "mcp.addField", "mcp.updateField", "mcp.setFieldStatus", "mcp.reorderFields",
        "mcp.addOption", "mcp.updateOption", "mcp.saveRules", "mcp.saveView", "mcp.saveReport",
        // mcp3c 整份定義建立
        "mcp.createModulesFromDefinition",
    ];

    /// <summary>
    /// mcp2b：出廠高風險工具，登記級別 HighRisk（實際級別由執行器依政策 mcp.highRiskTools 覆寫）；mcp3d：刪欄位、刪模組在地板，一律高風險。
    /// </summary>
    private static readonly string[] HighRiskTools = ["mcp.deleteRecord", "mcp.approve", "mcp.reject", "mcp.deleteField", "mcp.deleteModule"];

    /// <summary>mcp4a：AI 服務連接器的同意、拒絕、換發（mcp4 設計 §9），一般寫入。</summary>
    private static readonly string[] OAuthCodes = ["mcp.oauth.approve", "mcp.oauth.deny", "mcp.oauth.exchange"];

    [Fact]
    public void McpGroup_HasFiftyCodes()
    {
        AuditActions.CodesOf(AuditActions.Mcp).Should().BeEquivalentTo(
            Tools.Concat(WriteTools).Concat(HighRiskTools).Concat(["mcp.access", "mcp.token.create", "mcp.token.revoke", "mcp.token.revokeAll", "mcp.unknownTool", .. OAuthCodes]));
    }

    [Fact]
    public void ToolCodes_AreRead_OthersWrite()
    {
        foreach (var code in Tools.Append(McpToolCatalog.UnknownToolAuditCode))
            AuditActions.Find(code)!.Risk.Should().Be(AuditRiskLevel.Read, code);
        foreach (var code in WriteTools.Concat(["mcp.access", "mcp.token.create", "mcp.token.revoke", "mcp.token.revokeAll", .. OAuthCodes]))
            AuditActions.Find(code)!.Risk.Should().Be(AuditRiskLevel.Write, code);
        foreach (var code in HighRiskTools)
            AuditActions.Find(code)!.Risk.Should().Be(AuditRiskLevel.HighRisk, code);
    }

    [Fact]
    public void EveryCatalogTool_HasRegisteredAuditCode() =>
        McpToolCatalog.Production.Should().OnlyContain(t => AuditActions.Find(t.AuditCode) != null && AuditActions.Find(t.AuditCode)!.Group == AuditActions.Mcp);

    [Theory]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    [InlineData("th")]
    [InlineData("vi")]
    public void WriteTools_LabelledInEveryBuiltinLocale(string locale)
    {
        var ui = JsonDocument.Parse(File.ReadAllText(Path.Combine(BuiltinServerTextTests.RepoRoot(), "shared", "i18n", locale, "ui.json"))).RootElement;
        var mcp = ui.GetProperty("audit").GetProperty("actions").GetProperty("mcp");
        foreach (var code in WriteTools.Concat(HighRiskTools))
            mcp.GetProperty(code["mcp.".Length..]).GetString().Should().NotBeNullOrWhiteSpace(code);
    }

    /// <summary>mcp4a：連接器授權的三個稽核動作在稽核頁的顯示名稱（四語）。</summary>
    [Theory]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    [InlineData("th")]
    [InlineData("vi")]
    public void OAuthCodes_LabelledInEveryBuiltinLocale(string locale)
    {
        var ui = JsonDocument.Parse(File.ReadAllText(Path.Combine(BuiltinServerTextTests.RepoRoot(), "shared", "i18n", locale, "ui.json"))).RootElement;
        var oauth = ui.GetProperty("audit").GetProperty("actions").GetProperty("mcp").GetProperty("oauth");
        foreach (var code in OAuthCodes)
            oauth.GetProperty(code["mcp.oauth.".Length..]).GetString().Should().NotBeNullOrWhiteSpace(code);
    }

    /// <summary>mcp3a：設計讀取工具在稽核頁的顯示名稱（四語，mcp3 設計 §10）。</summary>
    [Theory]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    [InlineData("th")]
    [InlineData("vi")]
    public void DesignReadTools_LabelledInEveryBuiltinLocale(string locale)
    {
        var ui = JsonDocument.Parse(File.ReadAllText(Path.Combine(BuiltinServerTextTests.RepoRoot(), "shared", "i18n", locale, "ui.json"))).RootElement;
        var mcp = ui.GetProperty("audit").GetProperty("actions").GetProperty("mcp");
        foreach (var code in McpToolCatalog.Production.Where(McpToolCatalog.IsDesignTool).Select(t => t.AuditCode))
            mcp.GetProperty(code["mcp.".Length..]).GetString().Should().NotBeNullOrWhiteSpace(code);
    }
}
