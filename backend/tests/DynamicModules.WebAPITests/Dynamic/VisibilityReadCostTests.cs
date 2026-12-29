using System.Data.Common;
using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService;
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
    private async Task<long> BookedAsync(string no, int lines)
    {
        var kinds = new List<long>();
        for (var i = 0; i < lines; i++) kinds.Add(await KindAsync(i == 0 ? "甲" : "乙", "建", $"{no}-{i}"));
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
}
