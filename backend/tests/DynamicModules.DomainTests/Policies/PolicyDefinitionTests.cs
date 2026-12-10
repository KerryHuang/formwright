using DynamicModules.Domain.Policies;
using FluentAssertions;
using Xunit;

namespace DynamicModules.DomainTests.Policies;

public class PolicyDefinitionTests
{
    private static PolicyDefinition Int() => new("t.int", "task", PolicyKind.Integer, PolicyScope.Module, "20", 1, 100);
    private static PolicyDefinition Bool() => new("t.bool", "task", PolicyKind.Boolean, PolicyScope.Module, "true");
    private static PolicyDefinition Choice() => new("t.choice", "locale", PolicyKind.Choice, PolicyScope.System, "monday", Options: ["monday", "sunday"]);
    private static PolicyDefinition Roles() => new("t.roles", "task", PolicyKind.RoleSet, PolicyScope.Module, "assignee,creator", Options: ["assignee", "creator"]);
    private static PolicyDefinition Exts() => new("t.ext", "attachment", PolicyKind.CodeList, PolicyScope.System, "pdf", 1, 40);

    private static string FortyOne() => string.Join(",", Enumerable.Range(1, 41).Select(i => $"e{i}"));

    [Theory]
    [InlineData("20", "20")]
    [InlineData("1", "1")]
    [InlineData("100", "100")]
    [InlineData("0", null)]
    [InlineData("101", null)]
    [InlineData("abc", null)]
    [InlineData("2.5", null)]
    [InlineData("+5", null)]
    [InlineData(" 5", null)]
    [InlineData(null, null)]
    public void Integer_Normalize(string? raw, string? expected) => Int().Normalize(raw).Should().Be(expected);

    [Theory]
    [InlineData("true", "true")]
    [InlineData("TRUE", "true")]
    [InlineData("False", "false")]
    [InlineData("no", null)]
    [InlineData(null, null)]
    public void Boolean_Normalize(string? raw, string? expected) => Bool().Normalize(raw).Should().Be(expected);

    [Theory]
    [InlineData("monday", "monday")]
    [InlineData("sunday", "sunday")]
    [InlineData("Monday", null)]
    [InlineData("", null)]
    public void Choice_Normalize(string? raw, string? expected) => Choice().Normalize(raw).Should().Be(expected);

    [Theory]
    [InlineData("creator,assignee", "assignee,creator")]
    [InlineData("", "")]
    [InlineData("creator,creator", "creator")]
    [InlineData("owner", null)]
    [InlineData(null, null)]
    public void RoleSet_Normalize(string? raw, string? expected) => Roles().Normalize(raw).Should().Be(expected);

    /// <summary>HostList（mcp4 設計 §8.1、T-12）：小寫、去空白、去重保留首次順序；不收 IP、萬用字元、scheme、埠、單段名稱；項數 0 到 20。</summary>
    [Theory]
    [InlineData("Claude.AI, chatgpt.com ,claude.ai", "claude.ai,chatgpt.com")]
    [InlineData("", "")]
    [InlineData("a-b.example.test", "a-b.example.test")]
    [InlineData("localhost", null)]
    [InlineData("203.0.113.7", null)]
    [InlineData("*.claude.ai", null)]
    [InlineData("https://claude.ai", null)]
    [InlineData("claude.ai:443", null)]
    [InlineData("claude.ai/path", null)]
    [InlineData("claude..ai", null)]
    [InlineData("claude_ai.com", null)]
    [InlineData(null, null)]
    public void HostList_Normalize(string? raw, string? expected) => PolicyCatalog.McpOAuthAllowedHosts.Normalize(raw).Should().Be(expected);

    [Fact]
    public void HostList_ItemLengthAndCount()
    {
        var def = PolicyCatalog.McpOAuthAllowedHosts;
        var label = new string('a', 63);
        var host253 = string.Join(".", label, label, label, new string('b', 61));
        host253.Length.Should().Be(253);
        def.Normalize(host253).Should().Be(host253);
        def.Normalize(host253 + "c").Should().BeNull();
        def.Normalize(string.Join(",", Enumerable.Range(1, 20).Select(i => $"h{i}.example.test"))).Should().NotBeNull();
        def.Normalize(string.Join(",", Enumerable.Range(1, 21).Select(i => $"h{i}.example.test"))).Should().BeNull();
        // 部署設定檔用的 Clamp 對 HostList 等於 Normalize（壞值不截短放行）
        def.Clamp("claude.ai,*.x.test").Should().BeNull();
    }

