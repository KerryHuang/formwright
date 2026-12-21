using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 明細條件 <c>lines.where</c>（pb1 設計 D-09～D-13、TD-06；驗收 PB1-09、10、11、20）。自建「採購 → 進貨」等價的四個模組加一個品項模組：
/// 來源明細參照品項，品項有「品項類型」（實物／服務）；轉換只轉品項類型是實物的列。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionWhereTests : IClassFixture<ConversionWhereTests.WhereApp>
{
    /// <summary>
    /// 記錄 repository 包一層：<see cref="AfterScopeCheck"/> 設定時，讀者路徑對那筆記錄做範圍判斷（帶範圍的查詢）一完成就執行一次動作，
    /// 模擬「範圍判斷之後、另外取值之前」別人改了記錄（#525 修正第一輪必修 1）。沒設定時原樣轉呼叫。
    /// </summary>
    public sealed class WhereApp : TestApp
    {
        public (long Id, Action Act)? AfterScopeCheck { get; set; }

        public WhereApp()
        {
            ExtraServices = s =>
            {
                var original = s.Last(d => d.ServiceType == typeof(IRecordRepository));
                s.Remove(original);
                s.Add(new ServiceDescriptor(typeof(IRecordRepository), sp =>
                {
                    var inner = (IRecordRepository)(original.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!));
                    var proxy = System.Reflection.DispatchProxy.Create<IRecordRepository, ScopeHookRecords>();
                    var hook = (ScopeHookRecords)(object)proxy;
                    (hook.Inner, hook.App) = (inner, this);
                    return proxy;
                }, original.Lifetime));
            };
        }
    }

    public class ScopeHookRecords : System.Reflection.DispatchProxy
    {
        public IRecordRepository Inner { get; set; } = null!;
        public WhereApp App { get; set; } = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(Inner, args); }
            catch (System.Reflection.TargetInvocationException e) { throw e.InnerException!; }
            if (method.Name is nameof(IRecordRepository.ListVisibleIdsAsync) or "ListInScopeAsync"
                && App.AfterScopeCheck is { } hook && args![1] is IReadOnlyCollection<long> ids && ids.Contains(hook.Id))
            {
                ((Task)result!).GetAwaiter().GetResult();
                App.AfterScopeCheck = null;
                hook.Act();
            }
            return result;
        }
    }

    private const string NotMatched = "這一列不符合轉換條件";
    private const string WhereHidden = "沒有明細條件欄位的檢視權限";
    private const string WarehouseGroup = "warehouse", KeeperUser = "keeper01";

    private readonly WhereApp _app;
    private readonly HttpClient _admin, _keeper, _sales;

    public ConversionWhereTests(WhereApp app)
    {
        _app = app;
        _admin = app.AsUser("admin");
        _keeper = app.AsUser(KeeperUser);
        _sales = app.AsUser("sales01");
    }

    private sealed record Rig(
        string Item, string Src, string SrcLine, string Dst, string DstLine,
        string ItemTitle, string ItemTypeKey, long ItemType, long Goods, long Service,
        string SrcTitle, string LineTitle, string LineItem, long LineItemId, string LineQty,
        long SrcTitleId, long LineTitleId, long LineQtyId, long DstTitleId, long DstQtyId, long DstFromId, long DstLineFromId, long DstLineTitleId,
        long LineKind, long KindA);

    private sealed record Source(long Id, long Goods, long Service);

    private static long Id(string key) => long.Parse(key[2..]);
    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    private async Task<Rig> SetupAsync()
    {
        var item = await CreateModule(_admin);
        var itemType = await AddField(_admin, item, "enum");
        var goods = await OptionAsync(itemType.Id, "實物");
        var service = await OptionAsync(itemType.Id, "服務");
        var src = await CreateModule(_admin);
        var srcLine = await CreateModule(_admin);
        var dst = await CreateModule(_admin);
        var dstLine = await CreateModule(_admin);
        await AddField(_admin, srcLine, "reference", new { refTarget = new { kind = "module", key = src }, relation = "detail" });
        var lineItem = await AddField(_admin, srcLine, "reference", new { refTarget = new { kind = "module", key = item } });
        var qty = await AddField(_admin, srcLine, "decimal", new { scale = 2 });
        var kind = await AddField(_admin, srcLine, "enum");
        var kindA = await OptionAsync(kind.Id, "甲");
        var dstFrom = await AddField(_admin, dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        await AddField(_admin, dstLine, "reference", new { refTarget = new { kind = "module", key = dst }, relation = "detail" });
        var dstQty = await AddField(_admin, dstLine, "decimal", new { scale = 2 });
        var dstLineFrom = await AddField(_admin, dstLine, "integer", new { readOnly = true });
        foreach (var m in new[] { item, src, srcLine, dst, dstLine }) await Activate(_admin, m);
        foreach (var m in new[] { src, srcLine, dst, dstLine }) _app.GrantBusinessGroups(m);
        Grant(item, except: WarehouseGroup);   // D-11：倉管對品項沒有任何權限

        var srcTitle = await TitleKey(_admin, src);
        var lineTitle = await TitleKey(_admin, srcLine);
        var dstTitle = await TitleKey(_admin, dst);
        var dstLineTitle = await TitleKey(_admin, dstLine);
        return new Rig(item, src, srcLine, dst, dstLine, await TitleKey(_admin, item), itemType.Key, itemType.Id, goods, service,
            srcTitle, lineTitle, lineItem.Key, lineItem.Id, qty.Key,
            Id(srcTitle), Id(lineTitle), qty.Id, Id(dstTitle), dstQty.Id, dstFrom.Id, dstLineFrom.Id, Id(dstLineTitle), kind.Id, kindA);
    }

    private void Grant(string moduleKey, string except)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis" && g.Key != except).ToList())
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanPrint = true, CanAmt = true
            });
        db.SaveForTests();
    }

    private static object? Where(Rig r, params long[] options) =>
        options.Length == 0 ? null : new { viaFieldId = r.LineItemId, fieldId = r.ItemType, optionIds = options };

    private static object Body(Rig r, string key, object? where, object? anyOf = null) => new
    {
        key, name = Zh("轉進貨"), sourceModuleKey = r.Src, targetModuleKey = r.Dst, active = true,
        definition = new
        {
            sourceStates = Array.Empty<long>(),
            header = new { sourceFieldId = r.DstFromId, copy = new[] { new { from = r.SrcTitleId, to = r.DstTitleId } } },
            lines = new
            {
                sourceModuleKey = r.SrcLine, targetModuleKey = r.DstLine, sourceLineFieldId = r.DstLineFromId,
                quantity = new { from = r.LineQtyId, to = r.DstQtyId },
                copy = new[] { new { from = r.LineTitleId, to = r.DstLineTitleId } },
                where, anyOf
            }
        }
    };

    private async Task<string> DefineAsync(Rig r, object? where, object? anyOf = null)
    {
        var key = "cw-" + Guid.NewGuid().ToString("N")[..8];
        var res = await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, key, where, anyOf));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return key;
    }

    private Task<HttpResponseMessage> SaveAsync(Rig r, string key, object? where) =>
        _admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(r, key, where));

    private async Task<long> ItemAsync(Rig r, string no, long? type, HttpClient? client = null)
    {
        var values = new Dictionary<string, object> { [r.ItemTitle] = no };
        if (type is { } t) values[r.ItemTypeKey] = $"opt_{t}";
        var res = await (client ?? _admin).PostAsJsonAsync($"{Base}/modules/{r.Item}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>PB1-09 的 PO-0106：第 1 列 A-100（實物）數量 5、第 2 列 S-1（服務）數量 1。</summary>
    /// <remarks>goods／service 給了就用那兩筆品項（例如由倉管建立、在他的資料範圍內），否則由管理者新建。</remarks>
    private async Task<Source> SourceAsync(Rig r, string no, long? goodsItem = null, long? serviceItem = null)
    {
        var goods = goodsItem ?? await ItemAsync(r, "A-100", r.Goods);
        var service = serviceItem ?? await ItemAsync(r, "S-1", r.Service);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Src}/records", new
        {
            values = new Dictionary<string, object> { [r.SrcTitle] = no },
            details = new Dictionary<string, object[]>
            {
                [r.SrcLine] =
                [
                    new { values = new Dictionary<string, object> { [r.LineTitle] = "A-100", [r.LineItem] = goods, [r.LineQty] = 5 } },
                    new { values = new Dictionary<string, object> { [r.LineTitle] = "S-1", [r.LineItem] = service, [r.LineQty] = 1 } }
                ]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        var lines = body.GetProperty("details").GetProperty(r.SrcLine).EnumerateArray().OrderBy(x => x.GetProperty("id").GetInt64()).ToList();
        return new Source(body.GetProperty("id").GetInt64(), lines[0].GetProperty("id").GetInt64(), lines[1].GetProperty("id").GetInt64());
    }

    /// <summary>記錄頁某個轉換的明細清單：(列 Id, 標題, 剩餘量)。</summary>
    private static async Task<List<(long Id, string Title, decimal Remaining)>> LinesAsync(HttpClient client, long sourceId, string key)
    {
        var res = await client.GetAsync($"{Base}/records/{sourceId}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var conversion = (await JsonOf(res)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        return conversion.GetProperty("lines").EnumerateArray()
            .Select(l => (l.GetProperty("lineId").GetInt64(), l.GetProperty("title").GetString()!, l.GetProperty("remaining").GetDecimal())).ToList();
    }

    private static Task<HttpResponseMessage> ConvertAsync(HttpClient client, long sourceId, string key, long lineId, decimal qty) =>
        client.PostAsJsonAsync($"{Base}/records/{sourceId}/conversions/{key}/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = qty } } });

    private int TargetCount(Rig r)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var id = db.Set<Module>().Single(m => m.Key == r.Dst).Id;
        return db.Set<Record>().Count(x => x.ModuleId == id && !x.DeleteFlag);
    }

    private static async Task<JsonElement> ErrorsAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors");
    }

    [Fact]
    public async Task RecordConversions_ServiceLineHidden()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0106");

        // PB1-09：清單只有 A-100，剩餘 5
        (await LinesAsync(_admin, s.Id, key)).Should().Equal((s.Goods, "A-100", 5m));
    }

    [Fact]
    public async Task Convert_ServiceLineDirect_400()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0106");
        var before = TargetCount(r);

        // PB1-10：直接送 API 轉服務列
        var errors = await ErrorsAsync(await ConvertAsync(_admin, s.Id, key, s.Service, 1));
        errors.GetProperty("lines[0].sourceLineId")[0].GetString().Should().Be(NotMatched);
        TargetCount(r).Should().Be(before);
        // 實物列照轉
        (await ConvertAsync(_admin, s.Id, key, s.Goods, 5)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task RecordConversions_ItemCleared_LineHidden()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods, r.Service));
        var s = await SourceAsync(r, "PO-0111");
        // PB1-11：第 2 列的品項以資料庫夾具清空
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var line = db.Set<Record>().Single(x => x.Id == s.Service);
            var values = JsonNode.Parse(line.ValuesJson)!.AsObject();
            values.Remove(r.LineItem);
            line.ValuesJson = values.ToJsonString();
            db.SaveForTests();
        }

        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods);
        (await ErrorsAsync(await ConvertAsync(_admin, s.Id, key, s.Service, 1))).GetProperty("lines[0].sourceLineId")[0].GetString().Should().Be(NotMatched);
    }

    /// <summary>
    /// #525（取代 D-11 原本的「讀者沒有品項讀取權照樣過濾」）：倉管讀不到品項主檔，等於看不到條件欄位；
    /// 依它篩列會讓「哪幾列出現」透露品項類型，所以同分組欄位看不到：記錄頁說明原因、不列明細，轉換 403、什麼都不建。
    /// </summary>
    [Fact]
    public async Task Where_ReaderWithoutItemRead_IsForbidden()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0112");
        var before = TargetCount(r);

        (await _keeper.GetAsync($"{Base}/modules/{r.Item}/records")).StatusCode.Should().NotBe(HttpStatusCode.OK);
        var conv = await AvailabilityAsync(_keeper, s.Id, key);
        conv.GetProperty("allowed").GetBoolean().Should().BeFalse();
        conv.GetProperty("reason").GetString().Should().Be(WhereHidden);
        conv.TryGetProperty("lines", out _).Should().BeFalse("看不到條件欄位時不列明細");
        foreach (var line in new[] { s.Goods, s.Service })
        {
            var res = await ConvertAsync(_keeper, s.Id, key, line, 1);
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().Contain(WhereHidden, "符合與不符合的列回應相同");
        }
        TargetCount(r).Should().Be(before);
        // 管理者照常
        (await ConvertAsync(_admin, s.Id, key, s.Goods, 2)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>
    /// #525：讀者讀得到品項、但品項類型（經參照的條件欄位）對他隱藏。只改服務品項的類型（服務 → 實物）：
    /// 讀者的記錄頁回應前後完全一致；看得到的管理者會多一列（證明情境本身會變）。
    /// </summary>
    [Fact]
    public async Task Where_HiddenViaConditionField_ResponseDoesNotDependOnIt()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        HideField(r.ItemType, WarehouseGroup);
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0118");
        var keeperBefore = (await AvailabilityAsync(_keeper, s.Id, key)).GetRawText();
        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods);

        SetItemType(r, s.Service, r.Goods);

        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods, s.Service);
        var keeperAfter = await AvailabilityAsync(_keeper, s.Id, key);
        keeperAfter.GetRawText().Should().Be(keeperBefore, "條件欄位隱藏時回應不能隨隱藏值改變");
        keeperAfter.GetProperty("reason").GetString().Should().Be(WhereHidden);
        var res = await ConvertAsync(_keeper, s.Id, key, s.Goods, 1);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
    }

    /// <summary>#525：沒有 via、條件欄位是明細自己的下拉欄位而且對讀者隱藏，同樣說明原因、不列明細、轉換 403。</summary>
    [Fact]
    public async Task Where_HiddenLineConditionField_IsForbidden()
    {
        var r = await SetupAsync();
        HideField(r.LineKind, WarehouseGroup);
        var key = await DefineAsync(r, new { viaFieldId = (long?)null, fieldId = r.LineKind, optionIds = new[] { r.KindA } });
        var s = await SourceAsync(r, "PO-0119");
        SetLineKind(s.Goods, r);

        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods);
        var conv = await AvailabilityAsync(_keeper, s.Id, key);
        conv.GetProperty("reason").GetString().Should().Be(WhereHidden);
        conv.TryGetProperty("lines", out _).Should().BeFalse();
        var res = await ConvertAsync(_keeper, s.Id, key, s.Goods, 1);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// #525：讀者讀得到品項模組、看得到品項類型，但品項記錄不在他的資料範圍（只看自己的）：
    /// 依那筆記錄判斷的列一律不列（不論符不符合），直接轉 403；只改那筆品項的類型，讀者回應前後一致。
    /// </summary>
    [Fact]
    public async Task Where_ReferencedRecordOutsideScope_LineNotListedAndForbidden()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        ScopeToOwn(r.Item, WarehouseGroup);
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0120");
        var keeperBefore = await AvailabilityAsync(_keeper, s.Id, key);
        keeperBefore.GetProperty("lines").GetArrayLength().Should().Be(0, "品項都是管理者建的，不在倉管的資料範圍");

        SetItemType(r, s.Service, r.Goods);

        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods, s.Service);
        (await AvailabilityAsync(_keeper, s.Id, key)).GetRawText().Should().Be(keeperBefore.GetRawText());
        var res = await ConvertAsync(_keeper, s.Id, key, s.Goods, 1);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().Contain(WhereHidden);
    }

    /// <summary>
    /// #525 修正第一輪必修 1：讀者路徑的範圍判斷與取值必須是同一次查詢。服務品項原本在倉管的資料範圍內（倉管建的）；
    /// 範圍查詢一完成就（模擬並行的另一筆交易）把它改成別人的、類型改成實物。讀者的判斷只能用範圍查詢當下讀到的值（服務 → 不列），
    /// 不能另外不帶範圍再讀一次而讀到改主體後的值（實物 → 多列一列）。
    /// </summary>
    [Fact]
    public async Task Where_ScopeCheckAndValueAreOneRead_SubjectChangeInBetweenIsNotObserved()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        ScopeToOwn(r.Item, WarehouseGroup);
        var goods = await ItemAsync(r, "A-200", r.Goods, _keeper);
        var service = await ItemAsync(r, "S-2", r.Service, _keeper);
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0121", goods, service);

        _app.AfterScopeCheck = (service, () => MutateItem(service, (row, values) =>
        {
            row.OwnerUserId = "admin";
            values[r.ItemTypeKey] = $"opt_{r.Goods}";
        }));
        var lines = await LinesAsync(_keeper, s.Id, key);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要真的在讀者路徑的範圍查詢之後觸發");

        lines.Select(l => l.Id).Should().Equal([s.Goods], "只能用範圍查詢當下讀到的值（服務），不能讀到改主體後的實物");
        (await LinesAsync(_keeper, s.Id, key)).Select(l => l.Id).Should().Equal([s.Goods], "改完之後那筆品項已不在範圍，照樣不列");
    }

    /// <summary>#525 建議 1：明細的 via 參照欄位本身對讀者隱藏（品項模組與品項類型都看得到），同樣說明原因、不列明細、轉換 403。</summary>
    [Fact]
    public async Task Where_HiddenViaReferenceField_IsForbidden()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        HideField(r.LineItemId, WarehouseGroup);
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0122");

        var conv = await AvailabilityAsync(_keeper, s.Id, key);
        conv.GetProperty("reason").GetString().Should().Be(WhereHidden);
        conv.TryGetProperty("lines", out _).Should().BeFalse();
        var res = await ConvertAsync(_keeper, s.Id, key, s.Goods, 1);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// #525 建議 1：anyOf 第一條看得到而且成立（明細自己的下拉是「甲」），第二條依賴隱藏的品項類型；
    /// 不能因為第一條已成立就短路放行，依賴檢查要涵蓋全部條件：說明原因、轉換 403。管理者照常（第一條成立）。
    /// </summary>
    [Fact]
    public async Task Where_AnyOfWithOneHiddenCondition_IsForbiddenEvenWhenAVisibleOneMatches()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        HideField(r.ItemType, WarehouseGroup);
        var key = await DefineAsync(r, null, new object[]
        {
            new { viaFieldId = (long?)null, fieldId = r.LineKind, optionIds = new[] { r.KindA } },
            new { viaFieldId = r.LineItemId, fieldId = r.ItemType, optionIds = new[] { r.Goods } }
        });
        var s = await SourceAsync(r, "PO-0123");
        SetLineKind(s.Service, r);

        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods, s.Service);
        (await AvailabilityAsync(_keeper, s.Id, key)).GetProperty("reason").GetString().Should().Be(WhereHidden);
        var res = await ConvertAsync(_keeper, s.Id, key, s.Service, 1);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().Contain(WhereHidden);
    }

    /// <summary>#525 建議 1：條件設 onEmpty: match，via 指向的記錄不在讀者範圍：不能被當成「判斷不到 → 符合」放行，一律不列、403。</summary>
    [Fact]
    public async Task Where_OnEmptyMatch_DoesNotAdmitOutOfScopeRecord()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        ScopeToOwn(r.Item, WarehouseGroup);
        var key = await DefineAsync(r, new { viaFieldId = r.LineItemId, fieldId = r.ItemType, optionIds = new[] { r.Goods }, onEmpty = "match" });
        var s = await SourceAsync(r, "PO-0124");

        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods);
        (await LinesAsync(_keeper, s.Id, key)).Should().BeEmpty();
        foreach (var line in new[] { s.Goods, s.Service })
        {
            var res = await ConvertAsync(_keeper, s.Id, key, line, 1);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        }
    }

    /// <summary>
    /// #525 建議 1：同一次轉換混合範圍內的列（倉管建的品項）與範圍外的列（管理者建的品項）：整筆 403，
    /// 一張目標都不建、來源記錄沒被動到（RowVersion 不變）。
    /// </summary>
    [Fact]
    public async Task Where_MixedInScopeAndOutOfScopeLines_NothingCreated()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        ScopeToOwn(r.Item, WarehouseGroup);
        var key = await DefineAsync(r, Where(r, r.Goods, r.Service));
        var mine = await ItemAsync(r, "A-300", r.Goods, _keeper);
        var s = await SourceAsync(r, "PO-0125", goodsItem: mine);
        var before = (TargetCount(r), RowVersion(s.Id));

        (await LinesAsync(_keeper, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods);
        var res = await _keeper.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert",
            new { lines = new[] { new { sourceLineId = s.Goods, quantity = 1m }, new { sourceLineId = s.Service, quantity = 1m } } });
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        (TargetCount(r), RowVersion(s.Id)).Should().Be(before);
        // 只送範圍內的列照常
        (await ConvertAsync(_keeper, s.Id, key, s.Goods, 1)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>
    /// #525 建議 2：執行端一致性。同一列、同一數量，只改隱藏值前後各轉一次，狀態碼、錯誤鍵與完整訊息都一樣：
    /// 範圍外的服務品項由不符合改成符合；條件欄位隱藏時同一列由不符合改成符合。
    /// </summary>
    [Fact]
    public async Task Convert_OutcomeDoesNotDependOnHiddenValue()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        ScopeToOwn(r.Item, WarehouseGroup);
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0126");
        var before = await OutcomeAsync(await ConvertAsync(_keeper, s.Id, key, s.Service, 1));
        SetItemType(r, s.Service, r.Goods);
        (await OutcomeAsync(await ConvertAsync(_keeper, s.Id, key, s.Service, 1))).Should().Be(before, "範圍外記錄的值改變不影響回應");
        before.Should().StartWith("403");

        var r2 = await SetupAsync();
        GrantGroup(r2.Item, WarehouseGroup);
        HideField(r2.ItemType, WarehouseGroup);
        var key2 = await DefineAsync(r2, Where(r2, r2.Goods));
        var s2 = await SourceAsync(r2, "PO-0127");
        var hiddenBefore = await OutcomeAsync(await ConvertAsync(_keeper, s2.Id, key2, s2.Service, 1));
        SetItemType(r2, s2.Service, r2.Goods);
        (await OutcomeAsync(await ConvertAsync(_keeper, s2.Id, key2, s2.Service, 1))).Should().Be(hiddenBefore, "隱藏條件欄位的值改變不影響回應");
        hiddenBefore.Should().StartWith("403");
    }

    /// <summary>
    /// #525 建議 3：已刪除的參照記錄。範圍內已刪除 → 判斷不到、照 onEmpty（預設不符合，400「這一列不符合轉換條件」）；
    /// 範圍外（含已刪除）→ 403，範圍判斷優先於刪除與 onEmpty。
    /// </summary>
    [Fact]
    public async Task Where_DeletedReference_InScopeFollowsOnEmpty_OutOfScopeIsForbidden()
    {
        var r = await SetupAsync();
        GrantGroup(r.Item, WarehouseGroup);
        ScopeToOwn(r.Item, WarehouseGroup);
        var goods = await ItemAsync(r, "A-400", r.Goods, _keeper);
        var service = await ItemAsync(r, "S-4", r.Goods, _keeper);
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0128", goods, service);
        MutateItem(service, (row, _) => row.DeleteFlag = true);

        (await LinesAsync(_keeper, s.Id, key)).Select(l => l.Id).Should().Equal(s.Goods);
        (await ErrorsAsync(await ConvertAsync(_keeper, s.Id, key, s.Service, 1))).GetProperty("lines[0].sourceLineId")[0].GetString().Should().Be(NotMatched);

        MutateItem(service, (row, _) => row.OwnerUserId = "admin");
        var res = await ConvertAsync(_keeper, s.Id, key, s.Service, 1);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
    }

    /// <summary>回應的狀態碼與本文（拿掉每次不同的 traceId），比較前後是否一致用。</summary>
    private static async Task<string> OutcomeAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        var node = string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body);
        if (node is JsonObject o) o.Remove("traceId");
        return $"{(int)res.StatusCode} {node?.ToJsonString()}";
    }

    private string RowVersion(long recordId)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<Record>().Single(x => x.Id == recordId).RowVersion;
    }

    /// <summary>直接改庫改一筆品項（不經權限）：row 可改擁有者、刪除旗標，values 是它的欄位值。</summary>
    private void MutateItem(long itemId, Action<Record, JsonObject> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var item = db.Set<Record>().Single(x => x.Id == itemId);
        var values = JsonNode.Parse(item.ValuesJson)!.AsObject();
        change(item, values);
        item.ValuesJson = values.ToJsonString();
        db.SaveForTests();
    }

    private void GrantGroup(string moduleKey, string groupKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanPrint = true, CanAmt = true
        });
        db.SaveForTests();
    }

    private void HideField(long fieldId, string groupKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = fieldId, Access = FieldAccess.Hidden });
        db.SaveForTests();
    }

    private void ScopeToOwn(string moduleKey, string groupKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        var module = db.Set<Module>().Single(m => m.Key == moduleKey);
        db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = module.Id, GroupId = group.Id, Scope = DataScope.Own });
        db.SaveForTests();
    }

    /// <summary>直接改庫：把某一列明細參照的品項改成指定類型（不經權限與鎖定）。</summary>
    private void SetItemType(Rig r, long lineId, long option)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var line = db.Set<Record>().Single(x => x.Id == lineId);
        var itemId = long.Parse(JsonNode.Parse(line.ValuesJson)![r.LineItem]!.ToString());
        var item = db.Set<Record>().Single(x => x.Id == itemId);
        var values = JsonNode.Parse(item.ValuesJson)!.AsObject();
        values[r.ItemTypeKey] = $"opt_{option}";
        item.ValuesJson = values.ToJsonString();
        db.SaveForTests();
    }

    /// <summary>直接改庫：把某一列明細自己的下拉欄位設成「甲」。</summary>
    private void SetLineKind(long lineId, Rig r)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var line = db.Set<Record>().Single(x => x.Id == lineId);
        var values = JsonNode.Parse(line.ValuesJson)!.AsObject();
        values[$"f_{r.LineKind}"] = $"opt_{r.KindA}";
        line.ValuesJson = values.ToJsonString();
        db.SaveForTests();
    }

    private static async Task<JsonElement> AvailabilityAsync(HttpClient client, long sourceId, string key)
    {
        var res = await client.GetAsync($"{Base}/records/{sourceId}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
    }

    [Fact]
    public async Task Where_LineConvertedThenTypeChanged_StillCounts()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0113");
        (await ConvertAsync(_admin, s.Id, key, s.Goods, 3)).StatusCode.Should().Be(HttpStatusCode.Created);

        // D-13：品項改成服務後，這一列不再出現，但已轉量照算（來源減量到 2 仍被擋）
        var source = await JsonOf(await _admin.GetAsync($"{Base}/records/{s.Id}"));
        var goodsLine = source.GetProperty("details").GetProperty(r.SrcLine).EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == s.Goods);
        var itemId = goodsLine.GetProperty("values").GetProperty(r.LineItem).GetInt64();
        var item = await JsonOf(await _admin.GetAsync($"{Base}/records/{itemId}"));
        (await _admin.PutAsJsonAsync($"{Base}/records/{itemId}", new
        {
            values = new Dictionary<string, object> { [r.ItemTypeKey] = $"opt_{r.Service}" }, rowVersion = item.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await LinesAsync(_admin, s.Id, key)).Should().BeEmpty();
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{s.Id}", new
        {
            values = new { }, rowVersion = source.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [r.SrcLine] = [new { id = s.Goods, values = new Dictionary<string, object?> { [r.LineQty] = 2 }, rowVersion = goodsLine.GetProperty("rowVersion").GetString() }]
            }
        });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        JsonDocument.Parse(body).RootElement.GetProperty("message").GetString().Should().Be("數量不能小於已轉出的 3");
    }

    [Fact]
    public async Task SaveConversion_WhereBothOptions_ShowsBoth()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0114");

        // PB1-20 後端：兩個選項都勾、儲存後兩列都列
        (await SaveAsync(r, key, Where(r, r.Goods, r.Service))).StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await JsonOf(await _admin.GetAsync($"{Base}/conversions/{key}"));
        var where = saved.GetProperty("definition").GetProperty("lines").GetProperty("where");
        where.GetProperty("viaFieldId").GetInt64().Should().Be(r.LineItemId);
        where.GetProperty("fieldId").GetInt64().Should().Be(r.ItemType);
        where.GetProperty("optionIds").EnumerateArray().Select(x => x.GetInt64()).Should().Equal(r.Goods, r.Service);
        (await LinesAsync(_admin, s.Id, key)).Select(l => l.Title).Should().Equal("A-100", "S-1");
    }

    [Fact]
    public async Task SaveConversion_ClearWhere()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0115");

        (await SaveAsync(r, key, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await JsonOf(await _admin.GetAsync($"{Base}/conversions/{key}"));
        // API 省略 null 屬性（WhenWritingNull）：清除後回應沒有 where
        saved.GetProperty("definition").GetProperty("lines").TryGetProperty("where", out _).Should().BeFalse();
        (await LinesAsync(_admin, s.Id, key)).Should().HaveCount(2);
    }

    [Fact]
    public async Task SaveConversion_WhereOnLineOwnField_Filters()
    {
        var r = await SetupAsync();
        // 沒有 via：條件欄位是明細自己的下拉欄位；兩列都沒有值 → 都不符合
        var key = await DefineAsync(r, new { viaFieldId = (long?)null, fieldId = r.LineKind, optionIds = new[] { r.KindA } });
        var s = await SourceAsync(r, "PO-0116");
        (await LinesAsync(_admin, s.Id, key)).Should().BeEmpty();
    }

    [Fact]
    public async Task Where_InvalidOption_DefinitionInvalid()
    {
        var r = await SetupAsync();
        var key = "cw-" + Guid.NewGuid().ToString("N")[..8];
        // 存檔：選項不是條件欄位的、沒有選項、條件欄位不是下拉、via 是表頭參照，都 400
        foreach (var bad in new object[]
                 {
                     new { viaFieldId = r.LineItemId, fieldId = r.ItemType, optionIds = new[] { r.KindA } },
                     new { viaFieldId = r.LineItemId, fieldId = r.ItemType, optionIds = Array.Empty<long>() },
                     new { viaFieldId = r.LineItemId, fieldId = r.LineQtyId, optionIds = new[] { r.Goods } },
                     new { viaFieldId = r.LineItemId, fieldId = r.ItemType, optionIds = new[] { r.Goods, r.Goods } }
                 })
        {
            var errors = await ErrorsAsync(await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, key, bad)));
            errors.GetProperty("definition.lines.where")[0].GetString().Should().StartWith("明細條件必須是");
        }

        // 存檔後選項被停用：記錄頁顯示定義已失效、轉換 409
        key = await DefineAsync(r, Where(r, r.Goods));
        var s = await SourceAsync(r, "PO-0117");
        (await _admin.PutAsJsonAsync($"{Base}/options/{r.Goods}", new { label = Zh("實物"), color = (string?)null, active = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var availability = (await JsonOf(await _admin.GetAsync($"{Base}/records/{s.Id}/conversions"))).EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == key);
        availability.GetProperty("allowed").GetBoolean().Should().BeFalse();
        availability.GetProperty("reason").GetString().Should().Be("轉換定義已失效，請聯絡管理者檢查設定");
        (await ConvertAsync(_admin, s.Id, key, s.Goods, 1)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Delete_FieldUsedByWhere_Blocked()
    {
        var r = await SetupAsync();
        await DefineAsync(r, Where(r, r.Goods));

        // TD-06：明細條件引用的條件欄位（品項模組上）與 via 欄位都被轉換擋下
        foreach (var field in new[] { r.ItemType, r.LineItemId })
        {
            var check = await JsonOf(await _admin.GetAsync($"{Base}/fields/{field}/delete-check"));
            check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("conversion");
        }
    }

    [Fact]
    public async Task WhereOptions_ListsLineAndViaFields()
    {
        var r = await SetupAsync();
        // 停用的選項不列
        var extra = await OptionAsync(r.ItemType, "停產");
        (await _admin.PutAsJsonAsync($"{Base}/options/{extra}", new { label = Zh("停產"), color = (string?)null, active = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await _admin.GetAsync($"{Base}/modules/{r.SrcLine}/conversion-where-options");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var list = (await JsonOf(res)).EnumerateArray().ToList();
        // 第一項是明細本身；表頭參照（detail）不列，品項參照列一項
        // 「明細本身」的 viaFieldId 是 null，API 省略 null 屬性，所以沒有這個鍵
        list.Select(x => x.TryGetProperty("viaFieldId", out var v) ? v.GetInt64() : (long?)null).Should().Equal(null, r.LineItemId);
        list[0].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("fieldId").GetInt64()).Should().Equal(r.LineKind);
        var itemFields = list[1].GetProperty("fields").EnumerateArray().ToList();
        itemFields.Select(f => f.GetProperty("fieldId").GetInt64()).Should().Equal(r.ItemType);
        itemFields[0].GetProperty("options").EnumerateArray().Select(o => (o.GetProperty("optionId").GetInt64(), o.GetProperty("label").GetString()))
            .Should().Equal((r.Goods, "實物"), (r.Service, "服務"));

        // 設計器端點：一般使用者不能讀
        (await _sales.GetAsync($"{Base}/modules/{r.SrcLine}/conversion-where-options")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

/// <summary>套件格式 13 的 <c>conversions[].lines.where</c>（pb1 D-09、TD-01、TD-06）：舊格式拒絕、開啟時解析成 Id、匯出往返、升級偵測。</summary>
[Trait("Category", "Postgres")]
public class ConversionWherePackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string ItemField = """{ "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": { "required": true } },""";
    private const string CopyLine = "\"copy\": [ { \"from\": \"quote-line.item\", \"to\": \"order-line.item\" } ] } } ]";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public ConversionWherePackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    /// <summary>報價明細多一個下拉欄位 kind（goods／service），報價轉訂單只轉 <paramref name="inList"/>。</summary>
    private static string Package(int formatVersion = 13, string inList = "\"goods\"", string version = "1.0.0")
    {
        var json = AppTestPackagesV3.Sales(formatVersion: formatVersion);
        var first = json.IndexOf(ItemField, StringComparison.Ordinal);
        first.Should().BeGreaterThan(0);
        json = json[..first] + ItemField + """
            { "code": "kind", "type": "enum", "label": { "zh-TW": "kind" }, "config": {},
              "options": [ { "code": "goods", "label": { "zh-TW": "實物" } }, { "code": "service", "label": { "zh-TW": "服務" } } ] },
            """ + json[(first + ItemField.Length)..];
        json.Should().Contain(CopyLine);
        json = json.Replace(CopyLine, CopyLine[..^6] + $$""", "where": { "field": "quote-line.kind", "in": [ {{inList}} ] } } } ]""");
        return json.Replace("\"version\": \"1.0.0\"", $"\"version\": \"{version}\"");
    }

    private Task<HttpResponseMessage> ImportAsync(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<string> BadRequestAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    private async Task OpenAsync()
    {
        var imported = await ImportAsync(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/sales-flow/open",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "create" }, ["lead"] = new { mode = "create" } } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Format12_WithWhere_Rejected()
    {
        (await BadRequestAsync(await ImportAsync(Package(formatVersion: 12)))).Should().Contain("formatVersion 13 才支援 lines.where");
    }

    [Fact]
    public async Task Format13_WhereBadOption_Rejected()
    {
        (await BadRequestAsync(await ImportAsync(Package(inList: "\"goods\", \"rental\"")))).Should().Contain("rental 不是 quote-line.kind 的選項代號");
        (await BadRequestAsync(await ImportAsync(Package(inList: "")))).Should().Contain("至少要有一個選項代號");
    }

    [Fact]
    public async Task Format13_WhereViaDetailModule_Rejected()
    {
        // via 指向明細模組：設計器端已擋，套件端也要擋，否則開啟後轉換永遠是「定義已失效」
        var json = Package()
            .Replace(ItemField, ItemField + """
                { "code": "peer", "type": "reference", "label": { "zh-TW": "peer" },
                  "config": { "refTarget": { "kind": "module", "key": "quote-line" } } },
                """, StringComparison.Ordinal)
            .Replace("\"field\": \"quote-line.kind\"", "\"via\": \"quote-line.peer\", \"field\": \"quote-line.kind\"");
        json.Should().Contain("quote-line.peer");

        (await BadRequestAsync(await ImportAsync(json))).Should().Contain("conversions[0].lines.where.via");
    }

    [Fact]
    public async Task Format13_Where_InstallsAndExports()
    {
        await OpenAsync();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var where = db.Set<Conversion>().Single(x => x.Key == "sales-quote-to-order").Definition.Lines!.Where!;
            var line = db.Set<Module>().Single(m => m.Key == "sales-flow-quote-line");
            var kind = db.Set<Field>().AsEnumerable().Single(f => f.ModuleId == line.Id && f.LabelI18n.Resolve("zh-TW") == "kind");
            where.ViaFieldId.Should().BeNull();
            where.FieldId.Should().Be(kind.Id);
            where.OptionIds.Should().Equal(db.Set<FieldOption>().Where(o => o.FieldId == kind.Id && o.LabelI18n != null).AsEnumerable()
                .Where(o => o.LabelI18n.Resolve("zh-TW") == "實物").Select(o => o.Id));
        }

        var exported = await _admin.GetAsync($"{Apps}/sales-flow/export");
        exported.StatusCode.Should().Be(HttpStatusCode.OK, await exported.Content.ReadAsStringAsync());
        var package = JsonNode.Parse(await exported.Content.ReadAsStringAsync())!;
        var conversion = package["conversions"]!.AsArray().Single(c => (string?)c!["code"] == "sales-quote-to-order")!;
        conversion["lines"]!["where"]!.ToJsonString().Should().Be("""{"field":"quote-line.kind","in":["goods"]}""");
    }

    [Fact]
    public async Task Upgrade_WhereChanged_Detected()
    {
        await OpenAsync();
        var next = await ImportAsync(Package(inList: "\"goods\", \"service\"", version: "1.1.0"));
        next.StatusCode.Should().Be(HttpStatusCode.OK, await next.Content.ReadAsStringAsync());

        var res = await _admin.PostAsJsonAsync($"{Apps}/sales-flow/upgrade/preview", new { });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var item = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == "conversion:sales-quote-to-order");
        // 轉換整份序列化比對：明細設定（含 where）是一個屬性 lines，只改了 where 也要被偵測到
        var lines = item.GetProperty("properties").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "lines");
        lines.GetRawText().Should().Contain("service");
    }
}
