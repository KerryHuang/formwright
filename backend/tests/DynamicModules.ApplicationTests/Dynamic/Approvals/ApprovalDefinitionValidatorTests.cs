using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>流程定義的結構驗證：每條規則一個案例（設計 §4.3、§6.1、§9.2）。</summary>
public class ApprovalDefinitionValidatorTests : ApprovalTestBase
{
    private PurchaseRig _r = null!;

    private async Task<Dictionary<string, string[]>> Validate(ApprovalDefinition d)
    {
        _r ??= await BuildPurchase();
        var module = (await Svc<IModuleRepository>().GetByKeyAsync(_r.Module, includeChildren: true, CancellationToken.None))!;
        return await Svc<ApprovalDefinitionValidator>().ValidateAsync(module, module.Workflow!, d, null, CancellationToken.None).InZh();
    }

    /// <summary>正式碼缺必填文字時的訊息（RequiredTextGuard.MissingMessage），必填語系為套件範圍的繁中。</summary>
    private static string RequiredMissing(string subjectKey) =>
        DynamicModules.Application.Common.RequiredTextGuard.MissingMessage(DynamicModules.Application.Common.MessageRef.Of(subjectKey), DynamicModules.Application.Common.PackageTextScope.RequiredLocales).Resolve(null);

    private static string E(Dictionary<string, string[]> errors, string key)
    {
        errors.Should().ContainKey(key, string.Join("；", errors.Select(e => $"{e.Key}={e.Value[0]}")));
        return errors[key][0];
    }

    private ApprovalDefinition Valid(params ApprovalStageDef[] stages) =>
        Def(null, stages.Length > 0 ? stages : [Stage("mgr", Manager(1))]);

    [Fact]
    public async Task Valid_NoErrors()
    {
        await BuildRig();
        var d = Def(Cond(_r.Total, "gte", 100000),
            Stage("mgr", Manager(1), dueHours: 24),
            Stage("fin", Group(FinanceGroup), mode: ApprovalModes.All, editable: [_r.Memo, _r.DueDate]),
            Stage("ceo", Users("gm"), when: Cond(_r.Status, "eq", Opt(_r.Changing))),
            Stage("pick", new ApproverSource(ApprovalSources.InitiatorPick, CandidateGroupIds: [BoardGroup], Min: 1, Max: 2)),
            Stage("owner", new ApproverSource(ApprovalSources.UserField, FieldId: _r.Owner, CandidateGroupIds: [PurchaseLeadGroup]),
                onEmpty: ApprovalOnEmpty.Skip)) with { RejectTo = _r.Draft, FallbackApprovers = Group(BoardGroup) };

        (await Validate(d)).Should().BeEmpty();
    }

    private async Task BuildRig() => _r ??= await BuildPurchase();

    [Fact]
    public async Task InitiatorPick_RemoveUnmatchedCandidates_WhileEmpty_400()
    {
        // 開啟時候選群組全被略過的發起人自選：清掉標記後候選為空 = 任何啟用中的使用者都可被選，等於放寬簽核控制
        await BuildRig();
        var module = (await Svc<IModuleRepository>().GetByKeyAsync(_r.Module, includeChildren: true, CancellationToken.None))!;
        var flagged = new ApproverSource(ApprovalSources.InitiatorPick, CandidateGroupIds: [], Min: 1, Max: 1, CandidatesUnmatched: true);
        var previous = Valid(Stage("pick", flagged));
        Task<Dictionary<string, string[]>> Save(ApproverSource next) =>
            Svc<ApprovalDefinitionValidator>().ValidateAsync(module, module.Workflow!, Valid(Stage("pick", next)), previous, CancellationToken.None).InZh();

        E(await Save(flagged with { CandidatesUnmatched = false }), "stages[0].approvers").Should().Be(DynamicModules.Application.Common.MessageText.Get(null, DynamicModules.Application.Common.MessageText.ApprovalPickCandidatesStillRequired));
        (await Save(flagged)).Should().BeEmpty("標記還在，執行時交給備援");
        (await Save(flagged with { CandidatesUnmatched = false, CandidateGroupIds = [BoardGroup] })).Should().BeEmpty("先選了候選群組就能移除標記");
        // 沒有被略過過的發起人自選，候選留空仍是「不限」（設計 §6.3）
        var plain = new ApproverSource(ApprovalSources.InitiatorPick, CandidateGroupIds: [], Min: 1, Max: 1);
        (await Validate(Valid(Stage("pick", plain)))).Should().BeEmpty();
    }

