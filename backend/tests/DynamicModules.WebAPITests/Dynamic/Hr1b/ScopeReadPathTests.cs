using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1b;

/// <summary>
/// T-HR12 範圍一致性：每條讀取路徑 × 每種範圍案例，看不到的那筆一律不出現（清單類）或回應和不存在的 id 一字不差（單筆類）。
/// 讀取路徑登記在 <see cref="ListPaths"/>、<see cref="IdPaths"/>、<see cref="McpIdTools"/>；範圍案例登記在 <see cref="Cases"/>。
/// 新的範圍形狀（kn2 群組讀取條件、ext2a 外部範圍）只要在 <see cref="Cases"/> 加一個案例（建模組、授權、回傳看得到與看不到的兩筆），
/// 所有路徑自動跑過；新的讀取路徑在三張表其中一張加一列。雙跑：範圍述詞走 SQL。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class ScopeReadPathTests(ScopeReadPathTests.PathApp app) : IClassFixture<ScopeReadPathTests.PathApp>
{
    private const long Missing = 999_999_999;
    private const string Viewer = "sales01";

    /// <summary>一個範圍案例建出來的世界：Viewer 看得到 Visible、看不到 Hidden（標題都是唯一字串）；Parents 是被參照的上層記錄（有的話，相關清單用）。</summary>
    public sealed record World(string Module, long TitleFieldId, long GroupFieldId, long VisibleId, string VisibleTitle, long HiddenId, string HiddenTitle,
        IReadOnlyList<long> Parents, long? ParentFieldId = null, bool VisibleIsMine = false);

    public sealed record ScopeCase(string Name, Func<PathApp, Task<World>> Build);

    /// <summary>範圍案例（kn2、ext2a 在這裡加）。</summary>
    public static readonly ScopeCase[] Cases =
    [
        new("subjectVia", BuildSubjectViaAsync),   // 報價經參照客戶的負責人（H-08），本人範圍
        new("department", BuildDepartmentAsync),   // 主體是建立者，本部門範圍（H-07）
        new("subjectField", BuildSubjectFieldAsync),   // 主體是本筆的使用者欄位，本人範圍
        new("subjectDepartment", BuildSubjectDepartmentAsync),   // 主體明指部門欄位，本部門範圍
    ];

    /// <summary>清單類：回應內文（可串多個回應）不得含看不到的標題，要含看得到的（陽性對照）。</summary>
    private static readonly (string Name, Func<HttpClient, World, Task<string>> Body)[] ListPaths =
    [
        ("list.paged", (c, w) => Text(c.GetAsync($"{Base}/modules/{w.Module}/records/paged?pagesSize=100"))),
        ("list.light (reference picker)", (c, w) => Text(c.GetAsync($"{Base}/modules/{w.Module}/records/light?size=100"))),
        ("list.keyword", (c, w) => Text(c.GetAsync($"{Base}/modules/{w.Module}/records/paged?pagesSize=100&q=" + Uri.EscapeDataString("標記")))),
        ("export.csv", (c, w) => Text(c.GetAsync($"{Base}/modules/{w.Module}/export?format=csv"))),
        ("board", (c, w) => Text(c.PostAsJsonAsync($"{Base}/modules/{w.Module}/board", new { config = new { version = 1, groupBy = w.GroupFieldId } }))),
        ("report.preview", (c, w) => Text(c.PostAsJsonAsync($"{Base}/reports/preview", ReportDef(w, columns: true)))),
        ("report.drill", DrillAsync),
        ("tasks.board (visible)", (c, w) => Text(c.PostAsJsonAsync($"{Base}/task-board/columns",
            new { config = new { version = 1, groupBy = "assignee", scope = "visible" } }))),
        ("board.mineOnly", (c, w) => Text(c.PostAsJsonAsync($"{Base}/modules/{w.Module}/board", new { config = new { version = 1, groupBy = w.GroupFieldId }, mineOnly = true }))),
        ("dashboard.card", DashboardAsync),
        ("related", async (c, w) => string.Join("\n", await Task.WhenAll(w.Parents.Select(p => Text(c.GetAsync($"{Base}/records/{p}/related/{w.ParentFieldId}/paged")))))),
    ];

    /// <summary>單筆類：看不到的 id 和不存在的 id 回應相同（狀態碼與去掉 traceId 的內文）；Control＝看得到的 id 要和不存在的不同。</summary>
    private static readonly (string Name, Func<long, HttpRequestMessage> Request, bool Control)[] IdPaths =
    [
        ("record", id => new(HttpMethod.Get, $"{Base}/records/{id}"), true),
        ("history", id => new(HttpMethod.Get, $"{Base}/records/{id}/history"), true),
        ("related.of", id => new(HttpMethod.Get, $"{Base}/records/{id}/related"), true),
        ("print", id => new(HttpMethod.Get, $"{Base}/records/{id}/print/any"), false),
        ("conversions", id => new(HttpMethod.Get, $"{Base}/records/{id}/conversions"), true),
        ("approval", id => new(HttpMethod.Get, $"{Base}/records/{id}/approval"), true),
        ("effects", id => new(HttpMethod.Get, $"{Base}/records/{id}/effects"), true),
        ("amendments", id => new(HttpMethod.Get, $"{Base}/records/{id}/amendments"), true),
        ("tasks.of", id => new(HttpMethod.Get, $"{Base}/records/{id}/tasks"), true),
        ("tasks.create", id => new(HttpMethod.Post, $"{Base}/records/{id}/tasks") { Content = JsonContent.Create(new { title = "關聯任務" }) }, false),
        ("attachment.download", id => new(HttpMethod.Get, $"{Base}/records/{id}/attachments/1/none"), false),
    ];

    /// <summary>MCP 唯讀工具：看不到的 id 和不存在的 id 回同一個錯誤碼；看得到的沒有錯誤。</summary>
    private static readonly string[] McpIdTools = ["get_record", "get_record_history", "get_record_approval"];

    public static TheoryData<string, string> ListCases() => Matrix(ListPaths.Select(p => p.Name));
    public static TheoryData<string, string> IdCases() => Matrix(IdPaths.Select(p => p.Name));
    public static TheoryData<string, string> McpCases() => Matrix(McpIdTools.Append("query_records"));

    private static TheoryData<string, string> Matrix(IEnumerable<string> paths)
    {
        var data = new TheoryData<string, string>();
        foreach (var p in paths)
            foreach (var c in Cases)
                data.Add(p, c.Name);
        return data;
    }

    [Theory]
    [MemberData(nameof(ListCases))]
    public async Task ListPath_HiddenAbsent_VisiblePresent(string path, string scopeCase)
    {
        var w = await app.WorldAsync(scopeCase);
        var body = await ListPaths.Single(p => p.Name == path).Body(app.Viewer, w);
        if (path == "related" && w.Parents.Count == 0) return;   // 沒有上層記錄的案例不適用
        body.Should().NotContain(w.HiddenTitle, $"{path} × {scopeCase}");
        if (path == "board.mineOnly" && !w.VisibleIsMine) return;   // 只看我負責的：同部門別人的那筆本來就不列，陽性對照只在看得到的那筆屬於讀者時做
        body.Should().Contain(w.VisibleTitle, $"{path} × {scopeCase}（陽性對照）");
    }

    [Theory]
    [MemberData(nameof(IdCases))]
    public async Task IdPath_HiddenSameAsMissing(string path, string scopeCase)
    {
        var w = await app.WorldAsync(scopeCase);
        var (_, request, control) = IdPaths.Single(p => p.Name == path);
        var hidden = await Snapshot(app.Viewer, request(w.HiddenId));
        var missing = await Snapshot(app.Viewer, request(Missing));
        hidden.Should().Be(missing, $"{path} × {scopeCase}");
        if (control) (await Snapshot(app.Viewer, request(w.VisibleId))).Should().NotBe(missing, $"{path} × {scopeCase}（陽性對照）");
    }

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var c in Cases) data.Add(c.Name);
        return data;
    }

    /// <summary>陽性對照：真的列印範本與真的附件，看得到的那筆拿到內容；看不到的那筆和不存在的 id 回應相同。</summary>
    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task RealPrintAndAttachment_VisibleGetsContent_HiddenSameAsMissing(string scopeCase)
    {
        var w = await app.WorldAsync(scopeCase);
        var admin = app.Admin;
        var template = "scope-sheet";
        (await admin.PostAsJsonAsync($"{Base}/modules/{w.Module}/print-templates",
            new { key = template, name = new Dictionary<string, string> { ["zh-TW"] = "範圍單" }, body = "<p>範圍列印內容</p>", active = true })).EnsureSuccessStatusCode();
        var visiblePrint = await app.Viewer.GetAsync($"{Base}/records/{w.VisibleId}/print/{template}");
        visiblePrint.StatusCode.Should().Be(HttpStatusCode.OK, scopeCase);
        (await visiblePrint.Content.ReadAsStringAsync()).Should().Contain("範圍列印內容");
        (await Snapshot(app.Viewer, new(HttpMethod.Get, $"{Base}/records/{w.HiddenId}/print/{template}")))
            .Should().Be(await Snapshot(app.Viewer, new(HttpMethod.Get, $"{Base}/records/{Missing}/print/{template}")), scopeCase);

        var field = await AddField(admin, w.Module, "attachment");
        byte[] bytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        var files = new Dictionary<long, string>();
        foreach (var id in new[] { w.VisibleId, w.HiddenId })
        {
            var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "範圍.png" } };
            var up = await admin.PostAsync($"{Base}/records/{id}/attachments/{field.Id}", form);
            up.StatusCode.Should().Be(HttpStatusCode.Created, await up.Content.ReadAsStringAsync());
            files[id] = (await JsonOf(up)).GetProperty("id").GetString()!;
        }
        var down = await app.Viewer.GetAsync($"{Base}/records/{w.VisibleId}/attachments/{field.Id}/{files[w.VisibleId]}");
        down.StatusCode.Should().Be(HttpStatusCode.OK, scopeCase);
        (await down.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);
        var hidden = files[w.HiddenId];
        (await Snapshot(app.Viewer, new(HttpMethod.Get, $"{Base}/records/{w.HiddenId}/attachments/{field.Id}/{hidden}")))
            .Should().Be(await Snapshot(app.Viewer, new(HttpMethod.Get, $"{Base}/records/{Missing}/attachments/{field.Id}/{hidden}")), scopeCase);
    }

    /// <summary>既存列試算（rows/preview 帶 recordId）：看得到的那筆照常試算；看不到的和不存在的 id 回應相同（hr1b 審查 r2 建議）。</summary>
    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task RowPreview_ExistingRecord_HiddenSameAsMissing(string scopeCase)
    {
        var w = await app.WorldAsync(scopeCase);
        HttpRequestMessage Preview(long id) => new(HttpMethod.Post, $"{Base}/modules/{w.Module}/rows/preview")
            { Content = JsonContent.Create(new { values = new Dictionary<string, object>(), recordId = id }) };
        var visible = await app.Viewer.SendAsync(Preview(w.VisibleId));
        visible.StatusCode.Should().Be(HttpStatusCode.OK, await visible.Content.ReadAsStringAsync());
        (await Snapshot(app.Viewer, Preview(w.HiddenId))).Should().Be(await Snapshot(app.Viewer, Preview(Missing)), scopeCase);
    }

    [Theory]
    [MemberData(nameof(McpCases))]
    public async Task McpRead_HiddenSameAsMissing(string tool, string scopeCase)
    {
        var w = await app.WorldAsync(scopeCase);
        var mcp = await app.McpAsync();
        if (tool == "query_records")
        {
            var text = Regex.Unescape((await Call(mcp, tool, new { moduleKey = w.Module, pageSize = 100 })).GetRawText());
            text.Should().NotContain(w.HiddenTitle).And.Contain(w.VisibleTitle);
            return;
        }
        var hidden = await Call(mcp, tool, new { recordId = w.HiddenId });
        var missing = await Call(mcp, tool, new { recordId = Missing });
        Code(hidden).Should().NotBeNull().And.Be(Code(missing), $"{tool} × {scopeCase}");
        Regex.Unescape(hidden.GetRawText()).Should().NotContain(w.HiddenTitle);
        if (tool == "get_record") Code(await Call(mcp, tool, new { recordId = w.VisibleId })).Should().BeNull();
    }

    // ---- 範圍案例 ----

    private static async Task<World> BuildSubjectViaAsync(PathApp app)
    {
        var admin = app.Admin;
        var customer = await CreateModule(admin);
        var customerTitle = await TitleKey(admin, customer);
        var owner = await AddField(admin, customer, "user");
        var quote = await CreateModule(admin);
        var quoteTitle = await TitleKey(admin, quote);
        var reference = await AddField(admin, quote, "reference", new { refTarget = new { kind = "module", key = customer } });
        var group = await AddField(admin, quote, "user");
        await Activate(admin, customer);
        await Activate(admin, quote);
        app.GrantBusinessGroups(customer);
        app.GrantBusinessGroups(quote);
        (await admin.PutAsJsonAsync($"{Base}/modules/{customer}/subject", new { personFieldId = owner.Id })).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"{Base}/modules/{quote}/subject", new { personFieldId = reference.Id })).EnsureSuccessStatusCode();
        app.ScopeFor(Viewer, quote, DataScope.Own);

        var mine = await CreateAsync(admin, customer, new() { [customerTitle] = "客戶甲", [owner.Key] = Viewer });
        var others = await CreateAsync(admin, customer, new() { [customerTitle] = "客戶乙", [owner.Key] = "sales03" });
        var visible = await CreateAsync(admin, quote, new() { [quoteTitle] = "標記可見經參照", [reference.Key] = mine.ToString() });
        var hidden = await CreateAsync(admin, quote, new() { [quoteTitle] = "標記隱藏經參照", [reference.Key] = others.ToString() });
        await TasksAsync(admin, (visible, "標記可見經參照"), (hidden, "標記隱藏經參照"));
        return new World(quote, TitleId(quoteTitle), group.Id, visible, "標記可見經參照", hidden, "標記隱藏經參照", [mine, others], reference.Id, VisibleIsMine: true);
    }

    private static async Task<World> BuildDepartmentAsync(PathApp app)
    {
        var admin = app.Admin;
        app.EnsureDepartments();
        var module = await CreateModule(admin);
        var title = await TitleKey(admin, module);
        var group = await AddField(admin, module, "user");
        await Activate(admin, module);
        app.GrantBusinessGroups(module);
        foreach (var u in new[] { Viewer, "sales02", "planner01" }) app.ScopeFor(u, module, DataScope.Department);
        var visible = await CreateAsync(app.AsUser("sales02"), module, new() { [title] = "標記可見同部門" });
        var hidden = await CreateAsync(app.AsUser("planner01"), module, new() { [title] = "標記隱藏別部門" });
        await TasksAsync(admin, (visible, "標記可見同部門"), (hidden, "標記隱藏別部門"));
        return new World(module, TitleId(title), group.Id, visible, "標記可見同部門", hidden, "標記隱藏別部門", []);
    }

    private static async Task<World> BuildSubjectFieldAsync(PathApp app)
    {
        var admin = app.Admin;
        var module = await CreateModule(admin);
        var title = await TitleKey(admin, module);
        var person = await AddField(admin, module, "user");
        await Activate(admin, module);
        app.GrantBusinessGroups(module);
        (await admin.PutAsJsonAsync($"{Base}/modules/{module}/subject", new { personFieldId = person.Id })).EnsureSuccessStatusCode();
        app.ScopeFor(Viewer, module, DataScope.Own);
        // 兩筆都由管理員建立：看得到與否只看人員欄位，不看建立者
        var visible = await CreateAsync(admin, module, new() { [title] = "標記可見人員欄位", [person.Key] = Viewer });
        var hidden = await CreateAsync(admin, module, new() { [title] = "標記隱藏人員欄位", [person.Key] = "sales03" });
        await TasksAsync(admin, (visible, "標記可見人員欄位"), (hidden, "標記隱藏人員欄位"));
        return new World(module, TitleId(title), person.Id, visible, "標記可見人員欄位", hidden, "標記隱藏人員欄位", [], VisibleIsMine: true);
    }

    private static async Task<World> BuildSubjectDepartmentAsync(PathApp app)
    {
        var admin = app.Admin;
        var (sales, prod) = app.EnsureDepartments();
        var module = await CreateModule(admin);
        var title = await TitleKey(admin, module);
        var group = await AddField(admin, module, "user");
        var dept = await AddField(admin, module, "reference", new { refTarget = new { kind = "entity", key = "department" } });
        await Activate(admin, module);
        app.GrantBusinessGroups(module);
        (await admin.PutAsJsonAsync($"{Base}/modules/{module}/subject", new { departmentFieldId = dept.Id })).EnsureSuccessStatusCode();
        app.ScopeFor(Viewer, module, DataScope.Department);
        // 兩筆都由管理員建立：看得到與否只看部門欄位
        var visible = await CreateAsync(admin, module, new() { [title] = "標記可見部門欄位", [dept.Key] = sales.ToString() });
        var hidden = await CreateAsync(admin, module, new() { [title] = "標記隱藏部門欄位", [dept.Key] = prod.ToString() });
        await TasksAsync(admin, (visible, "標記可見部門欄位"), (hidden, "標記隱藏部門欄位"));
        return new World(module, TitleId(title), group.Id, visible, "標記可見部門欄位", hidden, "標記隱藏部門欄位", []);
    }

    // ---- 工具 ----

    /// <summary>每筆記錄掛一張未指派的任務（標題含記錄標題）：讀者只能經記錄的資料範圍看到它（看板設計 §4.4）。</summary>
    private static async Task TasksAsync(HttpClient admin, params (long Id, string Title)[] records)
    {
        foreach (var (id, title) in records)
        {
            var res = await admin.PostAsJsonAsync($"{Base}/records/{id}/tasks", new { title = "任務" + title });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        }
    }

    private static long TitleId(string titleKey) => long.Parse(titleKey["f_".Length..]);

    private static async Task<long> CreateAsync(HttpClient c, string module, Dictionary<string, object> values)
    {
        var res = await c.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static async Task<string> Text(Task<HttpResponseMessage> call)
    {
        var res = await call;
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return Regex.Unescape(text);   // JSON 的 \uXXXX 轉回中文再比對
    }

    private static async Task<string> Snapshot(HttpClient c, HttpRequestMessage request)
    {
        var res = await c.SendAsync(request);
        var text = Regex.Replace(await res.Content.ReadAsStringAsync(), "\"traceId\":\"[^\"]*\"", "\"traceId\":\"\"");
        return $"{(int)res.StatusCode} {text}";
    }

    private static Dictionary<string, object?> ReportDef(World w, bool columns) => new()
    {
        ["version"] = 1, ["mainModuleKey"] = w.Module, ["child"] = null,
        ["columns"] = columns ? new object[] { new { source = "main", fieldId = w.TitleFieldId, viaFieldId = (long?)null } } : Array.Empty<object>(),
        ["groups"] = columns ? Array.Empty<object>() : new object[] { new { field = new { source = "main", fieldId = w.TitleFieldId, viaFieldId = (long?)null }, bucket = (string?)null } },
        ["measures"] = columns ? Array.Empty<object>() : new object[] { new { id = "n", kind = "countMain", field = (object?)null, condition = (object?)null } },
        ["filters"] = Array.Empty<object>(), ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
    };

    /// <summary>報表下鑽：讀者自己建一份依標題分組的報表，對兩個標題各下鑽一次。</summary>
    private static async Task<string> DrillAsync(HttpClient c, World w)
    {
        var created = await c.PostAsJsonAsync($"{Base}/reports", new { name = "範圍下鑽 " + w.Module, definition = ReportDef(w, columns: false) });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        var run = await Text(c.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }));
        var hidden = await Text(c.PostAsJsonAsync($"{Base}/reports/{id}/drill", new { groupKeys = new[] { w.HiddenTitle } }));
        var visible = await Text(c.PostAsJsonAsync($"{Base}/reports/{id}/drill", new { groupKeys = new[] { w.VisibleTitle } }));
        return string.Join("\n", run, hidden, visible);
    }

    /// <summary>儀表板：讀者自己建依標題分組的報表，放進自己的儀表板後執行卡片。</summary>
    private static async Task<string> DashboardAsync(HttpClient c, World w)
    {
        var report = await c.PostAsJsonAsync($"{Base}/reports", new { name = "範圍儀表板 " + w.Module, definition = ReportDef(w, columns: false) });
        report.StatusCode.Should().Be(HttpStatusCode.Created, await report.Content.ReadAsStringAsync());
        var reportId = (await JsonOf(report)).GetProperty("id").GetInt64();
        var card = new { id = "c", reportId, title = (string?)null, viz = "table", x = 0, y = 0, w = 6, h = 3, options = new { } };
        var board = await c.PostAsJsonAsync($"{Base}/dashboards", new { name = "範圍儀表板 " + w.Module, layout = new { cards = new[] { card } } });
        board.StatusCode.Should().Be(HttpStatusCode.Created, await board.Content.ReadAsStringAsync());
        var boardId = (await JsonOf(board)).GetProperty("id").GetInt64();
        return await Text(c.PostAsJsonAsync($"{Base}/dashboards/{boardId}/cards/c/run", new { filterRange = (object?)null }));
    }

    private static async Task<JsonElement> Call(McpClient mcp, string tool, object args)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args));
        return (await mcp.CallToolAsync(tool, dict)).StructuredContent!.Value;
    }

    private static string? Code(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null;

    /// <summary>每個範圍案例只建一次；MCP 連線共用。</summary>
    public sealed class PathApp : IAsyncLifetime, IDisposable
    {
        /// <summary>MCP 要 NewApp 的連線設定（本機埠），所以包一個 TestApp 而不是繼承。</summary>
        public TestApp App { get; } = NewApp();
        private readonly Dictionary<string, Task<World>> _worlds = [];
        private readonly SemaphoreSlim _gate = new(1, 1);
        private McpClient? _mcp;
        private (long Sales, long Prod)? _departments;

        public HttpClient Admin { get; private set; } = null!;
        public HttpClient Viewer { get; private set; } = null!;

        public Task InitializeAsync()
        {
            Admin = App.AsUser();
            Viewer = App.AsUser(ScopeReadPathTests.Viewer);
            EnableMcp(App);
            EnsureUser(App, ScopeReadPathTests.Viewer, u => u.IsDemoAccount = false);   // 示範帳號不能用 MCP
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_mcp is not null) await _mcp.DisposeAsync();
        }

        public void Dispose() => App.Dispose();

        public HttpClient AsUser(string user) => App.AsUser(user);

        public void GrantBusinessGroups(string moduleKey) => App.GrantBusinessGroups(moduleKey);

        /// <summary>直接改資料；授權與組織資料要經 SaveForTests 才寫得進去。</summary>
        private void WithDb(Action<DynamicModules.Domain.Data.DynamicDbContext> act)
        {
            using var scope = App.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>();
            act(db);
            db.SaveForTests();
        }

        public async Task<World> WorldAsync(string name)
        {
            await _gate.WaitAsync();
            try
            {
                if (!_worlds.TryGetValue(name, out var task))
                    _worlds[name] = task = Cases.Single(c => c.Name == name).Build(this);
                return await task;
            }
            finally { _gate.Release(); }
        }

        public async Task<McpClient> McpAsync() => _mcp ??= await ConnectAsync(App, IssueToken(App, ScopeReadPathTests.Viewer).Raw);

        public void ScopeFor(string user, string moduleKey, DataScope scope) => WithDb( db =>
        {
            var m = db.Set<Module>().Single(x => x.Key == moduleKey);
            foreach (var groupId in db.Set<UserGroupMapping>().Where(x => x.UserId == user).Select(x => x.GroupId).ToList())
            {
                var existing = db.Set<ModuleDataScope>().SingleOrDefault(x => x.ModuleId == m.Id && x.GroupId == groupId);
                if (existing is null) db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = m.Id, GroupId = groupId, Scope = scope });
                else existing.Scope = scope;
            }
        });

        /// <summary>業務部（sales01、sales02）與生產部（planner01）。</summary>
        public (long Sales, long Prod) EnsureDepartments()
        {
            if (_departments is { } done) return done;
            WithDb(db =>
            {
                var sales = new Department { Code = "t12-sales", NameI18n = new() };
                var prod = new Department { Code = "t12-prod", NameI18n = new() };
                db.Set<Department>().AddRange(sales, prod);
                db.SaveChanges();
                db.Set<UserDepartment>().AddRange(
                    new UserDepartment { UserId = ScopeReadPathTests.Viewer, DepartmentId = sales.Id },
                    new UserDepartment { UserId = "sales02", DepartmentId = sales.Id },
                    new UserDepartment { UserId = "planner01", DepartmentId = prod.Id });
                _departments = (sales.Id, prod.Id);
            });
            return _departments!.Value;
        }
    }
}
