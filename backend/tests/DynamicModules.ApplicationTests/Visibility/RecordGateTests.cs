using System.Reflection;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>讀者關卡（vg1 設計 §5、§9 U0）：表頭 → 明細 → 子表三層，業務只看得到自己的表頭、看不到子表的金額。</summary>
public class RecordGateTests : DesignerTestBase
{
    private const string Head = "vg-head", Line = "vg-line", Sub = "vg-sub", Reader = "sales01";

    private sealed record Rig(Module Head, Module Line, Module Sub, Field Note, Field Secret, Field Peer, Field LineLink, Field SubLink, Field Amount,
        long Mine, long MyLine, long MySub, long Other, long OtherLine);

    private async Task<Rig> RigAsync()
    {
        foreach (var key in new[] { Head, Line, Sub }) await NewModule(key);
        var note = await MustAdd(Head, FieldType.Text, label: "備註");
        var secret = await MustAdd(Head, FieldType.Decimal, label: "底價");
        var peer = await MustAdd(Head, FieldType.Reference, RefTo(Head), "相關");
        var lineLink = await MustAdd(Line, FieldType.Reference, RefTo(Head, ReferenceRelation.Detail), "表頭");
        // 設計器不能建子表的明細欄位（只有積木包能定義），先建一般參照再改成指向明細
        var subLink = await MustAdd(Sub, FieldType.Reference, RefTo(Head), "明細");
        var amount = await MustAdd(Sub, FieldType.Decimal, label: "金額");
        foreach (var key in new[] { Head, Line, Sub })
            (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var link = Db.Context.Set<Field>().Single(f => f.Id == subLink.Id);
        link.Config = link.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, Line), Relation = ReferenceRelation.Detail };
        await Db.Context.SaveChangesAsync();

        var sales = await Db.Context.Set<PermissionGroup>().AsNoTracking().SingleAsync(g => g.Key == "sales");
        await PermitAsync(Head, sales.Id, new FieldPermissionDto(secret.Id, sales.Id, FieldAccess.Hidden), new FieldPermissionDto(peer.Id, sales.Id, FieldAccess.Hidden));
        await PermitAsync(Sub, sales.Id, new FieldPermissionDto(amount.Id, sales.Id, FieldAccess.Hidden));

        var other = await TreeAsync("別人的");
        var mine = await TreeAsync("我的");
        Db.Context.Set<Record>().Single(r => r.Id == mine.Head).OwnerUserId = Reader;
        await Db.Context.SaveChangesAsync();
        var (h, l, s) = (await ModuleAsync(Head), await ModuleAsync(Line), await ModuleAsync(Sub));
        return new Rig(h, l, s, F(h, note.Id), F(h, secret.Id), F(h, peer.Id), F(l, lineLink.Id), F(s, subLink.Id), F(s, amount.Id),
            mine.Head, mine.Line, mine.Sub, other.Head, other.Line);

