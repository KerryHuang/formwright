using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 事件 set 的取值鏈與查表（s3c1 K-02，驗收 T-K3）：單據完成時建異動，品項先取單據備註、沒有再查對照表。
/// 對照表（代碼、值、啟用）只是測試資料；沒有任何業務名詞寫在核心。
/// </summary>
public class EventLookupChainTests : EffectsTestBase
{
    protected override bool ScopePerRequest => true;

    /// <summary>依值查記錄（<see cref="IRecordRepository.ListWhereValuesInAsync"/>）做完後執行：模組 id 與那個請求的服務。</summary>
    private Action<long, IServiceProvider>? _afterValuesRead;

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        var original = services.Last(d => d.ServiceType == typeof(IRecordRepository));
        services.Remove(original);
        services.Add(new ServiceDescriptor(typeof(IRecordRepository), sp =>
        {
            var proxy = System.Reflection.DispatchProxy.Create<IRecordRepository, HookedRecords>();
            var hook = (HookedRecords)(object)proxy;
            hook.Inner = (IRecordRepository)(original.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!));
            hook.After = module => _afterValuesRead?.Invoke(module, sp);
            return proxy;
        }, original.Lifetime));
    }

    public class HookedRecords : System.Reflection.DispatchProxy
    {
        public IRecordRepository Inner { get; set; } = null!;
        public Action<long> After { get; set; } = _ => { };

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(Inner, args); }
            catch (System.Reflection.TargetInvocationException e) { throw e.InnerException!; }
            if (method.Name == nameof(IRecordRepository.ListWhereValuesInAsync))
            {
                ((Task)result!).GetAwaiter().GetResult();
                After((long)args![0]!);
            }
            return result;
        }
    }

    private sealed record Map(string Key, long Code, long Value, long Active);

    private async Task<Map> BuildMap(string p)
    {
        await NewModule($"{p}-map");
        var code = await MustAdd($"{p}-map", FieldType.Text, new FieldConfig { IsFilterable = true }, "代碼");
        var value = await MustAdd($"{p}-map", FieldType.Text, label: "值");
        var active = await MustAdd($"{p}-map", FieldType.Boolean, label: "啟用");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-map"))).IsSuccess.Should().BeTrue();
        return new Map($"{p}-map", code.Id, value.Id, active.Id);
    }

    private async Task AddMapRow(Map m, string code, string value, bool active)
    {
        var title = (await Detail(m.Key)).TitleFieldId!.Value;
        var r = await Send(new CreateRecordRequest(m.Key, new Dictionary<string, JsonElement?>
        {
            [K(title)] = J($"\"{code}-{value}\""), [K(m.Code)] = J($"\"{code}\""), [K(m.Value)] = J($"\"{value}\""), [K(m.Active)] = J(active ? "true" : "false")
        }));
        r.IsCreated.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
    }

    private static EventLookup Lookup(Map m, string code, bool asSystem = true) =>
        new(m.Key, [new EventLookupMatch(m.Code, null, JsonDocument.Parse($"\"{code}\"").RootElement.Clone())], m.Value, asSystem, m.Active);

    /// <summary>品項：單據備註 → 對照表 code 的值。</summary>
    private async Task<ServiceResult> SaveEvent(Stock s, Map m, string code = "R1", bool asSystem = true) =>
        await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone),
            Create("post", s.Move, null,
                Const(s.MoveTitle, "\"異動\""), Const(s.MoveQty, "1"),
                new EventSet(s.MoveItem, null, null, null, false)
                {
                    Chain = [new EventSource(new EventFrom("header", s.DocMemo), null, null, null), new EventSource(null, null, null, Lookup(m, code, asSystem))]
                }))));

    private async Task<(Stock S, Map M)> Build(string p, bool itemRequired = true, bool asSystem = true)
    {
        var s = await BuildStock(p);
        var m = await BuildMap(p);
        if (itemRequired)
        {
            var item = Db.Context.Set<Field>().AsNoTracking().Single(f => f.Id == s.MoveItem);
            (await Send(new Application.Dynamic.FieldService.Commands.UpdateField.UpdateFieldRequest(item.Id, item.Type, item.LabelI18n,
                new FieldConfig { IsFilterable = true, Required = true }, item.BlockId))).IsSuccess.Should().BeTrue();
        }
        var saved = await SaveEvent(s, m, asSystem: asSystem);
        saved.IsCreated.Should().BeTrue(string.Join(";", saved.Errors.Select(e => e.Key + e.Value[0])));
        return (s, m);
    }

    /// <summary>admin 建單（extra 是另外要填的欄位），再送到「已完成」；給了 user 就以那個使用者送。</summary>
    private async Task<ServiceResult> CompleteDoc(Stock s, string? memo, string? user = null, Dictionary<string, JsonElement?>? extra = null)
    {
        var title = (await Detail(s.Doc)).TitleFieldId!.Value;
        var values = new Dictionary<string, JsonElement?>(extra ?? []) { [K(title)] = J("\"d1\"") };
        if (memo is not null) values[K(s.DocMemo)] = J($"\"{memo}\"");
        var created = (DynamicRecordResponse)(await Send(new CreateRecordRequest(s.Doc, values))).Data!;
        if (user is not null) As(user);
        var r = await Send(new UpdateRecordRequest(created.Id, new Dictionary<string, JsonElement?> { [K(s.DocStatus)] = J($"\"opt_{s.DocDone}\"") }, created.RowVersion));
        if (!r.IsSuccess) Db.Context.ChangeTracker.Clear();
        As("admin");
        return r;
    }

    private List<string?> MoveItems(Stock s)
    {
        var moduleId = Db.Context.Set<Module>().Single(x => x.Key == s.Move).Id;
        return Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag).AsEnumerable()
            .Select(r => RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(K(s.MoveItem))?.GetString()).ToList();
    }

    [Fact]
    public async Task T_K3_First_source_empty_falls_back_to_lookup()
    {
        var (s, m) = await Build("klc");
        await AddMapRow(m, "R1", "查到的值", active: true);
        await AddMapRow(m, "R2", "別的值", active: true);

        (await CompleteDoc(s, memo: null)).IsSuccess.Should().BeTrue();
        MoveItems(s).Should().Equal("查到的值");
    }

    [Fact]
    public async Task T_K3_First_source_with_value_wins()
    {
        var (s, m) = await Build("klf");
        await AddMapRow(m, "R1", "查到的值", active: true);

        (await CompleteDoc(s, memo: "單據上的值")).IsSuccess.Should().BeTrue();
        MoveItems(s).Should().Equal("單據上的值");
    }

    [Fact]
    public async Task T_K3_No_match_and_required_target_is_409()
    {
        var (s, m) = await Build("kln");
        await AddMapRow(m, "R9", "不相干", active: true);

        var r = await CompleteDoc(s, memo: null);
        r.IsConflict.Should().BeTrue(r.Message);
        r.Message.Should().Contain(s.Doc + "-post").And.Contain("品項");
        MoveItems(s).Should().BeEmpty("整筆回滾");
    }

    /// <summary>
    /// 取值鏈全空、目標欄位必填：訊息只在原操作者看得到目標欄位（回寫時還要看得到那一筆）時才說出欄位名稱，照樣整筆 409。
    /// </summary>
    [Theory]
    [InlineData(false, "none")]
    [InlineData(false, "field")]
    [InlineData(false, "module")]
    [InlineData(true, "none")]
    [InlineData(true, "field")]
    [InlineData(true, "module")]
    [InlineData(true, "record")]
    public async Task U4R3_Empty_chain_names_the_target_field_only_when_the_operator_sees_it(bool update, string hide)
    {
        var p = $"kn{(update ? 'u' : 'c')}{hide[0]}";
        Stock s;
        Map m;
        string module;
        long field;
        Dictionary<string, JsonElement?>? extra = null;
        if (!update)
        {
            (s, m) = await Build(p);
            (module, field) = (s.Move, s.MoveItem);
        }
        else
        {
            (s, m, module) = (await BuildStock(p), await BuildMap(p), $"{p}-tgt");
            await NewModule(module);
            field = (await MustAdd(module, FieldType.Text, new FieldConfig { Required = true }, "品項")).Id;
            (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest(module))).IsSuccess.Should().BeTrue();
            var docRef = await MustAdd(s.Doc, FieldType.Reference, RefTo(module), "目標");
            var target = (DynamicRecordResponse)(await Send(new CreateRecordRequest(module, new Dictionary<string, JsonElement?>
            {
                [K((await Detail(module)).TitleFieldId!.Value)] = J("\"t1\""), [K(field)] = J("\"原值\"")
            }))).Data!;
            (await Send(new CreateEventRequest(Event(s.Doc + "-sync", s.Doc, OnTransition(s.DocDone),
                UpdateVia("sync", module, docRef.Id, new EventSet(field, null, null, null, false)
                {
                    Chain = [new EventSource(new EventFrom("header", s.DocMemo), null, null, null)]
                }))))).IsCreated.Should().BeTrue();
            extra = new() { [K(docRef.Id)] = J(target.Id.ToString()) };
        }
        var sales = Db.Context.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
        await GrantSales(s, m, hidden: hide == "field" ? field : null);
        if (hide != "module")
            Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = sales, ProgramCode = (await Detail(module)).ProgramCode, CanRead = true });
        if (hide == "record")
            Db.Context.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = Db.Context.Set<Module>().Single(x => x.Key == module).Id, GroupId = sales, Scope = DataScope.Own });
        await Db.Context.SaveForTestsAsync();

        var r = await CompleteDoc(s, memo: null, user: "sales01", extra: extra);

        r.IsConflict.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        r.Message.Should().Contain(s.Doc + (update ? "-sync" : "-post"));
        r.Message!.Contains("品項").Should().Be(hide == "none", r.Message);
    }

    [Fact]
    public async Task No_match_and_optional_target_leaves_it_blank()
    {
        var (s, _) = await Build("klo", itemRequired: false);
        (await CompleteDoc(s, memo: null)).IsSuccess.Should().BeTrue();
        MoveItems(s).Should().Equal([null]);
    }

    /// <summary>
    /// 審查必修：update 效果的取值鏈全空、目的欄位必填時，和 create 一樣整筆 409「沒有可用的值」（設計 §10.2），不是 400。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Update_chain_empty_and_required_target_is_409_like_create(bool required)
    {
        var p = required ? "kur" : "kuo";
        var s = await BuildStock(p);
        var m = await BuildMap(p);
        await NewModule($"{p}-tgt");
        var item = await MustAdd($"{p}-tgt", FieldType.Text, new FieldConfig { Required = required }, "品項");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-tgt"))).IsSuccess.Should().BeTrue();
        var docRef = await MustAdd(s.Doc, FieldType.Reference, RefTo($"{p}-tgt"), "目標");
        var tgtTitle = (await Detail($"{p}-tgt")).TitleFieldId!.Value;
        var target = (DynamicRecordResponse)(await Send(new CreateRecordRequest($"{p}-tgt", new Dictionary<string, JsonElement?>
        {
            [K(tgtTitle)] = J("\"t1\""), [K(item.Id)] = J("\"原值\"")
        }))).Data!;
        (await Send(new CreateEventRequest(Event(s.Doc + "-sync", s.Doc, OnTransition(s.DocDone),
            UpdateVia("sync", $"{p}-tgt", docRef.Id, new EventSet(item.Id, null, null, null, false)
            {
                Chain = [new EventSource(new EventFrom("header", s.DocMemo), null, null, null), new EventSource(null, null, null, Lookup(m, "R1"))]
            }))))).IsCreated.Should().BeTrue();

        var docTitle = (await Detail(s.Doc)).TitleFieldId!.Value;
        var doc = (DynamicRecordResponse)(await Send(new CreateRecordRequest(s.Doc, new Dictionary<string, JsonElement?>
        {
            [K(docTitle)] = J("\"d1\""), [K(docRef.Id)] = J(target.Id.ToString())
        }))).Data!;
        var r = await Send(new UpdateRecordRequest(doc.Id, new Dictionary<string, JsonElement?> { [K(s.DocStatus)] = J($"\"opt_{s.DocDone}\"") }, doc.RowVersion));
        if (!r.IsSuccess) Db.Context.ChangeTracker.Clear();

        var stored = Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(x => x.Id == target.Id);
        var after = RecordValueProcessor.Parse(stored.ValuesJson).GetValueOrDefault(K(item.Id));
        if (required)
        {
            r.IsConflict.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
            r.Message.Should().Contain(s.Doc + "-sync").And.Contain("品項");
            after?.GetString().Should().Be("原值", "整筆回滾");
        }
        else
        {
            r.IsSuccess.Should().BeTrue(r.Message);
            after?.GetString().Should().BeNull("選填照舊留空");
        }
    }

    [Fact]
    public async Task T_K3_Two_matches_is_409_duplicate_without_record_content()
    {
        var (s, m) = await Build("kld");
        await AddMapRow(m, "R1", "甲值", active: true);
        await AddMapRow(m, "R1", "乙值", active: true);

        var r = await CompleteDoc(s, memo: null);
        r.IsConflict.Should().BeTrue(r.Message);
        r.Message.Should().Contain("重複").And.NotContain("甲值").And.NotContain("乙值");
        MoveItems(s).Should().BeEmpty();
    }

    [Fact]
    public async Task T_K3_Inactive_records_are_not_matched()
    {
        var (s, m) = await Build("kli");
        await AddMapRow(m, "R1", "停用的值", active: false);
        await AddMapRow(m, "R1", "啟用的值", active: true);

        (await CompleteDoc(s, memo: null)).IsSuccess.Should().BeTrue();
        MoveItems(s).Should().Equal("啟用的值");
    }

    /// <summary>sales 群組：單據可讀、可新增、可修改，對照表只讀；hidden 給了就把那個對照表欄位設成隱藏，scope 給了就設對照表的資料範圍。</summary>
    private async Task GrantSales(Stock s, Map m, long? hidden, DataScope? scope = null)
    {
        var sales = Db.Context.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
        foreach (var (key, write) in new[] { (s.Doc, true), (m.Key, false) })
            Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = sales, ProgramCode = (await Detail(key)).ProgramCode, CanRead = true, CanAdd = write, CanEdit = write
            });
        if (hidden is { } id) Db.Context.Set<FieldPermission>().Add(new FieldPermission { FieldId = id, GroupId = sales, Access = FieldAccess.Hidden });
        if (scope is { } sc)
            Db.Context.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = Db.Context.Set<Module>().Single(x => x.Key == m.Key).Id, GroupId = sales, Scope = sc });
        await Db.Context.SaveForTestsAsync();
    }

    [Fact]
    public async Task Lookup_as_user_reads_when_every_used_field_is_visible()
    {
        var (s, m) = await Build("klu", asSystem: false);
        await AddMapRow(m, "R1", "查到的值", active: true);
        await GrantSales(s, m, hidden: null);

        var r = await CompleteDoc(s, memo: null, user: "sales01");
        r.IsSuccess.Should().BeTrue(r.Message);
        MoveItems(s).Should().Equal("查到的值");
    }

    /// <summary>審查建議：以觸發者身分查表照他的資料範圍；對照列不在範圍內（別人建的、只看自己的）就當查不到。</summary>
    [Fact]
    public async Task Lookup_as_user_outside_data_scope_is_not_found()
    {
        var (s, m) = await Build("kls", asSystem: false);
        await AddMapRow(m, "R1", "別人的值", active: true);   // admin 建的
        await GrantSales(s, m, hidden: null, scope: DataScope.Own);

        var r = await CompleteDoc(s, memo: null, user: "sales01");
        r.IsConflict.Should().BeTrue(r.Message);
        r.Message.Should().NotContain("別人的值");
        MoveItems(s).Should().BeEmpty("整筆回滾");
    }

    /// <summary>
    /// 範圍判斷和取值是同一次查詢（vg1 U4 修正輪必修 1 的同類）：對照列讀出之後才換主體、改值，
    /// 判斷當下不在範圍內就是查不到，不會把範圍外時的值寫進觸發者看得到的單據。
    /// </summary>
    [Fact]
    public async Task U4R2_Lookup_as_user_never_writes_a_value_read_outside_the_scope()
    {
        var (s, m) = await Build("klr", asSystem: false);
        await AddMapRow(m, "R1", "別人的值", active: true);
        await GrantSales(s, m, hidden: null, scope: DataScope.Own);
        var moduleId = Db.Context.Set<Module>().Single(x => x.Key == m.Key).Id;
        var fired = false;
        _afterValuesRead = (module, sp) =>
        {
            if (module != moduleId || fired) return;
            fired = true;
            sp.GetRequiredService<DynamicDbContext>().Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.ModuleId == moduleId)
                .ExecuteUpdate(u => u.SetProperty(r => r.OwnerUserId, "sales01"));
        };

        var r = await CompleteDoc(s, memo: null, user: "sales01");
        fired.Should().BeTrue("掛鉤要在查表讀出對照列之後觸發");
        r.IsConflict.Should().BeTrue(r.Message);
        MoveItems(s).Should().BeEmpty("整筆回滾");
    }

    /// <summary>
    /// 複審必修：取值鏈裡有以觸發者身分的查表時，同一條鏈的 from.via 也照觸發者讀被參照的記錄（讀取權、資料範圍、欄位可見性），
    /// 讀不到當空值再往下取（I-09）。否則觸發者看得到的參照指向他讀不到的記錄時，寫入結果會透露那筆記錄的值。
    /// </summary>
    [Theory]
    [InlineData("visible")]
    [InlineData("scope")]
    [InlineData("hidden")]
    [InlineData("refhidden")]   // 第三輪複審：來源上的參照欄位本身對觸發者隱藏，沿它讀出的值會透露它指向誰
    public async Task Chain_via_with_user_lookup_reads_the_referenced_record_as_the_trigger(string mode)
    {
        var p = $"klv{mode[0]}{mode.Length}";
        var s = await BuildStock(p);
        var m = await BuildMap(p);
        await NewModule($"{p}-src");
        var srcCode = await MustAdd($"{p}-src", FieldType.Text, label: "代碼");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-src"))).IsSuccess.Should().BeTrue();
        var docRef = await MustAdd(s.Doc, FieldType.Reference, RefTo($"{p}-src"), "來源");
        var item = Db.Context.Set<Field>().AsNoTracking().Single(f => f.Id == s.MoveItem);
        (await Send(new Application.Dynamic.FieldService.Commands.UpdateField.UpdateFieldRequest(item.Id, item.Type, item.LabelI18n,
            new FieldConfig { IsFilterable = true, Required = true }, item.BlockId))).IsSuccess.Should().BeTrue();
        var saved = await Send(new CreateEventRequest(Event(s.Doc + "-post", s.Doc, OnTransition(s.DocDone),
            Create("post", s.Move, null, Const(s.MoveTitle, "\"異動\""), Const(s.MoveQty, "1"),
                new EventSet(s.MoveItem, null, null, null, false)
                {
                    Chain = [new EventSource(new EventFrom("header", srcCode.Id, ViaFieldId: docRef.Id), null, null, null),
                             new EventSource(null, null, null, Lookup(m, "R1", asSystem: false))]
                }))));
        saved.IsCreated.Should().BeTrue(string.Join(";", saved.Errors.Select(e => e.Key + e.Value[0])));

        var srcTitle = (await Detail($"{p}-src")).TitleFieldId!.Value;
        var src = (DynamicRecordResponse)(await Send(new CreateRecordRequest($"{p}-src", new Dictionary<string, JsonElement?>
        {
            [K(srcTitle)] = J("\"s1\""), [K(srcCode.Id)] = J("\"別人記錄上的值\"")
        }))).Data!;   // admin 建的
        await GrantSales(s, m, hidden: null);
        var sales = Db.Context.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
        Db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = sales, ProgramCode = (await Detail($"{p}-src")).ProgramCode, CanRead = true });
        var srcModuleId = Db.Context.Set<Module>().Single(x => x.Key == $"{p}-src").Id;
        if (mode == "scope") Db.Context.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = srcModuleId, GroupId = sales, Scope = DataScope.Own });
        if (mode == "hidden") Db.Context.Set<FieldPermission>().Add(new FieldPermission { FieldId = srcCode.Id, GroupId = sales, Access = FieldAccess.Hidden });
        if (mode == "refhidden") Db.Context.Set<FieldPermission>().Add(new FieldPermission { FieldId = docRef.Id, GroupId = sales, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();

        var r = await CompleteDoc(s, memo: null, user: "sales01", extra: new() { [K(docRef.Id)] = J(src.Id.ToString()) });
        if (mode == "visible")
        {
            r.IsSuccess.Should().BeTrue(r.Message);
            MoveItems(s).Should().Equal("別人記錄上的值");
        }
        else
        {
            r.IsConflict.Should().BeTrue(r.Message);
            r.Message.Should().NotContain("別人記錄上的值");
            MoveItems(s).Should().BeEmpty("整筆回滾");
        }
    }

    /// <summary>
    /// 審查必修：取值欄位看得到、比對欄位（或啟用欄位）看不到時，事件不能依隱藏的值篩選後寫回結果，否則能反推隱藏資料（I-09 當查不到）。
    /// </summary>
    [Theory]
    [InlineData("match", true)]
    [InlineData("match", false)]
    [InlineData("active", true)]
    public async Task Lookup_as_user_with_hidden_match_or_active_field_is_not_found(string hiddenField, bool itemRequired)
    {
        var p = $"klh{hiddenField[0]}{(itemRequired ? "r" : "o")}";
        var (s, m) = await Build(p, itemRequired, asSystem: false);
        await AddMapRow(m, "R1", "隱藏比對的值", active: true);
        await GrantSales(s, m, hidden: hiddenField == "match" ? m.Code : m.Active);

        var r = await CompleteDoc(s, memo: null, user: "sales01");
        if (itemRequired)
        {
            r.IsConflict.Should().BeTrue(r.Message);
            r.Message.Should().NotContain("隱藏比對的值");
            MoveItems(s).Should().BeEmpty("整筆回滾");
        }
        else
        {
            r.IsSuccess.Should().BeTrue(r.Message);
            MoveItems(s).Should().Equal([null]);
        }
    }

    [Fact]
    public async Task Lookup_definition_is_validated()
    {
        var s = await BuildStock("klv");
        var m = await BuildMap("klv");
        var bad = await Send(new CreateEventRequest(Event(s.Doc + "-bad", s.Doc, OnTransition(s.DocDone),
            Create("post", s.Move, null, Const(s.MoveTitle, "\"異動\""),
                new EventSet(s.MoveItem, null, null, null, false) { Lookup = new EventLookup(m.Key, [], m.Value, true, m.Code) }))));
        bad.IsInvalid.Should().BeTrue();
        bad.Errors.Keys.Should().Contain(k => k.EndsWith(".lookup.active")).And.Contain(k => k.EndsWith(".lookup.match"));

        var both = await Send(new CreateEventRequest(Event(s.Doc + "-both", s.Doc, OnTransition(s.DocDone),
            Create("post", s.Move, null, Const(s.MoveTitle, "\"異動\""),
                new EventSet(s.MoveItem, new EventFrom("header", s.DocMemo), null, null, false) { Lookup = Lookup(m, "R1") }))));
        both.IsInvalid.Should().BeTrue();
    }
}