    [Fact]
    public void Normalize_UsesGivenOptions()
    {
        // 語系類政策的選項由 Application 的 PolicyOptionSource 提供（計畫判斷 22；i4a 換成已安裝語系）
        PolicyCatalog.LocaleDefault.Normalize("ja", ["zh-TW", "ja"]).Should().Be("ja");
        PolicyCatalog.LocaleDefault.Normalize("ja").Should().BeNull();
        PolicyCatalog.LocaleEnabled.Normalize("ja,zh-TW", ["zh-TW", "ja"]).Should().Be("zh-TW,ja");
        PolicyCatalog.LocaleEnabled.Normalize("ja,zh-TW").Should().BeNull();
    }

    [Theory]
    [InlineData(".PDF, png,pdf", "pdf,png")]
    [InlineData("", null)]
    [InlineData("p-d", null)]
    [InlineData(null, null)]
    public void CodeList_Normalize(string? raw, string? expected) => Exts().Normalize(raw).Should().Be(expected);

    [Fact]
    public void CodeList_OverMax_Rejected() => Exts().Normalize(FortyOne()).Should().BeNull();

    [Theory]
    [InlineData("0", "1")]
    [InlineData("999", "100")]
    [InlineData("50", "50")]
    [InlineData("x", null)]
    public void Integer_Clamp(string? raw, string? expected) => Int().Clamp(raw).Should().Be(expected);

    [Fact]
    public void CodeList_Clamp_DropsBadItems_AndTruncates()
    {
        Exts().Clamp("pdf,bad-ext").Should().Be("pdf");
        Exts().Clamp("bad-ext").Should().BeNull();
        Exts().Clamp(FortyOne()).Should().Be(string.Join(",", Enumerable.Range(1, 40).Select(i => $"e{i}")));
    }

    [Theory]
    [InlineData("pdf,exe")]
    [InlineData("HTML")]
    [InlineData(".svg,png")]
    public void Normalize_ForbiddenExtension_Rejected(string raw)
    {
        PolicyCatalog.AttachmentAllowedExtensions.Normalize(raw).Should().BeNull();
        PolicyCatalog.AttachmentAllowedExtensions.ForbiddenIn(raw).Should().NotBeEmpty();
    }

    [Fact]
    public void Clamp_ForbiddenExtension_Dropped()
    {
        // 部署設定檔：黑名單項目丟掉；Clamp 本身不記 log，Warning 由 PolicyEnvironmentDefaults.Build 記（見 Clamp_ConfigForbiddenExtension_DroppedWithWarning）
        PolicyCatalog.AttachmentAllowedExtensions.Clamp("pdf,exe,.SVG,png").Should().Be("pdf,png");
        PolicyCatalog.AttachmentAllowedExtensions.Clamp("exe,html").Should().BeNull();
    }

    [Fact]
    public void Forbidden_ListIsNotInFactory_AndMatchesLowercaseItems()
    {
        var forbidden = PolicyCatalog.AttachmentAllowedExtensions.Forbidden!;
        forbidden.Should().Contain(["html", "svg", "exe", "js", "sh", "php"]);
        PolicyCatalog.AttachmentAllowedExtensions.Factory.Split(',').Should().NotIntersectWith(forbidden);
        PolicyCatalog.AttachmentAllowedExtensions.IsForbidden("EXE").Should().BeTrue();
        PolicyCatalog.AttachmentAllowedExtensions.IsForbidden("pdf").Should().BeFalse();
    }

    [Fact]
    public void Clamp_OtherKinds_SameAsNormalize()
    {
        Bool().Clamp("TRUE").Should().Be("true");
        Roles().Clamp("owner").Should().BeNull();
    }

    [Fact]
    public void ApprovalPolicies_FactoryEqualsLegacyConstants()
    {
        new[]
        {
            PolicyCatalog.ApprovalMaxStages.Factory, PolicyCatalog.ApprovalMaxApprovers.Factory, PolicyCatalog.ApprovalMaxDueHours.Factory,
            PolicyCatalog.ApprovalMaxCommentLength.Factory, PolicyCatalog.ApprovalMaxManagerLevel.Factory,
            PolicyCatalog.ApprovalAllowSelfApproval.Factory, PolicyCatalog.ApprovalAdminBypassTransitionGroups.Factory
        }.Should().Equal("10", "20", "8760", "1000", "5", "false", "true");
        PolicyCatalog.ApprovalMaxStages.Max.Should().Be(20);
        PolicyCatalog.ApprovalMaxDueHours.Max.Should().Be(8760);
        PolicyCatalog.ApprovalAllowSelfApproval.Scope.Should().Be(PolicyScope.Module);
        PolicyCatalog.ApprovalAdminBypassTransitionGroups.Scope.Should().Be(PolicyScope.System);
        PolicyCatalog.ApprovalMaxCommentLength.Scope.Should().Be(PolicyScope.System);
    }

