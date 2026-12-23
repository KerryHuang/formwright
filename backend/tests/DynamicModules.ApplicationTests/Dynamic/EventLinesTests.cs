using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.LedgerService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 事件建立含明細的記錄（s3c1 K-01，驗收 T-K1、T-K2 與沖銷、上限、循環判定）：單據完成時建一筆「彙整」，
/// 一列固定（取表頭費用，0 就不建）＋逐單據明細各一列。彙整與它的明細只是測試資料。
/// </summary>
public partial class EventLinesTests : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    private sealed record Sum(string Key, string Line, long Title, long LineTitle, long Note, long Reversal, long LineName, long LineAmount, long Cancelled, long Fee);

    /// <summary>單據多一個費用欄位與「已作廢」狀態；彙整表頭有預設值欄位與沖銷欄位，明細有名稱（必填）與金額。</summary>
    private async Task<(Stock S, Sum T)> Build(string p, bool ledger = false, bool lineNameRequired = false)
    {
        var s = await BuildStock(p);
        var fee = await MustAdd(s.Doc, FieldType.Decimal, label: "費用");
        var cancelled = ((OptionResponse)(await Send(new AddOptionRequest(s.DocStatus, Text("已作廢"), null))).Data!).Id;
        (await Send(new SaveWorkflowRequest(s.Doc, new WorkflowInput(s.DocStatus, s.DocDraft,
            [new WorkflowState(s.DocDraft), new WorkflowState(s.DocDone), new WorkflowState(cancelled, true)],
            [new WorkflowTransition(s.DocDraft, s.DocDone, []), new WorkflowTransition(s.DocDone, cancelled, [])])))).IsSuccess.Should().BeTrue();

        var key = $"{p}-sum";
        await NewModule(key);
        var note = await MustAdd(key, FieldType.Text, new FieldConfig { DefaultValue = J("\"預設備註\"") }, "備註");
        var reversal = await MustAdd(key, FieldType.Reference, RefTo(key) with { ReadOnly = true }, "沖銷自");
        await NewModule($"{key}-line");
        await MustAdd($"{key}-line", FieldType.Reference, RefTo(key, ReferenceRelation.Detail), "表頭");
        var name = await MustAdd($"{key}-line", FieldType.Text, new FieldConfig { Required = lineNameRequired }, "名稱");
        var amount = await MustAdd($"{key}-line", FieldType.Decimal, label: "金額");
        (await Send(new ActivateModuleRequest($"{key}-line"))).IsSuccess.Should().BeTrue();
        (await Send(new ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        if (ledger) (await Send(new SaveLedgerRequest(key, new LedgerInput(reversal.Id, [], [], false)))).IsSuccess.Should().BeTrue();
        return (s, new Sum(key, $"{key}-line", (await Detail(key)).TitleFieldId!.Value, (await Detail($"{key}-line")).TitleFieldId!.Value, note.Id, reversal.Id, name.Id, amount.Id, cancelled, fee.Id));
    }

    private static EventEffect PostEffect(Stock s, Sum t, string? each = null)
    {
        var fixedLine = new EventLineTemplate(t.Line, null, [Const(t.LineTitle, "\"列\""), Const(t.LineName, "\"固定列\""), FromHeader(t.LineAmount, t.Fee)], null, [t.LineAmount]);
        var eachLine = new EventLineTemplate(t.Line, s.Line, [Const(t.LineTitle, "\"列\""), FromLine(t.LineName, s.LineItem), FromLine(t.LineAmount, s.LineQty)]);
        return Create("post", t.Key, each, Const(t.Title, "\"彙整\"")) with { Lines = [fixedLine, eachLine] };
    }

    private async Task SavePost(Stock s, Sum t)
    {
        var r = await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone), PostEffect(s, t))));
        r.IsCreated.Should().BeTrue(string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
    }

    private async Task<DynamicRecordResponse> NewDoc(Stock s, Sum t, decimal fee, params string[] items)
    {
        var lineTitle = (await Detail(s.Line)).TitleFieldId!.Value;
        var rows = items.Select(i => new DetailRowInput(null, new Dictionary<string, JsonElement?>
        {
            [K(lineTitle)] = J("\"行\""), [K(s.LineItem)] = J(JsonSerializer.Serialize(i)), [K(s.LineQty)] = J("2"),
        }, null)).ToList();
        var r = await Send(new CreateRecordRequest(s.Doc, new Dictionary<string, JsonElement?>
        {
            [K((await Detail(s.Doc)).TitleFieldId!.Value)] = J("\"d1\""), [K(t.Fee)] = J(fee.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        }, Details: new Dictionary<string, List<DetailRowInput>> { [s.Line] = rows }));
        r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        return (DynamicRecordResponse)r.Data!;
    }

    private async Task<ServiceResult> Move(Stock s, DynamicRecordResponse doc, long to)
    {
        var current = (DynamicRecordResponse)(await Send(new GetRecordRequest(doc.Id))).Data!;
        var r = await Send(new UpdateRecordRequest(doc.Id, new Dictionary<string, JsonElement?> { [K(s.DocStatus)] = J($"\"opt_{to}\"") }, current.RowVersion));
        if (!r.IsSuccess) Db.Context.ChangeTracker.Clear();
        return r;
    }

    private async Task MoveOk(Stock s, DynamicRecordResponse doc, long to)
    {
        var r = await Move(s, doc, to);
        r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
    }

    private List<Dictionary<string, JsonElement?>> Rows(string module)
    {
        var moduleId = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == module).Id;
        return Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking()
            .Where(r => r.ModuleId == moduleId && !r.DeleteFlag).OrderBy(r => r.Id).AsEnumerable()
            .Select(r => RecordValueProcessor.Parse(r.ValuesJson)).ToList();
    }

    [Fact]
    public async Task T_K1_One_header_and_fixed_plus_each_lines_in_one_request()
    {
        var (s, t) = await Build("kla");
        await SavePost(s, t);
        var doc = await NewDoc(s, t, 5, "A", "B", "C");

        await MoveOk(s, doc, s.DocDone);

        Rows(t.Key).Should().HaveCount(1);
        var lines = Rows(t.Line);
        lines.Select(l => l[K(t.LineName)]!.Value.GetString()).Should().Equal("固定列", "A", "B", "C");
        lines[0][K(t.LineAmount)]!.Value.GetDecimal().Should().Be(5);
    }

    [Fact]
    public async Task T_K1_SkipIfZero_drops_the_zero_line()
    {
        var (s, t) = await Build("klz");
        await SavePost(s, t);
        var doc = await NewDoc(s, t, 0, "A", "B", "C");

        await MoveOk(s, doc, s.DocDone);
        Rows(t.Line).Select(l => l[K(t.LineName)]!.Value.GetString()).Should().Equal("A", "B", "C");
    }

    [Fact]
    public async Task T_K2_Created_record_gets_defaults_and_a_line_rule_failure_rolls_everything_back()
    {
        var (s, t) = await Build("klr", lineNameRequired: true);
        await SavePost(s, t);
        var ok = await NewDoc(s, t, 5, "A");
        await MoveOk(s, ok, s.DocDone);
        Rows(t.Key).Single()[K(t.Note)]!.Value.GetString().Should().Be("預設備註", "沒給值的欄位照跑預設");

        var bad = await NewDoc(s, t, 5, "A", "");   // 第二列名稱空白 → 明細必填失敗
        var r = await Move(s, bad, s.DocDone);
        r.IsSuccess.Should().BeFalse();
        Rows(t.Key).Should().HaveCount(1, "整筆回滾");
        Rows(t.Line).Should().HaveCount(2);
        var reloaded = (DynamicRecordResponse)(await Send(new GetRecordRequest(bad.Id))).Data!;
        reloaded.Values[K(s.DocStatus)]!.Value.GetString().Should().Be($"opt_{s.DocDraft}", "來源轉移失敗");
    }

    [Fact]
    public async Task Empty_chain_on_a_required_line_field_is_409_with_event_and_field_names()
    {
        var (s, t) = await Build("klc", lineNameRequired: true);
        var line = new EventLineTemplate(t.Line, s.Line, [Const(t.LineTitle, "\"列\""),
            new EventSet(t.LineName, null, null, null, false) { Chain = [new EventSource(new EventFrom("line", s.LineItem), null, null, null)] }]);
        var saved = await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone),
            Create("post", t.Key, null, Const(t.Title, "\"彙整\"")) with { Lines = [line] })));
        saved.IsCreated.Should().BeTrue(string.Join(";", saved.Errors.Select(e => e.Key + e.Value[0])));
        var doc = await NewDoc(s, t, 5, "A", "");

        var r = await Move(s, doc, s.DocDone);
        r.IsConflict.Should().BeTrue(r.Message);
        r.Message.Should().Contain(s.Doc + "-post").And.Contain("名稱");
        Rows(t.Key).Should().BeEmpty();
    }

    [Fact]
    public async Task Too_many_lines_is_rejected_by_the_detail_row_cap()
    {
        var (s, t) = await Build("klm");
        await SavePost(s, t);
        (await Send(new UpdateModulePolicyRequest(t.Line, PolicyCatalog.RecordMaxDetailRows.Code, JsonSerializer.SerializeToElement(2)))).IsSuccess.Should().BeTrue();
        var doc = await NewDoc(s, t, 5, "A", "B");

        var r = await Move(s, doc, s.DocDone);
        r.IsSuccess.Should().BeFalse();
        string.Join(";", r.Errors.SelectMany(e => e.Value)).Should().Contain("2");
        Rows(t.Key).Should().BeEmpty();
    }

    [Fact]
    public async Task Lines_cannot_be_combined_with_header_each()
    {
        var (s, t) = await Build("kle");
        var r = await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone), PostEffect(s, t, each: s.Line))));
        r.IsInvalid.Should().BeTrue();
        r.Errors.Keys.Should().Contain(k => k.EndsWith(".lines"));
    }

    [Fact]
    public async Task Bad_templates_are_rejected()
    {
        var (s, t) = await Build("klb");
        var effect = Create("post", t.Key, null, Const(t.Title, "\"彙整\"")) with
        {
            Lines =
            [
                new EventLineTemplate(s.Line, null, [Const(t.LineName, "\"x\"")]),                                 // 不是目標的明細
                new EventLineTemplate(t.Line, t.Line, [Const(t.LineName, "\"x\"")]),                               // each 不是來源的明細
                new EventLineTemplate(t.Line, null, [Const(t.LineName, "\"x\"")], null, [t.LineName]),             // skipIfZero 不是數字欄位
            ]
        };
        var r = await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone), effect)));
        r.IsInvalid.Should().BeTrue();
        r.Errors.Keys.Should().Contain(k => k.EndsWith(".lines[0].moduleKey"))
            .And.Contain(k => k.EndsWith(".lines[1].each")).And.Contain(k => k.EndsWith(".lines[2].skipIfZero"));
    }

    private async Task SaveCancel(Stock s, Sum t)
    {
        var undo = new EventEffect("undo", "reverse", t.Key, null, null, null, s.Doc + "-post", "post", null, null);
        var r = await Send(new CreateEventRequest(Event(s.Doc + "-cancel", s.Doc, OnTransition(t.Cancelled), undo)));
        r.IsCreated.Should().BeTrue(string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
    }

    [Fact]
    public async Task Reversing_a_non_ledger_target_deletes_the_header_and_its_lines()
    {
        var (s, t) = await Build("kld");
        await SavePost(s, t);
        await SaveCancel(s, t);
        var doc = await NewDoc(s, t, 5, "A", "B");
        await MoveOk(s, doc, s.DocDone);
        Rows(t.Line).Should().HaveCount(3);

        await MoveOk(s, doc, t.Cancelled);
        Rows(t.Key).Should().BeEmpty();
        Rows(t.Line).Should().BeEmpty();
    }

    [Fact]
    public async Task Reversing_a_ledger_target_mirrors_the_header_and_its_lines()
    {
        var (s, t) = await Build("kll", ledger: true);
        await SavePost(s, t);
        await SaveCancel(s, t);
        var doc = await NewDoc(s, t, 5, "A");
        await MoveOk(s, doc, s.DocDone);

        await MoveOk(s, doc, t.Cancelled);
        Rows(t.Key).Should().HaveCount(2, "原表頭＋沖銷表頭");
        Rows(t.Key)[1][K(t.Reversal)].Should().NotBeNull();
        Rows(t.Line).Select(l => l[K(t.LineName)]!.Value.GetString()).Should().Equal("固定列", "A", "固定列", "A");
    }

    [Fact]
    public async Task Reversing_a_non_ledger_target_of_a_plain_create_is_still_rejected()
    {
        var (s, t) = await Build("klp");
        (await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone),
            Create("post", t.Key, null, Const(t.Title, "\"彙整\"")))))).IsCreated.Should().BeTrue();
        var undo = new EventEffect("undo", "reverse", t.Key, null, null, null, s.Doc + "-post", "post", null, null);
        var r = await Send(new CreateEventRequest(Event(s.Doc + "-cancel", s.Doc, OnTransition(t.Cancelled), undo)));
        r.IsInvalid.Should().BeTrue();
        r.Errors.Keys.Should().Contain(k => k.EndsWith(".targetModuleKey"));
    }

    [Fact]
    public async Task Event_graph_counts_created_lines_as_writes()
    {
        var (s, t) = await Build("klg");
        var node = await Svc<EventValidator>().NodeAsync(s.Doc + "-post", s.Doc,
            new EventDefinition(OnTransition(s.DocDone), null, [PostEffect(s, t)]), CancellationToken.None);
        node.Writes.Should().Contain(w => w.ModuleKey == t.Line && w.Create).And.Contain(w => w.ModuleKey == t.Key && w.Create);
    }
}