        async Task<(long Head, long Line, long Sub)> TreeAsync(string title)
        {
            var titles = new Dictionary<string, string>();
            foreach (var key in new[] { Head, Line, Sub }) titles[key] = $"f_{(await Detail(key)).TitleFieldId}";
            var sub = new DetailRowInput(null, new() { [titles[Sub]] = J("\"子表列\""), [$"f_{amount.Id}"] = J("98765") }, null);
            var line = new DetailRowInput(null, new() { [titles[Line]] = J("\"明細\"") }, null, Details: new() { [Sub] = [sub] });
            var r = await Send(new CreateRecordRequest(Head,
                new() { [titles[Head]] = J($"\"{title}\""), [$"f_{note.Id}"] = J("\"看得到\""), [$"f_{secret.Id}"] = J("123.45") }, Details: new() { [Line] = [line] }));
            r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
            var head = ((Application.Dynamic.RecordService.Data.DynamicRecordResponse)r.Data!).Id;
            var lineId = await ChildAsync(Line, head);
            return (head, lineId, await ChildAsync(Sub, lineId));
        }
    }

    /// <summary>表頭或明細底下剛建的那一筆。</summary>
    private async Task<long> ChildAsync(string module, long parent)
    {
        var id = await Db.Context.Set<Module>().Where(m => m.Key == module).Select(m => m.Id).SingleAsync();
        return (await Db.Context.Set<Record>().AsNoTracking().Where(r => r.ModuleId == id).ToListAsync())
            .Single(r => JsonDocument.Parse(r.ValuesJson).RootElement.EnumerateObject().Any(p => p.Value.ToString() == parent.ToString())).Id;
    }

    /// <summary>表頭給群組「自己的」範圍；明細與子表的動作和範圍沿用表頭，只設欄位。</summary>
    private async Task PermitAsync(string module, long group, params FieldPermissionDto[] fields)
    {
        List<GroupPermissionDto> groups = module == Head
            ? [new GroupPermissionDto(group, new PrivilegesDto(true, true, true, false, false, false, false), DataScope.Own)] : [];
        var r = await Send(new SaveModulePermissionsRequest(module, new ModulePermissionsDto(groups, [], [.. fields], [])));
        r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
    }

    private Task<Module> ModuleAsync(string key) =>
        Db.Context.Set<Module>().Include(m => m.Workflow).Include(m => m.Blocks).ThenInclude(b => b.Fields).SingleAsync(m => m.Key == key);

    private static Field F(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == id);

    private IRecordGate Gate => Svc<IRecordGate>();

    private Task<IModuleView?> Open(Module m) => Gate.OpenAsync(m, CancellationToken.None);

    private Task<IModuleView?> OpenForMessage(Module m) => Gate.OpenForMessageAsync(m, CancellationToken.None);

    /// <summary>只有事件排程能進入內部執行（internal），測試用反射模擬。</summary>
    private IDisposable EnterScheduledRun() =>
        (IDisposable)typeof(ScheduledRun).GetMethod("Enter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Svc<ScheduledRun>(), null)!;

    private static bool[] Seen(Rig r, IModuleView v) => [v.CanSee(r.Note), v.CanSee(r.Secret), v.TitleVisible, v.Unrestricted];

    [Fact]
    public async Task VG03_讀不到權限輸入或沒有權限_回null()
    {
        var r = await RigAsync();
        As("no-such-user");
        (await Open(r.Head)).Should().BeNull("讀不到權限輸入");
        (await OpenForMessage(r.Head)).Should().BeNull();
        (await Open(r.Sub)).Should().BeNull();
        As(Reader);
        await NewModuleWithoutPermission();
        (await Open(await ModuleAsync("vg-none"))).Should().BeNull("沒有 Read");

        async Task NewModuleWithoutPermission()
        {
            As("admin");
            await NewModule("vg-none", activate: true);
            As(Reader);
        }
    }

    [Fact]
    public async Task VG04_事件的系統身分途中_看得到的和系統身分外相同()
    {
        var r = await RigAsync();
        As(Reader);
        var outside = (await Open(r.Head))!;
        using (Svc<ISystemIdentity>().Enter(null))
        {
            var inside = (await Open(r.Head))!;
            Seen(r, inside).Should().Equal(Seen(r, outside)).And.Equal(true, false, true, false);
            (await inside.ByIdsAsync([r.Other], default))[r.Other].State.Should().Be(LookupState.Restricted, "系統身分不能放大讀者的範圍");
            Seen(r, (await OpenForMessage(r.Head))!).Should().Equal(Seen(r, outside));
            Svc<ISystemIdentity>().Active.Should().BeTrue("判斷完要還原");
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("feed:x", false)]
    [InlineData("feed:x", true)]
    public async Task VG05_沒有使用者身分只有排程的內部執行組訊息時看得到(string user, bool scheduled)
    {
        var r = await RigAsync();
        As(user);
        using var run = scheduled ? EnterScheduledRun() : null;
        using var writing = Svc<ISystemIdentity>().Enter(null);

        (await Open(r.Head)).Should().BeNull("讀資料用一律讀不到");
        var message = await OpenForMessage(r.Head);
        if (user == "" && scheduled)
        {
            Seen(r, message!).Should().Equal(true, true, true, true);
            (await Gate.SeeForMessageAsync(r.Head, await RowAsync(r.Other), default))!.Title.Should().Be("別人的");
        }
        else message.Should().BeNull("遺失身分或饋送的身分不能當成排程");
        Svc<ISystemIdentity>().Active.Should().BeTrue();
    }

    private Task<Record> RowAsync(long id) => Db.Context.Set<Record>().AsNoTracking().SingleAsync(x => x.Id == id);

    [Fact]
    [Trait("Category", "Postgres")]
    public async Task VG06_自己的_別人的_不存在的_只有自己的有值()
    {
        var r = await RigAsync();
        As(Reader);
        var got = await (await Open(r.Head))!.ByIdsAsync([r.Mine, r.Other, 987654321], default);

        got.ToDictionary(x => x.Key, x => x.Value.State).Should().BeEquivalentTo(new Dictionary<long, LookupState>
        { [r.Mine] = LookupState.Visible, [r.Other] = LookupState.Restricted, [987654321] = LookupState.Missing });
        got[r.Other].Record.Should().BeNull();
        got[987654321].Record.Should().BeNull();
        var mine = got[r.Mine].Record!;
        mine.Title.Should().Be("我的");
        mine.Get(r.Note).TryGet(out var note).Should().BeTrue();
        note!.Value.GetString().Should().Be("看得到");
        mine.Get(r.Secret).IsHidden.Should().BeTrue();
        mine.VisibleValues.Should().NotContainKey(r.Secret.Key);
        mine.Get(r.Peer).IsHidden.Should().BeTrue();
        (await Gate.SeeForMessageAsync(r.Head, await RowAsync(r.Other), default)).Should().BeNull();
        (await Gate.SeeForMessageAsync(r.Line, await RowAsync(r.Mine), default)).Should().BeNull("別的模組的記錄");
    }

    [Theory]
    [Trait("Category", "Postgres")]
    [InlineData("none")]
    [InlineData("root")]
    [InlineData("line")]
    [InlineData("sub")]
    [InlineData("rootOutOfScope")]
    public async Task VG07_子表列要逐層連回未刪除且在範圍內的根表頭(string broken)
    {
        var r = await RigAsync();
        var target = await Db.Context.Set<Record>().SingleAsync(x => x.Id == (broken == "line" ? r.MyLine : broken == "sub" ? r.MySub : r.Mine));
        if (broken == "rootOutOfScope") target.OwnerUserId = "admin";
        else if (broken != "none") target.DeleteFlag = true;
        await Db.Context.SaveChangesAsync();
        As(Reader);
        var view = (await Open(r.Sub))!;

        var got = (await view.ByIdsAsync([r.MySub], default))[r.MySub];
        var rows = await view.ByRefAsync(r.SubLink, r.MyLine, default);
        if (broken == "none")
        {
            got.Record!.Title.Should().Be("子表列");
            got.Record.Get(r.Amount).IsHidden.Should().BeTrue();
            rows.Rows.Should().ContainSingle().Which.Id.Should().Be(r.MySub);
            rows.AnyOutside.Should().BeFalse();
        }
        else
        {
            got.Record.Should().BeNull();
            rows.Rows.Should().BeEmpty();
            if (broken != "sub") rows.AnyOutside.Should().BeTrue("有列不在範圍內，不能當成沒有列");
        }
    }

    /// <summary>說明「這次剛刪的列」：上層一起刪掉也算看得到，但只限這列本身已刪除、根表頭仍在讀者範圍內。</summary>
    [Theory]
    [Trait("Category", "Postgres")]
    [InlineData("line,sub", true, true, true)]
    [InlineData("root,line,sub", true, true, true)]
    [InlineData("line,sub", false, true, false)]
    [InlineData("line", true, true, false)]
    [InlineData("line,sub", true, false, false)]
    public async Task VG07b_剛刪的子表列_上層同時刪除時只在範圍內看得到(string deleted, bool includeDeleted, bool inScope, bool seen)
    {
        var r = await RigAsync();
        foreach (var (name, id) in new[] { ("root", r.Mine), ("line", r.MyLine), ("sub", r.MySub) })
            if (deleted.Split(',').Contains(name)) Db.Context.Set<Record>().Single(x => x.Id == id).DeleteFlag = true;
        if (!inScope) Db.Context.Set<Record>().Single(x => x.Id == r.Mine).OwnerUserId = "admin";
        await Db.Context.SaveChangesAsync();
        As(Reader);

        var got = await Gate.SeeForMessageAsync(r.Sub, await RowAsync(r.MySub), default, includeDeleted);
        (got is not null).Should().Be(seen);
        if (seen) got!.Get(r.Amount).IsHidden.Should().BeTrue("欄位遮罩照舊");
    }

    [Fact]
    public async Task VG08_判斷途中丟例外_系統身分還原到進入前的層數_換讀者不沿用()
    {
        var r = await RigAsync();
        As(Reader);
        var system = Svc<ISystemIdentity>();
        var outer = system.Enter(null);
        var inner = system.Enter(null);
        var act = () => Svc<ReaderContext>().ReadAsync<object>(true, () =>
        {
            system.Active.Should().BeFalse("途中是讀者");
            throw new InvalidOperationException("途中");
        });
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("途中");
        system.Active.Should().BeTrue();
        inner.Dispose();
        system.Active.Should().BeTrue("外層還在");
        outer.Dispose();
        system.Active.Should().BeFalse();

        (await Open(r.Head))!.CanSee(r.Secret).Should().BeFalse();
        As("admin");
        (await Open(r.Head))!.CanSee(r.Secret).Should().BeTrue("關卡不快取，換讀者重新判斷");
        As(Reader);
        (await Open(r.Head))!.CanSee(r.Secret).Should().BeFalse();
    }

    [Fact]
    public async Task VG09_依賴不完整或看不到就遮蔽_隱藏的參照欄位不能拿來查列()
    {
        var r = await RigAsync();
        var row = await Db.Context.Set<Record>().SingleAsync(x => x.Id == r.Mine);
        row.ValuesJson = JsonSerializer.Serialize(new Dictionary<string, object> { [r.Peer.Key] = r.Other.ToString() });
        await Db.Context.SaveChangesAsync();
        (await Deactivate(r.Note.Id)).IsSuccess.Should().BeTrue();
        As("admin");
        var head = await ModuleAsync(Head);
        var full = (await (await Open(head))!.ByIdsAsync([r.Mine], default))[r.Mine].Record!;
        full.Disclose(8.50m, F(head, r.Secret.Id)).Text.Should().Be("8.5");
        full.Disclose(8m).Text.Should().Be(Disclosed.Mask, "沒說依賴什麼");
        full.Disclose(8m, r.Amount).IsHidden.Should().BeTrue("別的模組的欄位");
        full.Disclose(8m, F(head, r.Secret.Id), F(head, r.Note.Id)).IsHidden.Should().BeTrue("停用的欄位");
        default(Disclosed).Text.Should().Be("…");
        default(Disclosed).TryGet(out _).Should().BeFalse();

        As(Reader);
        var view = (await Open(head))!;
        (await view.ByIdsAsync([r.Mine], default))[r.Mine].Record!.Disclose(8m, F(head, r.Secret.Id)).IsHidden.Should().BeTrue("看不到的欄位");
        foreach (var id in new[] { r.Other, 123456789L })
        {
            var rows = await view.ByRefAsync(F(head, r.Peer.Id), id, default);
            rows.Rows.Should().BeEmpty();
            rows.AnyOutside.Should().BeTrue("有沒有命中回應一樣");
        }
    }

    [Theory]
    [InlineData(ModuleStatus.Active, true)]
    [InlineData(ModuleStatus.Closed, true)]
    [InlineData(ModuleStatus.Draft, false)]
    [InlineData(ModuleStatus.Inactive, false)]
    public async Task VG10_已關閉的模組讀得到_草稿與停用讀不到(ModuleStatus status, bool readable)
    {
        var r = await RigAsync();
        r.Head.Status = status;
        await Db.Context.SaveChangesAsync();
        As(Reader);
        (await Open(r.Head) is not null).Should().Be(readable);
        (await Open(r.Sub) is not null).Should().Be(readable, "子表跟著根表頭");
    }
}