    [Fact]
    public void ApprovalMaxCommentLength_Above1000_Invalid()
    {
        PolicyCatalog.ApprovalMaxCommentLength.Normalize("1001").Should().BeNull();
        PolicyCatalog.ApprovalMaxCommentLength.Normalize("1000").Should().Be("1000");
    }

    [Fact]
    public void ApprovalMaxManagerLevel_IsModuleScope_Max10()
    {
        PolicyCatalog.ApprovalMaxManagerLevel.Scope.Should().Be(PolicyScope.Module);
        PolicyCatalog.ApprovalMaxManagerLevel.Max.Should().Be(10);
        PolicyCatalog.ApprovalMaxManagerLevel.Normalize("10").Should().Be("10");
        PolicyCatalog.ApprovalMaxManagerLevel.Normalize("11").Should().BeNull();
    }

    [Fact]
    public void ApprovalAddSignLimits_FactoryRangeAndScope()
    {
        // 設計 §7.6：一到五位、至多 5 個加簽關卡（A32）；技術上限 20
        foreach (var d in new[] { PolicyCatalog.ApprovalMaxAddSignUsers, PolicyCatalog.ApprovalMaxAddSignStages })
        {
            d.Factory.Should().Be("5");
            d.Scope.Should().Be(PolicyScope.Module);
            d.Max.Should().Be(20);
            d.Unit.Should().Be("count");
            d.Normalize("20").Should().Be("20");
            d.Normalize("21").Should().BeNull();
            d.Normalize("0").Should().BeNull();
            PolicyCatalog.All.Should().Contain(d);
        }
    }

    [Fact]
    public void ApprovalOverdueReminderHours_FactoryRangeAndScope()
    {
        // 設計 §12 的「超過 24 小時」（A36）；技術上限 720 小時
        var d = PolicyCatalog.ApprovalOverdueReminderHours;
        d.Code.Should().Be("approval.overdueReminderHours");
        d.Factory.Should().Be("24");
        d.Scope.Should().Be(PolicyScope.Module);
        d.Unit.Should().Be("hours");
        d.Normalize("720").Should().Be("720");
        d.Normalize("721").Should().BeNull();
        d.Normalize("0").Should().BeNull();
        PolicyCatalog.All.Should().Contain(d);
    }

    [Fact]
    public void ApprovalMaxBranches_FactoryRangeAndScope()
    {
        // 流程圖設計 §15 的「每個分支節點的分支數」（A37）；技術範圍 2 到 10
        var d = PolicyCatalog.ApprovalMaxBranches;
        d.Code.Should().Be("approval.maxBranches");
        d.Factory.Should().Be("5");
        d.Scope.Should().Be(PolicyScope.Module);
        d.Unit.Should().Be("count");
        (d.Min, d.Max).Should().Be((2, 10));
        d.Normalize("2").Should().Be("2");
        d.Normalize("10").Should().Be("10");
        d.Normalize("1").Should().BeNull();
        d.Normalize("11").Should().BeNull();
        PolicyCatalog.All.Should().Contain(d);
    }

    [Fact]
    public void ApprovalMaxApprovers_TechnicalMax50()
    {
        PolicyCatalog.ApprovalMaxApprovers.Scope.Should().Be(PolicyScope.Module);
        PolicyCatalog.ApprovalMaxApprovers.Max.Should().Be(50);
        PolicyCatalog.ApprovalMaxApprovers.Normalize("51").Should().BeNull();
    }

    private static PolicyDefinition Recips() => PolicyCatalog.ApprovalAlertRecipients;

    [Fact]
    public void Recipients_Normalize_DedupesKeepsOrder() =>
        Recips().Normalize("user:fin1,admins,user:fin1").Should().Be("user:fin1,admins");

