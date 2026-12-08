using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DynamicModules.TestSupport;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// mcp3a 權杖範圍（mcp3 設計 §6.2、T-07，AC-01 與 AC-02 的權杖部分）：<c>me/mcp</c> 回這個人能勾的範圍；
/// 建權杖送出不在其中的範圍回 400 <c>TokenScopeInvalid</c>。人員與資料全是虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpDesignScopeApiTests : IDisposable
{
    private const string Designer = "mcp-designer", Reader = "mcp-design-reader", Password = "design-pass-1";
    private readonly TestApp _app = NewApp();

    public McpDesignScopeApiTests()
    {
        EnableMcp(_app);
        SetPassword(UserId);
        SetPassword(Reader);
        SetPassword(Designer);
        GrantDesigner(Reader, read: true);
        GrantDesigner(Designer, read: true, edit: true);
    }

    public void Dispose() => _app.Dispose();

    private void SetPassword(string userId) =>
        EnsureUser(_app, userId, u => u.PasswordHash = new PasswordHasher<AppUser>().HashPassword(new AppUser(), Password));

    private void GrantDesigner(string userId, bool read, bool edit = false) => Permits(db => db.Set<UserProgramPrivilege>().Add(
        new UserProgramPrivilege { UserId = userId, ProgramCode = SystemProgramCodes.Designer, CanRead = read, CanAdd = edit, CanEdit = edit }));

    /// <summary>授權表要在測試許可內存檔（權限軸設計 §7.4）。</summary>
    private void Permits(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private void DesignTools(bool on) => SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, on ? "true" : "false");

    private async Task<List<string>> Scopes(string userId)
    {
        var info = await JsonOf(await _app.AsUser(userId).GetAsync($"{Base}/me/mcp"));
        return info.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!).ToList();
    }

    private Task<HttpResponseMessage> Create(string userId, params string[] scopes) =>
        _app.AsUser(userId).PostAsJsonAsync($"{Base}/me/mcp/tokens", new
        {
            name = "設計權杖", scopes, expiresOn = DateOnly.FromDateTime(DateTime.Now).AddDays(10).ToString("yyyy-MM-dd"), password = Password,
        });

    private static async Task ShouldBeScopeError(HttpResponseMessage res, string message)
    {
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        body.GetProperty("errors").GetProperty("scopes").EnumerateArray().Select(e => e.GetString()).Should().Contain(message);
    }

    private int Tokens(string userId) => Query(_app, db => db.Set<McpToken>().AsNoTracking().Count(t => t.UserId == userId));

    /// <summary>AC-01：政策出廠關閉時，有設計器權限的人也看不到、建不了 design.read；業務範圍照常。</summary>
    [Fact]
    public async Task PolicyOff_Factory_NoDesignScope_CreateRejected()
    {
        (await Scopes(Designer)).Should().Equal(McpScopes.BusinessRead, McpScopes.BusinessWrite);
        (await Scopes("admin")).Should().Equal(McpScopes.BusinessRead, McpScopes.BusinessWrite);

        await ShouldBeScopeError(await Create(Designer, McpScopes.BusinessRead, McpScopes.DesignRead), "請至少選一個可用的權杖範圍");
        Tokens(Designer).Should().Be(0);

        DesignTools(false);
        (await Scopes(Designer)).Should().NotContain(McpScopes.DesignRead);
        (await Create(Designer, McpScopes.BusinessRead)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>政策存了壞值：當成關閉（fail closed），不列 design.read。</summary>
    [Fact]
    public async Task PolicyBadValue_TreatedAsOff()
    {
        SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, "maybe");
        (await Scopes(Designer)).Should().NotContain(McpScopes.DesignRead);
        await ShouldBeScopeError(await Create(Designer, McpScopes.DesignRead), "請至少選一個可用的權杖範圍");
    }

    /// <summary>AC-02：政策開啟；沒有設計器權限的人不含 design.*、送了回 400；只有設計器讀取的人只有 design.read；
    /// 有設計器新增或修改權的人多 design.write（mcp3b），只勾它不勾 design.read 回 400 <c>TokenScopeMissingRequired</c>。</summary>
    [Fact]
    public async Task PolicyOn_OnlyDesignersGetDesignRead()
    {
        DesignTools(true);

        (await Scopes(UserId)).Should().Equal(McpScopes.BusinessRead, McpScopes.BusinessWrite);
        await ShouldBeScopeError(await Create(UserId, McpScopes.BusinessRead, McpScopes.DesignRead), "請至少選一個可用的權杖範圍");
        Tokens(UserId).Should().Be(0);

        (await Scopes(Reader)).Should().Equal(McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead);
        (await Scopes(Designer)).Should().Equal(McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead, McpScopes.DesignWrite);
        (await Scopes("admin")).Should().Equal(McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead, McpScopes.DesignWrite);

        var created = await Create(Reader, McpScopes.DesignRead);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        (await JsonOf(created)).GetProperty("item").GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Equal(McpScopes.DesignRead);

        // 只有讀取權的人送 design.write 回範圍不可用；設計者只勾修改不勾讀取回「也要勾讀取」
        await ShouldBeScopeError(await Create(Reader, McpScopes.DesignRead, McpScopes.DesignWrite), "請至少選一個可用的權杖範圍");
        await ShouldBeScopeError(await Create(Designer, McpScopes.DesignWrite), "勾選寫入範圍時，也要勾選同一類的讀取範圍");
        Tokens(Designer).Should().Be(0);
        var write = await Create(Designer, McpScopes.DesignRead, McpScopes.DesignWrite);
        write.StatusCode.Should().Be(HttpStatusCode.Created, await write.Content.ReadAsStringAsync());
        (await JsonOf(write)).GetProperty("item").GetProperty("scopes").EnumerateArray().Select(s => s.GetString())
            .Should().Equal(McpScopes.DesignRead, McpScopes.DesignWrite);
    }

    /// <summary>設計器授權拿掉之後不再列 design.read（既有權杖不撤銷，呼叫由 behavior 擋）。</summary>
    [Fact]
    public async Task DesignerRevoked_NoLongerIssuable()
    {
        DesignTools(true);
        (await Scopes(Reader)).Should().Contain(McpScopes.DesignRead);
        Permits(db => db.Set<UserProgramPrivilege>().RemoveRange(db.Set<UserProgramPrivilege>().Where(p => p.UserId == Reader)));
        (await Scopes(Reader)).Should().NotContain(McpScopes.DesignRead);
        await ShouldBeScopeError(await Create(Reader, McpScopes.DesignRead), "請至少選一個可用的權杖範圍");
    }

    /// <summary>政策關閉時設計者也不列 design.write、送了回 400（AC-01 延伸到修改範圍）。</summary>
    [Fact]
    public async Task PolicyOff_NoDesignWrite()
    {
        (await Scopes(Designer)).Should().NotContain(McpScopes.DesignWrite);
        await ShouldBeScopeError(await Create(Designer, McpScopes.DesignRead, McpScopes.DesignWrite), "請至少選一個可用的權杖範圍");
    }

    /// <summary>英文介面的範圍錯誤訊息照語系（訊息沿用 McpTokenScopeInvalid）。</summary>
    [Fact]
    public async Task ScopeError_Localized()
    {
        var en = _app.AsUser(UserId);
        en.DefaultRequestHeaders.Add("X-Locale", "en-US");
        var res = await en.PostAsJsonAsync($"{Base}/me/mcp/tokens", new
        {
            name = "x", scopes = new[] { McpScopes.DesignRead }, expiresOn = DateOnly.FromDateTime(DateTime.Now).AddDays(10).ToString("yyyy-MM-dd"),
            password = Password,
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(res)).GetProperty("errors").GetProperty("scopes")[0].GetString().Should().MatchRegex("^[ -~]+$");
    }
}
