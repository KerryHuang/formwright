using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.McpService;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// mcp3a 設計讀取工具經正式 <c>/mcp</c>（mcp3 設計 §7.8，AC-01、AC-03、AC-04、AC-05）：政策開關、設計定義與「不提供給 AI」標示、
/// 分段讀與大小上限、積木包清單只給系統管理員。人名、模組與值全是虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpDesignReadToolsApiTests : IAsyncLifetime
{
    private const string Designer = "mcp-designer";
    private const string SecretId = "Q987654321", SecretSalary = "8765432";
    private static readonly string DesignScopes = McpScopes.Join([McpScopes.BusinessRead, McpScopes.DesignRead]);

    private TestApp _app = null!;
    private HttpClient _admin = null!;
    private string _module = "";
    private long _idField, _salaryField, _yearlyField, _plainField;

    public async Task InitializeAsync()
    {
        _app = NewApp();
        EnableMcp(_app);
        DesignTools(true);
        _admin = _app.AsUser();
        EnsureUser(_app, Designer);
        Permits(db => db.Set<UserProgramPrivilege>().Add(
            new UserProgramPrivilege { UserId = Designer, ProgramCode = SystemProgramCodes.Designer, CanRead = true }));

        // 啟用中、有資料的模組：「身分證字號」與「月薪」標了不提供給 AI，「年薪」公式引用月薪
        _module = await CreateModule(_admin);
        var title = await TitleKey(_admin, _module);
        string idKey, salaryKey;
        (_idField, idKey, _) = await AddField(_admin, _module, "text");
        (_salaryField, salaryKey, _) = await AddField(_admin, _module, "decimal");
        (_yearlyField, _, _) = await AddField(_admin, _module, "formula", new { formula = $"{{{_salaryField}}} * 12", resultType = "number", scale = 0 });
        (_plainField, _, _) = await AddField(_admin, _module, "text");
        Permits(db =>
        {
            foreach (var f in db.Set<Field>().Where(f => f.Id == _idField || f.Id == _salaryField)) f.ExcludeFromAi = true;
        });
        await Activate(_admin, _module);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{_module}/records",
            new { values = new Dictionary<string, object> { [title] = "測試員工甲", [idKey] = SecretId, [salaryKey] = decimal.Parse(SecretSalary) } });
        res.EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _app.Dispose();
        return Task.CompletedTask;
    }

    private void DesignTools(bool on) => SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, on ? "true" : "false");

    private void Permits(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private static async Task<JsonElement> Call(McpClient client, string tool, object? args = null)
    {
        var dict = args is null ? null : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args));
        return (await client.CallToolAsync(tool, dict)).StructuredContent!.Value;
    }

    private static string? Code(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null;

    private static JsonElement Ok(JsonElement r)
    {
        Code(r).Should().BeNull(r.GetRawText());
        return r;
    }

    private static IEnumerable<JsonElement> FieldsOf(JsonElement r) =>
        r.GetProperty("data").GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray());

    /// <summary>管理員建一張計數報表（主模組是 <see cref="_module"/>），回報表 id。</summary>
    private async Task<long> CreateReport()
    {
        var created = await _admin.PostAsJsonAsync($"{Base}/reports", new
        {
            name = "員工筆數",
            definition = new Dictionary<string, object?>
            {
                ["version"] = 1, ["mainModuleKey"] = _module, ["child"] = null, ["columns"] = Array.Empty<object>(),
                ["groups"] = Array.Empty<object>(),
                ["measures"] = new object[] { new { id = "n", kind = "countMain", field = (object?)null, condition = (object?)null } },
                ["filters"] = Array.Empty<object>(), ["primaryDateField"] = null, ["dateRange"] = null,
                ["sort"] = Array.Empty<object>(), ["viz"] = "table",
            },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await JsonOf(created)).GetProperty("id").GetInt64();
    }

    private List<AuditLogEntry> Audits(string action) =>
        Query(_app, db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToList());

    // ───────── AC-01 開關 ─────────

    /// <summary>
    /// AC-01：政策關閉時，已有 design.read 的權杖呼叫設計工具回 forbidden「系統管理員已關閉 AI 設計器工具」、稽核被拒原因 designToolsDisabled、
    /// 計入今日次數；tools/list 和開啟時相同；同一把權杖的業務工具照常；whoami 回 designToolsEnabled。
    /// </summary>
    [Fact]
    public async Task PolicyOff_DesignToolsForbidden_ListUnchanged_BusinessToolsWork()
    {
        var (raw, tokenId) = IssueToken(_app, "admin", DesignScopes);
        await using var client = await ConnectAsync(_app, raw);
        var listedOn = (await client.ListToolsAsync()).Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
        listedOn.Should().Contain(["list_design_modules", "describe_module_design", "describe_report", "list_groups", "list_apps", "list_modules"]);
        (await Call(client, "whoami")).GetProperty("data").GetProperty("designToolsEnabled").GetBoolean().Should().BeTrue();

        DesignTools(false);
        var denied = await Call(client, "list_design_modules");
        Code(denied).Should().Be(McpErrorCodes.Forbidden);
        denied.GetProperty("error").GetProperty("message").GetString().Should().Be("系統管理員已關閉 AI 設計器工具");
        Code(await Call(client, "describe_module_design", new { moduleKey = _module })).Should().Be(McpErrorCodes.Forbidden);

        (await client.ListToolsAsync()).Select(t => t.Name).Order(StringComparer.Ordinal).Should().Equal(listedOn);
        Ok(await Call(client, "list_modules"));
        (await Call(client, "whoami")).GetProperty("data").GetProperty("designToolsEnabled").GetBoolean().Should().BeFalse();

        var row = Audits("mcp.listDesignModules").Single(a => a.TokenId == tokenId);
        (row.Result, row.ReasonCode, row.Channel).Should().Be((AuditResult.Denied, McpMessages.ReasonDesignToolsDisabled, AuditChannel.Mcp));
        var tokens = await JsonOf(await _admin.GetAsync($"{Base}/me/mcp/tokens"));
        var today = Query(_app, db => db.Set<AuditLogEntry>().Count(a => a.TokenId == tokenId && a.Action.StartsWith("mcp.") && a.Action != "mcp.access"));
        tokens.EnumerateArray().Single(t => t.GetProperty("id").GetInt64() == tokenId).GetProperty("todayCalls").GetInt32().Should().Be(today);
    }

    /// <summary>政策存了壞值：設計工具當成關閉（fail closed），英文介面訊息照語系。</summary>
    [Fact]
    public async Task PolicyBadValue_FailsClosed_Localized()
    {
        SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, "yes-please");
        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw, locale: "en-US");
        var r = await Call(client, "list_groups");
        Code(r).Should().Be(McpErrorCodes.Forbidden);
        r.GetProperty("error").GetProperty("message").GetString().Should().Be("The system administrator has turned off the AI designer tools");
    }

    /// <summary>只在讀 <c>mcp.designToolsEnabled</c> 時丟例外的政策讀取（模擬資料庫讀不到這一列）；其他政策照實讀。</summary>
    private sealed class DesignPolicyDownReader(PolicyReader inner) : IPolicyReader
    {
        private static PolicyDefinition Guard(PolicyDefinition def) =>
            def.Code == PolicyCatalog.McpDesignToolsEnabled.Code ? throw new InvalidOperationException("db down") : def;
        public Task<PolicyResolution> ResolveAsync(PolicyDefinition def, long? moduleId, CancellationToken ct) => inner.ResolveAsync(Guard(def), moduleId, ct);
        public Task<int> IntAsync(PolicyDefinition def, long? moduleId, CancellationToken ct) => inner.IntAsync(Guard(def), moduleId, ct);
        public Task<bool> BoolAsync(PolicyDefinition def, long? moduleId, CancellationToken ct) => inner.BoolAsync(Guard(def), moduleId, ct);
        public Task<string> ChoiceAsync(PolicyDefinition def, long? moduleId, CancellationToken ct) => inner.ChoiceAsync(Guard(def), moduleId, ct);
        public Task<IReadOnlyList<string>> ListAsync(PolicyDefinition def, long? moduleId, CancellationToken ct) => inner.ListAsync(Guard(def), moduleId, ct);
        public void Invalidate() => inner.Invalidate();
    }

    /// <summary>讀政策丟例外（不是存了壞值）：設計工具當成關閉、whoami 回 designToolsEnabled=false；業務工具照常（審查 S1）。</summary>
    [Fact]
    public async Task PolicyReadThrows_FailsClosed_BusinessToolsWork()
    {
        using var app = NewApp(services: s => s.AddScoped<IPolicyReader>(sp =>
            new DesignPolicyDownReader(ActivatorUtilities.CreateInstance<PolicyReader>(sp))));
        EnableMcp(app);
        SetPolicy(app, PolicyCatalog.McpDesignToolsEnabled, "true");
        await using var client = await ConnectAsync(app, IssueToken(app, "admin", DesignScopes).Raw);

        var denied = await Call(client, "list_design_modules");
        Code(denied).Should().Be(McpErrorCodes.Forbidden);
        denied.GetProperty("error").GetProperty("message").GetString().Should().Be("系統管理員已關閉 AI 設計器工具");
        (await Call(client, "whoami")).GetProperty("data").GetProperty("designToolsEnabled").GetBoolean().Should().BeFalse();
        Ok(await Call(client, "list_modules"));
    }

    /// <summary>設計範圍的權杖，擁有者被拿掉設計器權限：權杖照舊，呼叫由設計器 behavior 回 forbidden（通用訊息）。</summary>
    [Fact]
    public async Task OwnerWithoutDesigner_Forbidden()
    {
        await using var client = await ConnectAsync(_app, IssueToken(_app, UserId, McpScopes.DesignRead).Raw);
        var r = await Call(client, "list_design_modules");
        Code(r).Should().Be(McpErrorCodes.Forbidden);
        r.GetProperty("error").GetProperty("message").GetString().Should().NotContain("AI 設計器工具");
    }

    /// <summary>
    /// mcp3 設計 §6.2：設計者有自己的報表、拿到 design.read 權杖後被撤回全部設計器權限；權杖照舊，五個設計工具都回 forbidden，
    /// 包括一般畫面不需設計器權限的報表定義（審查 R1）。撤權前同一把權杖讀得到那張報表。
    /// </summary>
    [Fact]
    public async Task DesignerRevoked_AllDesignTools_Forbidden_IncludingOwnReport()
    {
        var reportId = await CreateReport();
        Db(_app, db => db.Set<Report>().Single(r => r.Id == reportId).OwnerUserId = Designer);
        await using var client = await ConnectAsync(_app, IssueToken(_app, Designer, McpScopes.DesignRead).Raw);
        Ok(await Call(client, "describe_report", new { reportId }));

        Permits(db => db.Set<UserProgramPrivilege>().RemoveRange(
            db.Set<UserProgramPrivilege>().Where(p => p.UserId == Designer && p.ProgramCode == SystemProgramCodes.Designer)));

        var calls = new (string Tool, object? Args)[]
        {
            ("describe_report", new { reportId }), ("list_design_modules", null), ("describe_module_design", new { moduleKey = _module }),
            ("list_groups", null), ("list_apps", null),
        };
        foreach (var (tool, args) in calls)
            Code(await Call(client, tool, args)).Should().Be(McpErrorCodes.Forbidden, tool);
    }

    // ───────── AC-03 讀設計 ─────────

    /// <summary>
    /// AC-03：啟用中、有資料、「身分證字號」標了不提供給 AI 的模組；describe_module_design 回所有欄位定義，該欄位 excludeFromAi、
    /// 引用月薪的公式 aiMasked；整份結果沒有任何記錄值；有 contentTrust。
    /// </summary>
    [Fact]
    public async Task DescribeModuleDesign_DefinitionsWithAiFlags_NoRecordValues()
    {
        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);
        var r = Ok(await Call(client, "describe_module_design", new { moduleKey = _module }));

        r.GetProperty("contentTrust").GetString().Should().Be(McpTexts.ContentTrust);
        var module = r.GetProperty("data").GetProperty("module");
        (module.GetProperty("key").GetString(), module.GetProperty("status").GetString()).Should().Be((_module, "active"));
        module.GetProperty("version").GetInt32().Should().BePositive();
        r.GetProperty("meta").GetProperty("include").EnumerateArray().Select(x => x.GetString()).Should().Equal("fields", "rules", "views");
        r.GetProperty("data").TryGetProperty("rules", out _).Should().BeTrue();
        r.GetProperty("data").TryGetProperty("views", out _).Should().BeTrue();

        var fields = FieldsOf(r).ToDictionary(f => f.GetProperty("id").GetInt64());
        fields.Keys.Should().Contain([_idField, _salaryField, _yearlyField, _plainField]);
        (fields[_idField].GetProperty("excludeFromAi").GetBoolean(), fields[_idField].GetProperty("aiMasked").GetBoolean()).Should().Be((true, true));
        (fields[_yearlyField].GetProperty("excludeFromAi").GetBoolean(), fields[_yearlyField].GetProperty("aiMasked").GetBoolean())
            .Should().Be((false, true), "公式引用不提供給 AI 的月薪");
        (fields[_plainField].GetProperty("excludeFromAi").GetBoolean(), fields[_plainField].GetProperty("aiMasked").GetBoolean()).Should().Be((false, false));
        fields[_yearlyField].GetProperty("config").GetProperty("formula").GetString().Should().Contain(_salaryField.ToString());

        var text = r.GetRawText();
        text.Should().NotContain(SecretId).And.NotContain(SecretSalary).And.NotContain("測試員工甲");

        var audit = Audits("mcp.describeModuleDesign").Last();
        (audit.Result, audit.TargetKind, audit.TargetId).Should().Be((AuditResult.Success, "module", _module));
    }

    /// <summary>
    /// aiMasked 的彙總分支：表頭的彙總加總明細裡標了不提供給 AI 的欄位，彙總與引用它的公式都標 aiMasked；
    /// 加總明細其他欄位的彙總不標（結構性判斷，同 PermissionResolver 的 AI 連帶遮罩）。
    /// </summary>
    [Fact]
    public async Task DescribeModuleDesign_RollupOverExcludedField_AiMasked()
    {
        var line = await CreateModule(_admin);
        var main = await CreateModule(_admin);
        var parentRef = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = main }, relation = "detail" });
        var cost = await AddField(_admin, line, "decimal", new { scale = 0 });
        var qty = await AddField(_admin, line, "decimal", new { scale = 0 });
        var costSum = await AddField(_admin, main, "rollup", new { rollup = new { sourceFieldId = parentRef.Id, function = "sum", aggregateFieldId = cost.Id } });
        var qtySum = await AddField(_admin, main, "rollup", new { rollup = new { sourceFieldId = parentRef.Id, function = "sum", aggregateFieldId = qty.Id } });
        var margin = await AddField(_admin, main, "formula", new { formula = $"{{{costSum.Id}}} + 1", resultType = "number", scale = 0 });
        Permits(db => db.Set<Field>().Single(f => f.Id == cost.Id).ExcludeFromAi = true);

        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);
        var fields = FieldsOf(Ok(await Call(client, "describe_module_design", new { moduleKey = main, include = new[] { "fields" } })))
            .ToDictionary(f => f.GetProperty("id").GetInt64(), f => f.GetProperty("aiMasked").GetBoolean());
        (fields[costSum.Id], fields[margin.Id], fields[qtySum.Id]).Should().Be((true, true, false));
    }

    /// <summary>彙總的來源欄位查不到（定義殘留）：無法判斷，彙總與引用它的公式都標 aiMasked（fail closed，審查 R2）。</summary>
    [Fact]
    public async Task DescribeModuleDesign_RollupSourceMissing_AiMasked()
    {
        var line = await CreateModule(_admin);
        var main = await CreateModule(_admin);
        var parentRef = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = main }, relation = "detail" });
        var qty = await AddField(_admin, line, "decimal", new { scale = 0 });
        var qtySum = await AddField(_admin, main, "rollup", new { rollup = new { sourceFieldId = parentRef.Id, function = "sum", aggregateFieldId = qty.Id } });
        var doubled = await AddField(_admin, main, "formula", new { formula = $"{{{qtySum.Id}}} * 2", resultType = "number", scale = 0 });
        const long missingSource = 987_654_321;
        Db(_app, db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == qtySum.Id);
            f.Config = f.Config with { Rollup = f.Config.Rollup! with { SourceFieldId = missingSource } };
        });
        Query(_app, db => db.Set<Field>().Any(x => x.Id == missingSource)).Should().BeFalse();

        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);
        var fields = FieldsOf(Ok(await Call(client, "describe_module_design", new { moduleKey = main, include = new[] { "fields" } })))
            .ToDictionary(f => f.GetProperty("id").GetInt64(), f => f.GetProperty("aiMasked").GetBoolean());
        (fields[qtySum.Id], fields[doubled.Id]).Should().Be((true, true));
    }

    /// <summary>只有設計器讀取的人：讀得到定義；沒有這個模組的資料讀取權，檢視段讀不到，列在 meta.unavailable，其他段照回。</summary>
    [Fact]
    public async Task DescribeModuleDesign_DesignerOnly_ViewsUnavailable()
    {
        await using var client = await ConnectAsync(_app, IssueToken(_app, Designer, McpScopes.DesignRead).Raw);
        var r = Ok(await Call(client, "describe_module_design", new { moduleKey = _module }));
        FieldsOf(r).Should().NotBeEmpty();
        r.GetProperty("meta").GetProperty("unavailable").GetProperty("views").GetString().Should().Be(McpErrorCodes.Forbidden);
        r.GetProperty("data").TryGetProperty("views", out _).Should().BeFalse();
        r.GetRawText().Should().NotContain(SecretId);
    }

    /// <summary>include：省略回預設三段、空陣列只回模組設定、其他分段；null、未知名稱或錯型別回 invalid_arguments（不略過）；不存在的模組回錯誤。</summary>
    [Fact]
    public async Task DescribeModuleDesign_IncludeSections_AndBadArguments()
    {
        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);

        var all = Ok(await Call(client, "describe_module_design",
            new { moduleKey = _module, include = new[] { "permissions", "flows", "workflow", "fields" } }));
        all.GetProperty("meta").GetProperty("include").EnumerateArray().Select(x => x.GetString())
            .Should().Equal("fields", "workflow", "flows", "permissions");
        var data = all.GetProperty("data");
        data.TryGetProperty("rules", out _).Should().BeFalse();
        data.GetProperty("workflow").ValueKind.Should().Be(JsonValueKind.Null, "沒有狀態流程");
        all.GetProperty("meta").TryGetProperty("unavailable", out _).Should().BeFalse();
        data.TryGetProperty("permissions", out _).Should().BeTrue();
        data.GetProperty("flows").EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo("events", "checks", "conversions", "approvalFlows", "printTemplates", "taskRules");

        var omitted = Ok(await Call(client, "describe_module_design", new { moduleKey = _module }));
        omitted.GetProperty("meta").GetProperty("include").EnumerateArray().Select(x => x.GetString()).Should().Equal("fields", "rules", "views");
        var bare = Ok(await Call(client, "describe_module_design", new { moduleKey = _module, include = Array.Empty<string>() }));
        bare.GetProperty("data").EnumerateObject().Select(p => p.Name).Should().Equal("module");
        bare.GetProperty("meta").GetProperty("include").GetArrayLength().Should().Be(0);
        var nullInclude = await Call(client, "describe_module_design", new { moduleKey = _module, include = (string[]?)null });
        Code(nullInclude).Should().Be(McpErrorCodes.InvalidArguments, "明確的 null 不是陣列（審查 R3）");
        nullInclude.GetRawText().Should().Contain("include");

        Code(await Call(client, "describe_module_design", new { moduleKey = _module, include = new[] { "records" } })).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call(client, "describe_module_design", new { moduleKey = _module, include = "fields" })).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call(client, "describe_module_design", new { moduleKey = _module, include = new object[] { 1 } })).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call(client, "describe_module_design")).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call(client, "describe_module_design", new { moduleKey = "no-such-module" })).Should().BeOneOf(McpErrorCodes.NotFound, McpErrorCodes.Forbidden);
    }

    // ───────── AC-04 分段讀 ─────────

    /// <summary>AC-04：設計超過 40,000 字的模組，不帶 include 回 result_too_large 與分段提示；include: ["fields"] 成功。</summary>
    [Fact]
    public async Task DescribeModuleDesign_TooLarge_SuggestsInclude()
    {
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == _module).Id);
        var longText = new string('規', 180);
        Db(_app, db =>
        {
            for (var i = 0; i < 80; i++)
            {
                var message = new I18nText();
                foreach (var locale in new[] { "zh-TW", "en-US", "th", "vi" }) message.Set(locale, $"{i}-{locale}-{longText}");
                db.Set<Rule>().Add(new Rule
                {
                    ModuleId = moduleId, Kind = RuleKind.Validation, Condition = JsonDocument.Parse("""{"all":[]}""").RootElement.Clone(),
                    Targets = [$"field:{_plainField}"], MessageI18n = message, Sequence = i + 1,
                });
            }
        });
        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);

        var big = await Call(client, "describe_module_design", new { moduleKey = _module });
        Code(big).Should().Be(McpErrorCodes.ResultTooLarge);
        big.GetProperty("error").GetProperty("hint").GetString().Should().Be(McpTexts.DescribeModuleDesignOversizeHint);

        var fields = Ok(await Call(client, "describe_module_design", new { moduleKey = _module, include = new[] { "fields" } }));
        FieldsOf(fields).Should().NotBeEmpty();
    }

    // ───────── AC-05 應用程式清單 ─────────

    /// <summary>AC-05：設計者（非系統管理員）呼叫 list_apps 回 forbidden；系統管理員成功（空系統也是合法清單）。</summary>
    [Fact]
    public async Task ListApps_SystemAdminOnly()
    {
        await using var designer = await ConnectAsync(_app, IssueToken(_app, Designer, McpScopes.DesignRead).Raw);
        Code(await Call(designer, "list_apps")).Should().Be(McpErrorCodes.Forbidden);

        await using var admin = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);
        var r = Ok(await Call(admin, "list_apps"));
        r.GetProperty("data").GetProperty("apps").ValueKind.Should().Be(JsonValueKind.Array);
        r.GetProperty("data").GetProperty("packages").ValueKind.Should().Be(JsonValueKind.Array);
    }

    // ───────── 其餘唯讀工具 ─────────

    /// <summary>list_design_modules 列草稿與啟用的模組（含 version）；list_groups 只有 id、代碼、名稱，不列成員。</summary>
    [Fact]
    public async Task ListDesignModules_IncludesDrafts_ListGroups_NoMembers()
    {
        var draft = await CreateModule(_admin);
        await using var client = await ConnectAsync(_app, IssueToken(_app, Designer, McpScopes.DesignRead).Raw);

        var modules = Ok(await Call(client, "list_design_modules")).GetProperty("data").EnumerateArray()
            .ToDictionary(m => m.GetProperty("key").GetString()!);
        modules[_module].GetProperty("status").GetString().Should().Be("active");
        modules[draft].GetProperty("status").GetString().Should().Be("draft");
        modules[draft].GetProperty("version").GetInt32().Should().BePositive();

        var groups = Ok(await Call(client, "list_groups")).GetProperty("data").EnumerateArray().ToList();
        groups.Should().NotBeEmpty();
        groups.Should().OnlyContain(g => g.EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "code", "id", "name" }));
    }

    /// <summary>describe_report：自己的報表回定義、不回資料列；不存在的回錯誤；參數錯誤回 invalid_arguments。</summary>
    [Fact]
    public async Task DescribeReport_OwnDefinition()
    {
        var reportId = await CreateReport();

        await using var client = await ConnectAsync(_app, IssueToken(_app, "admin", DesignScopes).Raw);
        var r = Ok(await Call(client, "describe_report", new { reportId }));
        r.GetProperty("data").GetProperty("definition").GetProperty("mainModuleKey").GetString().Should().Be(_module);
        r.GetRawText().Should().NotContain("測試員工甲");

        Code(await Call(client, "describe_report", new { reportId = 999_999_999 })).Should().BeOneOf(McpErrorCodes.NotFound, McpErrorCodes.Forbidden);
        Code(await Call(client, "describe_report", new { reportId = "x" })).Should().Be(McpErrorCodes.InvalidArguments);
    }
}
