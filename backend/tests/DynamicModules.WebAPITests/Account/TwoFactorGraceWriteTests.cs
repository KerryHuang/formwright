using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AccountService.TwoFactor;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Account.TwoFactorKit;

namespace DynamicModules.WebAPITests.Account;

/// <summary>票 #108：寬限起點一直寫不進去時，寬限會一直從當下算（人不會被擋），要讓維運看得到，不能只留 Warning log。</summary>
public class TwoFactorGraceWriteTests
{
    private const string Me = "/api/v3/dynamic/me";
    private const string Code = "infra.graceStartWriteFailed";

    private sealed class Switch { public bool Fail = true; }

    private sealed class FailingGraceWrite(Switch s) : IPipelineBehavior<SyncTwoFactorGraceRequest, ServiceResult>
    {
        public Task<ServiceResult> Handle(SyncTwoFactorGraceRequest request, RequestHandlerDelegate<ServiceResult> next, CancellationToken ct) =>
            s.Fail ? throw new InvalidOperationException("database is locked") : next();
    }

    [Fact]
    public async Task ConsecutiveWriteFailures_OpenOpsIncident_SuccessResetsTheCount()
    {
        var writes = new Switch();
        using var app = NewApp(a =>
        {
            a.TwoFactorFactoryPolicy = true;
            a.ExtraServices = s => s.AddSingleton<IPipelineBehavior<SyncTwoFactorGraceRequest, ServiceResult>>(new FailingGraceWrite(writes));
        });
        await AddUser(app, "admin", admin: true);
        await AddUser(app, "boss2", admin: true);
        var first = await SignInPassword(app, "admin", AdminPw, "203.0.113.201");
        var second = await SignInPassword(app, "boss2", Pw, "203.0.113.202");
        async Task Request(HttpClient c, int times)
        {
            for (var i = 0; i < times; i++) (await c.GetAsync(Me)).EnsureSuccessStatusCode();
        }
        async Task<List<OpsIncident>> Opened()
        {
            await app.Services.GetRequiredService<IncidentInboxDrain>().FlushAsync(CancellationToken.None);
            return await Incidents(app, Code);
        }

        await Request(first, 2);
        writes.Fail = false;
        await Request(first, 1);
        writes.Fail = true;
        await Request(second, 2);
        (await Opened()).Should().BeEmpty("中間成功過一次，還沒連續三次");

        await Request(second, 1);

        var incident = (await Opened()).Should().ContainSingle().Subject;
        incident.Source.Should().Be(IncidentSource.Server);
        incident.Category.Should().Be(IncidentCategory.Infra);
        incident.Severity.Should().Be(IncidentSeverity.Warning);
        incident.TitleKey.Should().Be("ops.title.graceStartWriteFailed");
    }
}