    [Fact]
    public async Task InitiatorPick_RenameStageCode_DropsUnmatchedFlag_400()
    {
        // 票 #9（a5d 複審 N4）：改關卡代碼讓上一版同代碼比對不到，不能藉此一次清掉標記又留空候選
        await BuildRig();
        var module = (await Svc<IModuleRepository>().GetByKeyAsync(_r.Module, includeChildren: true, CancellationToken.None))!;
        var flagged = new ApproverSource(ApprovalSources.InitiatorPick, CandidateGroupIds: [], Min: 1, Max: 1, CandidatesUnmatched: true);
        var previous = Valid(Stage("pick", flagged));
        Task<Dictionary<string, string[]>> Save(params ApprovalStageDef[] stages) =>
            Svc<ApprovalDefinitionValidator>().ValidateAsync(module, module.Workflow!, Valid(stages), previous, CancellationToken.None).InZh();
        var cleared = flagged with { CandidatesUnmatched = false };

        E(await Save(Stage("pick2", cleared)), "stages[0].approvers").Should().Be(DynamicModules.Application.Common.MessageText.Get(null, DynamicModules.Application.Common.MessageText.ApprovalPickCandidatesStillRequired));
        (await Save(Stage("pick2", flagged))).Should().BeEmpty("改代碼但標記保留");
        (await Save(Stage("pick2", cleared with { CandidateGroupIds = [BoardGroup] }))).Should().BeEmpty("改代碼並先選了候選群組");
        (await Save(Stage("pick", flagged), Stage("extra", cleared))).Should().BeEmpty("略過標記的關卡還在，另加的新關卡候選留空仍是「不限」");
    }

