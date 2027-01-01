using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 讀一張單據時，條件來源的授權只算一次、資料庫查詢不隨明細列數成長（vg1 設計 §10，VG-77、VG-78）。
/// 履約欄位能不能手填要逐列看條件（申請明細的類型主檔），每列指向不同的類型。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class VisibilityReadCostTests : PartnerEventTestKit
{
    private const string KeeperUser = ConversionQuantityRig.KeeperUser, Warehouse = ConversionQuantityRig.WarehouseGroup;
    private const int Many = 50;

    private readonly Counter _count;

    private readonly Xunit.Abstractions.ITestOutputHelper output;

    public VisibilityReadCostTests(Xunit.Abstractions.ITestOutputHelper output) : this(new Counter(), output) { }

    private VisibilityReadCostTests(Counter count, Xunit.Abstractions.ITestOutputHelper output) : base(app =>
    {
        app.Interceptors.Add(count);
        app.ExtraServices = s => s.AddScoped<IDynamicAccessGuard>(sp => new CountingGuard(ActivatorUtilities.CreateInstance<DynamicAccessGuard>(sp), count));
    }) => (_count, this.output) = (count, output);

    /// <summary>一次請求裡的授權次數與資料庫讀取次數。</summary>
    private sealed class Counter : DbCommandInterceptor
    {
        private int _auth;

        /// <summary>最後一次讀取的參數個數。</summary>
        public int Parameters { get; private set; }

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _sql = new();

        public (List<string> Sql, int Auth) Take()
        {
            var sql = new List<string>();
            while (_sql.TryDequeue(out var text)) sql.Add(text);
            return (sql, Interlocked.Exchange(ref _auth, 0));
        }

        public void Authorized() => Interlocked.Increment(ref _auth);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            _sql.Enqueue(command.CommandText);
            Parameters = command.Parameters.Count;
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }

    private sealed class CountingGuard(IDynamicAccessGuard inner, Counter count) : IDynamicAccessGuard
    {
        public Task<AccessResult> AuthorizeAsync(Module module, PermissionAction action, CancellationToken ct)
        {
            count.Authorized();
            return inner.AuthorizeAsync(module, action, ct);
        }

        public Task<AccessResult> AuthorizeDetailAsync(Module parent, Module child, PermissionAction action, CancellationToken ct)
        {
            count.Authorized();
            return inner.AuthorizeDetailAsync(parent, child, action, ct);
        }

        public Task<(EffectivePermissions? Read, EffectivePermissions? Export)> AuthorizeReadAndExportAsync(Module? parent, Module module, CancellationToken ct)
        {
            count.Authorized();
            return inner.AuthorizeReadAndExportAsync(parent, module, ct);
        }

        public Task<bool> StateEditAllowedAsync(Module header, Record record, CancellationToken ct) => inner.StateEditAllowedAsync(header, record, ct);
        public Task<IReadOnlySet<PermissionAction>> DesignerActionsAsync(CancellationToken ct) => inner.DesignerActionsAsync(ct);
        public Task<bool> IsPermissionAdminAsync(CancellationToken ct) => inner.IsPermissionAdminAsync(ct);
        public Task<bool> IsOrganizationAdminAsync(CancellationToken ct) => inner.IsOrganizationAdminAsync(ct);
    }

    /// <summary>倉管對類型主檔的範圍：all 不限、own 本人、department 本部門；類型主檔的主體都是他自己。</summary>
    private void Scope(string scope)
    {
        if (scope == "all") return;
        Db(db =>
        {
            var kind = db.Set<Module>().Single(m => m.Key == P.Kind).Id;
            db.Set<ModuleDataScope>().Add(new ModuleDataScope
            {
                ModuleId = kind, GroupId = db.Set<PermissionGroup>().Single(g => g.Key == Warehouse).Id,
                Scope = scope == "own" ? DataScope.Own : DataScope.Department
            });
            if (scope != "department") return 0;
            var dept = new Department { Code = "vg-cost", CreatedUserId = "admin" };
            db.Set<Department>().Add(dept);
            db.SaveForTests();
            db.Set<UserDepartment>().Add(new UserDepartment { UserId = KeeperUser, DepartmentId = dept.Id });
            return 0;
        });
    }

    /// <summary>一張已核准（已記帳、明細履約仍可手填）的申請單，每列一個不同的類型：第一列由系統計算（單據因此記帳），其餘可手填。</summary>
    private async Task<long> BookedAsync(string no, int lines, bool allComputed = false)
    {
        var kinds = new List<long>();
        for (var i = 0; i < lines; i++) kinds.Add(await KindAsync(i == 0 || allComputed ? "甲" : "乙", "建", $"{no}-{i}"));
        VisibilityTestKit.OwnedBy(App, KeeperUser, [.. kinds]);
        var req = await ReqAsync(no, [.. kinds.Select(k => ((long?)k, 1m))]);
        (await SetStatusAsync(P.Req, req.Id, "已核准")).EnsureSuccessStatusCode();
        return req.Id;
    }

    private async Task<(List<string> Sql, int Auth, JsonElement Body)> ReadAsync(long id)
    {
        var keeper = App.AsUser(KeeperUser);
        await RecordAsync(id, keeper);   // 先跑一次，排除程序層級的快取第一次載入
        _count.Take();
        var body = await RecordAsync(id, keeper);
        var (sql, auth) = _count.Take();
        return (sql, auth, body);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("own")]
    [InlineData("department")]
    public async Task VG77_ReadingARecord_AuthorizesOnce_WhateverTheNumberOfLines(string scope)
    {
        await SetupAsync(withZ: false);
        Scope(scope);
        var (one, two, many) = (await BookedAsync("C-1", 1), await BookedAsync("C-2", 2), await BookedAsync("C-50", Many));
        // 補連動的選項逐列判斷「補了會不會建出東西」，本來就隨列數成長（設計第 10 節列為已知），不在這裡量
        Db(db =>
        {
            foreach (var e in db.Set<ModuleEvent>().ToList()) e.Definition = e.Definition with { CatchUp = null };
            return 0;
        });

        var single = await ReadAsync(one);
        var small = await ReadAsync(two);   // 和 50 列同形狀（兩種類型都有），SQL 次數才能直接比
        var large = await ReadAsync(many);

        var got = await KeyAsync(P.ReqLine, "got");
        var rows = large.Body.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray()
            .Select(x => x.GetProperty("manualTraceFields").EnumerateArray().Any(k => k.GetString() == got)).ToList();
        rows.Should().HaveCount(Many);
        rows.Count(x => x).Should().Be(Many - 1, "類型乙沒有適用的來源、可以手填，甲由系統計算");
        large.Body.GetProperty("editAccess").GetString().Should().Be("limited", "有走到編輯等級的第二次判斷");

        var numbers = $"1 列：SQL {single.Sql.Count}、授權 {single.Auth}；2 列：SQL {small.Sql.Count}、授權 {small.Auth}；{Many} 列：SQL {large.Sql.Count}、授權 {large.Auth}";
        output.WriteLine(numbers);
        new[] { small.Auth, large.Auth }.Should().AllBeEquivalentTo(single.Auth, $"授權次數不隨列數成長（{numbers}）");
        var before = small.Sql.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var grown = large.Sql.GroupBy(x => x).Select(x => (Sql: x.Key, More: x.Count() - before.GetValueOrDefault(x.Key))).Where(x => x.More > 0)
            .OrderByDescending(x => x.More).Select(x => $"多 {x.More} 次：{x.Sql}").ToList();
        large.Sql.Count.Should().Be(small.Sql.Count, $"SQL 次數不隨列數成長（{numbers}）：\n" + string.Join('\n', grown).Replace("{", "{{").Replace("}", "}}"));
    }

    /// <summary>
    /// #589：記錄回應的補連動選項要判斷「補了會不會建出東西」，查詢次數不隨明細列數成長。
    /// linked：已經連動過（列都有事實）；unlinked：整合關閉期間核准、重新開啟後還沒補（列都沒事實，要看來源 via；只有第一列符合建立條件）；
    /// unlinked-all：同上但每一列都符合，另外要看每列的追溯。
    /// </summary>
    [Theory]
    [InlineData("linked")]
    [InlineData("unlinked")]
    [InlineData("unlinked-all")]
    public async Task Issue589_CatchUpOptions_queries_do_not_grow_with_the_number_of_lines(string how)
    {
        await SetupAsync(withZ: false);
        if (how != "linked") await CloseAsync(P.X);
        var all = how == "unlinked-all";
        var (two, many) = (await BookedAsync("C-2", 2, all), await BookedAsync("C-50", Many, all));
        if (how != "linked") await ReopenAsync(P.X);

        async Task<(List<string> Sql, List<string> Options)> ReadOptionsAsync(long id)
        {
            await RecordAsync(id);   // 先跑一次，排除程序層級的快取第一次載入
            _count.Take();
            var body = await RecordAsync(id);
            var sql = _count.Take().Sql;
            return (sql, body.TryGetProperty("catchUp", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(x => x.GetProperty("event").GetString()!).ToList() : []);
        }

        var small = await ReadOptionsAsync(two);
        var large = await ReadOptionsAsync(many);

        string[] expected = how != "linked" ? [P.Make] : [];
        small.Options.Should().Equal(expected);
        large.Options.Should().Equal(expected);
        var numbers = $"2 列 {small.Sql.Count}、{Many} 列 {large.Sql.Count}";
        output.WriteLine(numbers);
        var before = small.Sql.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
        var grown = large.Sql.GroupBy(x => x).Select(x => (Sql: x.Key, More: x.Count() - before.GetValueOrDefault(x.Key))).Where(x => x.More > 0)
            .OrderByDescending(x => x.More).Select(x => $"多 {x.More} 次：{x.Sql}").ToList();
        large.Sql.Count.Should().Be(small.Sql.Count, $"SQL 次數不隨列數成長（{numbers}）：\n" + string.Join('\n', grown).Replace("{", "{{").Replace("}", "}}"));
    }

    /// <summary>VG-78：同一個請求（scope）裡換讀者或進出系統身分都要重新授權，不沿用前一位的結果。</summary>
    [Theory]
    [InlineData("field")]
    [InlineData("scope")]
    public async Task VG78_ReaderAuthorization_IsNotSharedAcrossReadersOrSystemIdentity(string how)
    {
        await SetupAsync(withZ: false);
        var kind = await KindAsync("甲", "建");
        var type = await KeyAsync(P.Kind, "類型");
        if (how == "field") VisibilityTestKit.HideField(App, long.Parse(type[2..]), Warehouse);
        else VisibilityTestKit.OwnOnly(App, P.Kind, Warehouse);

        using var scope = App.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var filter = sp.GetRequiredService<ConversionLineFilter>();
        var line = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(P.ReqLine, true, default))!;
        var via = line.Blocks.SelectMany(b => b.Fields).Single(f => f.Type == FieldType.Reference && f.Config.RefTarget?.Key == P.Kind);
        ConversionLineWhere[] where = [new(via.Id, long.Parse(type[2..]), [long.Parse((await OptionAsync(P.Kind, "類型", "甲"))[4..])])];
        var values = new Dictionary<string, JsonElement?> { [via.Key] = JsonSerializer.SerializeToElement(kind) };
        async Task<bool> Sees() => await filter.ReaderAccessAsync(where, line, _ => true, default) is { } view && await filter.ViaInScopeAsync(line, view, values, default);
        async Task<bool> SeesAs(string user)
        {
            using var acting = ActingScope.Begin(user);
            return await Sees();
        }

        (await SeesAs("admin")).Should().BeTrue();
        (await SeesAs(KeeperUser)).Should().BeFalse("不沿用管理者的授權");
        using (ActingScope.Begin(KeeperUser))
        {
            using (sp.GetRequiredService<ISystemIdentity>().Enter(null)) (await Sees()).Should().BeTrue("系統身分照系統判斷");
            (await Sees()).Should().BeFalse("離開系統身分後不沿用系統的授權");
        }
        (await SeesAs("admin")).Should().BeTrue("看不到的結果也不外溢");
    }

    /// <summary>同一個 scope 裡直接用條件判斷：申請明細的類型參照指向的類型主檔，條件是「類型＝甲」。</summary>
    private sealed class Judge(IServiceProvider sp, Module line, Field via, ConversionLineWhere where)
    {
        public IServiceProvider Services => sp;
        public ConversionLineFilter Filter { get; } = sp.GetRequiredService<ConversionLineFilter>();
        public Module Line => line;

        public Dictionary<string, JsonElement?> Row(long? kind) => new() { [via.Key] = kind is { } id ? JsonSerializer.SerializeToElement(id) : null };

        /// <summary>讀者的判斷；看不到條件或 via 在範圍外是 null。</summary>
        public async Task<bool?> ReaderAsync(long kind) =>
            await ViewAsync() is { } view && await Filter.ViaInScopeAsync(line, view, Row(kind), default)
                ? await Filter.ReaderMatchesAsync(where, line, view, Row(kind), default) : null;

        public Task<ConversionLineFilter.ReaderView?> ViewAsync() => Filter.ReaderAccessAsync([where], line, _ => true, default);

        public Task<bool> SystemAsync(long kind) => Filter.MatchesAsync(where, line, Row(kind), default);

        /// <summary>和正式寫入同一條路：改追蹤中的記錄再由 UnitOfWork 存檔。</summary>
        public async Task WriteAsync(long id, Action<Record> change)
        {
            change(await sp.GetRequiredService<DynamicDbContext>().Set<Record>().SingleAsync(x => x.Id == id));
            await sp.GetRequiredService<IUnitOfWork>().CommitAsync(default);
        }
    }

    private async Task<(Judge Judge, string Type, string A, string B)> JudgeAsync(IServiceProvider sp)
    {
        var (type, a, b) = (await KeyAsync(P.Kind, "類型"), await OptionAsync(P.Kind, "類型", "甲"), await OptionAsync(P.Kind, "類型", "乙"));
        var line = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(P.ReqLine, true, default))!;
        var via = line.Blocks.SelectMany(x => x.Fields).Single(f => f.Type == FieldType.Reference && f.Config.RefTarget?.Key == P.Kind);
        return (new Judge(sp, line, via, new ConversionLineWhere(via.Id, long.Parse(type[2..]), [long.Parse(a[4..])])), type, a, b);
    }

    private static Action<Record> Set(string key, string value) => row =>
    {
        var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
        values[key] = value;
        row.ValuesJson = values.ToJsonString();
    };

    /// <summary>VG-82：同一個請求裡寫入 via 指向的記錄（值或主體）後，再判斷要用新的；寫入回滾後用回滾後的。授權沒變，不重算。</summary>
    [Theory]
    [InlineData("value")]
    [InlineData("owner")]
    public async Task VG82_AWriteOrItsRollback_InTheSameRequest_IsSeenByTheNextJudgement(string what)
    {
        await SetupAsync(withZ: false);
        var kind = await KindAsync("甲", "建");
        VisibilityTestKit.OwnedBy(App, KeeperUser, kind);
        Scope("own");
        using var acting = ActingScope.Begin(KeeperUser);
        using var scope = App.Services.CreateScope();
        var (judge, type, _, b) = await JudgeAsync(scope.ServiceProvider);
        async Task Expect(bool? reader, bool system, string because)
        {
            (await judge.ReaderAsync(kind)).Should().Be(reader, because);
            (await judge.SystemAsync(kind)).Should().Be(system, because);
        }
        var changed = what == "value" ? ((bool?)false, false) : (null, true);
        Task Write() => judge.WriteAsync(kind, what == "value" ? Set(type, b) : row => row.OwnerUserId = "admin");

        await using var tx = await scope.ServiceProvider.GetRequiredService<ITransactionManager>().BeginAsync(default);
        await Expect(true, true, "寫入前");
        _count.Take();
        var savepoint = await scope.ServiceProvider.GetRequiredService<IWorkSavepoints>().CreateAsync(default);
        await Write();
        await Expect(changed.Item1, changed.Item2, "寫入後");
        await savepoint.RollbackAsync(default);
        await Expect(true, true, "回滾後");
        await Write();
        await Expect(changed.Item1, changed.Item2, "再寫一次");
        _count.Take().Auth.Should().Be(0, "寫入記錄不影響授權，沿用同一次");
        await tx.RollbackAsync(default);
    }

    /// <summary>VG-82：存檔回應的編輯等級在事件跑完後才算，事件改了 via 指向的記錄就要照新的條件。</summary>
    [Fact]
    public async Task VG82_EditAccess_AfterAWriteInTheSameRequest_UsesTheNewCondition()
    {
        await SetupAsync(withZ: false);
        var id = await BookedAsync("E-1", 2);
        // 狀態看不到就沒有能做的轉移：編輯等級只剩「有沒有可手填的履約」
        VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(P.Req, "status"))[2..]), Warehouse);
        var kindKey = await KeyAsync(P.ReqLine, "kind");
        var manual = (await RecordAsync(id)).GetProperty("details").GetProperty(P.ReqLine).EnumerateArray()
            .Single(x => x.GetProperty("manualTraceFields").GetArrayLength() > 0).GetProperty("values").GetProperty(kindKey).GetInt64();

        using var acting = ActingScope.Begin(KeeperUser);
        using var scope = App.Services.CreateScope();
        var (judge, type, a, _) = await JudgeAsync(scope.ServiceProvider);
        var sp = scope.ServiceProvider;
        var record = (await sp.GetRequiredService<IRecordRepository>().GetAsync(id, default))!;
        var module = (await sp.GetRequiredService<IModuleRepository>().GetByIdAsync(record.ModuleId, true, default))!;
        var perms = (await sp.GetRequiredService<IDynamicAccessGuard>().AuthorizeAsync(module, PermissionAction.Edit, default)).Permissions!;
        Task<string?> Level() => sp.GetRequiredService<RecordEditAccess>().ForAsync(module, record, perms, frozen: true, granted: false, default);

        (await Level()).Should().Be(RecordEditAccess.Limited, "類型乙那一列可以手填");
        await judge.WriteAsync(manual, Set(type, a));
        (await Level()).Should().Be(RecordEditAccess.None, "改成甲之後由系統計算，沒有能改的了");
    }

    /// <summary>
    /// VG-78：同一位讀者只授權一次；同一個 scope 進到下一個請求（日誌清空）時，授權與 via 指向的值都重新讀。
    /// </summary>
    [Fact]
    public async Task VG78_OneAuthorizationPerRequest_AndTheNextRequestStartsOver()
    {
        await SetupAsync(withZ: false);
        var (kind, other) = (await KindAsync("甲", "建"), await KindAsync("甲", "建", "另一個"));
        using var acting = ActingScope.Begin(KeeperUser);
        using var scope = App.Services.CreateScope();
        var (judge, type, _, b) = await JudgeAsync(scope.ServiceProvider);
        var journal = scope.ServiceProvider.GetRequiredService<IWriteJournal>();
        _count.Take();
        for (var i = 0; i < 3; i++) foreach (var id in new[] { kind, other }) (await judge.ReaderAsync(id)).Should().BeTrue();
        _count.Take().Auth.Should().Be(1);

        VisibilityTestKit.SetValue(App, kind, type, JsonValue.Create(b));
        journal.Clear();
        (await judge.ReaderAsync(kind)).Should().BeFalse("值重新讀");
        (await judge.SystemAsync(kind)).Should().BeFalse("值重新讀");
        (await judge.ReaderAsync(other)).Should().BeTrue();
        _count.Take().Auth.Should().Be(1, "新的請求重新授權，也只一次");

        VisibilityTestKit.HideField(App, long.Parse(type[2..]), Warehouse);
        journal.Clear();
        (await judge.ReaderAsync(other)).Should().BeNull("條件欄位看不到了");
        (await judge.ReaderAsync(kind)).Should().BeNull();
        _count.Take().Auth.Should().Be(1);
    }

    /// <summary>
    /// VG-83：同一張單的各列分別指向範圍內、範圍外、已刪除、不存在的類型與空白時，一次讀完再判斷和逐列判斷的結果相同。
    /// </summary>
    [Fact]
    public async Task VG83_MixedRows_ReadAtOnce_AgreeWithRowByRow()
    {
        await SetupAsync(withZ: false);
        long[] kinds = [await KindAsync("甲", "建", "1"), await KindAsync("乙", "建", "2"), await KindAsync("乙", "建", "3"),
            await KindAsync("乙", "建", "4"), await KindAsync("乙", "建", "5")];
        VisibilityTestKit.OwnedBy(App, KeeperUser, kinds[0], kinds[1], kinds[3]);
        VisibilityTestKit.Db(App, db => { foreach (var x in db.Set<Record>().Where(x => x.Id == kinds[3] || x.Id == kinds[4])) x.DeleteFlag = true; });
        Scope("own");
        long?[] vias = [kinds[0], kinds[1], kinds[2], kinds[3], kinds[4], 99_999_999, null];
        using var acting = ActingScope.Begin(KeeperUser);

        async Task<List<bool>> OpenAsync(bool atOnce)
        {
            using var scope = App.Services.CreateScope();
            var (judge, _, _, _) = await JudgeAsync(scope.ServiceProvider);
            var activity = scope.ServiceProvider.GetRequiredService<TraceTotalActivity>();
            var active = await activity.ActiveSourcesAsync(await scope.ServiceProvider.GetRequiredService<ITraceTotalRepository>().ListSourcesAsync(default), default);
            var got = TraceTotalSnapshot.TraceFields(judge.Line).Single();
            var rows = vias.Select(judge.Row).ToList();
            if (atOnce) return (await activity.OpenFieldsAsync(judge.Line, [got], active, _ => true, rows, default)).Select(x => x.Count > 0).ToList();
            var open = new List<bool>();
            foreach (var row in rows)
                open.Add(await activity.CanJudgeAsync(judge.Line, got, active, _ => true, row, default)
                    && await activity.LockedAsync(judge.Line, got, active, row, default) == false);
            return open;
        }

        // 甲：系統計算；乙：可手填；範圍外、範圍外已刪除、不存在：判斷不了；範圍內已刪除、空白：沒有適用的來源
        (await OpenAsync(atOnce: true)).Should().Equal(false, true, false, true, false, false, true);
        (await OpenAsync(atOnce: false)).Should().Equal(await OpenAsync(atOnce: true));
    }

    /// <summary>VG-88：幾千個不同的 via 一次查得出來，回傳的集合正確，查一次之後逐列判斷不再查。</summary>
    [Fact]
    public async Task VG88_ThousandsOfDistinctVias_AreReadInOneQuery()
    {
        await SetupAsync(withZ: false);
        const int count = 2_000;
        using var acting = ActingScope.Begin(KeeperUser);
        using var scope = App.Services.CreateScope();
        var (judge, type, a, b) = await JudgeAsync(scope.ServiceProvider);
        var rows = Enumerable.Range(0, count).Select(i => new Record
        {
            OwnerUserId = i % 2 == 0 ? KeeperUser : "admin", RowVersion = Guid.NewGuid().ToString(), Title = $"K{i}",
            ValuesJson = new JsonObject { [type] = i % 4 == 0 ? a : b }.ToJsonString()
        }).ToList();
        VisibilityTestKit.Db(App, db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == P.Kind).Id;
            foreach (var x in rows) x.ModuleId = module;
            db.Set<Record>().AddRange(rows);
        });
        Scope("own");

        var view = (await judge.ViewAsync())!;
        _count.Take();
        await judge.Filter.PreloadAsync(judge.Line, view, rows.Select(x => judge.Row(x.Id)), default);
        var sql = _count.Take().Sql;
        output.WriteLine($"{count} 個 via：SQL {sql.Count} 次、參數 {_count.Parameters} 個");
        sql.Should().ContainSingle();
        var results = new List<bool?>();
        foreach (var x in rows) results.Add(await judge.ReaderAsync(x.Id));
        results.Should().Equal(Enumerable.Range(0, count).Select(i => i % 2 != 0 ? (bool?)null : i % 4 == 0));
        _count.Take().Sql.Should().BeEmpty("已經讀過");
    }
}
