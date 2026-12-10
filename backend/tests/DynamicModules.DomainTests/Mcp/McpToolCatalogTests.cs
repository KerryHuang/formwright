using DynamicModules.Domain.Mcp;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Mcp;

public class McpToolCatalogTests
{
    [Fact]
    public void Production_FortyFiveTools_IncludingWhoami() =>
        McpToolCatalog.Production.Select(t => t.Name).Should().BeEquivalentTo(
            "whoami", "list_modules", "describe_module", "query_records", "get_record", "get_record_history",
            "list_reports", "run_report", "list_my_tasks", "get_task", "list_approval_tasks", "get_record_approval",
            "list_notifications", "mark_notifications_read",
            "list_design_modules", "describe_module_design", "describe_report", "list_groups", "list_apps",
            "create_record", "update_record", "create_task", "update_task", "add_task_comment", "submit_approval", "withdraw_approval",
            "delete_record", "approve", "reject",
            "update_module", "add_block", "update_block", "add_field", "update_field", "set_field_status", "reorder_fields",
            "add_option", "update_option", "save_rules", "save_view", "save_report",
            "preview_module_definition", "create_modules_from_definition",
            "delete_field", "delete_module");

    [Fact]
    public void Names_UniqueSnakeCase()
    {
        var names = McpToolCatalog.Production.Select(t => t.Name).ToList();
        names.Should().OnlyHaveUniqueItems();
        names.Should().OnlyContain(n => System.Text.RegularExpressions.Regex.IsMatch(n, "^[a-z]+(_[a-z]+)*$"));
    }

    [Fact]
    public void AuditCodes_UniqueCamelCase()
    {
        var codes = McpToolCatalog.Production.Select(t => t.AuditCode).Append(McpToolCatalog.UnknownToolAuditCode).ToList();
        codes.Should().OnlyHaveUniqueItems();
        codes.Should().OnlyContain(c => System.Text.RegularExpressions.Regex.IsMatch(c, @"^[a-z][A-Za-z]*(\.[a-z][A-Za-z]*)+$"));
        codes.Should().OnlyContain(c => c.StartsWith("mcp."));
    }

    [Fact]
    public void Scopes_ReadToolsBusinessOrDesignRead_WriteToolsBusinessOrDesignWrite()
    {
        McpToolCatalog.Find("whoami")!.Scope.Should().BeNull();
        var read = McpToolCatalog.Production.Where(t => t.Risk == McpRisk.Read).ToList();
        var write = McpToolCatalog.Production.Where(t => t.Risk != McpRisk.Read).ToList();
        (read.Count, write.Count).Should().Be((19, 26));
        // mcp3a：設計讀取的五個工具範圍是 design.read；mcp3c 的整份定義預覽唯讀但範圍是 design.write（§6.2）；其餘唯讀工具是 business.read
        string[] design = ["list_design_modules", "describe_module_design", "describe_report", "list_groups", "list_apps"];
        read.Where(t => design.Contains(t.Name)).Should().HaveCount(5).And.OnlyContain(t => t.Scope == McpScopes.DesignRead && McpToolCatalog.IsDesignTool(t));
        var preview = McpToolCatalog.Find("preview_module_definition")!;
        (preview.Risk, preview.Scope, McpToolCatalog.IsDesignTool(preview)).Should().Be((McpRisk.Read, McpScopes.DesignWrite, true));
        read.Where(t => t.Name != "whoami" && t != preview && !design.Contains(t.Name))
            .Should().OnlyContain(t => t.Scope == McpScopes.BusinessRead && !McpToolCatalog.IsDesignTool(t));
        // mcp3b 12 個逐項設計寫入、mcp3c 整份定義建立是 design.write、一般寫入、受設計器工具開關管；
        // mcp3d 刪欄位、刪模組也是 design.write，但是地板（一律高風險）；其餘寫入是 business.write
        var designWrite = write.Where(t => t.Scope == McpScopes.DesignWrite).ToList();
        designWrite.Should().HaveCount(15).And.OnlyContain(t => McpToolCatalog.IsDesignTool(t));
        designWrite.Where(t => t.Risk == McpRisk.Write).Should().HaveCount(13);
        write.Except(designWrite).Should().OnlyContain(t => t.Scope == McpScopes.BusinessWrite && !McpToolCatalog.IsDesignTool(t));
        // mcp2b：刪除記錄與簽核出廠高風險；mcp3d：刪欄位、刪模組在地板（C7），其餘一般寫入
        write.Where(t => t.Risk == McpRisk.HighRisk).Select(t => t.Name).Should().BeEquivalentTo("delete_record", "approve", "reject", "delete_field", "delete_module");
        McpToolCatalog.Production.Where(t => t.HighRiskFloor).Select(t => (t.Name, t.Scope, t.Risk, t.LoopTargetArg))
            .Should().Equal(("delete_field", McpScopes.DesignWrite, McpRisk.HighRisk, (string?)null), ("delete_module", McpScopes.DesignWrite, McpRisk.HighRisk, (string?)null));
        McpToolCatalog.HighRiskFloor.Should().Equal("delete_field", "delete_module");
        // 迴圈偵測（mcp3 設計 §7.6）：記錄類照舊；設計物件只偵測修改類，新增類不偵測
        McpToolCatalog.Production.Where(t => t.LoopTargetArg != null).Select(t => (t.Name, t.LoopTargetArg, t.LoopTargetKind))
            .Should().BeEquivalentTo([
                ("update_record", "recordId", "record"), ("submit_approval", "recordId", "record"),
                ("update_module", "moduleKey", "module"), ("update_block", "blockId", "block"), ("update_field", "fieldId", "field"),
                ("set_field_status", "fieldId", "field"), ("reorder_fields", "blockId", "block"), ("update_option", "optionId", "option"),
                ("save_rules", "moduleKey", "rule"), ("save_view", "viewId", "view"), ("save_report", "reportId", "report"),
            ]);
        McpLoopTargets.IsKeyed("module").Should().BeTrue();
        McpLoopTargets.IsKeyed("rule").Should().BeTrue();
        McpLoopTargets.IsKeyed("field").Should().BeFalse();
        McpLoopTargets.IsKeyed("record").Should().BeFalse();
    }

    [Fact]
    public void Find_UnknownIsNull_CaseSensitive()
    {
        McpToolCatalog.Find("nope").Should().BeNull();
        McpToolCatalog.Find("WHOAMI").Should().BeNull();
        McpToolCatalog.Find("query_records")!.AuditCode.Should().Be("mcp.queryRecords");
    }
}
