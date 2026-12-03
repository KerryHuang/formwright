using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2f 測試積木包 test-amend 的共用操作（套件見 <see cref="AppTestPackagesAmend"/>）。</summary>
public abstract class AmendTestKit : PartnerEventTestKit
{
    /// <summary>匯入並開啟 test-amend（套件群組 aPlanner 建成新群組），授權所有群組讀寫它的模組。</summary>
    protected async Task SetupAmendAsync(string? package = null)
    {
        await ImportOkAsync(package ?? A.Package());
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/{A.Id}/open",
            new { groupMap = new Dictionary<string, object> { [A.Planner] = new { mode = "create" } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        Grant(A.Doc, A.Line, A.Ref, A.Job, A.Ship, A.ShipLine);
    }

    /// <summary>套件限定欄位名（例 am-job.qty）→ 欄位 Id。</summary>
    protected long FieldIdOf(string name) => Db(db => db.Set<AppField>().AsNoTracking().Single(f => f.Name == name).FieldId);

    /// <summary>套件「模組.選項」（例 am-job.cancelled）→ 選項 Id。</summary>
    protected long OptionIdOf(string name) => Db(db => db.Set<AppOption>().AsNoTracking().Single(o => o.Name == name).OptionId);

    protected ModuleEvent EventOf(string key) => Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == key));
}
