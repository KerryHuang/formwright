using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1a;

/// <summary>
/// 經群組授予或收回系統權限（含組織管理 SYS00002）時，稽核標 HighRisk（後端規範：授予或收回高權限的稽核標 HighRisk，含經群組成員異動間接取得；
/// hr1a 審查必修 4）。成員異動沒有改變任何人的系統權限時維持一般寫入。
/// </summary>
public sealed class OrganizationAdminRiskTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public OrganizationAdminRiskTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private AuditLogEntry LastAudit(string action)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AuditLogEntry>().AsNoTracking()
            .Where(a => a.Action == action).OrderByDescending(a => a.Id).First();
    }

    private static async Task Ok(HttpResponseMessage res) =>
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

    [Fact]
    public async Task GroupMembershipAndDelete_ThatChangeOrganizationAdminHolders_AreHighRisk()
    {
        var created = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "人資測試群組" }));
        var id = created.GetProperty("id").GetInt64();
        var privileges = new { designer = new { read = false, add = false, edit = false, delete = false }, permissionAdmin = false, organizationAdmin = true };
        await Ok(await _admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/system-privileges", privileges));

        // 加入成員 → sales01 開始持有組織管理
        await Ok(await _admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = new[] { "sales01" } }));
        LastAudit("group.setMembers").RiskLevel.Should().Be(AuditRiskLevel.HighRisk);

        // 移出成員 → 收回
        await Ok(await _admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = Array.Empty<string>() }));
        LastAudit("group.setMembers").RiskLevel.Should().Be(AuditRiskLevel.HighRisk);

        // 沒有成員時再設一次空成員：沒有人的系統權限改變，維持一般寫入
        var plain = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "一般群組" }));
        await Ok(await _admin.PutAsJsonAsync($"{Base}/admin/groups/{plain.GetProperty("id").GetInt64()}/members", new { userIds = new[] { "sales02" } }));
        LastAudit("group.setMembers").RiskLevel.Should().Be(AuditRiskLevel.Write);

        // 刪除仍有持有者的群組 → 收回
        await Ok(await _admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = new[] { "sales01" } }));
        await Ok(await _admin.DeleteAsync($"{Base}/admin/groups/{id}"));
        LastAudit("group.delete").RiskLevel.Should().Be(AuditRiskLevel.HighRisk);
    }
}
