using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>VG-42 的另一維：讀取途中記錄沒動，是管理員把讀者的資料範圍由「全部」改成「本人」（vg1 U3 第二輪 A）。</summary>
public partial class ScopedReadRaceTests
{
    private const string Withheld = "withheld", AsAuthorized = "asAuthorized";

    /// <summary>
    /// 路徑、改權限的時點、結果。重新授權過的那一層用新範圍，整份當讀不到（<see cref="Withheld"/>）；整條路徑只授權一次的，照那一次的範圍回完
    /// （<see cref="AsAuthorized"/>，和 vg1 U3 之前的程式跑同一組案例的結果相同），下一個請求才用新範圍。
    /// </summary>
    public static TheoryData<string, string, string> NarrowedCases() => new()
    {
        { "record", "headerDone", Withheld }, { "print", "headerDone", Withheld },
        { "record", "linesDone", Withheld },
        { "update", nameof(IRecordRepository.GetAsync), Withheld },
        { "list", "before:" + nameof(IRecordRepository.QueryAsync), AsAuthorized },
        { "related", "before:" + nameof(IRecordRepository.QueryByRefAsync), AsAuthorized },
        { "board", "any:" + nameof(IRecordRepository.GroupCountAsync), AsAuthorized },
        { "export", "any:" + nameof(IRecordRepository.QueryAsync), AsAuthorized },
        { "extension", nameof(IRecordRepository.GetByHostAsync), AsAuthorized },
    };

