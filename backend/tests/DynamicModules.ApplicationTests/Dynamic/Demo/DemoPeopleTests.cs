using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Persistence.Seed;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>示範人員由產生器在交易內建立：標記、衝突、回滾。</summary>
public class DemoPeopleTests
{
    /// <summary>產生器加完人員後把 maint01 拿掉，讓時間線上第一個 maint01 的步驟失敗。</summary>
    internal static void WithoutMaintenanceUser(IServiceCollection services) =>
        services.AddScoped<IDemoPeople>(sp => new DropMaintenance(
            new DemoPeopleSeeder(sp.GetRequiredService<DynamicDbContext>(), sp.GetRequiredService<IBusinessTime>(), sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<DynamicDbContext>()));

    private sealed class DropMaintenance(IDemoPeople inner, DynamicDbContext db) : IDemoPeople
    {
        public Task<IReadOnlyList<string>> ConflictsAsync(CancellationToken ct) => inner.ConflictsAsync(ct);

        public async Task AddAsync(CancellationToken ct)
        {
            await inner.AddAsync(ct);
            await db.Set<UserGroupMapping>().Where(m => m.UserId == "maint01").ExecuteDeleteAsync(ct);
            await db.Set<AppUser>().Where(u => u.UserId == "maint01").ExecuteDeleteAsync(ct);
        }
    }

    [Fact]
    public async Task Generate_ExistingDemoUser_Conflict()
    {
        await using var host = await DemoTestHost.CreateAsync();
        host.Db.Context.Set<AppUser>().Add(new AppUser { UserId = "sales01", DisplayName = "自建" });
        await host.Db.Context.SaveChangesAsync();

        var r = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));

        r.IsConflict.Should().BeTrue();
        ((DemoConflicts)r.Data!).Items.Should().Contain("使用者 sales01 已存在");
        (await host.Db.Context.Set<Module>().AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Generate_Failure_RollsBackPeople()
    {
        await using var host = await DemoTestHost.CreateAsync(configure: WithoutMaintenanceUser);

        var r = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));

        r.IsSuccess.Should().BeFalse();
        var db = host.Db.Context;
        (await db.Set<AppUser>().AsNoTracking().AnyAsync(u => u.UserId == "sales01")).Should().BeFalse();
        (await db.Set<PermissionGroup>().AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AddPeople_GivesDemoAccountsVerifiedEmails_ExceptFloor02_AndLeavesSiteNameAlone()
    {
        await using var host = await DemoTestHost.CreateAsync();
        await TestPermits.RunForTestsAsync(() => host.Services.GetRequiredService<IDemoPeople>().AddAsync(CancellationToken.None));

        var users = await host.Db.Context.Set<AppUser>().AsNoTracking().Where(u => u.IsDemoAccount).ToListAsync();
        // 示範帳號加上「雙因素示範」mfa01（au1b 先建，§13.1）：已驗證 Email、不在任何群組；與「人資人員」hr01（HRM §21 hr1a）
        users.Should().HaveCount(DemoPeople.Users.Length + 2);
        users.Should().Contain(u => u.UserId == "mfa01" && u.DisplayName == "雙因素示範" && u.EmailVerifiedUtc != null);
        (await host.Db.Context.Set<UserGroupMapping>().AsNoTracking().AnyAsync(m => m.UserId == "mfa01")).Should().BeFalse();
        // 帳號安全設計 §13.1、§13.3：已啟用雙因素、10 組復原碼雜湊；建置時不寫 TOTP 密文（啟動時才用當下的金鑰寫回）
        var mfa = users.Single(u => u.UserId == "mfa01");
        mfa.TotpEnabledUtc.Should().NotBeNull();
        mfa.TotpSecretProtected.Should().BeNull();
        (await host.Db.Context.Set<UserRecoveryCode>().AsNoTracking().CountAsync(c => c.UserId == "mfa01" && c.UsedUtc == null)).Should().Be(10);
        users.Should().OnlyContain(u => u.Email == u.UserId + "@example.com");
        users.Where(u => u.EmailVerifiedUtc == null).Select(u => u.UserId).Should().Equal(DemoPeople.UnverifiedEmailUser);
        // 公司名稱是全站設定，不跟著示範人員寫（階段 5 設計 §11.5）
        (await host.Db.Context.Set<SystemSetting>().AsNoTracking().AnyAsync(s => s.Key == "site.name")).Should().BeFalse();
    }

    [Fact]
    public async Task AddPeople_Hr01_InExecutiveOffice_HrGroupGrantsOrganizationAdmin_NotPermissionAdmin()
    {
        await using var host = await DemoTestHost.CreateAsync();
        await TestPermits.RunForTestsAsync(() => host.Services.GetRequiredService<IDemoPeople>().AddAsync(CancellationToken.None));
        var db = host.Db.Context;

        var hr = await db.Set<AppUser>().AsNoTracking().SingleAsync(u => u.UserId == "hr01");
        hr.DisplayName.Should().Be("人資人員");
        hr.IsDemoAccount.Should().BeTrue();
        hr.IsSystemAdmin.Should().BeFalse();
        var group = await db.Set<PermissionGroup>().AsNoTracking().SingleAsync(g => g.Key == "hr");
        (await db.Set<UserGroupMapping>().AsNoTracking().Where(m => m.GroupId == group.Id).Select(m => m.UserId).ToListAsync())
            .Should().Equal("hr01");
        var rows = await db.Set<GroupProgramPrivilege>().AsNoTracking().Where(p => p.GroupId == group.Id).ToListAsync();
        var direct = DynamicModules.Application.Common.Security.SystemPrivilegeRules.Direct(rows);
        direct.OrganizationAdmin.Should().BeTrue();
        direct.PermissionAdmin.Should().BeFalse();
        direct.Designer.Any.Should().BeFalse();
        var exec = await db.Set<Department>().AsNoTracking().SingleAsync(d => d.Code == "exec");
        (await db.Set<UserDepartment>().AsNoTracking().SingleAsync(m => m.UserId == "hr01")).DepartmentId.Should().Be(exec.Id);
    }

    [Fact]
    public async Task Generate_ExistingHrGroup_Conflict()
    {
        await using var host = await DemoTestHost.CreateAsync();
        host.Db.Context.Set<PermissionGroup>().Add(new PermissionGroup { Key = "hr", NameI18n = new DynamicModules.Domain.ValueObjects.I18nText() });
        await host.Db.Context.SaveChangesAsync();

        var r = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));

        r.IsConflict.Should().BeTrue();
        ((DemoConflicts)r.Data!).Items.Should().Contain("群組 hr 已存在");
    }
}
