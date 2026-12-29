using System.Net;
using System.Text.Json;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U2：手選候選的系統身分路徑連回根表頭（VG-39，#547-4）、候選的顯示文字沿用判斷那一次讀到的值（VG-53）。</summary>
public partial class ScopedReadRaceTests
{
    [Theory]
    [InlineData("live", true)]
    [InlineData("rootDeleted", false)]
    [InlineData("midDeleted", false)]
    public async Task VG39_System_line_pick_of_sub_line_needs_a_live_root_header(string broken, bool candidate)
    {
        var r = await SubLineRigAsync("all");
        Break(r, broken);
        using var scope = _app.Services.CreateScope();
        var main = (await scope.ServiceProvider.GetRequiredService<IModuleRepository>().GetByKeyAsync(r.Main, includeChildren: true, default))!;
        var field = main.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == r.Trace.Id);
        var selector = scope.ServiceProvider.GetRequiredService<LinePickSelector>();

        var pick = (await selector.ScopeAsync(field, asSystem: true, default))!;
        (await selector.CandidatesAsync(pick, null, null, default)).Select(c => c.Id).Should().Equal(candidate ? new[] { r.SubId } : []);
        (await selector.IsSelectableAsync(field, r.SubId, asSystem: true, default)).Should().Be(candidate);
    }

    /// <summary>候選讀出之後，那一列被移出讀者範圍並改指另一筆：清單的顯示文字用判斷當下的參照，不出現新的標題。</summary>
    [Fact]
    public async Task VG53_Line_options_show_the_reference_read_with_the_scope_check()
    {
        await OpenAsync();
        var (tag, source, main) = (await CreateModule(_admin), await CreateModule(_admin), await CreateModule(_admin));
        var tagRef = await AddField(_admin, source, "reference", new { refTarget = new { kind = "module", key = tag } });
        var trace = await AddField(_admin, main, "reference", new { refTarget = new { kind = "module", key = source } });
        foreach (var m in new[] { tag, source, main }) await Activate(_admin, m);
        await GrantAsync(tag, "all");
        await GrantAsync(source, "own");
        await GrantAsync(main, "all");
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == trace.Id);
            field.Config = field.Config with { Relation = ReferenceRelation.HeaderTrace, LinePick = new LinePickConfig(null, null, [tagRef.Id]) };
        });
        var tagTitle = await TitleKey(_admin, tag);
        var open = await CreateAsync(_admin, tag, new() { [tagTitle] = "公開標籤" });
        var secret = await CreateAsync(_admin, tag, new() { [tagTitle] = "機密標籤" });
        var id = await CreateAsync(_sales, source, new() { [await TitleKey(_admin, source)] = "來源", [tagRef.Key] = open });

        _app.HookMethods = [nameof(IRecordRepository.ListWhereValuesInAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (id, () =>
        {
            SetRef(id, tagRef.Key, secret);
            SetOwner(id, "admin");
        });
        var body = await Body(await _sales.GetAsync($"{Base}/fields/{trace.Id}/line-options"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀候選時觸發");
        body.Should().NotContain("機密標籤");
        JsonDocument.Parse(body).RootElement.GetProperty("items")[0].GetProperty("fields").GetProperty(tagRef.Key).GetString().Should().Be("公開標籤");
    }
}
