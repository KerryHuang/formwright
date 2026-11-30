using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.ApplicationTests.Dynamic.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 畫面通道的彙總與公式遮罩（#74、#75；使用者 2026-11-21 裁決：比照 MCP 通道）。讀者看不到的欄位，不能經由
/// 一般參照來源的彙總、以它為條件的彙總、或引用它的停用公式帶出值；系統管理員照常看得到。
/// 情境：附加費用（一般參照指回採購單）的「機密」與單據的「獎金」對 buyers、finance 隱藏，明細「單價」對 buyers 隱藏。
/// 採購單另加：機密合計（加總機密）、機密筆數（條件是機密 &gt; 0）、機密合計公式、高價筆數（明細來源、條件是單價 &gt; 100）、
/// 數量筆數（條件是數量，對照組）、獎金公式（獎金 × 1，存值後停用）。
/// </summary>
[Trait("Category", "Postgres")]
public class RollupFormulaMaskTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    private PurchaseRig _r = null!;
    private long _secret, _refSum, _refCount, _refSumX, _priceCount, _qtyCount, _bonus, _bonusX, _buyers;

    private async Task Rig()
    {
        _r = await BuildPurchase();
        _secret = (await MustAdd(_r.Extra, FieldType.Decimal, new FieldConfig { IsFilterable = true, Scale = 0 }, "機密")).Id;
        _refSum = (await MustAdd(_r.Module, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(_r.ExtraRef, RollupFunction.Sum, _secret, null) }, "機密合計")).Id;
        _refCount = (await MustAdd(_r.Module, FieldType.Rollup, new FieldConfig
        {
            Rollup = new RollupConfig(_r.ExtraRef, RollupFunction.Count, null, J($$"""{"field":{{_secret}},"op":"gt","value":0}"""))
        }, "機密筆數")).Id;
        _refSumX = (await MustAdd(_r.Module, FieldType.Formula,
            new FieldConfig { Formula = $"{{{_refSum}}} * 1", ResultType = "number", Scale = 0 }, "機密合計公式")).Id;
        _priceCount = (await MustAdd(_r.Module, FieldType.Rollup, new FieldConfig
        {
            Rollup = new RollupConfig(_r.LineHead, RollupFunction.Count, null, J($$"""{"field":{{_r.LinePrice}},"op":"gt","value":100}"""))
        }, "高價筆數")).Id;
        _qtyCount = (await MustAdd(_r.Module, FieldType.Rollup, new FieldConfig
        {
            Rollup = new RollupConfig(_r.LineHead, RollupFunction.Count, null, J($$"""{"field":{{_r.LineQty}},"op":"gt","value":0}"""))
        }, "數量筆數")).Id;
        _bonus = (await MustAdd(_r.Module, FieldType.Decimal, new FieldConfig { Scale = 0 }, "獎金")).Id;
        _bonusX = (await MustAdd(_r.Module, FieldType.Formula,
            new FieldConfig { Formula = $"{{{_bonus}}} * 1", ResultType = "number", Scale = 0 }, "獎金公式")).Id;
        await SeedFlow(_r, "po-g", _r.Confirmed, 1, Def(null, Stage("fin", Group(FinanceGroup))));
        (await SaveWorkflow(_r, [Needs(_r.Draft, _r.Confirmed), Plain(_r.Confirmed, _r.Partial), Plain(_r.Partial, _r.Received),
            Plain(_r.Confirmed, _r.Cancelled)])).IsSuccess.Should().BeTrue();

        var group = new PermissionGroup { Key = "buyers", NameI18n = Text("buyers") };
        Db.Context.Add(group);
        await Db.Context.SaveForTestsAsync();
        _buyers = group.Id;
        Db.Context.AddRange(new UserGroupMapping { GroupId = _buyers, UserId = "buyer1" }, new UserGroupMapping { GroupId = _buyers, UserId = "buyer2" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        As("admin");
        foreach (var (m, field) in new[] { (_r.Module, _bonus), (_r.Extra, _secret) })
        {
            var res = await Send(new SaveModulePermissionsRequest(m, new ModulePermissionsDto(
                [new GroupPermissionDto(_buyers, new PrivilegesDto(true, true, true, true, true, true, false), DataScope.All)], [],
                [new FieldPermissionDto(field, _buyers, FieldAccess.Hidden), new FieldPermissionDto(field, FinanceGroup, FieldAccess.Hidden)], [])));
            res.IsSuccess.Should().BeTrue(Dump(res));
        }
        await HideDetailFor(_r.Line, _r.LinePrice, _buyers);
    }

    private async Task<EffectivePermissions> Perms(string user)
    {
        As(user);
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var m = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(_r.Module, includeChildren: true, CancellationToken.None))!;
        return (await sp.GetRequiredService<IDynamicAccessGuard>().AuthorizeAsync(m, PermissionAction.Read, CancellationToken.None)).Permissions!;
    }

    /// <summary>admin 建一張單據（明細單價 300）與一筆附加費用（機密 1234），獎金 7；回傳單據 Id。</summary>
    private async Task<long> PoWithExtra()
    {
        As("admin");
        var po = await NewPo(_r, qty: 2, price: 300, extra: V((_bonus, 7)));
        var created = await Send(new CreateRecordRequest(_r.Extra, new Dictionary<string, JsonElement?>
        {
            [$"f_{TitleId(_r.Extra)}"] = JsonSerializer.SerializeToElement("運費"), [$"f_{_r.ExtraRef}"] = JsonSerializer.SerializeToElement(po.Id),
            [$"f_{_secret}"] = JsonSerializer.SerializeToElement(1234),
        }));
        created.IsCreated.Should().BeTrue(Dump(created));
        return po.Id;
    }

    private async Task<DynamicRecordResponse> Get(string user, long id)
    {
        As(user);
        var res = await Send(new GetRecordRequest(id));
        res.IsSuccess.Should().BeTrue(Dump(res));
        return (DynamicRecordResponse)res.Data!;
    }

    private string[] RefKeys => [$"f_{_refSum}", $"f_{_refCount}", $"f_{_refSumX}"];

    // ───────── #74 第 1 點：一般參照來源的彙總 ─────────

    [Fact]
    public async Task Guard_RegularRefSource_SumOfHidden_HiddenForReader_VisibleForAdmin()
    {
        await Rig();
        (await Perms("buyer1")).HiddenFieldIds.Should().Contain([_refSum, _refSumX]);
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Record_RegularRefSource_SumOfHidden_NotReturned()
    {
        await Rig();
        var po = await PoWithExtra();

        var admin = await Get("admin", po);
        admin.Values[$"f_{_refSum}"]!.Value.GetDecimal().Should().Be(1234, "對照：來源只有一筆時 SUM 等於原值");
        admin.Values[$"f_{_refSumX}"]!.Value.GetDecimal().Should().Be(1234);
        (await Get("buyer1", po)).Values.Keys.Should().NotContain([$"f_{_refSum}", $"f_{_refSumX}"]);
    }

    [Fact]
    public async Task List_RegularRefSource_SumOfHidden_NotReturned()
    {
        await Rig();
        await PoWithExtra();

        async Task<DynamicRecordResponse> Row(string user)
        {
            As(user);
            var res = await Send(new GetPagedRecordsRequest(_r.Module, 1, 20, null, [], [], null));
            res.IsSuccess.Should().BeTrue(Dump(res));
            return ((PagedResponse<DynamicRecordResponse>)res.Data!).Items.Single();
        }
        (await Row("admin")).Values.Keys.Should().Contain(RefKeys);
        (await Row("buyer1")).Values.Keys.Should().NotContain(RefKeys);
    }

    [Fact]
    public async Task Export_RegularRefSource_SumOfHidden_ColumnExcluded()
    {
        await Rig();
        await PoWithExtra();
        async Task<string> Csv(string user)
        {
            As(user);
            var res = await Send(new ExportRecordsRequest(_r.Module, "csv", null, [], [], null, "zh-TW"));
            res.IsSuccess.Should().BeTrue(Dump(res));
            return Encoding.UTF8.GetString(((ExportFile)res.Data!).Content);
        }

        (await Csv("admin")).Should().Contain("機密合計").And.Contain("機密筆數").And.Contain("1234");
        (await Csv("buyer1")).Should().NotContain("機密合計").And.NotContain("機密筆數").And.NotContain("1234");
    }

    // ───────── #75：條件引用看不到欄位的彙總 ─────────

    [Fact]
    public async Task Guard_ConditionOnHidden_HiddenForReader_VisibleForAdmin()
    {
        await Rig();
        var buyer = await Perms("buyer1");
        buyer.HiddenFieldIds.Should().Contain(_refCount, "一般參照來源、條件是看不到的機密")
            .And.Contain(_priceCount, "明細來源、條件是看不到的單價")
            .And.NotContain(_qtyCount, "條件只引用看得到的數量");
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Record_ConditionOnHidden_NotReturned()
    {
        await Rig();
        var po = await PoWithExtra();

        var admin = await Get("admin", po);
        admin.Values[$"f_{_refCount}"]!.Value.GetDecimal().Should().Be(1);
        admin.Values[$"f_{_priceCount}"]!.Value.GetDecimal().Should().Be(1);
        var buyer = await Get("buyer1", po);
        buyer.Values.Keys.Should().NotContain([$"f_{_refCount}", $"f_{_priceCount}"]).And.Contain($"f_{_qtyCount}");
    }

    /// <summary>條件解析失敗（運算子不存在）時 RollupCalculator 會略過條件算全部來源列，讀者端一律隱藏；管理員照常。</summary>
    [Fact]
    public async Task Guard_ConditionUnparsable_HiddenForReader()
    {
        await Rig();
        var field = await Db.Context.Set<Field>().SingleAsync(f => f.Id == _qtyCount);
        field.Config = field.Config with { Rollup = field.Config.Rollup! with { Condition = J($$"""{"field":{{_r.LineQty}},"op":"bogus","value":0}""") } };
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        (await Perms("buyer1")).HiddenFieldIds.Should().Contain(_qtyCount);
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    // ───────── #74 第 2 點：引用隱藏欄位的停用公式 ─────────

    private async Task DisableBonusFormula()
    {
        var field = await Db.Context.Set<Field>().SingleAsync(f => f.Id == _bonusX);
        field.Status = FieldStatus.Inactive;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task DisabledFormula_RefsHidden_NotReturned()
    {
        await Rig();
        var po = await PoWithExtra();
        await DisableBonusFormula();

        (await Get("admin", po)).Values[$"f_{_bonusX}"]!.Value.GetDecimal().Should().Be(7, "對照：停用的公式存過的值仍讀得到");
        (await Perms("buyer1")).HiddenFieldIds.Should().Contain(_bonusX);
        (await Get("buyer1", po)).Values.Keys.Should().NotContain($"f_{_bonusX}");
    }

    /// <summary>
    /// 公式與彙總本來不記歷程（RecordHistoryWriter 略過計算欄位）；這裡直接寫兩列，鎖住歷程查詢套用同一個遮罩
    /// （舊資料或日後改寫入規則時不外洩）。
    /// </summary>
    [Fact]
    public async Task History_DisabledFormulaAndRefRollup_HiddenForReader()
    {
        await Rig();
        var po = await PoWithExtra();
        await DisableBonusFormula();
        foreach (var field in new[] { _bonusX, _refSum })
            Db.Context.Add(new RecordHistory
            {
                RecordId = po, FieldId = field, Operation = RecordHistoryOperation.Update, OldValue = "1", NewValue = "1234",
                ChangedUserId = "admin", ChangedTime = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Unspecified),
            });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        async Task<List<string?>> Keys(string user)
        {
            As(user);
            var res = await Send(new GetRecordHistoryRequest(po, 1, 100, null));
            res.IsSuccess.Should().BeTrue(Dump(res));
            return ((PagedResponse<RecordHistoryResponse>)res.Data!).Items.Select(i => i.FieldKey).ToList();
        }
        (await Keys("admin")).Should().Contain([$"f_{_bonusX}", $"f_{_refSum}"], "對照：管理員讀得到這兩列");
        (await Keys("buyer1")).Should().NotContain([$"f_{_bonusX}", $"f_{_refSum}"]);
    }

    // ───────── 來源參照欄位停用 ─────────

    /// <summary>
    /// 彙總的來源參照欄位停用後（直接改資料庫；正式路徑要先停用彙總才能停用它），彙總設定已失效、重新啟用前要重驗，
    /// 讀者端一律隱藏（fail closed）；管理員照常。用「追加費用合計」：加總對象（金額）讀者看得到，只因來源失效而隱藏。
    /// </summary>
    [Fact]
    public async Task SourceRefInactive_RollupHiddenForReader_VisibleForAdmin()
    {
        await Rig();
        (await Perms("buyer1")).HiddenFieldIds.Should().NotContain(_r.ExtraSum, "對照：來源有效時讀者看得到");
        var field = await Db.Context.Set<Field>().SingleAsync(f => f.Id == _r.ExtraRef);
        field.Status = FieldStatus.Inactive;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        (await Perms("buyer1")).HiddenFieldIds.Should().Contain(_r.ExtraSum);
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    // ───────── #156：對來源模組沒有讀取權 ─────────

    private long _extraCount, _extraCountX, _assist;

    /// <summary>
    /// 採購單加「附加費用筆數」（一般參照來源、沒有加總對象也沒有條件）與引用它的公式；assist 群組（emp1）對採購單有讀取與 Pricing，
    /// 對附加費用、明細沒有任何權限列（明細的動作軸取表頭，看得到）。buyers 對兩個模組都有讀取權（對照組）。
    /// </summary>
    private async Task RigNoSourceRead()
    {
        await Rig();
        _extraCount = (await MustAdd(_r.Module, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(_r.ExtraRef, RollupFunction.Count, null, null) }, "附加費用筆數")).Id;
        _extraCountX = (await MustAdd(_r.Module, FieldType.Formula,
            new FieldConfig { Formula = $"{{{_extraCount}}} * 1", ResultType = "number", Scale = 0 }, "附加費用筆數公式")).Id;
        var group = new PermissionGroup { Key = "assist", NameI18n = Text("assist") };
        Db.Context.Add(group);
        await Db.Context.SaveForTestsAsync();
        _assist = group.Id;
        Db.Context.Add(new UserGroupMapping { GroupId = _assist, UserId = "emp1" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        As("admin");
        var all = new PrivilegesDto(true, true, true, true, true, true, false);
        var res = await Send(new SaveModulePermissionsRequest(_r.Module, new ModulePermissionsDto(
            [new GroupPermissionDto(_buyers, all, DataScope.All), new GroupPermissionDto(_assist, all, DataScope.All)], [],
            [new FieldPermissionDto(_bonus, _buyers, FieldAccess.Hidden), new FieldPermissionDto(_bonus, FinanceGroup, FieldAccess.Hidden)], [])));
        res.IsSuccess.Should().BeTrue(Dump(res));
    }

    [Fact]
    public async Task Guard_NoSourceRead_CountSumAndFormula_Hidden()
    {
        await RigNoSourceRead();
        var assist = await Perms("emp1");
        assist.HiddenFieldIds.Should().Contain(_extraCount, "沒有加總對象也沒有條件的筆數彙總，來源模組沒有讀取權也隱藏")
            .And.Contain(_r.ExtraSum, "加總對象（金額）沒有欄位例外，只因來源模組沒有讀取權而隱藏")
            .And.Contain([_extraCountX, _r.Total, _r.NetTotal], "引用它的公式一併隱藏");
        assist.HiddenFieldIds.Should().NotContain([_qtyCount, _r.LineSum], "明細來源的動作軸取表頭，表頭看得到就照舊");
        var buyer = await Perms("buyer1");
        buyer.HiddenFieldIds.Should().NotContain([_extraCount, _extraCountX, _r.ExtraSum], "對照：有來源讀取權照舊");
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Record_NoSourceRead_RollupsNotReturned()
    {
        await RigNoSourceRead();
        var po = await PoWithExtra();

        var admin = await Get("admin", po);
        admin.Values[$"f_{_extraCount}"]!.Value.GetDecimal().Should().Be(1);
        admin.Values[$"f_{_extraCountX}"]!.Value.GetDecimal().Should().Be(1);
        (await Get("buyer1", po)).Values.Keys.Should().Contain([$"f_{_extraCount}", $"f_{_extraCountX}", $"f_{_r.ExtraSum}"]);
        var assist = await Get("emp1", po);
        assist.Values.Keys.Should().NotContain([$"f_{_extraCount}", $"f_{_extraCountX}", $"f_{_r.ExtraSum}", $"f_{_r.Total}"])
            .And.Contain([$"f_{_qtyCount}", $"f_{_r.LineSum}"]);
    }

    private async Task<EffectivePermissions> PermsOf(string user, string moduleKey)
    {
        As(user);
        using var scope = NewScope();
        var sp = scope.ServiceProvider;
        var m = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(moduleKey, includeChildren: true, CancellationToken.None))!;
        return (await sp.GetRequiredService<IDynamicAccessGuard>().AuthorizeAsync(m, PermissionAction.Read, CancellationToken.None)).Permissions!;
    }

    private async Task<long> NewGroup(string key, params string[] users)
    {
        var group = new PermissionGroup { Key = key, NameI18n = Text(key) };
        Db.Context.Add(group);
        await Db.Context.SaveForTestsAsync();
        foreach (var u in users) Db.Context.Add(new UserGroupMapping { GroupId = group.Id, UserId = u });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        return group.Id;
    }

    private async Task GrantProgramRead(long groupId, string moduleKey)
    {
        As("admin");
        Db.Context.Add(new GroupProgramPrivilege { GroupId = groupId, ProgramCode = (await Detail(moduleKey)).ProgramCode, CanRead = true });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    /// <summary>
    /// #156 審查必修 1：來源是明細模組、但彙總經一般參照（明細上的「供應商別」指回供應商）時，能不能讀照讀明細的規則看表頭（採購單）的動作軸。
    /// emp2：讀得到供應商、明細模組殘留讀取列、讀不到採購單 → 隱藏；emp3：讀得到供應商與採購單、明細沒有自己的列 → 顯示。
    /// </summary>
    [Fact]
    public async Task DetailSourceViaRegularRef_ReadFollowsHeader()
    {
        await Rig();
        var vendorRef = (await MustAdd(_r.Line, FieldType.Reference, RefTo(_r.Vendor), "供應商別")).Id;
        var lineCount = (await MustAdd(_r.Vendor, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(vendorRef, RollupFunction.Count, null, null) }, "明細筆數")).Id;
        var residual = await NewGroup("residual", "emp2");
        var header = await NewGroup("header", "emp3");
        As("admin");
        var read = new PrivilegesDto(true, false, false, false, false, false, false);
        var res = await Send(new SaveModulePermissionsRequest(_r.Vendor, new ModulePermissionsDto(
            [new GroupPermissionDto(residual, read, DataScope.All), new GroupPermissionDto(header, read, DataScope.All)], [], [], [])));
        res.IsSuccess.Should().BeTrue(Dump(res));
        await GrantProgramRead(residual, _r.Line);
        await GrantProgramRead(header, _r.Module);

        (await PermsOf("emp2", _r.Vendor)).HiddenFieldIds.Should().Contain(lineCount, "明細殘留的讀取列不算數，表頭讀不到");
        (await PermsOf("emp3", _r.Vendor)).HiddenFieldIds.Should().NotContain(lineCount, "表頭讀得到就讀得到明細");
    }

    /// <summary>
    /// #165：來源是明細模組、經一般參照（明細上的「供應商別」）的無條件筆數。emp3 讀得到供應商與採購單（表頭），
    /// 表頭模組停用或表頭 program 停用後就讀不到明細，筆數要隱藏；用 <see cref="RollupSourceMasks.PrepareAsync"/>
    /// 預載的批次路徑與單人路徑（guard）結果一致。
    /// </summary>
    [Theory]
    [InlineData("module")]
    [InlineData("program")]
    public async Task DetailSourceViaRegularRef_HeaderOff_CountHidden_BatchSameAsSingle(string off)
    {
        await Rig();
        var vendorRef = (await MustAdd(_r.Line, FieldType.Reference, RefTo(_r.Vendor), "供應商別")).Id;
        var lineCount = (await MustAdd(_r.Vendor, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(vendorRef, RollupFunction.Count, null, null) }, "明細筆數")).Id;
        var header = await NewGroup("header", "emp3");
        As("admin");
        var res = await Send(new SaveModulePermissionsRequest(_r.Vendor, new ModulePermissionsDto(
            [new GroupPermissionDto(header, new PrivilegesDto(true, false, false, false, false, false, false), DataScope.All)], [], [], [])));
        res.IsSuccess.Should().BeTrue(Dump(res));
        await GrantProgramRead(header, _r.Module);

        async Task<IReadOnlySet<long>> Batched()
        {
            As("emp3");
            using var scope = NewScope();
            var sp = scope.ServiceProvider;
            var vendor = (await sp.GetRequiredService<IModuleRepository>().GetByKeyAsync(_r.Vendor, includeChildren: true, CancellationToken.None))!;
            var inputs = (await sp.GetRequiredService<IPermissionRepository>().LoadInputsAsync("emp3", vendor, CancellationToken.None))!;
            var masks = sp.GetRequiredService<RollupSourceMasks>();
            var batch = await masks.PrepareAsync(vendor, ["emp3"], CancellationToken.None);
            var (ok, mask) = await masks.LoadAsync(vendor, inputs, "emp3", CancellationToken.None, batch);
            ok.Should().BeTrue();
            return PermissionResolver.Resolve(vendor, inputs, null, mask).HiddenFieldIds;
        }

        (await PermsOf("emp3", _r.Vendor)).HiddenFieldIds.Should().NotContain(lineCount, "對照：表頭讀得到");
        (await Batched()).Should().NotContain(lineCount, "對照：批次路徑同樣顯示");

        var head = await Db.Context.Set<Module>().SingleAsync(m => m.Key == _r.Module);
        if (off == "module") head.Status = ModuleStatus.Inactive;
        else (await Db.Context.Set<DynamicProgram>().SingleAsync(p => p.ProgramCode == head.ProgramCode)).Active = false;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        var single = (await PermsOf("emp3", _r.Vendor)).HiddenFieldIds;
        single.Should().Contain(lineCount, $"表頭{(off == "module" ? "模組" : " program ")}停用，讀不到明細");
        (await Batched()).Should().BeEquivalentTo(single, "批次預載與單人路徑結果一致");
    }

    /// <summary>
    /// #156 審查必修 2：附加費用（B）上有「備註筆數」＝對備註模組（C）的無條件筆數，buyers 讀得到 A、B，讀不到 C。
    /// 採購單（A）的彙總以「備註筆數 &gt; 0」為條件（設計器已擋，直接改資料庫模擬既存定義）：不能經它推知 C 有沒有資料，讀者端隱藏。
    /// </summary>
    [Fact]
    public async Task SecondLevelCount_ViaOuterCondition_Hidden()
    {
        await Rig();
        var note = "po-note";
        await NewModule(note);
        var noteRef = (await MustAdd(note, FieldType.Reference, RefTo(_r.Extra), "附加費用")).Id;
        (await Send(new DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest(note))).IsSuccess.Should().BeTrue();
        var noteCount = (await MustAdd(_r.Extra, FieldType.Rollup,
            new FieldConfig { Rollup = new RollupConfig(noteRef, RollupFunction.Count, null, null) }, "備註筆數")).Id;
        var outer = (await MustAdd(_r.Module, FieldType.Rollup, new FieldConfig
        {
            Rollup = new RollupConfig(_r.ExtraRef, RollupFunction.Count, null, J($$"""{"field":{{_r.ExtraAmount}},"op":"gt","value":0}"""))
        }, "有備註的附加費用")).Id;
        var field = await Db.Context.Set<Field>().SingleAsync(f => f.Id == outer);
        field.Config = field.Config with { Rollup = field.Config.Rollup! with { Condition = J($$"""{"field":{{noteCount}},"op":"gt","value":0}""") } };
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        (await PermsOf("buyer1", _r.Extra)).HiddenFieldIds.Should().Contain(noteCount, "對照：直接讀附加費用時備註筆數已隱藏");
        (await Perms("buyer1")).HiddenFieldIds.Should().Contain(outer);
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    /// <summary>#156 審查必修 3：來源參照停用後，無條件筆數彙總與引用它的公式對讀者保守隱藏（即使讀得到來源模組）；管理員畫面照常。</summary>
    [Fact]
    public async Task SourceRefInactive_CountAll_HiddenForReader()
    {
        await RigNoSourceRead();
        (await Perms("buyer1")).HiddenFieldIds.Should().NotContain([_extraCount, _extraCountX], "對照：來源有效且讀得到");
        var field = await Db.Context.Set<Field>().SingleAsync(f => f.Id == _r.ExtraRef);
        field.Status = FieldStatus.Inactive;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        (await Perms("buyer1")).HiddenFieldIds.Should().Contain([_extraCount, _extraCountX]);
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    /// <summary>
    /// #156 複審：來源模組停用（模組與 program 一起停用，授權列保留）後，讀者直接讀來源會被拒，彙總與衍生公式也要隱藏；管理員畫面照常。
    /// </summary>
    [Fact]
    public async Task SourceModuleDeactivated_RollupHidden()
    {
        await RigNoSourceRead();
        (await Perms("buyer1")).HiddenFieldIds.Should().NotContain([_extraCount, _extraCountX, _r.ExtraSum], "對照：來源啟用且讀得到");
        As("admin");
        var res = await Send(new DynamicModules.Application.Dynamic.ModuleService.Commands.DeactivateModule.DeactivateModuleRequest(_r.Extra));
        res.IsSuccess.Should().BeTrue(Dump(res));

        (await Perms("buyer1")).HiddenFieldIds.Should().Contain([_extraCount, _extraCountX, _r.ExtraSum]);
        (await Perms("admin")).HiddenFieldIds.Should().BeEmpty();
    }

    /// <summary>只有 program 停用（模組狀態仍是啟用）：guard 拒絕讀取，彙總也隱藏。關閉（Closed）的模組 guard 照常放行讀取，彙總照常顯示。</summary>
    [Fact]
    public async Task SourceProgramInactive_Hidden_ClosedModuleVisible()
    {
        await RigNoSourceRead();
        var extra = await Db.Context.Set<Module>().SingleAsync(m => m.Key == _r.Extra);
        extra.Status = ModuleStatus.Closed;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        (await Perms("buyer1")).HiddenFieldIds.Should().NotContain([_extraCount, _extraCountX], "關閉的模組仍可查閱");

        var program = await Db.Context.Set<DynamicProgram>().SingleAsync(p => p.ProgramCode == extra.ProgramCode);
        program.Active = false;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        (await Perms("buyer1")).HiddenFieldIds.Should().Contain([_extraCount, _extraCountX]);
    }

    /// <summary>明細來源（經明細參照）：明細模組停用時讀不到明細，明細來源的彙總也隱藏。</summary>
    [Fact]
    public async Task DetailSourceModuleInactive_Hidden()
    {
        await RigNoSourceRead();
        (await Perms("buyer1")).HiddenFieldIds.Should().NotContain(_qtyCount, "對照：明細模組啟用");
        var line = await Db.Context.Set<Module>().SingleAsync(m => m.Key == _r.Line);
        line.Status = ModuleStatus.Inactive;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        (await Perms("buyer1")).HiddenFieldIds.Should().Contain(_qtyCount);
    }

    /// <summary>#156 審查建議：清單輸出不含沒有來源讀取權的彙總；群組沒有來源讀取權、個人權限有，合併後看得到。</summary>
    [Fact]
    public async Task List_NoSourceRead_NotReturned_PersonalReadMerges()
    {
        await RigNoSourceRead();
        await PoWithExtra();
        async Task<DynamicRecordResponse> Row(string user)
        {
            As(user);
            var res = await Send(new GetPagedRecordsRequest(_r.Module, 1, 20, null, [], [], null));
            res.IsSuccess.Should().BeTrue(Dump(res));
            return ((PagedResponse<DynamicRecordResponse>)res.Data!).Items.Single();
        }
        string[] keys = [$"f_{_extraCount}", $"f_{_extraCountX}", $"f_{_r.ExtraSum}"];
        (await Row("emp1")).Values.Keys.Should().NotContain(keys);
        (await Row("buyer1")).Values.Keys.Should().Contain(keys);

        As("admin");
        Db.Context.Add(new UserProgramPrivilege { UserId = "emp1", ProgramCode = (await Detail(_r.Extra)).ProgramCode, CanRead = true });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        (await Row("emp1")).Values.Keys.Should().Contain(keys, "群組沒有、個人有來源讀取權，合併後讀得到");
    }

    // ───────── 簽核臨時讀取權 ─────────

    [Fact]
    public async Task ApprovalGrant_RegularRefSourceAndDisabledFormula_Hidden()
    {
        await Rig();
        var po = await PoWithExtra();
        await DisableBonusFormula();
        As("admin");
        await MustSubmit(po, _r.Confirmed);

        var fin = await Get("fin1", po);
        fin.ApprovalGrant.Should().BeTrue("fin1 只靠簽核的臨時讀取權讀這筆");
        fin.Values.Keys.Should().NotContain([.. RefKeys, $"f_{_bonusX}"]);
        (await Get("admin", po)).Values.Keys.Should().Contain([.. RefKeys, $"f_{_bonusX}"]);
    }
}
