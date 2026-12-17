using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Board;

/// <summary>
/// 記錄看板（階段 5 設計 §6、§26 T-V01～T-V06）：檢視 CRUD 的看板設定、看板 API 的欄、轉移、欄數上限、欄位遮罩、分頁，
/// 以及拖拉時送的一般 PUT 照舊擋未定義與需簽核的轉移。
/// </summary>
[Trait("Category", "Postgres")]
public class BoardApiTests(BoardTestApp app) : IClassFixture<BoardTestApp>
{
    private readonly HttpClient _admin = app.AsUser();
    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private sealed record Rig(
        string Key, long ModuleId, string Title, (long Id, string Key) Status, long New, long Doing, long Pending, long Done, long Auto,
        (long Id, string Key) Category, long CatA, long CatB, long CatC, (long Id, string Key) Owner, (long Id, string Key) Amount,
        (long Id, string Key) Secret, (long Id, string Key) Note);

    private async Task<long> Option(long fieldId, string label) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = "blue" })))
        .GetProperty("id").GetInt64();

    private async Task<long> Group(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
        .Single(g => g.GetProperty("key").GetString() == key).GetProperty("id").GetInt64();

    private void Db(Action<DynamicDbContext> change)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    /// <summary>
    /// 模組：狀態（新建 → 處理中 → 待核准［需簽核］、處理中 → 已完成［限業務主管］、新建 → 自動完成［自動轉移］）、類別（甲乙丙，丙只開給業務主管）、
    /// 負責人、金額、機密（業務看不到）、備註。業務沒有金額權限（pricing），業務主管全部都有。
    /// </summary>
    private async Task<Rig> SetupAsync()
    {
        var key = await CreateModule(_admin);
        var status = await AddField(_admin, key, "enum", new { isFilterable = true });
        var n = await Option(status.Id, "新建");
        var p = await Option(status.Id, "處理中");
        var a = await Option(status.Id, "待核准");
        var d = await Option(status.Id, "已完成");
        var x = await Option(status.Id, "自動完成");
        var category = await AddField(_admin, key, "enum", new { isFilterable = true });
        var ca = await Option(category.Id, "甲");
        var cb = await Option(category.Id, "乙");
        var cc = await Option(category.Id, "丙");
        var owner = await AddField(_admin, key, "user", new { isFilterable = true });
        var amount = await AddField(_admin, key, "currency", new { scale = 0 });
        var secret = await AddField(_admin, key, "text");
        var note = await AddField(_admin, key, "text", new { isSortable = true });
        await Activate(_admin, key);
        var sales = await Group("sales");
        var manager = await Group("sales-manager");
        var all = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = true, approve = true };
        var noPricing = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = false, approve = false };
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/permissions", new
        {
            groups = new[] { new { groupId = sales, privileges = noPricing, scope = "all" }, new { groupId = manager, privileges = all, scope = "all" } },
            users = Array.Empty<object>(),
            fields = new[] { new { fieldId = secret.Id, groupId = sales, access = "hidden" } },
            options = new[] { new { optionId = cc, groupIds = new[] { manager } } }
        })).EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = n,
            states = new object[] { new { optionId = n }, new { optionId = p }, new { optionId = a }, new { optionId = d }, new { optionId = x } },
            transitions = new[]
            {
                new { from = n, to = p, groupIds = Array.Empty<long>() }, new { from = p, to = a, groupIds = Array.Empty<long>() },
                new { from = p, to = d, groupIds = new[] { manager } }, new { from = n, to = x, groupIds = Array.Empty<long>() }
            }
        })).EnsureSuccessStatusCode();
        var moduleId = 0L;
        // 需簽核與自動轉移由積木包宣告（設計器不能設 auto），直接改庫等同積木包宣告的結果
        Db(db =>
        {
            var wf = db.Set<Workflow>().Single(w => w.StatusFieldId == status.Id);
            moduleId = wf.ModuleId;
            wf.Transitions = wf.Transitions.Select(t =>
                t.From == p && t.To == a ? t with { Approval = new TransitionApproval(true) }
                : t.From == n && t.To == x ? t with { Auto = new AutoTransitionRule(0, AutoTransitionRule.All, 0, AutoTransitionRule.Gte, null, 1) }
                : t).ToList();
        });
        return new Rig(key, moduleId, await TitleKey(_admin, key), (status.Id, status.Key), n, p, a, d, x, (category.Id, category.Key), ca, cb, cc,
            (owner.Id, owner.Key), (amount.Id, amount.Key), (secret.Id, secret.Key), (note.Id, note.Key));
    }

    private static async Task<JsonElement> CreateAsync(HttpClient c, Rig r, Dictionary<string, object?> values)
    {
        var res = await c.PostAsJsonAsync($"{Base}/modules/{r.Key}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static Task<HttpResponseMessage> BoardAsync(HttpClient c, string key, object body) =>
        c.PostAsJsonAsync($"{Base}/modules/{key}/board", body);

    private static async Task<JsonElement> BoardOkAsync(HttpClient c, string key, object body)
    {
        var res = await BoardAsync(c, key, body);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement Column(JsonElement board, string key) =>
        board.GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);

    private static string Errors(JsonElement body) => body.GetProperty("errors").GetRawText();

    // ---- T-V01 ----

    [Fact]
    public async Task TV01_BoardView_GroupByMustBeStatusEnumUserOrReference()
    {
        var r = await SetupAsync();
        var manager = app.AsUser("manager01");
        object View(object config, object? columns = null, string display = "board") => new
        {
            name = Zh("看板"), shared = false, columns = columns ?? Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false, display, config
        };

        var text = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = r.Note.Id }));
        text.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Errors(await JsonOf(text)).Should().Contain("分欄欄位要是參照欄位，或已開啟篩選或排序的狀態、單選、使用者欄位");
        // 單選欄沒開篩選或排序就沒有索引，不能分欄（否則全部卡片會落到「未指定」）
        var plain = await AddField(_admin, r.Key, "enum");
        var unindexed = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = plain.Id }));
        unindexed.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var ok = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views",
            View(new { version = 1, groupBy = r.Status.Id, cardFields = new[] { r.Amount.Id, r.Owner.Id }, colorBy = r.Category.Id }));
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        var view = await JsonOf(ok);
        view.GetProperty("display").GetString().Should().Be("board");
        view.GetProperty("config").GetProperty("groupBy").GetInt64().Should().Be(r.Status.Id);
        view.GetProperty("config").GetProperty("cardFields").EnumerateArray().Select(x => x.GetInt64()).Should().Equal(r.Amount.Id, r.Owner.Id);
        view.GetProperty("columns").GetArrayLength().Should().Be(0);

        // 卡片欄位超過 6 個、未知鍵、舊顯示方式帶設定、日曆（v2）、看板帶欄位清單都拒收
        var seven = Enumerable.Repeat(r.Owner.Id, 1).Concat([r.Amount.Id, r.Note.Id, r.Category.Id, r.Status.Id, r.Secret.Id, long.Parse(r.Title[2..])]).ToArray();
        var many = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = r.Status.Id, cardFields = seven }));
        many.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Errors(await JsonOf(many)).Should().Contain("卡片最多顯示 6 個欄位");
        var unknown = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = r.Status.Id, lanes = 3 }));
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var calendar = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = r.Status.Id }, display: "calendar"));
        calendar.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var withColumns = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = r.Status.Id }, new[] { r.Note.Id }));
        withColumns.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var listWithConfig = await manager.PostAsJsonAsync($"{Base}/modules/{r.Key}/views",
            View(new { version = 1, groupBy = r.Status.Id }, new[] { r.Note.Id }, display: "list"));
        listWithConfig.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 看不到的欄位視同不存在：業務不能用「機密」分欄、也不能放進卡片
        var sales = app.AsUser("sales01");
        var hidden = await sales.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", View(new { version = 1, groupBy = r.Status.Id, cardFields = new[] { r.Secret.Id } }));
        hidden.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 清單也列出看板檢視；改成清單時設定清掉
        var listed = await JsonOf(await manager.GetAsync($"{Base}/modules/{r.Key}/views"));
        listed.EnumerateArray().Should().ContainSingle(v => v.GetProperty("display").GetString() == "board");
        var id = view.GetProperty("id").GetInt64();
        var toList = await manager.PutAsJsonAsync($"{Base}/views/{id}", new
        {
            name = Zh("改回清單"), columns = new[] { r.Note.Id }, sort = Array.Empty<object>(), isDefault = false, display = "list"
        });
        toList.StatusCode.Should().Be(HttpStatusCode.OK, await toList.Content.ReadAsStringAsync());
        var back = await JsonOf(toList);
        back.GetProperty("display").GetString().Should().Be("list");
        (!back.TryGetProperty("config", out var cfg) || cfg.ValueKind == JsonValueKind.Null).Should().BeTrue();
    }

    [Fact]
    public async Task TV01_SharedBoard_ReferencingHiddenField_CannotBeChangedByThoseWhoCannotSeeIt()
    {
        var r = await SetupAsync();
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", new
        {
            name = Zh("共用看板"), shared = true, columns = Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false,
            display = "board", config = new { version = 1, groupBy = r.Status.Id, cardFields = new[] { r.Secret.Id } }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        // 業務看得到這份共用看板，但卡片欄位裡的「機密」被剔除
        var listed = (await JsonOf(await app.AsUser("sales01").GetAsync($"{Base}/modules/{r.Key}/views"))).EnumerateArray()
            .Single(v => v.GetProperty("id").GetInt64() == id);
        listed.GetProperty("config").GetProperty("cardFields").GetArrayLength().Should().Be(0);

        // 業務就算有設計器的修改權，也不能存回這份共用看板（存回會連帶拿掉「機密」，影響所有人）
        var control = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", new
        {
            name = Zh("對照看板"), shared = true, columns = Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false,
            display = "board", config = new { version = 1, groupBy = r.Status.Id }
        });
        control.StatusCode.Should().Be(HttpStatusCode.Created, await control.Content.ReadAsStringAsync());
        var controlId = (await JsonOf(control)).GetProperty("id").GetInt64();
        object Edit(string name) => new
        {
            name = Zh(name), columns = Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false,
            display = "board", config = new { version = 1, groupBy = r.Status.Id, cardFields = Array.Empty<long>() }
        };
        Db(db => db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
            { UserId = "sales01", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true }));
        try
        {
            var sales = app.AsUser("sales01");
            // 對照：沒引用隱藏欄位的共用看板，業務照常能改（證明設計器權限有生效，下面的 403 是隱藏欄位擋的）
            var ok = await sales.PutAsJsonAsync($"{Base}/views/{controlId}", Edit("對照改過"));
            ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            var put = await sales.PutAsJsonAsync($"{Base}/views/{id}", Edit("業務改過"));
            put.StatusCode.Should().Be(HttpStatusCode.Forbidden, await put.Content.ReadAsStringAsync());
        }
        finally
        {
            Db(db => db.Set<UserProgramPrivilege>().RemoveRange(
                db.Set<UserProgramPrivilege>().Where(x => x.UserId == "sales01" && x.ProgramCode == SystemProgramCodes.Designer)));
        }
        var stored = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{r.Key}/views"))).EnumerateArray()
            .Single(v => v.GetProperty("id").GetInt64() == id);
        stored.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("共用看板");
        stored.GetProperty("config").GetProperty("cardFields").EnumerateArray().Select(x => x.GetInt64()).Should().Equal(r.Secret.Id);
    }

    // ---- 審查 r1 必修 2：可不可以拖和一般寫入用同一套「可寫」判斷 ----

    /// <summary>照狀態流程一步步改狀態（一般 PUT），回傳最新版本。</summary>
    private static async Task<string> MoveStatusAsync(HttpClient c, Rig r, JsonElement created, params long[] path)
    {
        var id = created.GetProperty("id").GetInt64();
        var version = created.GetProperty("rowVersion").GetString()!;
        foreach (var to in path)
        {
            var res = await c.PutAsJsonAsync($"{Base}/records/{id}",
                new { values = new Dictionary<string, object> { [r.Status.Key] = $"opt_{to}" }, rowVersion = version });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            version = (await JsonOf(res)).GetProperty("rowVersion").GetString()!;
        }
        return version;
    }

    [Fact]
    public async Task CanMove_LockedWorkflowState_OnlyTheStatusFieldIsWritable()
    {
        var r = await SetupAsync();
        // 「已完成」是唯讀狀態：記錄停在這裡時只能改狀態欄，改類別會被一般寫入忽略
        Db(db =>
        {
            var wf = db.Set<Workflow>().Single(w => w.StatusFieldId == r.Status.Id);
            wf.States = wf.States.Select(s => s.OptionId == r.Done ? s with { ReadOnly = true } : s).ToList();
        });
        var open = (await CreateAsync(_admin, r, new() { [r.Title] = "進行中", [r.Category.Key] = $"opt_{r.CatA}" })).GetProperty("id").GetInt64();
        var doneRecord = await CreateAsync(_admin, r, new() { [r.Title] = "已完成", [r.Category.Key] = $"opt_{r.CatA}" });
        var done = doneRecord.GetProperty("id").GetInt64();
        await MoveStatusAsync(app.AsUser("manager01"), r, doneRecord, r.Doing, r.Done);

        var board = await BoardOkAsync(_admin, r.Key, new { config = new { version = 1, groupBy = r.Category.Id } });
        bool CanMove(long id) => Column(board, $"opt_{r.CatA}").GetProperty("cards").EnumerateArray()
            .Single(c => c.GetProperty("record").GetProperty("id").GetInt64() == id).GetProperty("canMove").GetBoolean();
        CanMove(open).Should().BeTrue();
        CanMove(done).Should().BeFalse("唯讀狀態下類別不可寫，拖過去一般寫入會忽略它");

        // 依狀態分欄時，唯讀狀態的卡片仍可移（狀態欄本身可寫）
        var byStatus = await BoardOkAsync(_admin, r.Key, new { config = new { version = 1, groupBy = r.Status.Id } });
        Column(byStatus, $"opt_{r.Done}").GetProperty("cards").EnumerateArray().Single().GetProperty("canMove").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task CanMove_ReadOnlyGroupByField_NothingIsDroppable()
    {
        var r = await SetupAsync();
        await CreateAsync(_admin, r, new() { [r.Title] = "一號", [r.Category.Key] = $"opt_{r.CatA}" });
        Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == r.Category.Id);
            f.Config = f.Config with { ReadOnly = true };
        });
        var board = await BoardOkAsync(_admin, r.Key, new { config = new { version = 1, groupBy = r.Category.Id } });
        board.GetProperty("canEdit").GetBoolean().Should().BeFalse("分欄欄位設成唯讀，一般寫入會忽略它");
        board.GetProperty("columns").EnumerateArray().Should().OnlyContain(c => !c.GetProperty("droppable").GetBoolean());
        Column(board, $"opt_{r.CatA}").GetProperty("cards").EnumerateArray().Should().OnlyContain(c => !c.GetProperty("canMove").GetBoolean());
    }

    // ---- T-V02 ----

    [Fact]
    public async Task TV02_ByStatus_ColumnsFollowOptionOrder_TransitionsComputedPerUser()
    {
        var r = await SetupAsync();
        var sales = app.AsUser("sales01");
        await CreateAsync(sales, r, new() { [r.Title] = "一號" });
        var config = new { version = 1, groupBy = r.Status.Id };

        var board = await BoardOkAsync(sales, r.Key, new { config });
        board.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("key").GetString())
            .Should().Equal($"opt_{r.New}", $"opt_{r.Doing}", $"opt_{r.Pending}", $"opt_{r.Done}", $"opt_{r.Auto}");
        board.GetProperty("groupByKey").GetString().Should().Be(r.Status.Key);
        Column(board, $"opt_{r.New}").GetProperty("total").GetInt32().Should().Be(1);

        JsonElement T(JsonElement b, long from, long to) => b.GetProperty("transitions").EnumerateArray()
            .Single(t => t.GetProperty("from").GetString() == $"opt_{from}" && t.GetProperty("to").GetString() == $"opt_{to}");
        var approval = T(board, r.Doing, r.Pending);
        approval.GetProperty("droppable").GetBoolean().Should().BeFalse();
        approval.GetProperty("reason").GetString().Should().Be("needsApproval");
        approval.GetProperty("message").GetString().Should().Be("這個狀態要送簽核，請開單據送簽");
        var auto = T(board, r.New, r.Auto);
        auto.GetProperty("droppable").GetBoolean().Should().BeFalse();
        auto.GetProperty("reason").GetString().Should().Be("auto");
        T(board, r.New, r.Doing).GetProperty("droppable").GetBoolean().Should().BeTrue();
        var notMine = T(board, r.Doing, r.Done);
        notMine.GetProperty("droppable").GetBoolean().Should().BeFalse("業務不在「處理中 → 已完成」的轉移群組");
        notMine.GetProperty("reason").GetString().Should().Be("notPermitted");
        notMine.GetProperty("message").GetString().Should().Be("你不能把卡片移到「已完成」");
        Column(board, $"opt_{r.Pending}").GetProperty("blockedReason").GetString().Should().Be("needsApproval");

        var asManager = await BoardOkAsync(app.AsUser("manager01"), r.Key, new { config });
        T(asManager, r.Doing, r.Done).GetProperty("droppable").GetBoolean().Should().BeTrue();
        T(asManager, r.Doing, r.Pending).GetProperty("droppable").GetBoolean().Should().BeFalse("需簽核的轉移誰都不能拖");
    }

    // ---- T-V03 ----

    [Fact]
    public async Task TV03_ByUser_MoreUsersThanPolicy_OverflowMergedIntoOther_Truncated()
    {
        var r = await SetupAsync();
        var extra = Enumerable.Range(1, 30).Select(i => $"board-u{i:00}").ToList();
        Db(db =>
        {
            foreach (var id in extra.Where(id => !db.Set<AppUser>().Any(u => u.UserId == id)))
                db.Set<AppUser>().Add(new AppUser { UserId = id, DisplayName = $"看板人員{id[^2..]}", MustChangePassword = false });
        });
        var users = extra.Take(25).ToList();
        for (var i = 0; i < users.Count; i++)
            await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i}", [r.Owner.Key] = users[i] });
        // 前 5 位各多一張，卡數多的排前面
        for (var i = 0; i < 5; i++) await CreateAsync(_admin, r, new() { [r.Title] = $"加{i}", [r.Owner.Key] = users[i] });
        await CreateAsync(_admin, r, new() { [r.Title] = "沒人負責" });

        var board = await BoardOkAsync(_admin, r.Key, new { config = new { version = 1, groupBy = r.Owner.Id } });
        var columns = board.GetProperty("columns").EnumerateArray().ToList();
        columns.Count(c => c.GetProperty("kind").GetString() == "value").Should().Be(20);
        columns.Single(c => c.GetProperty("kind").GetString() == "none").GetProperty("total").GetInt32().Should().Be(1);
        var other = columns.Single(c => c.GetProperty("kind").GetString() == "other");
        other.GetProperty("total").GetInt32().Should().Be(5);
        other.GetProperty("droppable").GetBoolean().Should().BeFalse();
        other.GetProperty("cards").EnumerateArray().Should().OnlyContain(c => !c.GetProperty("canMove").GetBoolean(), "「其他」欄唯讀");
        board.GetProperty("truncated").GetBoolean().Should().BeTrue();
        board.GetProperty("truncatedMessage").GetString().Should().Be("欄太多，只顯示前 20 欄，其餘併入「其他」；請加篩選");
        var values = columns.Where(c => c.GetProperty("kind").GetString() == "value").ToList();
        values.Take(5).Select(c => c.GetProperty("total").GetInt32()).Should().OnlyContain(n => n == 2);
        values[0].GetProperty("title").GetString().Should().StartWith("看板人員");
        values[0].GetProperty("value").GetString().Should().Be(users[0]);
    }

    // ---- T-V04 ----

    [Fact]
    public async Task TV04_CardFields_HiddenFieldAndAmountMaskedLikeTheList()
    {
        var r = await SetupAsync();
        await CreateAsync(_admin, r, new() { [r.Title] = "一號", [r.Amount.Key] = 1200, [r.Secret.Key] = "機密內容", [r.Category.Key] = $"opt_{r.CatA}" });
        var config = new { version = 1, groupBy = r.Status.Id, cardFields = new[] { r.Amount.Id, r.Secret.Id, r.Category.Id } };

        // 業務自己送的設定帶看不到的金額欄：視同不存在，拒收（不回遮罩後的卡片）
        (await BoardAsync(app.AsUser("sales01"), r.Key, new { config = new { version = 1, groupBy = r.Status.Id, cardFields = new[] { r.Amount.Id, r.Category.Id } } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var asSales = await BoardOkAsync(app.AsUser("sales01"), r.Key, new { config = new { version = 1, groupBy = r.Status.Id, cardFields = new[] { r.Category.Id } } });
        var card = Column(asSales, $"opt_{r.New}").GetProperty("cards")[0].GetProperty("record").GetProperty("values");
        card.TryGetProperty(r.Amount.Key, out _).Should().BeFalse();
        card.GetProperty(r.Category.Key).GetString().Should().Be($"opt_{r.CatA}");

        // 共用看板把「機密」放進卡片：業務讀到的卡片仍沒有它
        var view = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", new
        {
            name = Zh("共用"), shared = true, columns = Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false, display = "board", config
        }));
        var viaView = await BoardOkAsync(app.AsUser("sales01"), r.Key, new { viewId = view.GetProperty("id").GetInt64() });
        var values = Column(viaView, $"opt_{r.New}").GetProperty("cards")[0].GetProperty("record").GetProperty("values");
        values.TryGetProperty(r.Secret.Key, out _).Should().BeFalse("欄位權限隱藏的欄位即使在 cardFields 也不回");
        values.TryGetProperty(r.Amount.Key, out _).Should().BeFalse();
        values.TryGetProperty(r.Title, out _).Should().BeFalse("卡片只帶卡片欄位，標題在 title");

        var asManager = await BoardOkAsync(app.AsUser("manager01"), r.Key, new { viewId = view.GetProperty("id").GetInt64() });
        var full = Column(asManager, $"opt_{r.New}").GetProperty("cards")[0].GetProperty("record").GetProperty("values");
        full.GetProperty(r.Secret.Key).GetString().Should().Be("機密內容");
        full.GetProperty(r.Amount.Key).GetDecimal().Should().Be(1200);

        // 業務不能用自己看不到的欄位分欄（不洩漏值）
        var hidden = await BoardAsync(app.AsUser("sales01"), r.Key, new { config = new { version = 1, groupBy = r.Secret.Id } });
        hidden.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Board_NoReadPermission_403_AndForeignPersonalView_404()
    {
        var r = await SetupAsync();
        (await BoardAsync(app.AsUser("floor01"), r.Key, new { config = new { version = 1, groupBy = r.Status.Id } }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var mine = await JsonOf(await app.AsUser("sales01").PostAsJsonAsync($"{Base}/modules/{r.Key}/views", new
        {
            name = Zh("我的"), shared = false, columns = Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false,
            display = "board", config = new { version = 1, groupBy = r.Status.Id }
        }));
        (await BoardAsync(app.AsUser("sales02"), r.Key, new { viewId = mine.GetProperty("id").GetInt64() }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await BoardAsync(app.AsUser("sales01"), r.Key, new { viewId = mine.GetProperty("id").GetInt64(), config = new { version = 1, groupBy = r.Status.Id } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BoardAsync(app.AsUser("sales01"), r.Key, new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ByEnum_OptionScope_InactiveOption_AndEmptyColumn()
    {
        var r = await SetupAsync();
        await CreateAsync(_admin, r, new() { [r.Title] = "甲單", [r.Category.Key] = $"opt_{r.CatA}" });
        await CreateAsync(_admin, r, new() { [r.Title] = "丙單", [r.Category.Key] = $"opt_{r.CatC}" });
        await CreateAsync(_admin, r, new() { [r.Title] = "乙單", [r.Category.Key] = $"opt_{r.CatB}" });
        await CreateAsync(_admin, r, new() { [r.Title] = "空白" });
        Db(db => db.Set<FieldOption>().Single(o => o.Id == r.CatB).Active = false);
        var config = new { version = 1, groupBy = r.Category.Id };

        // 業務：丙不在選項範圍 → 沒有丙欄，丙單進「其他」唯讀；停用的乙有卡片照列但不能放
        var sales = await BoardOkAsync(app.AsUser("sales01"), r.Key, new { config });
        sales.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("key").GetString())
            .Should().Equal("none", $"opt_{r.CatA}", $"opt_{r.CatB}", "other");
        Column(sales, "other").GetProperty("cards")[0].GetProperty("record").GetProperty("title").GetString().Should().Be("丙單");
        var inactive = Column(sales, $"opt_{r.CatB}");
        inactive.GetProperty("inactive").GetBoolean().Should().BeTrue();
        inactive.GetProperty("droppable").GetBoolean().Should().BeFalse();
        Column(sales, "none").GetProperty("droppable").GetBoolean().Should().BeTrue("類別不是必填");
        Column(sales, $"opt_{r.CatA}").GetProperty("cards")[0].GetProperty("canMove").GetBoolean().Should().BeTrue();

        var manager = await BoardOkAsync(app.AsUser("manager01"), r.Key, new { config });
        manager.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("key").GetString())
            .Should().Equal("none", $"opt_{r.CatA}", $"opt_{r.CatB}", $"opt_{r.CatC}");

        // 隱藏空欄：把甲單移走後甲欄不出現
        var hide = await BoardOkAsync(app.AsUser("manager01"), r.Key, new { config = new { version = 1, groupBy = r.Category.Id, hideEmptyColumns = true }, q = "丙" });
        hide.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("key").GetString()).Should().Equal($"opt_{r.CatC}");
    }

    // ---- T-V05 ----

    [Fact]
    public async Task TV05_Paging_FirstPageThenCursor()
    {
        var r = await SetupAsync();
        for (var i = 0; i < 45; i++) await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}" });
        var body = new { config = new { version = 1, groupBy = r.Status.Id }, sort = new[] { new { field = r.Note.Id, order = "asc" } } };

        var board = await BoardOkAsync(_admin, r.Key, body);
        board.GetProperty("pageSize").GetInt32().Should().Be(20);
        var col = Column(board, $"opt_{r.New}");
        col.GetProperty("total").GetInt32().Should().Be(45);
        var first = col.GetProperty("cards").EnumerateArray().Select(c => c.GetProperty("record").GetProperty("title").GetString()).ToList();
        first.Should().HaveCount(20);
        first[0].Should().Be("卡00", "欄內依檢視排序");
        var cursor = col.GetProperty("next").GetString()!;
        cursor.Should().StartWith("2.", "游標是頁碼加這一欄的資料版本");

        async Task<JsonElement> PageAsync(string after)
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/opt_{r.New}/page",
                new { config = body.config, sort = body.sort, after });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return await JsonOf(res);
        }
        var second = await PageAsync(cursor);
        second.GetProperty("cards").GetArrayLength().Should().Be(20);
        second.GetProperty("total").GetInt32().Should().Be(45);
        second.GetProperty("reset").GetBoolean().Should().BeFalse();
        var third = await PageAsync(second.GetProperty("next").GetString()!);
        third.GetProperty("cards").GetArrayLength().Should().Be(5);
        (third.TryGetProperty("next", out var last) ? last.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "最後一頁沒有游標");
        var ids = new[] { col, second, third }.SelectMany(p => p.GetProperty("cards").EnumerateArray())
            .Select(c => c.GetProperty("record").GetProperty("id").GetInt64()).ToList();
        ids.Should().OnlyHaveUniqueItems().And.HaveCount(45);

        (await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/opt_{r.New}/page", new { config = body.config, after = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // 只有頁碼、沒有版本的舊格式也不收
        (await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/opt_{r.New}/page", new { config = body.config, after = "2" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/opt_999999/page", new { config = body.config, after = cursor }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// 審查 r1 必修 4：載完第一頁後欄裡的資料變了（第一張被移走），位移式分頁會跳過一張；
    /// 游標帶這一欄的資料版本，版本不同就回這一欄的第一頁並標 reset，由前端整欄換掉。
    /// </summary>
    [Fact]
    public async Task Paging_ColumnChangedAfterFirstPage_ResetsTheColumn()
    {
        var r = await SetupAsync();
        var created = new List<JsonElement>();
        for (var i = 0; i < 45; i++) created.Add(await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}" }));
        var body = new { config = new { version = 1, groupBy = r.Status.Id }, sort = new[] { new { field = r.Note.Id, order = "asc" } } };
        var cursor = Column(await BoardOkAsync(_admin, r.Key, body), $"opt_{r.New}").GetProperty("next").GetString()!;

        await MoveStatusAsync(_admin, r, created[0], r.Doing);

        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/opt_{r.New}/page", new { config = body.config, sort = body.sort, after = cursor });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var page = await JsonOf(res);
        page.GetProperty("reset").GetBoolean().Should().BeTrue("欄裡的資料在第一頁之後變了");
        page.GetProperty("total").GetInt32().Should().Be(44);
        var titles = page.GetProperty("cards").EnumerateArray().Select(c => c.GetProperty("record").GetProperty("title").GetString()).ToList();
        titles.Should().HaveCount(20);
        titles[0].Should().Be("卡01", "回的是目前的第一頁，原第 21 張不會被跳過");

        // 沒變就照常接下一頁
        var next = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/opt_{r.New}/page",
            new { config = body.config, sort = body.sort, after = page.GetProperty("next").GetString() });
        var second = await JsonOf(next);
        second.GetProperty("reset").GetBoolean().Should().BeFalse();
        second.GetProperty("cards").EnumerateArray().First().GetProperty("record").GetProperty("title").GetString().Should().Be("卡21");
    }

    /// <summary>
    /// 審查 r2 必修：第二頁（也是最後一頁）讀欄版本之後、讀卡片之前，別人把第一張移走。
    /// 版本、總數、卡片在同一個讀取快照裡讀：這一頁是讀取開始時的一致資料（原第 21～40 張），不會跳過原第 21 張；
    /// 移走的那張由下一次載入反映。
    /// </summary>
    [Fact]
    public async Task Paging_CardMovedOutDuringLastPageRead_PageIsConsistent()
    {
        var r = await SetupAsync();
        var created = new List<JsonElement>();
        for (var i = 0; i < 40; i++) created.Add(await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}" }));
        var body = new { config = new { version = 1, groupBy = r.Status.Id }, sort = new[] { new { field = r.Note.Id, order = "asc" } } };
        var cursor = Column(await BoardOkAsync(_admin, r.Key, body), $"opt_{r.New}").GetProperty("next").GetString()!;

        try
        {
            app.Hooks.AfterVersion(async () => await MoveStatusAsync(app.AsUser(), r, created[0], r.Doing));
            var page = await ColumnPageAsync(r, $"opt_{r.New}", body.config, body.sort, cursor);
            page.GetProperty("reset").GetBoolean().Should().BeFalse("游標的版本和快照裡的相同");
            page.GetProperty("total").GetInt32().Should().Be(40, "總數和卡片同一個快照");
            TitlesOf(page).Should().Equal(Enumerable.Range(20, 20).Select(i => $"卡{i:00}"));
            HasNext(page).Should().BeFalse();
        }
        finally { app.Hooks.Clear(); }
    }

    /// <summary>
    /// 審查 r3 必修 1（ABA）：甲欄 01～40、前端已有 01～20。讀第二頁時，讀完版本後排在最前的卡 X 移入、讀完卡片後再移出，
    /// 版本前後相同。分開讀會拿到 20～39 而漏掉 40；同一個快照裡要回 21～40、沒有下一頁。
    /// </summary>
    [Fact]
    public async Task Paging_CardMovedInAndOutDuringRead_LastPageKeepsEveryCard()
    {
        var r = await SetupAsync();
        var (x, _, body) = await CategoryBoardAsync(r, 40);
        var col = Column(await BoardOkAsync(_admin, r.Key, body), $"opt_{r.CatA}");
        TitlesOf(col).Should().Equal(Cards(1, 20));
        var cursor = col.GetProperty("next").GetString()!;

        try
        {
            app.Hooks.AfterVersion(() => SetCategoryAsync(app.AsUser(), r, x, r.CatA));
            app.Hooks.AfterQuery(() => SetCategoryAsync(app.AsUser(), r, x, r.CatB));
            var page = await ColumnPageAsync(r, $"opt_{r.CatA}", body.Config, body.Sort, cursor);
            page.GetProperty("reset").GetBoolean().Should().BeFalse();
            page.GetProperty("total").GetInt32().Should().Be(40);
            TitlesOf(page).Should().Equal(Cards(21, 20), "卡40 不能被移入又移出的 X 擠掉");
            HasNext(page).Should().BeFalse();
        }
        finally { app.Hooks.Clear(); }
        await AssertCategoryAsync(r, x, r.CatB);
    }

    /// <summary>
    /// 審查 r3 必修 2：甲欄 01～20，載第一屏時讀完版本後 X（排在最前）移入。分開計數與取卡會回 X、01～19 而總數 20、沒有下一頁，
    /// 卡20 被擠掉；同一個快照裡要回完整的 01～20，總數也用快照裡的。
    /// </summary>
    [Fact]
    public async Task FirstScreen_CardMovedInDuringRead_ColumnIsConsistent()
    {
        var r = await SetupAsync();
        var (x, _, body) = await CategoryBoardAsync(r, 20);

        JsonElement board;
        try
        {
            app.Hooks.AfterVersion(() => SetCategoryAsync(app.AsUser(), r, x, r.CatA));
            board = await BoardOkAsync(_admin, r.Key, body);
        }
        finally { app.Hooks.Clear(); }
        await AssertCategoryAsync(r, x, r.CatA);
        var col = Column(board, $"opt_{r.CatA}");
        col.GetProperty("total").GetInt32().Should().Be(20);
        TitlesOf(col).Should().Equal(Cards(1, 20));
        HasNext(col).Should().BeFalse();
    }

    /// <summary>
    /// 審查 r3 必修 2（reset 重讀）：游標已過期（卡40 移走），改讀第一頁時讀完版本後 X 移入。
    /// 重讀的第一頁和總數同一個快照：完整的 01～20、總數 39、有下一頁。
    /// </summary>
    [Fact]
    public async Task Paging_ResetReread_CardMovedInDuringRead_FirstPageIsConsistent()
    {
        var r = await SetupAsync();
        var (x, ids, body) = await CategoryBoardAsync(r, 40);
        var cursor = Column(await BoardOkAsync(_admin, r.Key, body), $"opt_{r.CatA}").GetProperty("next").GetString()!;
        await SetCategoryAsync(_admin, r, ids[^1], r.CatB);

        JsonElement page;
        try
        {
            app.Hooks.AfterVersion(() => SetCategoryAsync(app.AsUser(), r, x, r.CatA));
            page = await ColumnPageAsync(r, $"opt_{r.CatA}", body.Config, body.Sort, cursor);
        }
        finally { app.Hooks.Clear(); }
        await AssertCategoryAsync(r, x, r.CatA);
        page.GetProperty("reset").GetBoolean().Should().BeTrue("游標過期");
        page.GetProperty("total").GetInt32().Should().Be(39);
        TitlesOf(page).Should().Equal(Cards(1, 20));
        page.GetProperty("next").GetString().Should().StartWith("2.");
    }

    private sealed record BoardBody(object Config, object Sort);

    private static string[] Cards(int from, int count) => Enumerable.Range(from, count).Select(i => $"卡{i:00}").ToArray();

    private static string?[] TitlesOf(JsonElement page) =>
        page.GetProperty("cards").EnumerateArray().Select(c => c.GetProperty("record").GetProperty("title").GetString()).ToArray();

    /// <summary>沒有下一頁時 next 省略不回。</summary>
    private static bool HasNext(JsonElement page) => page.TryGetProperty("next", out var n) && n.ValueKind != JsonValueKind.Null;

    private async Task<JsonElement> ColumnPageAsync(Rig r, string column, object config, object sort, string after)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/{column}/page", new { config, sort, after });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>甲欄建卡01～卡{count}（備註 01 起），乙欄一張 X（備註 00，依備註排序時在最前）；看板依類別分欄、隱藏空欄，甲是第一個讀的欄。</summary>
    private async Task<(long X, List<long> Ids, BoardBody Body)> CategoryBoardAsync(Rig r, int count)
    {
        var ids = new List<long>();
        for (var i = 1; i <= count; i++)
            ids.Add((await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}", [r.Category.Key] = $"opt_{r.CatA}" }))
                .GetProperty("id").GetInt64());
        var x = (await CreateAsync(_admin, r, new() { [r.Title] = "X", [r.Note.Key] = "00", [r.Category.Key] = $"opt_{r.CatB}" }))
            .GetProperty("id").GetInt64();
        return (x, ids, new BoardBody(new { version = 1, groupBy = r.Category.Id, hideEmptyColumns = true }, new[] { new { field = r.Note.Id, order = "asc" } }));
    }

    /// <summary>一般 PUT 改類別（別的使用者在讀取期間移動卡片）。</summary>
    private static async Task SetCategoryAsync(HttpClient c, Rig r, long id, long option)
    {
        var current = await JsonOf(await c.GetAsync($"{Base}/records/{id}"));
        var res = await c.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [r.Category.Key] = $"opt_{option}" },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>確認攔截的動作真的執行了（不是被略過才通過）。</summary>
    private async Task AssertCategoryAsync(Rig r, long id, long option) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values").GetProperty(r.Category.Key).GetString()
            .Should().Be($"opt_{option}");

    // ---- #503 簽核篩選 ----

    /// <summary>直接寫一筆進行中的簽核實例（等同這張單已送簽）。</summary>
    private void SendForApproval(Rig r, IEnumerable<long> recordIds) => Db(db =>
    {
        foreach (var id in recordIds)
            db.Set<ApprovalInstance>().Add(new ApprovalInstance
            {
                RecordId = id, ModuleId = r.ModuleId, FromOptionId = r.Doing, ToOptionId = r.Pending, InitiatorUserId = "admin",
                SubmittedTime = DateTime.Now, RowVersion = Guid.NewGuid().ToString("N"), OperationId = Guid.NewGuid().ToString("N"),
            });
    });

    /// <summary>
    /// #503：看板帶 approval（pending／none，語意同清單）：欄總數、卡片、分頁都只算符合的記錄，游標的欄版本也跟著篩選條件算。
    /// 45 張卡，每三張送簽（15 張進行中）：pending 一頁、none 30 張兩頁不漏不重。
    /// </summary>
    [Fact]
    public async Task ApprovalFilter_ColumnTotalsCardsAndPaging_OnlyCountMatching()
    {
        var r = await SetupAsync();
        var ids = new List<long>();
        for (var i = 0; i < 45; i++)
            ids.Add((await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}" })).GetProperty("id").GetInt64());
        SendForApproval(r, ids.Where((_, i) => i % 3 == 0));
        var config = new { version = 1, groupBy = r.Status.Id };
        var sort = new[] { new { field = r.Note.Id, order = "asc" } };
        var col = $"opt_{r.New}";

        var all = Column(await BoardOkAsync(_admin, r.Key, new { config, sort }), col);
        all.GetProperty("total").GetInt32().Should().Be(45, "不帶篩選照舊");

        var pending = Column(await BoardOkAsync(_admin, r.Key, new { config, sort, approval = "pending" }), col);
        pending.GetProperty("total").GetInt32().Should().Be(15);
        TitlesOf(pending).Should().Equal(Enumerable.Range(0, 15).Select(i => $"卡{i * 3:00}"));
        HasNext(pending).Should().BeFalse();

        var none = Column(await BoardOkAsync(_admin, r.Key, new { config, sort, approval = "none" }), col);
        none.GetProperty("total").GetInt32().Should().Be(30);
        var first = TitlesOf(none);
        first.Should().HaveCount(20).And.NotContain("卡00");
        var cursor = none.GetProperty("next").GetString()!;

        async Task<JsonElement> PageAsync(string after, string? approval)
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/{col}/page", new { config, sort, after, approval });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return await JsonOf(res);
        }
        var second = await PageAsync(cursor, "none");
        second.GetProperty("reset").GetBoolean().Should().BeFalse();
        second.GetProperty("total").GetInt32().Should().Be(30);
        var rest = TitlesOf(second);
        rest.Should().HaveCount(10);
        HasNext(second).Should().BeFalse();
        first.Concat(rest).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(Enumerable.Range(0, 45).Where(i => i % 3 != 0).Select(i => $"卡{i:00}"));

        // 換了篩選條件還拿舊游標：欄版本不同，回目前條件下的第一頁並標 reset，不會接錯頁
        var swapped = await PageAsync(cursor, "pending");
        swapped.GetProperty("reset").GetBoolean().Should().BeTrue();
        swapped.GetProperty("total").GetInt32().Should().Be(15);
        TitlesOf(swapped).Should().HaveCount(15).And.Contain("卡00");
    }

    /// <summary>
    /// #503 審查必修：游標的欄版本要綁定簽核條件。連續 48 個 Id、異動時間全相同；pending 是頭 12 加尾 12，none 是中間 24，
    /// 兩組筆數相同、Id 總和相同、最後異動時間相同，只靠資料摘要的版本會一樣。拿 none 第二頁游標查 pending 必須回 reset，不能接錯頁。
    /// </summary>
    [Fact]
    public async Task ApprovalFilter_CursorVersionIsBoundToTheFilter_EvenWhenDataDigestCollides()
    {
        var r = await SetupAsync();
        var ids = new List<long>();
        for (var i = 0; i < 48; i++)
            ids.Add((await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}" })).GetProperty("id").GetInt64());
        ids.Zip(ids.Skip(1), (a, b) => b - a).Should().OnlyContain(d => d == 1, "反例要 Id 連續");
        var stamp = new DateTime(2026, 12, 1, 8, 0, 0);
        Db(db => { foreach (var rec in db.Set<Domain.Entities.Dynamic.Record>().Where(x => x.ModuleId == r.ModuleId).ToList()) { rec.CreatedTime = stamp; rec.ModifiedTime = stamp; } });
        SendForApproval(r, ids.Take(12).Concat(ids.Skip(36)));
        var config = new { version = 1, groupBy = r.Status.Id };
        var sort = new[] { new { field = r.Note.Id, order = "asc" } };
        var col = $"opt_{r.New}";

        var none = Column(await BoardOkAsync(_admin, r.Key, new { config, sort, approval = "none" }), col);
        none.GetProperty("total").GetInt32().Should().Be(24);
        var cursor = none.GetProperty("next").GetString()!;

        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/{col}/page", new { config, sort, after = cursor, approval = "pending" });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var page = await JsonOf(res);
        page.GetProperty("reset").GetBoolean().Should().BeTrue("換了篩選，游標版本必須不同");
        page.GetProperty("total").GetInt32().Should().Be(24);
        TitlesOf(page)[0].Should().Be("卡00", "回的是 pending 的第一頁");
    }

    /// <summary>#503 審查建議：欄分頁端點對不認得的 approval 也回 400，錯誤落在 approval（游標有效時）。</summary>
    [Fact]
    public async Task ApprovalFilter_ColumnPageRejectsUnknownValue()
    {
        var r = await SetupAsync();
        for (var i = 0; i < 25; i++) await CreateAsync(_admin, r, new() { [r.Title] = $"卡{i:00}", [r.Note.Key] = $"{i:00}" });
        var config = new { version = 1, groupBy = r.Status.Id };
        var col = $"opt_{r.New}";
        var cursor = Column(await BoardOkAsync(_admin, r.Key, new { config }), col).GetProperty("next").GetString()!;
        foreach (var bad in new[] { "all", " ", "PENDING" })
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/board/columns/{col}/page", new { config, after = cursor, approval = bad });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"approval=\"{bad}\"");
            (await JsonOf(res)).GetProperty("errors").TryGetProperty("approval", out _).Should().BeTrue($"approval=\"{bad}\"");
        }
    }

    /// <summary>#503：存好的檢視（viewId）也能帶 approval；不認得的值回 400，和清單同一套驗證，不靜默當成不篩選。</summary>
    [Fact]
    public async Task ApprovalFilter_WithSavedView_AndUnknownValueIsRejected()
    {
        var r = await SetupAsync();
        var a = (await CreateAsync(_admin, r, new() { [r.Title] = "送簽中" })).GetProperty("id").GetInt64();
        await CreateAsync(_admin, r, new() { [r.Title] = "沒送簽" });
        SendForApproval(r, [a]);
        var view = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{r.Key}/views", new
        {
            name = Zh("看板"), shared = false, columns = Array.Empty<long>(), sort = Array.Empty<object>(), isDefault = false,
            display = "board", config = new { version = 1, groupBy = r.Status.Id }
        }));
        var viewId = view.GetProperty("id").GetInt64();

        var board = await BoardOkAsync(_admin, r.Key, new { viewId, approval = "pending" });
        TitlesOf(Column(board, $"opt_{r.New}")).Should().Equal("送簽中");

        foreach (var bad in new[] { "all", " ", "PENDING" })
        {
            var res = await BoardAsync(_admin, r.Key, new { viewId, approval = bad });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"approval=\"{bad}\"");
            Errors(await JsonOf(res)).Should().Contain("簽核篩選只能是 pending 或 none");
        }
        // 空字串等同不篩選（和清單一致）
        TitlesOf(Column(await BoardOkAsync(_admin, r.Key, new { viewId, approval = "" }), $"opt_{r.New}")).Should().HaveCount(2);
    }

    /// <summary>
    /// #503：簽核篩選只會縮小範圍。資料範圍只有本人的使用者，帶 pending 或 none 都只看得到自己的記錄，
    /// 管理員那幾筆送簽中的單不會因為篩選而出現，欄總數也不會洩漏範圍外的筆數。
    /// </summary>
    [Fact]
    public async Task ApprovalFilter_NeverWidensTheUsersDataScope()
    {
        var r = await SetupAsync();
        var sales = app.AsUser("sales01");
        var mineA = (await CreateAsync(sales, r, new() { [r.Title] = "我的送簽" })).GetProperty("id").GetInt64();
        await CreateAsync(sales, r, new() { [r.Title] = "我的未送簽" });
        var others = new List<long>();
        for (var i = 0; i < 3; i++) others.Add((await CreateAsync(_admin, r, new() { [r.Title] = $"別人{i}" })).GetProperty("id").GetInt64());
        SendForApproval(r, others.Append(mineA));
        var group = await Group("sales");
        // 權限存檔時已有 sales 群組的資料範圍列（scope = all），改成只有本人
        Db(db => db.Set<ModuleDataScope>().Single(s => s.ModuleId == r.ModuleId && s.GroupId == group).Scope = DataScope.Own);
        var config = new { version = 1, groupBy = r.Status.Id };
        var col = $"opt_{r.New}";

        var pending = Column(await BoardOkAsync(sales, r.Key, new { config, approval = "pending" }), col);
        TitlesOf(pending).Should().Equal("我的送簽");
        pending.GetProperty("total").GetInt32().Should().Be(1);
        var none = Column(await BoardOkAsync(sales, r.Key, new { config, approval = "none" }), col);
        TitlesOf(none).Should().Equal("我的未送簽");
        none.GetProperty("total").GetInt32().Should().Be(1);
        // 無讀取權的人帶篩選照樣被擋
        (await BoardAsync(app.AsUser("floor01"), r.Key, new { config, approval = "pending" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ---- T-V06 ----

    [Fact]
    public async Task TV06_DropViaPut_UndefinedAndApprovalTransitions_AreRejectedByTheNormalWritePath()
    {
        var r = await SetupAsync();
        var sales = app.AsUser("sales01");
        var created = await CreateAsync(sales, r, new() { [r.Title] = "一號" });
        var id = created.GetProperty("id").GetInt64();

        // 新建 → 已完成：沒有定義這條轉移
        var undefined = await sales.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object> { [r.Status.Key] = $"opt_{r.Done}" }, rowVersion = created.GetProperty("rowVersion").GetString() });
        undefined.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(undefined)).GetProperty("errors").GetProperty(r.Status.Key)[0].GetString().Should().Be("不允許這個狀態轉移");

        var moved = await sales.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object> { [r.Status.Key] = $"opt_{r.Doing}" }, rowVersion = created.GetProperty("rowVersion").GetString() });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        var version = (await JsonOf(moved)).GetProperty("rowVersion").GetString();

        // 處理中 → 待核准：需簽核，一般修改不能直接轉（要送簽）
        var approval = await sales.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object> { [r.Status.Key] = $"opt_{r.Pending}" }, rowVersion = version });
        approval.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(approval)).GetProperty("errors").GetProperty(r.Status.Key)[0].GetString().Should().Be("這個狀態需要送出簽核");

        // 版本過期回 409（看板據此重載該欄）
        var stale = await sales.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object> { [r.Status.Key] = $"opt_{r.New}" }, rowVersion = created.GetProperty("rowVersion").GetString() });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}