    [Theory]
    [InlineData("group:abc")]
    [InlineData("group:0")]
    [InlineData("user:A B")]
    [InlineData("user:x")]
    [InlineData("role:x")]
    [InlineData("")]
    public void Recipients_Normalize_RejectsBadSyntax(string raw) => Recips().Normalize(raw).Should().BeNull();

    [Fact]
    public void Recipients_Normalize_Over20_Null()
    {
        var twentyOne = string.Join(",", Enumerable.Range(1, 21).Select(i => $"group:{i}"));
        var twenty = string.Join(",", Enumerable.Range(1, 20).Select(i => $"group:{i}"));
        Recips().Normalize(twentyOne).Should().BeNull();
        Recips().Normalize(twenty).Should().Be(twenty);
    }

    [Fact]
    public void RecipientItems_SplitsExactly()
    {
        var items = PolicyDefinition.RecipientItems("group:12,admins");
        items.Should().Equal("group:12", "admins");
        items.Should().NotContain("group:1");
    }

    [Fact]
    public void Recipients_Catalog_FactoryAdmins_ScopesAsRegistered()
    {
        PolicyCatalog.ApprovalDefaultFallbackApprovers.Factory.Should().Be("admins");
        PolicyCatalog.ApprovalDefaultFallbackApprovers.Scope.Should().Be(PolicyScope.Module);
        PolicyCatalog.ApprovalAlertRecipients.Factory.Should().Be("admins");
        PolicyCatalog.ApprovalAlertRecipients.Scope.Should().Be(PolicyScope.System);
    }

    [Fact]
    public void Recipients_DynamicItem_OnlyWhereRegistered()
    {
        // ruleEditor 只在客戶設定類事件的收件人政策可用（維運設計 §17.2.5），大小寫照登記
        PolicyCatalog.OpsConfigIssueRecipients.Normalize("ruleEditor, admins,ruleEditor").Should().Be("ruleEditor,admins");
        PolicyCatalog.OpsConfigIssueRecipients.Factory.Should().Be("ruleEditor,admins");
        PolicyCatalog.OpsConfigIssueRecipients.Normalize("ruleeditor").Should().BeNull();
        PolicyCatalog.OpsAlertRecipients.Normalize("ruleEditor").Should().BeNull();
        Recips().Normalize("ruleEditor").Should().BeNull();
    }

    [Fact]
    public void SettingKey_HasPolicyPrefix() => Int().SettingKey.Should().Be("policy.t.int");

    [Theory]
    [InlineData(PolicyModuleTarget.Main, false, true)]
    [InlineData(PolicyModuleTarget.Main, true, false)]
    [InlineData(PolicyModuleTarget.Detail, false, false)]
    [InlineData(PolicyModuleTarget.Detail, true, true)]
    [InlineData(PolicyModuleTarget.Any, false, true)]
    [InlineData(PolicyModuleTarget.Any, true, true)]
    public void AppliesTo(PolicyModuleTarget target, bool isDetail, bool expected) =>
        (Int() with { Target = target }).AppliesTo(isDetail).Should().Be(expected);

    [Fact]
    public void Target_DefaultsToMain() => Int().Target.Should().Be(PolicyModuleTarget.Main);

    [Theory]
    [InlineData("+08:00", "+08:00")]
    [InlineData("-03:30", "-03:30")]
    [InlineData("+8:00", null)]
    [InlineData("+08:15", null)]
    [InlineData("UTC+8", null)]
    [InlineData(null, null)]
    public void UtcOffset_Normalize(string? raw, string? expected) =>
        PolicyCatalog.LocaleTimeZone.Normalize(raw).Should().Be(expected);

    [Fact]
    public void UtcOffset_Convert()
    {
        PolicyCatalog.UtcOffsetOf("+05:45").Should().Be(new TimeSpan(5, 45, 0));
        PolicyCatalog.UtcOffsetOf("-03:30").Should().Be(-new TimeSpan(3, 30, 0));
        PolicyCatalog.FormatUtcOffset(TimeSpan.Zero).Should().Be("+00:00");
        PolicyCatalog.FactoryBusinessOffset.Should().Be(TimeSpan.FromHours(8));
        PolicyCatalog.UtcOffsets.Should().HaveCount(38).And.OnlyHaveUniqueItems();
        foreach (var o in PolicyCatalog.UtcOffsets)
            PolicyCatalog.FormatUtcOffset(PolicyCatalog.UtcOffsetOf(o)).Should().Be(o);
    }
}
