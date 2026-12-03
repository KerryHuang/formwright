using System.Net;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>卸除的最後一步（整合列改回 Waiting）存檔時丟例外的開關：之前已刪掉事件、檢查、來源列與欄位。</summary>
internal sealed class UninstallRowSwitch : SaveChangesInterceptor
{
    public bool On { get; set; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (On && eventData.Context?.ChangeTracker.Entries<AppIntegration>().Any(e => e.State == EntityState.Modified && !e.Entity.Installed) == true)
            throw new InvalidOperationException("injected uninstall failure");
        return ValueTask.FromResult(result);
    }
}

/// <summary>T-B8(4)（修正輪 1 必修 9）：卸除中途失敗，整個刪除回滾——事件、檢查、欄位、履約來源、整合列與夥伴積木包都還在。</summary>
[Trait("Category", "Postgres")]
public class PartnerUninstallRollbackTests : PartnerEventTestKit
{
    private static readonly UninstallRowSwitch Switch = new();

    public PartnerUninstallRollbackTests() : base(app => app.Interceptors.Add(Switch)) { }

    [Fact]
    public async Task FailureMidUninstall_RollsBackEverything()
    {
        await SetupAsync(x: PartnerUninstallTests.XWithCheck(), withZ: false);
        bool CheckExists() => Db(db => db.Set<ModuleCheck>().Any(c => c.Key == PartnerUninstallTests.CheckCode));
        CheckExists().Should().BeTrue("整合宣告的檢查已安裝");
        var fieldsBefore = (await FieldsByLabel(Admin, P.Job)).Keys.ToList();
        var sources = Db(db => db.Set<TraceTotalSource>().Count());
        sources.Should().BePositive();
        await CloseAsync(P.Y);

        Switch.On = true;
        try
        {
            var res = await DeleteAppAsync(P.Y);
            res.IsSuccessStatusCode.Should().BeFalse(await res.Content.ReadAsStringAsync());
        }
        finally { Switch.On = false; }

        (await FieldsByLabel(Admin, P.Job)).Keys.Should().Contain(["來源申請單", "來源申請明細"]).And.BeEquivalentTo(fieldsBefore);
        Db(db => db.Set<ModuleEvent>().Any(e => e.Key == P.Make)).Should().BeTrue();
        CheckExists().Should().BeTrue("整合檢查跟著回滾");
        Db(db => db.Set<TraceTotalSource>().Count()).Should().Be(sources);
        Integration(P.FromY).Installed.Should().BeTrue();
        (await Admin.GetAsync($"{Apps}/{P.Y}")).StatusCode.Should().Be(HttpStatusCode.OK);
        // 開關關掉後照常可以刪
        (await DeleteAppAsync(P.Y)).StatusCode.Should().Be(HttpStatusCode.OK);
        Integration(P.FromY).Installed.Should().BeFalse();
        CheckExists().Should().BeFalse();
    }
}
