using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#539 修正第三輪必修 1、2 的範圍述詞本身：<see cref="DetailChain"/> 與上層模組確認，EF 與 raw SQL 兩種翻譯。</summary>
public partial class ScopedReadRaceTests
{
    /// <summary>
    /// 範圍述詞本身（EF 與 raw SQL 兩種翻譯）：以根表頭表達的四種範圍型別，經 <see cref="DetailChain"/> 套到子表，
    /// 根表頭在範圍內、各層未刪除且上層屬於預期模組才成立。範圍外用「鍵不符合」表達（不改資料）。
    /// </summary>
    [Theory]
    [InlineData("all", "live", true)]
    [InlineData("all", "rootDeleted", false)]
    [InlineData("all", "midDeleted", false)]
    [InlineData("all", "midWrongModule", false)]
    [InlineData("all", "subWrongModule", false)]
    [InlineData("owner", "live", true)]
    [InlineData("owner", "outOfScope", false)]
    [InlineData("owner", "midWrongModule", false)]
    [InlineData("owner", "subWrongModule", false)]
    [InlineData("field", "live", true)]
    [InlineData("field", "outOfScope", false)]
    [InlineData("field", "midWrongModule", false)]
    [InlineData("ref", "live", true)]
    [InlineData("ref", "outOfScope", false)]
    [InlineData("ref", "rootDeleted", false)]
    [InlineData("ref", "midWrongModule", false)]
    public async Task Chain_scope_needs_every_layer_live_in_the_expected_module(string kind, string broken, bool visible)
    {
        var r = await SubLineRigAsync("own");
        // 經參照取得主體（RefFieldIn）：根表頭參照一筆聯絡人，聯絡人的使用者欄位是業務
        var person = await CreateModule(_admin);
        var personUser = await AddField(_admin, person, "user");
        await Activate(_admin, person);
        var contact = await AddField(_admin, r.Head, "reference", new { refTarget = new { kind = "module", key = person } });
        var personTitle = await TitleKey(_admin, person);
        var p = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{person}/records",
            new { values = new Dictionary<string, object> { [personTitle] = "聯絡人", [personUser.Key] = Sales } }), HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        SetRef(r.HeadId, contact.Key, p);
        SetUser(r.HeadId, r.Subject.Key, r.Subject.Id, Sales);
        switch (broken)
        {
            case "rootDeleted": SoftDelete(r.HeadId); break;
            case "midDeleted": SoftDelete(r.LineId); break;
            case "midWrongModule": SetRef(r.LineId, r.LineLink.Key, r.Decoy); break;
            case "subWrongModule": SetRef(r.SubId, r.SubLink.Key, r.Decoy); break;
        }
        var keys = new HashSet<string>(StringComparer.Ordinal) { broken == "outOfScope" ? "nobody" : Sales };
        long personModuleId = 0;
        Db(db => personModuleId = db.Set<Module>().Single(m => m.Key == person).Id);
        var root = kind switch
        {
            "all" => RecordScope.All,
            "owner" => RecordScope.Owners(keys),
            "field" => RecordScope.AnyOf([new FieldIn(r.Subject.Id, keys)]),
            "ref" => RecordScope.AnyOf([new RefFieldIn(contact.Id, personModuleId, personUser.Id, keys)]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        using var scope = _app.Services.CreateScope();
        var modules = scope.ServiceProvider.GetRequiredService<IModuleRepository>();
        var records = scope.ServiceProvider.GetRequiredService<IRecordRepository>();
        var sub = (await modules.GetByKeyAsync(r.Sub, includeChildren: true, default))!;
        var chain = (await DetailChain.OfAsync(sub, k => modules.GetByKeyAsync(k, includeChildren: true, default)))!;
        chain.Layers.Select(m => m.Key).Should().Equal([r.Head, r.Line, r.Sub]);
        var onSub = chain.OnTarget(root);

        var ef = (await records.ListInScopeAsync(sub.Id, [r.SubId], onSub, default)).Where(x => !x.DeleteFlag).Select(x => x.Id);
        var (items, _) = await records.QueryAsync(new RecordQuery(sub.Id, null, [], null, DateOnly.FromDateTime(DateTime.Today), 1, 50, onSub), default);
        var byRef = await records.ListByRefInScopeAsync(r.SubLink.Id, r.LineId.ToString(), onSub, default);
        var expected = visible ? new[] { r.SubId } : [];
        ef.Should().Equal(expected, $"EF 述詞（{kind}／{broken}）");
        items.Select(x => x.Id).Should().Equal(expected, $"raw SQL 述詞（{kind}／{broken}）");
        if (broken != "subWrongModule")
        {
            byRef.Rows.Select(x => x.Id).Should().Equal(expected, $"依上層讀列（{kind}／{broken}）");
            byRef.AnyOutside.Should().Be(!visible, "連到這個上層、被範圍排除的列要回報出來");
        }
    }
}
