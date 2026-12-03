using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 變更狀態的結構規則（s2f 設計 §4.1，驗收 T-F1）：設計器存檔與套件驗證共用 <see cref="WorkflowSaveValidator.AmendingRuleErrors"/>。
/// 狀態 Id：1 草稿（起始）、2 已確認、3 變更中、4 已取消（唯讀、取消類）、5 第二個變更狀態。
/// </summary>
public class WorkflowAmendingRuleTests
{
    private const long Draft = 1, Confirmed = 2, Changing = 3, Cancelled = 4, Changing2 = 5;

    private static readonly AmendingFlag Flag = new(true);

    private static WorkflowState S(long id, bool editable = false, bool readOnly = false, bool cancelled = false, bool locks = false, bool amending = false) =>
        new(id, readOnly, editable, cancelled, locks, amending ? Flag : null);

    private static WorkflowTransition T(long from, long to, AutoTransitionRule? auto = null) => new(from, to, [], null, auto);

    private static List<WorkflowState> States(WorkflowState changing) =>
        [S(Draft), S(Confirmed), changing, S(Cancelled, readOnly: true, cancelled: true)];

    private static readonly List<WorkflowTransition> ValidTransitions =
        [T(Draft, Confirmed), T(Confirmed, Changing), T(Changing, Confirmed), T(Changing, Cancelled)];

    private static List<(string, long)> Errors(List<WorkflowState> states, List<WorkflowTransition> transitions, long initial = Draft) =>
        WorkflowSaveValidator.AmendingRuleErrors(states, transitions, initial);

    [Fact]
    public void ValidAmending_NoErrors() =>
        Errors(States(S(Changing, editable: true, amending: true)), ValidTransitions).Should().BeEmpty();

    [Fact]
    public void NotEditable_Rejected() =>
        Errors(States(S(Changing, amending: true)), ValidTransitions)
            .Should().Contain((MessageText.WorkflowAmendingNotEditable, Changing));

    [Fact]
    public void Initial_Rejected() =>
        Errors(States(S(Changing, editable: true, amending: true)), [.. ValidTransitions, T(Changing, Draft)], initial: Changing)
            .Should().Contain((MessageText.WorkflowAmendingInitial, Changing));

    [Fact]
    public void ReadOnly_Rejected() =>
        Errors(States(S(Changing, editable: true, readOnly: true, amending: true)), ValidTransitions)
            .Should().Contain((MessageText.WorkflowAmendingFlagConflict, Changing));

    [Fact]
    public void LocksDownstream_Rejected() =>
        Errors(States(S(Changing, editable: true, locks: true, amending: true)), ValidTransitions)
            .Should().Contain((MessageText.WorkflowAmendingFlagConflict, Changing));

    private static readonly AutoTransitionRule Auto = new(99, AutoTransitionRule.All, 98, AutoTransitionRule.Gte, CompareValue: 1);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void InAutoTransition_Rejected(int which)
    {
        var auto = which == 0 ? T(Changing, Draft, Auto) : T(Draft, Changing, Auto);
        Errors(States(S(Changing, editable: true, amending: true)), [.. ValidTransitions, auto])
            .Should().Contain((MessageText.WorkflowAmendingAuto, Changing));
    }

    [Fact]
    public void NoEntry_Rejected() =>
        Errors(States(S(Changing, editable: true, amending: true)), [T(Draft, Confirmed), T(Changing, Confirmed)])
            .Should().Contain((MessageText.WorkflowAmendingNoEntry, Changing));

    [Fact]
    public void NoExit_Rejected_OnlyCancelledExitDoesNotCount() =>
        Errors(States(S(Changing, editable: true, amending: true)), [T(Draft, Confirmed), T(Confirmed, Changing), T(Changing, Cancelled)])
            .Should().Contain((MessageText.WorkflowAmendingNoExit, Changing));

    [Fact]
    public void TwoAmendingStates_Independent()
    {
        var states = States(S(Changing, editable: true, amending: true));
        states.Add(S(Changing2, editable: true, amending: true));
        Errors(states, [.. ValidTransitions, T(Confirmed, Changing2), T(Changing2, Confirmed)]).Should().BeEmpty();
    }

    [Fact]
    public void EntryFromAmendingState_DoesNotCount()
    {
        var states = States(S(Changing, editable: true, amending: true));
        states.Add(S(Changing2, editable: true, amending: true));
        Errors(states, [.. ValidTransitions, T(Changing, Changing2), T(Changing2, Confirmed)])
            .Should().Equal((MessageText.WorkflowAmendingNoEntry, Changing2));
    }
}
