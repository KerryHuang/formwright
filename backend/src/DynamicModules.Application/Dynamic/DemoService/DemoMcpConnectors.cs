using DynamicModules.Application.Dynamic.McpService;
using DynamicModules.Application.Dynamic.McpService.Tokens;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// Demo 站的 AI 服務連接器展示列（mcp4 設計 §11.2）：<c>sales01</c> 有一個有效的 Claude 連線與一個已被取代的 ChatGPT 連線。
/// 只給畫面看、不能呼叫：<c>TokenHash</c> 是沒有任何明文對得上的佔位雜湊，沒有 access／refresh token，<c>Resource</c> 留空（audience 一定不符）。
/// 只在 Demo 站（<c>Demo:LoginEnabled</c>）由 <see cref="Commands.GenerateDemoData.GenerateDemoDataHandler"/> 呼叫：
/// 客戶安裝產生 Demo 資料時，管理員不該看到不存在的對外連線。
/// </summary>
public sealed class DemoMcpConnectors(IMcpTokenRepository tokens, McpPolicies policies, McpTokenViews views)
{
    private const string Owner = "sales01";

    public async Task ApplyAsync(CancellationToken ct)
    {
        var now = views.NowUtc;
        // 效期取政策最長值。展示狀態靠 Demo 每日重建維持：跨過到期日有效列會變過期，撤銷列依既有保留政策會被清理（不另改清理規則）
        var expires = views.ExpiresUtcOf(views.Today.AddDays((await policies.ReadAsync(ct)).TokenMaxLifetimeDays));
        var claude = Grant("Claude", "claude.ai", now.AddDays(-7), expires);
        claude.LastUsedUtc = now.AddDays(-1);
        var chatGpt = Grant("ChatGPT", "chatgpt.com", now.AddDays(-20), expires);
        chatGpt.RevokedUtc = now.AddDays(-3);
        chatGpt.RevokedBy = Owner;
        chatGpt.RevokeReason = McpRevokeReason.Replaced;
        tokens.Add(chatGpt);
        tokens.Add(claude);
    }

    private static McpToken Grant(string name, string host, DateTime createdUtc, DateTime expiresUtc) => new()
    {
        UserId = Owner, Name = name, TokenHash = McpSecrets.NewPlaceholderHash(), Last4 = "", Scopes = McpScopes.BusinessRead,
        CreatedUtc = createdUtc, ExpiresUtc = expiresUtc, Kind = McpTokenKind.Oauth, ClientId = $"https://{host}/demo/client.json",
        ClientName = name, RedirectHost = host,
    };
}
