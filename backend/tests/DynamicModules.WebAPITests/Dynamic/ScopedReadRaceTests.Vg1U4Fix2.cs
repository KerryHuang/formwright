using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U4 修正第二輪：報表的一般參照指向明細時，和單據同一個判準（明細自己的授權＋完整上層鏈）；明細追溯照舊只看上層鏈。</summary>
public partial class ScopedReadRaceTests
{
    private sealed record LineReportRig(SubRig Rig, (long Id, string Key) Plain, string Target, string Theirs, string Mine, string TargetTitle);

    /// <summary>
    /// 主模組另有一個一般參照指向明細（line）或子表（sub）：R-1 → 別人的列、R-2 → 自己的列。根表頭讀取與列印匯出都是全部；
    /// <paramref name="own"/> 是明細模組自己的授權：full、noRead、noExport，或各動作的範圍 ownScope（讀取與匯出都是本人）、exportOwn（只有匯出是本人）。
    /// </summary>
    private async Task<LineReportRig> LineReportRigAsync(string target, string own)
    {
        var (r, _, _, _, _, ownRow) = await ExportRigAsync("all", "all");
        var (module, theirs, mine) = target == "line" ? (r.Line, "中層明細", "自己的中層") : (r.Sub, "子表列", "自己的細項");
        var plain = await PlainToAsync(r.Main, r.Head, module);
        SetRef(r.Row, plain.Key, target == "line" ? r.LineId : r.SubId);
        SetRef(ownRow, plain.Key, IdByTitle(mine));
        SetOwner(target == "line" ? r.LineId : r.SubId, "admin");
        SetOwner(IdByTitle(mine), Sales);
        switch (own)
        {
            case "noRead": RemovePrivileges(module); break;
            case "noExport": RemoveExport(module); break;
            case "ownScope" or "exportOwn":
                foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(_app, module, group);
                SetActionScopes(module, own == "ownScope" ? "own" : "all", "own");
                break;
        }
        return new LineReportRig(r, plain, module, theirs, mine, await TitleKey(_admin, module));
    }