    [Fact]
    public async Task OnEmptySkip_SourceUnmatched_400()
    {
        // 審查 M2：開啟套件後標成對不上的關卡不能設 skip（不經備援），存檔或啟用時就擋；fallback 可以
        await BuildRig();
        ApproverSource[] flagged =
        [
            new(ApprovalSources.Group, GroupIds: [BoardGroup], UnmatchedGroups: ["gone"]),
            new(ApprovalSources.InitiatorPick, CandidateGroupIds: [], Min: 1, Max: 1, CandidatesUnmatched: true),
            new(ApprovalSources.UserField, FieldId: _r.Owner, CandidateGroupIds: [PurchaseLeadGroup], CandidatesUnmatched: true)
        ];
        foreach (var src in flagged)
        {
            E(await Validate(Valid(Stage("x", src, onEmpty: ApprovalOnEmpty.Skip))), "stages[0].onEmpty")
                .Should().Be(ApprovalMessages.OnEmptySkipUnmatched);
            (await Validate(Valid(Stage("x", src)))).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Shape_Unknown_400() =>
        E(await Validate(Valid() with { Shape = "mesh" }), "shape").Should().Be(ApprovalMessages.ShapeInvalid);

    [Fact]
    public async Task Sequence_WithNodes_400() =>
        E(await Validate(Valid() with { Nodes = [new ApprovalNodeDef("n1", ApprovalNodeKinds.End)] }), "shape").Should().Be(ApprovalMessages.ShapeInvalid);

    [Fact]
    public async Task Sequence_WithEdges_400() =>
        E(await Validate(Valid() with { Edges = [new ApprovalEdgeDef("e1", "a", "b")] }), "shape").Should().Be(ApprovalMessages.ShapeInvalid);

    [Fact]
    public async Task When_UnknownField_400()
    {
        await BuildRig();
        E(await Validate(Def(Cond(999999, "gte", 1), Stage("mgr", Manager(1)))), "when").Should().StartWith("條件不正確");
    }

    [Fact]
    public async Task RejectTo_NotAState_400() =>
        E(await Validate(Valid() with { RejectTo = 999999 }), "rejectTo").Should().Be(ApprovalMessages.RejectToInvalidState);

    [Fact]
    public async Task Fallback_Manager_Allowed() =>
        (await Validate(Valid() with { FallbackApprovers = Manager(2) })).Should().BeEmpty();

    [Fact]
    public async Task Fallback_ManagerLevel6_400() =>
        E(await Validate(Valid() with { FallbackApprovers = Manager(6) }), "fallbackApprovers").Should().Be(ApprovalMessages.ManagerLevel(5));

    [Fact]
    public async Task Fallback_UserFieldOrPick_400()
    {
        await BuildRig();
        E(await Validate(Valid() with
        {
            FallbackApprovers = new ApproverSource(ApprovalSources.UserField, FieldId: _r.Owner, CandidateGroupIds: [BoardGroup])
        }), "fallbackApprovers").Should().Be(ApprovalMessages.FallbackSourceInvalid);
        E(await Validate(Valid() with
        {
            FallbackApprovers = new ApproverSource(ApprovalSources.InitiatorPick, Min: 1, Max: 1)
        }), "fallbackApprovers").Should().Be(ApprovalMessages.FallbackSourceInvalid);
    }

    [Fact]
    public async Task Stages_None_400() =>
        E(await Validate(Def(null)), "stages").Should().Be(ApprovalMessages.StagesCount(10));

    [Fact]
    public async Task Stages_11_400() =>
        E(await Validate(Def(null, Enumerable.Range(0, 11).Select(i => Stage($"s{i}", Manager(1))).ToArray())), "stages")
            .Should().Be(ApprovalMessages.StagesCount(10));

    [Fact]
    public async Task StageCode_Pattern_400() =>
        E(await Validate(Valid(Stage("Mgr", Manager(1)))), "stages[0].code").Should().Be(ApprovalMessages.StageCodeInvalid);

    [Fact]
    public async Task StageCode_Duplicate_400() =>
        E(await Validate(Valid(Stage("a", Manager(1)), Stage("a", Manager(2)))), "stages").Should().Be(ApprovalMessages.StageCodeDuplicate);

    [Fact]
    public async Task StageName_MissingZhTw_400() =>
        E(await Validate(Valid(Stage("a", Manager(1)) with { Name = new() })), "stages[0].name").Should().Be(RequiredMissing(DynamicModules.Application.Common.MessageText.SubjectStageName));

    [Fact]
    public async Task StageWhen_Invalid_400()
    {
        await BuildRig();
        E(await Validate(Valid(Stage("a", Manager(1), when: Cond(_r.Total, "bogus", 1)))), "stages[0].when").Should().StartWith("條件不正確");
    }

    [Fact]
    public async Task Mode_Invalid_400() =>
        E(await Validate(Valid(Stage("a", Manager(1), mode: "most"))), "stages[0].mode").Should().Be(ApprovalMessages.ModeInvalid);

    [Fact]
    public async Task Source_Unknown_400() =>
        E(await Validate(Valid(Stage("a", new ApproverSource("role")))), "stages[0].approvers").Should().Be(ApprovalMessages.SourceInvalid);

    [Fact]
    public async Task Users_21_400()
    {
        await BuildRig();
        var ids = Enumerable.Range(0, 21).Select(i => $"u{i}").ToArray();
        foreach (var u in ids) Db.Context.Add(new AppUser { UserId = u, DisplayName = u });
        await Db.Context.SaveChangesAsync();
        E(await Validate(Valid(Stage("a", Users(ids)))), "stages[0].approvers").Should().Be(ApprovalMessages.UsersCountRef(20).Resolve(null));
    }

    [Fact]
    public async Task Users_InactiveOrMissing_400()
    {
        await BuildRig();
        await Db.Context.Set<AppUser>().Where(u => u.UserId == "gm").ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false));
        E(await Validate(Valid(Stage("a", Users("gm")))), "stages[0].approvers").Should().Be(ApprovalMessages.UsersInvalid);
        E(await Validate(Valid(Stage("a", Users("nobody")))), "stages[0].approvers").Should().Be(ApprovalMessages.UsersInvalid);
    }

