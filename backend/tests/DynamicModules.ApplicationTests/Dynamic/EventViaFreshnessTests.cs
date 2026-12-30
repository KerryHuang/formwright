using System.Text.Json;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#587：同一請求裡前面的自動動作改了參照目標，後面經參照讀一層（from.via）要讀到新值。</summary>
public class EventViaFreshnessTests : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    [Theory]
    [InlineData(false)]   // 同一個自動動作的前後兩個效果
    [InlineData(true)]    // 兩個自動動作
    public async Task Issue587_Via_read_after_the_target_was_updated_sees_the_new_value(bool twoEvents)
    {
        var p = twoEvents ? "vfb" : "vfa";
        var s = await BuildStock(p);
        await NewModule($"{p}-src");
        var code = await MustAdd($"{p}-src", FieldType.Text, label: "代碼");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-src"))).IsSuccess.Should().BeTrue();
        var docRef = await MustAdd(s.Doc, FieldType.Reference, RefTo($"{p}-src"), "來源");

        var read = new EventSet(s.MoveItem, new EventFrom("header", code.Id, ViaFieldId: docRef.Id), null, null, false);
        var before = Create("before", s.Move, null, Const(s.MoveTitle, "\"前\""), Const(s.MoveQty, "1"), read);
        var change = UpdateVia("change", $"{p}-src", docRef.Id, Const(code.Id, "\"新\""));
        var after = Create("after", s.Move, null, Const(s.MoveTitle, "\"後\""), Const(s.MoveQty, "1"), read);
        var events = twoEvents
            ? new[] { Event($"{p}-a", s.Doc, OnTransition(s.DocDone), before, change), Event($"{p}-b", s.Doc, OnTransition(s.DocDone), after) }
            : [Event($"{p}-a", s.Doc, OnTransition(s.DocDone), before, change, after)];
        foreach (var ev in events)
        {
            var saved = await Send(new CreateEventRequest(ev));
            saved.IsCreated.Should().BeTrue(string.Join(";", saved.Errors.Select(e => e.Key + e.Value[0])));
        }

        var srcTitle = (await Detail($"{p}-src")).TitleFieldId!.Value;
        var src = (DynamicRecordResponse)(await Send(new CreateRecordRequest($"{p}-src", new Dictionary<string, JsonElement?>
        {
            [K(srcTitle)] = J("\"s1\""), [K(code.Id)] = J("\"舊\"")
        }))).Data!;
        var docTitle = (await Detail(s.Doc)).TitleFieldId!.Value;
        var doc = (DynamicRecordResponse)(await Send(new CreateRecordRequest(s.Doc, new Dictionary<string, JsonElement?>
        {
            [K(docTitle)] = J("\"d1\""), [K(docRef.Id)] = J(src.Id.ToString())
        }))).Data!;

        var r = await Send(new UpdateRecordRequest(doc.Id, new Dictionary<string, JsonElement?> { [K(s.DocStatus)] = J($"\"opt_{s.DocDone}\"") }, doc.RowVersion));
        r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));

        var moveId = Db.Context.Set<Module>().Single(x => x.Key == s.Move).Id;
        Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(x => x.ModuleId == moveId && !x.DeleteFlag).AsEnumerable()
            .OrderBy(x => x.Id).Select(x => RecordValueProcessor.Parse(x.ValuesJson).GetValueOrDefault(K(s.MoveItem))?.GetString())
            .Should().Equal("舊", "新");
    }
}