    private void RemoveExport(string module) => Db(db =>
    {
        var code = db.Set<Module>().Single(m => m.Key == module).ProgramCode;
        db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code).ExecuteUpdate(u => u.SetProperty(p => p.CanPrint, false)).Should().BePositive();
    });

    /// <summary>明細報表：主模組標題，加上 <paramref name="columns"/>（欄位、經哪個參照帶出）；<paramref name="filter"/> 是「有值」條件。</summary>
    private async Task<long> SaveColumnsReportAsync(SubRig r, (long Field, long? Via)[] columns, (long Field, long? Via)? filter = null)
    {
        static object Ref((long Field, long? Via) c) => new { source = "main", fieldId = c.Field, viaFieldId = c.Via };
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null,
            ["columns"] = new[] { Ref((IdOf(r.MainTitle), null)) }.Concat(columns.Select(Ref)).ToArray(),
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(),
            ["filters"] = filter is { } f ? new object[] { new { field = Ref(f), op = "isNotEmpty", value = (object?)null } } : [],
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        // 業務存檔時就看不到的欄位存不進去；先有權、之後才被收回是一般情形，所以由管理者存好再改成業務的
        var id = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/reports", new { name = "明細參照", definition }), HttpStatusCode.Created))
            .RootElement.GetProperty("id").GetInt64();
        Db(db => db.Set<Report>().Single(x => x.Id == id).OwnerUserId = Sales);
        return id;
    }

    private async Task<JsonElement> RunReportAsync(long id) =>
        JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }), HttpStatusCode.OK)).RootElement;

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;

    public static TheoryData<string, string, string> LineReportCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var use in new[] { "title", "via", "titleFilter", "viaFilter" })
            foreach (var own in new[] { "full", "noRead", "noExport", "ownScope", "exportOwn" }) data.Add("line", use, own);
        foreach (var use in new[] { "title", "via", "titleFilter", "viaFilter" }) data.Add("sub", use, "noRead");
        data.Add("sub", "title", "ownScope");
        data.Add("sub", "viaFilter", "exportOwn");
        return data;
    }

    /// <summary>
    /// 一般參照指向明細或子表，放在標題欄、帶出欄與條件：明細模組自己沒有讀取權就讀不到（條件整張擋下）、沒有列印匯出權就整張不給匯出、
    /// 範圍排除的那一列沒有標題與帶出值，也不符合條件。根表頭讀得到、匯得出不能代替它。
    /// </summary>
    [Theory]
    [MemberData(nameof(LineReportCases))]
    public async Task U4R3_Report_of_a_referenced_line_needs_its_own_grant(string target, string use, string own)
    {
        var x = await LineReportRigAsync(target, own);
        (long, long?) column = use.StartsWith("via") ? (IdOf(x.TargetTitle), x.Plain.Id) : (x.Plain.Id, null);
        var filtered = use.EndsWith("Filter");
        var id = await SaveColumnsReportAsync(x.Rig, [column], filtered ? column : null);

        var readable = own != "noRead";
        var run = await RunReportAsync(id);
        run.GetProperty("state").GetString().Should().Be(filtered && !readable ? "restricted" : "ok", run.GetRawText());
        var shown = string.Join('\n', StringsOf(run));
        shown.Contains(x.Mine).Should().Be(readable, "自己的列：" + shown);
        shown.Contains(x.Theirs).Should().Be(own is "full" or "noExport" or "exportOwn", "別人的列：" + shown);
        if (filtered && readable) shown.Contains("R-1").Should().Be(own != "ownScope", "看不到的列不符合條件：" + shown);

        var exportable = own is not ("noRead" or "noExport");
        JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/reports/{id}"), HttpStatusCode.OK)).RootElement
            .GetProperty("canExport").GetBoolean().Should().Be(exportable);
        var res = await _sales.GetAsync($"{Base}/reports/{id}/export");
        if (!exportable)
        {
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, "明細自己沒有列印匯出權，整張不給");
            return;
        }
        var texts = await SheetTextsAsync(res);
        texts.Should().Contain(x.Mine);
        texts.Contains(x.Theirs).Should().Be(own == "full", texts);
        if (filtered) texts.Contains("R-1").Should().Be(own == "full", texts);
    }

    /// <summary>
    /// 同一個子表模組同時被一般參照與明細追溯用到：各照各的判準，欄位順序不影響。只有一般參照要子表自己的授權；
    /// 匯出時其中一個沒有列印匯出權就整張不給，只用明細追溯的報表照舊匯得出去。
    /// </summary>
    [Theory]
    [InlineData("full", true)]
    [InlineData("noRead", true)]
    [InlineData("noRead", false)]
    [InlineData("ownScope", true)]
    [InlineData("ownScope", false)]
    [InlineData("exportOwn", false)]
    [InlineData("noExport", true)]
    public async Task U4R3_Report_keeps_plain_and_trace_references_to_the_same_line_apart(string own, bool plainFirst)
    {
        var x = await LineReportRigAsync("sub", own);
        (long, long?)[] plain = [(x.Plain.Id, null), (IdOf(x.TargetTitle), x.Plain.Id)], trace = [(x.Rig.Trace.Id, null), (IdOf(x.TargetTitle), x.Rig.Trace.Id)];
        var both = await SaveColumnsReportAsync(x.Rig, plainFirst ? [.. plain, .. trace] : [.. trace, .. plain]);
        var traceOnly = await SaveColumnsReportAsync(x.Rig, trace);

        // 別人的那一列：標題與帶出各一格
        var run = string.Join('\n', StringsOf(await RunReportAsync(both)));
        CountOf(run, x.Theirs).Should().Be(own is "noRead" or "ownScope" ? 2 : 4, run);
        CountOf(run, x.Mine).Should().Be(own == "noRead" ? 2 : 4, run);

        var alone = await SheetTextsAsync(await _sales.GetAsync($"{Base}/reports/{traceOnly}/export"));
        CountOf(alone, x.Theirs).Should().Be(2, alone);
        var res = await _sales.GetAsync($"{Base}/reports/{both}/export");
        if (own is "noRead" or "noExport")
        {
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            return;
        }
        var sheet = await SheetTextsAsync(res);
        CountOf(sheet, x.Theirs).Should().Be(own == "full" ? 4 : 2, sheet);
        CountOf(sheet, x.Mine).Should().Be(4, sheet);
    }

    /// <summary>欄位目錄同一個判準：明細自己讀不到時，一般參照不列成欄位也不能帶出；明細追溯照舊列出。</summary>
    [Theory]
    [InlineData("full")]
    [InlineData("noRead")]
    public async Task U4R3_Report_catalog_lists_a_referenced_line_only_with_its_own_grant(string own)
    {
        var x = await LineReportRigAsync("sub", own);
        var body = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/reports/catalog/{x.Rig.Main}"), HttpStatusCode.OK)).RootElement;
        var fields = body.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("id").GetInt64()).ToList();
        var via = body.GetProperty("via").EnumerateArray().Select(v => v.GetProperty("fieldId").GetInt64()).ToList();
        foreach (var ids in new[] { fields, via })
        {
            ids.Should().Contain(x.Rig.Trace.Id);
            ids.Contains(x.Plain.Id).Should().Be(own == "full");
        }
    }

    /// <summary>
    /// 條件也用同一份授權：條件用到的模組授權過之後收回列印匯出權，這次匯出照開始時的結果（條件篩掉範圍外的列、合計正確），下一次整張擋下。
    /// 一般參照、帶出欄位各當一次條件；目標是表頭，或只看自己授權的明細模組。
    /// </summary>
    [Theory]
    [InlineData("head", false)]
    [InlineData("head", true)]
    [InlineData("line", false)]
    [InlineData("line", true)]
    public async Task U4R3_Report_conditions_use_the_same_authorization(string target, bool via)
    {
        SubRig r;
        (long Id, string Key) plain;
        string module, title, theirs, mine;
        if (target == "head")
        {
            var rig = await ExportRigAsync("all", "own");
            (r, plain) = (rig.Rig, (IdOf(rig.Plain), rig.Plain));
            (module, title, theirs, mine) = (r.Head, await TitleKey(_admin, r.Head), "來源單", "自己的單");
        }
        else
        {
            var x = await LineReportRigAsync("line", "exportOwn");
            (r, plain, module, title, theirs, mine) = (x.Rig, x.Plain, x.Target, x.TargetTitle, x.Theirs, x.Mine);
        }
        (long, long?) field = via ? (IdOf(title), plain.Id) : (plain.Id, null);
        var id = await SaveColumnsReportAsync(r, [field], field);
        long moduleId = 0;
        Db(db => moduleId = db.Set<Module>().Single(m => m.Key == module).Id);

        _app.HookMethods = [nameof(IDynamicAccessGuard.AuthorizeAsync), nameof(IDynamicAccessGuard.AuthorizeReadAndExportAsync)];
        // 明細會先問「經上層」再問「自己的」授權：收回要落在兩者都問過之後，才驗得到後面沿用同一份
        _app.SkipTouches = target == "line" ? 1 : 0;
        _app.AfterScopeCheck = (moduleId, () => RemoveExport(module));
        var texts = await SheetTextsAsync(await _sales.GetAsync($"{Base}/reports/{id}/export"));
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在第一次授權那個模組時觸發");
        texts.Should().Contain(mine).And.Contain("R-2").And.NotContain(theirs).And.NotContain("R-1", "條件照同一份範圍篩掉這一列");
        (await _sales.GetAsync($"{Base}/reports/{id}/export")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "收回之後的下一次");
    }
}