    [Fact]
    public async Task Group_EmptyOrMissing_400()
    {
        E(await Validate(Valid(Stage("a", Group()))), "stages[0].approvers").Should().Be(ApprovalMessages.GroupsInvalid);
        E(await Validate(Valid(Stage("a", Group(999999)))), "stages[0].approvers").Should().Be(ApprovalMessages.GroupsInvalid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task Level6_400(int level) =>
        E(await Validate(Valid(Stage("a", Manager(level)))), "stages[0].approvers").Should().Be(ApprovalMessages.ManagerLevel(5));

    [Fact]
    public async Task UserField_WithoutCandidates_400()
    {
        await BuildRig();
        var r = await Validate(Valid(Stage("a", new ApproverSource(ApprovalSources.UserField, FieldId: _r.Owner))));
        E(r, "stages[0].approvers").Should().Be("使用者欄位來源必須設定候選群組");
    }

    [Fact]
    public async Task UserField_NotUserField_400()
    {
        await BuildRig();
        var r = await Validate(Valid(Stage("a", new ApproverSource(ApprovalSources.UserField, FieldId: _r.Memo, CandidateGroupIds: [BoardGroup]))));
        E(r, "stages[0].approvers").Should().Be(ApprovalMessages.UserFieldInvalid);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 2)]
    [InlineData(1, 21)]
    public async Task InitiatorPick_Range_400(int min, int max) =>
        E(await Validate(Valid(Stage("a", new ApproverSource(ApprovalSources.InitiatorPick, Min: min, Max: max)))), "stages[0].approvers")
            .Should().Be(ApprovalMessages.PickRange(20));

    [Theory]
    [InlineData(0)]
    [InlineData(8761)]
    public async Task DueHours_OutOfRange_400(int hours) =>
        E(await Validate(Valid(Stage("a", Manager(1), dueHours: hours))), "stages[0].dueHours").Should().Be(ApprovalMessages.DueHours(8760));

    [Fact]
    public async Task OnEmpty_Invalid_400() =>
        E(await Validate(Valid(Stage("a", Manager(1), onEmpty: "drop"))), "stages[0].onEmpty").Should().Be(ApprovalMessages.OnEmptyInvalid);

    [Theory]
    [InlineData("formula")]
    [InlineData("rollup")]
    [InlineData("autonumber")]
    [InlineData("status")]
    [InlineData("lockFill")]
    [InlineData("otherModule")]
    [InlineData("missing")]
    public async Task EditableField_Formula_400(string kind)
    {
        await BuildRig();
        var id = kind switch
        {
            "formula" => _r.Total, "rollup" => _r.LineSum, "autonumber" => _r.No, "status" => _r.Status,
            "lockFill" => _r.SupplierName, "otherModule" => _r.LineQty, _ => 999999L
        };
        E(await Validate(Valid(Stage("a", Manager(1), editable: [id]))), "stages[0].editableFields")
            .Should().Be(ApprovalMessages.EditableFieldInvalid);
    }

    [Fact]
    public async Task EditableField_Inactive_400()
    {
        await BuildRig();
        (await Deactivate(_r.DueDate)).IsSuccess.Should().BeTrue();
        E(await Validate(Valid(Stage("a", Manager(1), editable: [_r.DueDate]))), "stages[0].editableFields")
            .Should().Be(ApprovalMessages.EditableFieldInvalid);
    }

    [Fact]
    public async Task EditableField_ConversionTrace_400()
    {
        await BuildRig();
        Db.Context.Add(new Conversion
        {
            Key = "to-po", NameI18n = Text("轉"), SourceModuleId = (await Detail(_r.Vendor)).Id, TargetModuleId = _r.ModuleId,
            Definition = new ConversionDefinition([], new ConversionHeader(_r.Supplier, []), null), CreatedUserId = "admin"
        });
        await Db.Context.SaveChangesAsync();
        E(await Validate(Valid(Stage("a", Manager(1), editable: [_r.Supplier]))), "stages[0].editableFields")
            .Should().Be(ApprovalMessages.EditableFieldInvalid);
    }
}
