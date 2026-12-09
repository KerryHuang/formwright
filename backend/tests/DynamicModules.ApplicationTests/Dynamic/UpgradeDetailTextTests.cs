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

    /// <summary>左邊是產生端（驗證器實際用的訊息函式與常數），右邊是反推必須命中的訊息鍵。</summary>
    public static TheoryData<string, string[]> FlowMessages() => new()
    {
        { ApprovalMessages.EntryMismatch("A"), [MessageText.ApprovalEntryMismatch] },
        { ApprovalMessages.NoFlow("A"), [MessageText.ApprovalNoFlow] },
        { ApprovalMessages.DirectNeedsActive("A"), [MessageText.ApprovalDirectNeedsActive] },
        { ApprovalMessages.LockEntry("A", "B"), [MessageText.ApprovalLockEntry] },
        { ApprovalMessages.InitialLocked, [MessageText.ApprovalInitialLocked] },
        { ApprovalMessages.LockedMarkedEditable("A"), [MessageText.ApprovalLockedMarkedEditable] },
        { ApprovalMessages.RejectToInvalid("F", "A", "B"), [MessageText.ApprovalRejectToInvalid] },
        { ApprovalMessages.RejectToLocked("F"), [MessageText.ApprovalRejectToLocked] },
        { ApprovalMessages.EditableFromLocked("F"), [MessageText.ApprovalEditableFromLocked] },
        { ApprovalMessages.EditableInClosure("X", ApprovalMessages.ViaCondition, "F"), [MessageText.ApprovalViaCondition, MessageText.ApprovalEditableInClosure] },
        { ApprovalMessages.EditableInClosure("X", "「Y」 → 「Z」", "F"), [MessageText.ApprovalEditableInClosure] },
        { ApprovalMessages.EventPushes("e", "A"), [MessageText.ApprovalEventPushes] },
        { ApprovalMessages.StagesCount(3), [MessageText.ApprovalStagesCount] },
        { ApprovalMessages.StagesCount(3, true), [MessageText.ApprovalStagesCount, MessageText.ApprovalKeepOld] },
        { ApprovalMessages.DueHours(24), [MessageText.ApprovalDueHoursRange] },
        { ApprovalMessages.DueHours(24, true), [MessageText.ApprovalDueHoursRange, MessageText.ApprovalKeepOld] },
        { ApprovalMessages.UsersCountRef(5, true).Resolve(null), [MessageText.ApprovalUsersCount, MessageText.ApprovalKeepOld] },
        { ApprovalMessages.ManagerLevel(2), [MessageText.ApprovalManagerLevelRange] },
        { ApprovalMessages.PickRange(5, true), [MessageText.ApprovalPickRange, MessageText.ApprovalKeepOld] },
        { ApprovalMessages.UsersInvalid, [MessageText.ApprovalUsersInactive] },
        { ApprovalMessages.GroupsInvalid, [MessageText.ApprovalGroupsMissing] },
        { ApprovalMessages.CandidateGroupsInvalid, [MessageText.ApprovalCandidateGroupsMissing] },
        { ApprovalMessages.UserFieldInvalid, [MessageText.ApprovalUserFieldMissing] },
        { ApprovalMessages.UserFieldWithoutCandidates, [MessageText.ApprovalUserFieldNeedsCandidates] },
        { ApprovalMessages.OnEmptySkipUnmatched, [MessageText.ApprovalSkipUnmatched] },
        { ApprovalMessages.EditableFieldInvalid, [MessageText.ApprovalEditableFieldNotAllowed] },
        { ApprovalMessages.EditableFieldHidden, [MessageText.ApprovalEditableFieldRestricted] },
        { ApprovalMessages.TemplateFieldInvalid, [MessageText.ApprovalTemplateFieldMissing] },
        { ApprovalMessages.Graph("approvalNodesTooMany", 3), [MessageText.ApprovalApprovalNodesRange] },
        { ApprovalMessages.Graph("branchesTooMany", 3, 2), [MessageText.ApprovalBranchLimit] },
        { ApprovalMessages.NotifyRecipientsCount(20), [MessageText.ApprovalNotifyRecipientsRange] },
        { MessageText.Get(null, MessageText.ApprovalTemplateLengthLimit, 500), [MessageText.ApprovalTemplateLengthLimit] },
        { WorkflowMessages.States(20), [MessageText.WorkflowStatesInvalid] },
        { WorkflowMessages.Transitions, [MessageText.WorkflowTransitionsInvalid] },
        { WorkflowMessages.ModuleKind, [MessageText.WorkflowModuleKind] },
        { WorkflowMessages.StatusField, [MessageText.WorkflowStatusField] },
        { WorkflowMessages.StatusFieldReadOnly, [MessageText.WorkflowStatusFieldReadOnly] },
        { WorkflowMessages.InitialNotListed, [MessageText.WorkflowInitialNotListed] },
        { WorkflowMessages.NoMatchInvalid, [MessageText.WorkflowNoMatchInvalid] },
    };

    /// <summary>記下反推時向訊息表要了哪些鍵。</summary>
    private sealed class Recording : IMessageCatalog
    {
        public List<string> Asked { get; } = [];
        public string Get(LocaleContext lc, string key, params object[] args)
        {
            // 判斷「請求語系是不是繁中」的探測帶單一空字串參數，不算命中
            if (args is not [""] && key != MessageText.UpgradeDetailSeparator) Asked.Add(key);
            return Catalog.Get(lc, key, args);
        }
        public I18nText AsI18n(string key, params object[] args) => Catalog.AsI18n(key, args);
    }

    [Theory]
    [MemberData(nameof(FlowMessages))]
    public void KnownFlowMessage_HitsItsKey(string zh, string[] keys)
    {
        var catalog = new Recording();
        var errors = new Dictionary<string, string[]> { ["k"] = [zh] };

        var en = UpgradeDetailText.Flow(catalog, En, errors, errors);

        catalog.Asked.Should().Equal(keys);
        en.Any(c => c is >= '　' and <= '鿿').Should().BeFalse(en);
        Flow(Zh, zh).Should().Be(zh);
    }

    [Theory]
    [InlineData("關卡必須有 1 到 很多 關")]
    [InlineData("狀態「A」需要簽核，但「B」還沒有任何簽核流程」需要簽核，但還沒有任何簽核流程")]
    public void DriftedFlowMessage_FallsBackToTheGenericSentence(string zh) =>
        Flow(En, zh, "k").Should().Be("The flow definition did not pass validation (at k)");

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

    /// <summary>
    /// 產生端改過字（或訊息表沒跟上）時要退回通用句：短範本「itemConflict: 欄位 {0}」不能把整段中文當欄位名稱吞進譯文。
    /// 各分支實際產生的原因由 WebAPITests 的 IntegrationReasonKeyTests 驅動調和器驗證。
    /// </summary>
    [Theory]
    [InlineData("itemConflict: 欄位 a.b 的型別或參照目標被改過；請還原成宣告的設定（保留原欄位）後重試", "itemConflict")]
    [InlineData("itemConflict: 事件 e 的定義被改過了", "itemConflict")]
    [InlineData("itemMissing: 檢查 c 不見了；請重建", "itemMissing")]
    [InlineData("unbound: 找不到整合宣告", "unbound")]
    public void UnmatchedIntegrationReason_FallsBackToTheGenericSentence(string zh, string code)
    {
        UpgradeDetailText.Integration(Catalog, En, zh)
            .Should().Be($"The integration cannot be updated to the new version ({code}); see the integrations tab for the reason");
        UpgradeDetailText.Integration(Catalog, Zh, zh).Should().Be(zh);
    }
}
