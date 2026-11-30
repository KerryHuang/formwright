using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#100：預覽原因的 detail 照請求語系；驗證器與調和器的繁中字面值都對得回字串表。</summary>
public class UpgradeDetailTextTests
{
    private static readonly IMessageCatalog Catalog = BuiltinMessageCatalog.Instance;
    private static readonly LocaleContext En = new("en-US", ["zh-TW"]);
    private static readonly LocaleContext Zh = new("zh-TW", ["zh-TW"]);

    private static string Flow(LocaleContext lc, string message, string key = "k")
    {
        var errors = new Dictionary<string, string[]> { [key] = [message] };
        return UpgradeDetailText.Flow(Catalog, lc, errors, errors);
    }

    public static TheoryData<string> FlowMessages() =>
    [
        ApprovalMessages.EntryMismatch("A"), ApprovalMessages.NoFlow("A"), ApprovalMessages.DirectNeedsActive("A"),
        ApprovalMessages.LockEntry("A", "B"), ApprovalMessages.InitialLocked, ApprovalMessages.LockedMarkedEditable("A"),
        ApprovalMessages.RejectToInvalid("F", "A", "B"), ApprovalMessages.RejectToLocked("F"), ApprovalMessages.EditableFromLocked("F"),
        ApprovalMessages.EditableInClosure("X", ApprovalMessages.ViaCondition, "F"), ApprovalMessages.EditableInClosure("X", "「Y」 → 「Z」", "F"),
        ApprovalMessages.EventPushes("e", "A"), ApprovalMessages.StagesCount(3), ApprovalMessages.StagesCount(3, true),
        ApprovalMessages.DueHours(24), ApprovalMessages.DueHours(24, true), ApprovalMessages.UsersCount(5, true), ApprovalMessages.ManagerLevel(2),
        ApprovalMessages.PickRange(5, true), ApprovalMessages.UsersInvalid, ApprovalMessages.GroupsInvalid, ApprovalMessages.CandidateGroupsInvalid,
        ApprovalMessages.UserFieldInvalid, ApprovalMessages.UserFieldWithoutCandidates, ApprovalMessages.OnEmptySkipUnmatched,
        ApprovalMessages.EditableFieldInvalid, ApprovalMessages.EditableFieldHidden, ApprovalMessages.TemplateFieldInvalid,
        ApprovalMessages.PickCandidatesUnmatchedRemoved, ApprovalMessages.Graph("approvalNodesTooMany", 3), ApprovalMessages.Graph("branchesTooMany", 3, 2),
        ApprovalMessages.NotifyRecipientsCount(20), ApprovalMessages.TemplateTooLong(500), WorkflowMessages.States(20), WorkflowMessages.Transitions,
        WorkflowMessages.ModuleKind, WorkflowMessages.StatusField, WorkflowMessages.StatusFieldReadOnly, WorkflowMessages.InitialNotListed,
        WorkflowMessages.NoMatchInvalid,
    ];

    [Theory]
    [MemberData(nameof(FlowMessages))]
    public void KnownFlowMessage_IsTranslated(string zh)
    {
        var en = Flow(En, zh);
        en.Should().NotStartWith("The flow definition did not pass validation").And.NotBe(zh);
        en.Any(c => c is >= '　' and <= '鿿').Should().BeFalse(en);
        Flow(Zh, zh).Should().Be(zh);
    }

    [Fact]
    public void ArgumentsKeepTheirPlaces()
    {
        Flow(En, ApprovalMessages.RejectToInvalid("Send", "Review", "Draft"))
            .Should().Be("Flow \"Send\" returns to \"Draft\", but \"Review → Draft\" is not a defined transition without approval");
        Flow(En, ApprovalMessages.DueHours(24, true))
            .Should().Be("Overdue hours must be between 1 and 24; an existing flow can still be saved with its previous number");
    }

    [Fact]
    public void UnknownFlowMessage_FallsBackToTheErrorKey() =>
        Flow(En, "沒見過的訊息", "stages[0].mode").Should().Be("The flow definition did not pass validation (at stages[0].mode)");

    public static TheoryData<string, string> IntegrationReasons() => new()
    {
        { "itemConflict: 欄位 a.b", "Field a.b differs from the integration declaration" },
        { "itemConflict: 欄位 a.b 的型別或參照目標被改過；請還原成宣告的定義（保留原欄位）後重試",
            "Field a.b was changed; restore the declared definition (keep the original field) and retry" },
        { "itemConflict: 事件 e 的來源模組不同", "Event e has a different source module" },
        { "itemConflict: 轉換 c 的定義被改過；請還原成宣告的定義後重試", "Conversion c was changed; restore the declared definition and retry" },
        { "itemMissing: 檢查 c 不見了；確認要重建後請重試整合", "Check c is missing; retry the integration to rebuild it" },
        { "itemDisabled: 事件 e 被停用", "Event e is disabled" },
        { "codeConflict: 事件代碼 e 已被其他來源使用", "Event code e is already used by another source" },
        { "approval: 事件 e 會把狀態改成需簽核的狀態", "Event e would move the status into a state that requires approval" },
        { "unbound: 找不到整合宣告", "The integration cannot be updated to the new version (unbound); see the integrations tab for the reason" },
    };

    [Theory]
    [MemberData(nameof(IntegrationReasons))]
    public void IntegrationReason_IsTranslated(string zh, string en)
    {
        UpgradeDetailText.Integration(Catalog, En, zh).Should().Be(en);
        UpgradeDetailText.Integration(Catalog, Zh, zh).Should().Be(zh);
    }
}