    [Theory]
    [MemberData(nameof(NarrowedCases))]
    public async Task VG42_Scope_narrowed_while_reading_never_shows_details_under_the_old_scope(string path, string moment, string expected)
    {
        var r = await SubLineRigAsync("all");
        await GrantAsync(r.Head, "all", printExport: true);
        var (headTitle, lineTitle, subTitle) = (await TitleKey(_admin, r.Head), await TitleKey(_admin, r.Line), await TitleKey(_admin, r.Sub));
        var peer = await AddField(_admin, r.Head, "reference", new { refTarget = new { kind = "module", key = r.Head } });
        // 表頭輸出之前會解析這張被參照單的標題，用它當「表頭讀完、明細還沒授權」的時點
        var target = await CreateAsync(_admin, r.Head, new() { [headTitle] = "被參照的單" });
        SetRef(r.HeadId, peer.Key, target);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{r.Head}/print-templates", new
        {
            key = "vg42n", name = Zh("單據"), active = true,
            body = $"<h1>{{{{_title}}}}</h1><p>{{{{{peer.Key}}}}}</p>{{{{#each {r.Line}}}}}<p>{{{{{lineTitle}}}}}</p>{{{{#each {r.Sub}}}}}<i>{{{{{subTitle}}}}}</i>{{{{/each}}}}{{{{/each}}}}"
        })).EnsureSuccessStatusCode();
        var (module, host) = (r.Head, "E-0005");
        if (path == "extension")
        {
            module = NewKey();
            await Body(await _admin.PostAsJsonAsync($"{Base}/modules", new { key = module, name = Zh("擴充"), kind = "extension", hostEntityKey = "test.entity" }), HttpStatusCode.Created);
            var note = await AddField(_admin, module, "text");
            await Activate(_admin, module);
            await GrantAsync(module, "all");
            await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
                new { values = new Dictionary<string, string> { [note.Key] = "來源單" }, hostKey = host }), HttpStatusCode.Created);
        }

        var version = (await JsonOf(await _admin.GetAsync($"{Base}/records/{r.HeadId}"))).GetProperty("rowVersion").GetString();
        async Task<(HttpStatusCode Status, string Body)> SendAsync()
        {
            var res = path switch
            {
                "record" => await _sales.GetAsync($"{Base}/records/{r.HeadId}"),
                "print" => await _sales.GetAsync($"{Base}/records/{r.HeadId}/print/vg42n"),
                "list" => await _sales.GetAsync($"{Base}/modules/{r.Head}/records/paged?pagesSize=100"),
                "related" => await _sales.GetAsync($"{Base}/records/{target}/related/{peer.Id}/paged"),
                "board" => await _sales.PostAsJsonAsync($"{Base}/modules/{r.Head}/board", new { config = new { version = 1, groupBy = r.Subject.Id } }),
                "export" => await _sales.GetAsync($"{Base}/modules/{r.Head}/export?format=csv"),
                "extension" => await _sales.GetAsync($"{Base}/modules/{module}/records/by-host/{host}"),
                "update" => await _sales.PutAsJsonAsync($"{Base}/records/{r.HeadId}", new { rowVersion = version, values = new Dictionary<string, object> { [headTitle] = "改過" } }),
                _ => throw new ArgumentOutOfRangeException(nameof(path), path, null)
            };
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }
        var details = path is "record" or "print";
        if (path != "update")
        {
            var (before, seen) = await SendAsync();
            before.Should().Be(HttpStatusCode.OK, seen);
            seen.Should().Contain("來源單", "對照：範圍是全部時讀得到");
            if (details) seen.Should().Contain("中層明細").And.Contain("子表列");
        }

        var at = moment.Split(':');
        var id = moment == "headerDone" ? target : path == "extension" ? IdByHost(module) : r.HeadId;
        _app.HookBefore = at[0] == "before" ? [at[1]] : [];
        _app.HookMethods = moment switch
        {
            "headerDone" => [nameof(IRecordRepository.ListInScopeAsync), nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListExistingAsync)],
            "linesDone" => [nameof(IRecordRepository.ListByRefInScopeAsync)],
            _ when at[0] == "before" => [],
            _ => [at[^1]]
        };
        _app.AnyCall = at[0] == "any";
        _app.AfterScopeCheck = (id, () => NarrowToOwn(module));
        var (status, body) = await SendAsync();
        _app.AfterScopeCheck.Should().BeNull($"{path}：掛鉤要在 {moment} 觸發");

        if (expected == Withheld)
        {
            status.Should().Be(HttpStatusCode.NotFound, body);
            body.Should().NotContain("來源單").And.NotContain("中層明細").And.NotContain("子表列");
        }
        else
        {
            status.Should().Be(HttpStatusCode.OK, body);
            body.Should().Contain("來源單", "這條路徑只授權一次，和改動前相同");
        }

        // 下一個請求一律用新範圍。修改被擋時整個交易回滾，掛鉤在同一個交易裡改的權限也跟著還原，所以重新改一次
        NarrowToOwn(module);
        var (after, next) = await SendAsync();
        next.Should().NotContain("來源單").And.NotContain("中層明細").And.NotContain("子表列");
        after.Should().Be(path is "record" or "print" or "update" or "related" or "extension" ? HttpStatusCode.NotFound : HttpStatusCode.OK, next);
    }

    private long IdByHost(string module)
    {
        long id = 0;
        Db(db => id = db.Set<Record>().Single(x => x.ModuleId == db.Set<Module>().Single(m => m.Key == module).Id).Id);
        return id;
    }

    /// <summary>管理員把這個模組每個群組的資料範圍改成「本人」；掛鉤在寫入請求裡觸發時用那個請求的連線與交易（同 <see cref="Change"/>）。</summary>
    private void NarrowToOwn(string module)
    {
        using var scope = _app.RequestServices is null ? _app.Services.CreateScope() : null;
        var db = (_app.RequestServices ?? scope!.ServiceProvider).GetRequiredService<DynamicDbContext>();
        var id = db.Set<Module>().AsNoTracking().Where(m => m.Key == module).Select(m => m.Id).Single();
        db.Set<ModuleDataScope>().Where(s => s.ModuleId == id).ExecuteUpdate(u => u.SetProperty(s => s.Scope, DataScope.Own)).Should().BePositive();
    }
}
