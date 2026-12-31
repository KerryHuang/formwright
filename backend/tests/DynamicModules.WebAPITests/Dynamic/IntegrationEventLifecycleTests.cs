using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using E = DynamicModules.WebAPITests.Dynamic.AppTestPackagesEvents;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 帶事件的整合的生命週期（pb3 設計 TD-02；原本以內建生產積木包的整合驗，逐案搬到測試專用套件）：
/// 擁有者 test-shipper 的整合 toStock 連到夥伴 test-stock，兩個都開、管理員啟用後才連動（自製套件的整合開啟後預設停用）。
/// </summary>
public class IntegrationEventLifecycleTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new(seedDemoPeople: false, fileDatabase: true);
    private readonly HttpClient _admin;

    /// <summary>擁有者的應用程式代號（匯入成複本的案例換成複本的代號）。</summary>
    private string _owner = E.Shipper;

    public IntegrationEventLifecycleTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    // ---- 匯入、開啟與讀取 ----

    private static async Task ImportOn(HttpClient admin, string json)
    {
        var res = await admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private static async Task OpenOn(HttpClient admin, string id)
    {
        var res = await admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap = new Dictionary<string, object>() });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private static async Task SetEnabledOn(HttpClient admin, string owner, bool enabled)
    {
        var res = await admin.PutAsJsonAsync($"{Apps}/{owner}/integrations/{E.Integration}", new { enabled });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>匯入兩個套件（都不開）。</summary>
    private async Task ImportBoth(string? shipper = null, string? stock = null)
    {
        await ImportOn(_admin, stock ?? E.StockPackage());
        await ImportOn(_admin, shipper ?? E.ShipperPackage());
    }

    private Task OpenOwner() => OpenOn(_admin, _owner);

    private Task OpenPartner() => OpenOn(_admin, E.Stock);

    /// <summary>管理員啟用整合（自製套件的整合預設停用），會觸發調和。</summary>
    private Task Enable() => SetEnabledOn(_admin, _owner, true);

    /// <summary>匯入並開啟兩個套件、啟用整合。</summary>
    private async Task OpenBoth(bool ownerFirst = true, string? shipper = null, string? stock = null)
    {
        await ImportBoth(shipper, stock);
        if (ownerFirst) { await OpenOwner(); await OpenPartner(); }
        else { await OpenPartner(); await OpenOwner(); }
        await Enable();
    }

    private async Task Close(string app) =>
        (await _admin.PostAsJsonAsync($"{Apps}/{app}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

    private async Task Reopen(string app)
    {
        var res = await _admin.PostAsync($"{Apps}/{app}/reopen", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<AppIntegration> Integration()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var appId = await db.Set<App>().Where(a => a.Key == _owner).Select(a => a.Id).SingleAsync();
        return await db.Set<AppIntegration>().AsNoTracking().SingleAsync(x => x.AppId == appId && x.Code == E.Integration);
    }

    private async Task<string> StatusOfIntegration() => (await Integration()).Status;

    private async Task<(Dictionary<string, string> Keys, Dictionary<string, string> Options)> Layout(string moduleKey)
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{moduleKey}"));
        string Label(JsonElement e) => e.GetProperty("label").GetProperty("zh-TW").GetString()!;
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        var keys = fields.ToDictionary(Label, f => f.GetProperty("key").GetString()!);
        var options = fields.Where(f => f.TryGetProperty("options", out _))
            .SelectMany(f => f.GetProperty("options").EnumerateArray().Select(o => (Field: Label(f), Option: o)))
            .ToDictionary(x => $"{x.Field}/{Label(x.Option)}", x => x.Option.GetProperty("value").GetString()!);
        return (keys, options);
    }

    private static long Id(JsonElement rec) => rec.GetProperty("id").GetInt64();

    private async Task<JsonElement> Get(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private async Task<HttpResponseMessage> TryMove(long id, string statusLabel)
    {
        var (keys, options) = await Layout(E.Ship);
        var current = await Get(id);
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?> { [keys["狀態"]] = options[$"狀態/{statusLabel}"] },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private async Task Move(long id, string statusLabel)
    {
        var res = await TryMove(id, statusLabel);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>草稿單據；stock 給了就一併填品名與倉別（整合欄位，連動用）。</summary>
    private async Task<long> Doc(decimal qty, (string Item, long Bin)? stock = null)
    {
        var (s, _) = await Layout(E.Ship);
        var values = new Dictionary<string, object?> { [s["數量"]] = qty };
        if (stock is { } st)
        {
            values[s["品名"]] = st.Item;
            values[s["倉別"]] = st.Bin;
        }
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{E.Ship}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return Id(await JsonOf(res));
    }

    private async Task<long> NewBin(string name)
    {
        var b = await FieldsByLabel(_admin, E.Bin);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{E.Bin}/records", new { values = new Dictionary<string, object?> { [b["名稱"]] = name } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return Id(await JsonOf(res));
    }

    /// <summary>夥伴建一個倉別並以一筆「增加」的異動放入期初量。</summary>
    private async Task<(string Item, long Bin)> Stocked(decimal qty, string item = "零件甲")
    {
        var bin = await NewBin("甲區");
        var (m, o) = await Layout(E.Move);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{E.Move}/records", new
        {
            values = new Dictionary<string, object?> { [m["品名"]] = item, [m["倉別"]] = bin, [m["數量"]] = qty, [m["類別"]] = o["類別/增加"], [m["單號"]] = "期初" }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (item, bin);
    }

    private async Task<List<JsonElement>> Moves()
    {
        var all = new List<JsonElement>();
        for (var page = 1; ; page++)
        {
            var res = await _admin.GetAsync($"{Base}/modules/{E.Move}/records/paged?currentPage={page}&pagesSize=200");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            var items = (await JsonOf(res)).GetProperty("items").EnumerateArray().ToList();
            all.AddRange(items);
            if (items.Count < 200) return all;
        }
    }

    private async Task<decimal> Balance((string Item, long Bin) stock)
    {
        var (m, _) = await Layout(E.Move);
        return (await Moves())
            .Where(x => InventoryRig.Str(x, m["品名"]) == stock.Item && InventoryRig.Ref(x, m["倉別"]) == stock.Bin)
            .Sum(x => InventoryRig.Num(x, m["數量"]) ?? 0);
    }

    private async Task<bool> DocHasIntegrationField() => (await Layout(E.Ship)).Keys.ContainsKey("倉別");

    private static async Task<string> Body(HttpResponseMessage res) => await res.Content.ReadAsStringAsync();

    // ---- 開關組合 ----

    [Fact]
    public async Task NeitherOpen_NothingIsInstalled()
    {
        await ImportBoth();
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        (await db.Set<AppIntegration>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ImportedOwner_IntegrationStartsDisabled()
    {
        await ImportBoth();
        await OpenOwner();
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Disabled, "自製套件的整合開啟後預設停用，要管理員啟用");

        // 只開擁有者時啟用：等夥伴（Waiting），沒有整合欄位，擁有者的單據照常過帳
        await Enable();
        var waiting = await Integration();
        waiting.Status.Should().Be(IntegrationStatus.Waiting, waiting.Reason);
        waiting.Installed.Should().BeFalse();
        (await DocHasIntegrationField()).Should().BeFalse();
        await Move(await Doc(10), "已過帳");

        await OpenPartner();
        var active = await Integration();
        active.Status.Should().Be(IntegrationStatus.Active, active.Reason);
        (await DocHasIntegrationField()).Should().BeTrue();
    }

    [Fact]
    public async Task OnlyPartner_HasNoIntegrationAndIsUntouched()
    {
        await ImportBoth();
        await OpenPartner();
        using var scope = _app.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppIntegration>().CountAsync()).Should().Be(0);
        (await NewBin("乙區")).Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothOpen_InEitherOrder_EnabledIsActive_PostCreatesAMove_AndCancelReversesIt(bool ownerFirst)
    {
        await OpenBoth(ownerFirst);
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);
        (await DocHasIntegrationField()).Should().BeTrue();

        var stock = await Stocked(100);
        var doc = await Doc(40, stock);
        (await Balance(stock)).Should().Be(100);
        await Move(doc, "已過帳");
        (await Balance(stock)).Should().Be(60);
        var moves = await Moves();
        InventoryRig.Str(moves.OrderBy(Id).Last(), (await Layout(E.Move)).Keys["單號"]).Should().NotBeNullOrEmpty().And.NotBe("期初");

        await Move(doc, "已取消");
        (await Balance(stock)).Should().Be(100);
    }

    [Fact]
    public async Task Active_PostingWithoutAnItem_IsRejected()
    {
        await OpenBoth();
        var doc = await Doc(10);
        var res = await TryMove(doc, "已過帳");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // 連動事件在檢查之前執行，夥伴異動的必填欄位先擋下；整合自己的檢查是第二道（夥伴若放寬必填也不會漏）
        (await Body(res)).Should().Contain(E.Post).And.Contain("必填");
    }

    [Fact]
    public async Task Active_IntegrationCheck_BlocksPostWithoutItem_EvenWhenPartnerFieldIsOptional()
    {
        // 夥伴把異動的品名改成不必填：連動事件照樣建得出異動，由整合自己的檢查擋下（原 MesItemMasterTests.P0_17）
        await OpenBoth(stock: E.StockPackage(itemRequired: false));
        var stock = await Stocked(10);
        var (s, o) = await Layout(E.Ship);
        var doc = await Doc(4);
        var put = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object?> { [s["倉別"]] = stock.Bin },
            rowVersion = (await Get(doc)).GetProperty("rowVersion").GetString()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await Body(put));
        var moves = (await Moves()).Count;

        var res = await TryMove(doc, "已過帳");

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
        (await Body(res)).Should().Contain(E.ItemCheckMessage).And.NotContain("必填");
        InventoryRig.Str(await Get(doc), s["狀態"]).Should().Be(o["狀態/草稿"]);
        (await Moves()).Should().HaveCount(moves, "連動事件建的異動隨交易一起撤回");
        (await Balance(stock)).Should().Be(10);
    }

    [Fact]
    public async Task DocsPostedBeforeTheIntegration_CanEachBeCancelled_AfterThePartnerOpens()
    {
        // 只開擁有者時過帳了兩張沒有品名的單據；之後開夥伴並啟用，整合 Active
        await ImportBoth();
        await OpenOwner();
        var s0 = await Doc(10);
        var s1 = await Doc(10);
        await Move(s0, "已過帳");
        await Move(s1, "已過帳");
        await OpenPartner();
        await Enable();
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);

        // 檢查以每張單據自成一組：S0 仍沒有品名，不該讓 S1 永遠取消不了
        var cancel = await TryMove(s1, "已取消");
        cancel.StatusCode.Should().Be(HttpStatusCode.OK, await Body(cancel));
    }

    [Fact]
    public async Task Active_InsufficientBalance_BlocksThePost_AndItStaysDraft()
    {
        await OpenBoth();
        var stock = await Stocked(5);
        var doc = await Doc(40, stock);
        var res = await TryMove(doc, "已過帳");
        res.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
        (await Body(res)).Should().Contain(E.NotEnough);
        var (s, o) = await Layout(E.Ship);
        InventoryRig.Str(await Get(doc), s["狀態"]).Should().Be(o["狀態/草稿"]);
        (await Balance(stock)).Should().Be(5);
    }

    /// <summary>
    /// #578 必修 4：登記的欄位 id 指到別的模組裡真的存在的欄位。停用時照它讀會讀不到倉別、把「有連動」當成沒有而放行；
    /// 要當成讀不出來擋下。運作中也擋，重新套用標成受阻。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredFieldIdBelongsToAnotherModule_IsBlocked_578(bool enabled)
    {
        await OpenBoth(shipper: E.ShipperPackageWithMixedEvent());
        var stock = await Stocked(10);
        var doc = await Doc(4, stock);
        if (!enabled) await SetEnabledOn(_admin, _owner, false);
        var moves = (await Moves()).Count;
        var mine = IntegrationItems.TryParse((await Integration()).ItemsJson)!.Fields.Single().FieldId;
        var other = long.Parse((await Layout(E.Move)).Keys.Values.First()[2..]);
        await SetItemsAsync(json => json.Replace($"\"fieldId\":{mine}", $"\"fieldId\":{other}"));
        IntegrationItems.TryParse((await Integration()).ItemsJson)!.Fields.Single().FieldId.Should().Be(other);

        var res = await TryMove(doc, "已過帳");

        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("讀不出來");
        (await Moves()).Should().HaveCount(moves);
        await Retry();
        var row = await Integration();
        (row.Status, row.Reason!.Contains("讀不出來")).Should().Be((IntegrationStatus.Blocked, true));
        IntegrationItems.TryParse(row.ItemsJson)!.Fields.Single().FieldId.Should().Be(other, "不猜、不改寫登記");
    }

    private async Task SetItemsAsync(Func<string, string> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var row = await db.Set<AppIntegration>().SingleAsync(x => x.Code == E.Integration);
        row.ItemsJson = change(row.ItemsJson);
        await db.SaveChangesAsync();
    }

    [Fact]   // s2g3：同一事件混合沖銷與建立時，建立的部分一樣受 blockWhenSet 保護；訊息依請求語系
    public async Task BlockWhenSet_MixedReverseAndCreateEvent_NothingToReverse_Disabled_IsBlocked()
    {
        await OpenBoth(shipper: E.ShipperPackageWithMixedEvent());
        var stock = await Stocked(10);
        var doc = await Doc(4, stock);
        await SetEnabledOn(_admin, _owner, false);
        var moves = (await Moves()).Count;
        var (s, o) = await Layout(E.Ship);

        _admin.DefaultRequestHeaders.Add("X-Locale", "en-US");
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object?> { [s["狀態"]] = o["狀態/已取消"] },
            rowVersion = (await Get(doc)).GetProperty("rowVersion").GetString()
        });
        _admin.DefaultRequestHeaders.Remove("X-Locale");

        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        JsonDocument.Parse(body).RootElement.GetProperty("message").GetString().Should().StartWith($"The integration \"{E.IntegrationNameEn}\" is not running");
        InventoryRig.Str(await Get(doc), s["狀態"]).Should().Be(o["狀態/草稿"]);
        (await Moves()).Should().HaveCount(moves);
    }

    /// <summary>以 X-Locale 送出狀態變更，回傳回應的 message（#245：入口守衛的三句 409 依請求語系）。</summary>
    private async Task<string> MoveMessageAsync(long id, string statusLabel, string locale)
    {
        _admin.DefaultRequestHeaders.Add("X-Locale", locale);
        try
        {
            var res = await TryMove(id, statusLabel);
            var body = await Body(res);
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            return JsonDocument.Parse(body).RootElement.GetProperty("message").GetString()!;
        }
        finally { _admin.DefaultRequestHeaders.Remove("X-Locale"); }
    }

    [Theory]   // #245：整合沒運作時取消已連動單據，訊息依請求語系，名稱取該語系
    [InlineData("en-US", "The integration \"Post documents to moves\" is not running, and this record has already been carried over")]
    [InlineData("zh-TW", "整合「單據過帳到異動」目前沒有運作，這筆記錄已經連動過")]
    public async Task Guard_Unlinked_MessageFollowsRequestLocale(string locale, string expectedStart)
    {
        await OpenBoth(shipper: E.ShipperPackageWithMixedEvent());
        var (doc, _) = await PostedAndMoved();
        await Close(E.Stock);

        (await MoveMessageAsync(doc, "已取消", locale)).Should().StartWith(expectedStart);
    }

    [Theory]   // #245：整合被阻擋
    [InlineData("en-US", "The integration \"Post documents to moves\" is currently blocked (test)")]
    [InlineData("zh-TW", "整合「單據過帳到異動」目前被阻擋（test）")]
    public async Task Guard_Blocked_MessageFollowsRequestLocale(string locale, string expectedStart)
    {
        await OpenBoth(shipper: E.ShipperPackageWithMixedEvent());
        var stock = await Stocked(100);
        var draft = await Doc(5, stock);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var row = await db.Set<AppIntegration>().SingleAsync(x => x.Code == E.Integration);
            row.Status = IntegrationStatus.Blocked;
            row.Reason = "test";
            await db.SaveChangesAsync();
        }

        (await MoveMessageAsync(draft, "已過帳", locale)).Should().StartWith(expectedStart);
    }

    [Theory]   // #245：夥伴必須開著（onPartnerClosed: block）
    [InlineData("en-US", "The integration \"Post documents to moves\" requires the partner ")]
    [InlineData("zh-TW", "整合「單據過帳到異動」要求夥伴 ")]
    public async Task Guard_Held_MessageFollowsRequestLocale(string locale, string expectedStart)
    {
        await OpenBoth(shipper: E.ShipperPackageWithMixedEvent(onPartnerClosed: "block"));
        var stock = await Stocked(100);
        var draft = await Doc(5, stock);
        await Close(E.Stock);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Held);

        (await MoveMessageAsync(draft, "已過帳", locale)).Should().StartWith(expectedStart);
    }

    // ---- 關閉與重新開啟 ----

    [Fact]
    public async Task ClosingThePartner_IsNotBlockedByTheIntegration_AndSuspendsIt_ThenReopenResumes()
    {
        await OpenBoth();
        var stock = await Stocked(100);

        await Close(E.Stock);   // 不需要 cascade：整合欄位不算依賴
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended);

        var during = await Doc(10);   // 夥伴關閉期間：過帳照常，不連動，也不需要品名
        await Move(during, "已過帳");

        await Reopen(E.Stock);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        (await Balance(stock)).Should().Be(100);   // 期間的過帳不補
        var after = await Doc(20, stock);
        await Move(after, "已過帳");
        (await Balance(stock)).Should().Be(80);
    }

    [Fact]
    public async Task ClosingTheOwner_SuspendsTheIntegration_AndThePartnerIsUnaffected()
    {
        await OpenBoth();
        await Close(E.Shipper);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended);
        (await NewBin("另一區")).Should().BeGreaterThan(0);
        await Reopen(E.Shipper);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothClosed_ReopenedInEitherOrder_EndsActive(bool ownerFirst)
    {
        await OpenBoth();
        await Close(E.Stock);
        await Close(E.Shipper);
        if (ownerFirst) { await Reopen(E.Shipper); (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended); await Reopen(E.Stock); }
        else { await Reopen(E.Stock); (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended); await Reopen(E.Shipper); }
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);
    }

    // ---- 入口守衛（整合設計 §5.8）：狀態 × 正向／反向 ----

    private async Task<(long Doc, (string Item, long Bin) Stock)> PostedAndMoved()
    {
        var stock = await Stocked(100);
        var doc = await Doc(40, stock);
        await Move(doc, "已過帳");
        (await Balance(stock)).Should().Be(60);
        return (doc, stock);
    }

    private async Task<string?> DocStatus(long doc)
    {
        var (s, _) = await Layout(E.Ship);
        return (await Get(doc)).GetProperty("values").GetProperty(s["狀態"]).GetString();
    }

    private async Task<string> StatusValue(string label) => (await Layout(E.Ship)).Options[$"狀態/{label}"];

    [Fact]
    public async Task Suspended_Reverse_CancelOfALinkedDoc_Is409_UntilThePartnerIsBack()
    {
        await OpenBoth();
        var (doc, stock) = await PostedAndMoved();
        await Close(E.Stock);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended);

        var cancel = await TryMove(doc, "已取消");
        cancel.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Body(cancel)).Should().Contain(E.IntegrationName);
        (await DocStatus(doc)).Should().Be(await StatusValue("已過帳"));

        await Reopen(E.Stock);
        await Move(doc, "已取消");
        (await Balance(stock)).Should().Be(100);
    }

    /// <summary>
    /// 另一個一般模組：建立記錄時，事件經參照把單據狀態改成 statusLabel。
    /// 單據的寫入來自事件效果（第 1 輪以後的日誌），不是使用者直接寫入，入口守衛同樣要擋。
    /// </summary>
    private async Task<Func<long, Task<HttpResponseMessage>>> ChainedStatusChange(string statusLabel)
    {
        var module = await CreateModule(_admin);
        var toDoc = await AddField(_admin, module, "reference", new { refTarget = new { kind = "module", key = E.Ship } });
        await Activate(_admin, module);
        var title = await TitleKey(_admin, module);
        var (s, o) = await Layout(E.Ship);
        var ev = await _admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "經參照改單據狀態" },
            sourceModuleKey = module, active = true,
            definition = new
            {
                trigger = new { on = "create" },
                effects = new[]
                {
                    new
                    {
                        code = "push", kind = "update", targetModuleKey = E.Ship, via = toDoc.Id,
                        set = new object[] { new { to = long.Parse(s["狀態"]["f_".Length..]), @const = o[$"狀態/{statusLabel}"] } }
                    }
                }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        return doc => _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object?> { [title] = "連鎖", [toDoc.Key] = doc } });
    }

    [Fact]
    public async Task Suspended_Reverse_ViaAnotherEventsEffect_Is409_BalanceAndDocUnchanged()
    {
        await OpenBoth();
        var (doc, stock) = await PostedAndMoved();
        var cancelViaChain = await ChainedStatusChange("已取消");
        await Close(E.Stock);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended);

        var res = await cancelViaChain(doc);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(res));
        (await Body(res)).Should().Contain(E.IntegrationName);
        (await DocStatus(doc)).Should().Be(await StatusValue("已過帳"));

        await Reopen(E.Stock);
        (await Balance(stock)).Should().Be(60);
    }

    [Fact]
    public async Task Blocked_Forward_ViaAnotherEventsEffect_Is409_NothingPosted()
    {
        await OpenBoth();
        var stock = await Stocked(100);
        var doc = await Doc(40, stock);
        var postViaChain = await ChainedStatusChange("已過帳");
        (await _admin.DeleteAsync($"{Base}/events/{E.Undo}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await postViaChain(doc);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(res));
        (await DocStatus(doc)).Should().Be(await StatusValue("草稿"));
        (await Balance(stock)).Should().Be(100);
    }

    [Fact]
    public async Task Disabled_Forward_PostsWithoutAMove_ButReverse_IsRejected()
    {
        await OpenBoth();
        var (doc, stock) = await PostedAndMoved();
        await SetEnabledOn(_admin, _owner, false);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Disabled);

        var plain = await Doc(10);
        await Move(plain, "已過帳");                 // 正向：允許，不連動
        (await Balance(stock)).Should().Be(60);
        (await TryMove(doc, "已取消")).StatusCode.Should().Be(HttpStatusCode.Conflict);   // 反向：已連動過，擋

        await Enable();
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        await Move(doc, "已取消");
        (await Balance(stock)).Should().Be(100);
    }

    [Fact]
    public async Task DeletingTheReverseEvent_MakesTheIntegrationBlocked_AndCancelIs409_NotASilentSkip()
    {
        await OpenBoth();
        var (doc, _) = await PostedAndMoved();
        (await _admin.DeleteAsync($"{Base}/events/{E.Undo}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var cancel = await TryMove(doc, "已取消");
        cancel.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Body(cancel)).Should().Contain(E.Undo);
    }

    [Fact]
    public async Task DisablingTheDocItemField_BlocksNewPosts_InsteadOfSilentlySkippingTheMove()
    {
        await OpenBoth();
        var stock = await Stocked(100);
        var doc = await Doc(10, stock);
        var fieldKey = (await Layout(E.Ship)).Keys["品名"];
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{E.Ship}"));
        var fieldId = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("key").GetString() == fieldKey).GetProperty("id").GetInt64();
        var off = await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}/status", new { status = "inactive" });
        if (off.StatusCode != HttpStatusCode.OK) return;   // 設計器若直接拒絕停用被事件引用的欄位，那是更早的一道防線，同樣不會漏

        var res = await TryMove(doc, "已過帳");
        res.StatusCode.Should().BeOneOf(HttpStatusCode.Conflict, HttpStatusCode.BadRequest);
        (await Balance(stock)).Should().Be(100);
    }

    private Task<HttpResponseMessage> Retry() => _admin.PostAsync($"{Apps}/{_owner}/integrations/{E.Integration}/retry", null);

    [Fact]
    public async Task Retry_IsIdempotent_RebuildsADeletedEvent_AndNeverDuplicates()
    {
        await OpenBoth();
        for (var i = 0; i < 2; i++)
            (await Retry()).StatusCode.Should().Be(HttpStatusCode.OK);
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);
        var events = await JsonOf(await _admin.GetAsync($"{Base}/events"));
        events.EnumerateArray().Count(e => e.GetProperty("key").GetString()!.StartsWith(E.Post)).Should().Be(2);

        (await _admin.DeleteAsync($"{Base}/events/{E.Undo}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var rebuilt = await Retry();
        rebuilt.StatusCode.Should().Be(HttpStatusCode.OK, await Body(rebuilt));
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
    }

    [Fact]
    public async Task ModifiedEventDefinition_RetryIsItemConflict_AndRestoringItRecovers()
    {
        await OpenBoth();
        var original = await JsonOf(await _admin.GetAsync($"{Base}/events/{E.Post}"));
        // 把觸發條件改成「建立時」：定義與宣告不同
        var changed = JsonNode.Parse(original.GetRawText())!.AsObject();
        var input = new JsonObject
        {
            ["key"] = E.Post, ["name"] = changed["name"]!.DeepClone(), ["sourceModuleKey"] = changed["sourceModuleKey"]!.DeepClone(),
            ["active"] = true, ["definition"] = changed["definition"]!.DeepClone()
        };
        var originalDefinition = input["definition"]!.DeepClone();
        input["definition"]!["trigger"] = JsonNode.Parse("""{ "on": "create" }""");
        (await _admin.PutAsJsonAsync($"{Base}/events/{E.Post}", input)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Retry()).StatusCode.Should().Be(HttpStatusCode.OK);
        var blocked = await Integration();
        blocked.Status.Should().Be(IntegrationStatus.Blocked);
        blocked.Reason.Should().Contain("itemConflict");

        input["definition"] = originalDefinition;
        (await _admin.PutAsJsonAsync($"{Base}/events/{E.Post}", input)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Retry()).StatusCode.Should().Be(HttpStatusCode.OK);
        var recovered = await Integration();
        recovered.Status.Should().Be(IntegrationStatus.Active, recovered.Reason);
    }

    /// <summary>客戶在設計器單獨停用整合裡的「已過帳必須有品名」檢查。</summary>
    private async Task DisableItemCheck()
    {
        var check = JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/checks/{E.ItemCheck}"))).GetRawText())!.AsObject();
        var input = new JsonObject
        {
            ["key"] = E.ItemCheck, ["name"] = check["name"]!.DeepClone(), ["moduleKey"] = check["moduleKey"]!.DeepClone(),
            ["active"] = false, ["definition"] = check["definition"]!.DeepClone()
        };
        var res = await _admin.PutAsJsonAsync($"{Base}/checks/{E.ItemCheck}", input);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    private async Task<bool> ItemCheckActive() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/checks/{E.ItemCheck}"))).GetProperty("active").GetBoolean();

    [Fact]
    public async Task ACustomerDisabledCheck_StaysBlocked_WhenOtherAppsOpen_UntilRetry()
    {
        await OpenBoth();
        await DisableItemCheck();

        // 開其他應用程式都會調和全部整合：第一次判定 Blocked，之後的調和不得自動啟用項目或解除 Blocked
        await ImportOn(_admin, AppTestPackagesConversion.PartnerPackage());
        await OpenOn(_admin, AppTestPackagesConversion.Partner);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Blocked);
        await Close(AppTestPackagesConversion.Partner);
        await Reopen(AppTestPackagesConversion.Partner);
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Blocked, integration.Reason);
        (await ItemCheckActive()).Should().BeFalse();

        (await Retry()).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        (await ItemCheckActive()).Should().BeTrue();
    }

    [Fact]
    public async Task ACustomerDisabledCheck_ClosingAndReopeningThePartner_StaysBlocked()
    {
        await OpenBoth();
        await DisableItemCheck();
        await Close(E.Stock);
        await Reopen(E.Stock);
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Blocked, integration.Reason);
        (await ItemCheckActive()).Should().BeFalse();
    }

    [Fact]
    public async Task ABlockedIntegration_RetriedWhileThePartnerIsClosed_ResumesOnReopen_WithoutASecondRetry()
    {
        await OpenBoth();
        await DisableItemCheck();
        await Close(E.Stock);
        await Reopen(E.Stock);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Blocked);
        await Close(E.Stock);

        // 夥伴關著時 retry：暫停並記下宣告為啟用的全部項目，夥伴重開就恢復，不必再 retry 一次
        (await Retry()).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Suspended);
        await Reopen(E.Stock);
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);
        (await ItemCheckActive()).Should().BeTrue();
    }

    [Fact]
    public async Task NonAdmins_CannotRetryOrToggleAnIntegration()
    {
        await OpenBoth();
        var user = _app.AsUser("sales01");
        (await user.PostAsync($"{Apps}/{_owner}/integrations/{E.Integration}/retry", null)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
        (await user.PutAsJsonAsync($"{Apps}/{_owner}/integrations/{E.Integration}", new { enabled = false }))
            .StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
    }

    // ---- 匯出與匯入 ----

    private const string Copy = "test-shipper-copy";

    /// <summary>另開一個資料庫，把兩個套件都開起來（整合 Active），匯出擁有者套件。</summary>
    private static async Task<JsonNode> ExportedShipper()
    {
        using var source = new TestApp(seedDemoPeople: false, fileDatabase: true);
        var admin = source.AsUser();
        await ImportOn(admin, E.StockPackage());
        await ImportOn(admin, E.ShipperPackage());
        await OpenOn(admin, E.Stock);
        await OpenOn(admin, E.Shipper);
        await SetEnabledOn(admin, E.Shipper, true);
        var res = await admin.GetAsync($"{Apps}/{E.Shipper}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    /// <summary>匯入成複本（換應用程式代號）；之後的開啟、啟用、整合查詢都對複本。</summary>
    private async Task ImportAsCopy(JsonNode package)
    {
        package["manifest"]!["id"] = Copy;
        await ImportOn(_admin, package.ToJsonString());
        _owner = Copy;
    }

    [Fact]
    public async Task Export_KeepsTheIntegrationApart_NotMixedIntoTheOwnersModulesEventsOrChecks()
    {
        var package = await ExportedShipper();
        package["formatVersion"]!.GetValue<int>().Should().Be(AppPackageData.CurrentFormatVersion);
        var integration = package["integrations"]!.AsArray().Single(i => i!["code"]!.GetValue<string>() == E.Integration)!;
        integration["with"]![0]!["id"]!.GetValue<string>().Should().Be(E.Stock);
        integration["fields"]!.AsArray().Select(f => f!["code"]!.GetValue<string>()).Should().BeEquivalentTo("stockBin");
        integration["events"]!.AsArray().Select(e => e!["code"]!.GetValue<string>()).Should().BeEquivalentTo(E.Post, E.Undo);

        var doc = package["modules"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == "t-ship")!;
        doc["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).Select(f => f!["code"]!.GetValue<string>())
            .Should().NotContain("stockBin").And.Contain("item", "品名是擁有者自己的欄位");
        (package["events"]?.AsArray().Select(e => e!["code"]!.GetValue<string>()) ?? []).Should().NotContain([E.Post, E.Undo]);
        (package["checks"]?.AsArray().Select(c => c!["code"]!.GetValue<string>()) ?? []).Should().NotContain(E.ItemCheck);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExportThenImportIntoAnEmptyDatabase_IsDisabledUntilEnabled_ThenBehavesTheSame(bool ownerFirst)
    {
        var package = await ExportedShipper();
        await ImportOn(_admin, E.StockPackage());
        await ImportAsCopy(package);
        if (ownerFirst) { await OpenOwner(); await OpenPartner(); }
        else { await OpenPartner(); await OpenOwner(); }

        // 匯入的套件不自動連動別的應用程式：要管理員啟用
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Disabled);
        (await DocHasIntegrationField()).Should().BeFalse();
        await Enable();
        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);

        var stock = await Stocked(100);
        var doc = await Doc(40, stock);
        await Move(doc, "已過帳");
        (await Balance(stock)).Should().Be(60);
        await Move(doc, "已取消");
        (await Balance(stock)).Should().Be(100);
    }

    [Fact]
    public async Task OnPartnerClosedBlock_ClosingThePartnerHoldsBothDirections_AndReopenReleases()
    {
        await OpenBoth(shipper: E.ShipperPackage(onPartnerClosed: "block"));
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        var stock = await Stocked(100);
        var posted = await Doc(10, stock);
        await Move(posted, "已過帳");
        var draft = await Doc(5, stock);   // 夥伴關閉後就選不到它的記錄，所以先備好草稿

        await Close(E.Stock);
        var held = await Integration();
        held.Status.Should().Be(IntegrationStatus.Held);

        // 正向（過帳）與反向（取消）都被擋，且不是默默略過
        var forward = await TryMove(draft, "已過帳");
        forward.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(forward));
        var reverse = await TryMove(posted, "已取消");
        reverse.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(reverse));
        (await _admin.GetAsync($"{Base}/records/{posted}")).StatusCode.Should().Be(HttpStatusCode.OK);   // 夥伴關閉後資料仍可讀

        await Reopen(E.Stock);
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        await Move(draft, "已過帳");
        await Move(posted, "已取消");
    }

    // ---- 夥伴是範本（範本套件設計 §7.5，TP-24、24a、24b）：一律等待，不安裝、不連動、不擋來源寫入 ----

    /// <summary>直接寫資料庫把應用程式的種類改成範本（正常匯入進不來，V5、V6；這是防線）。</summary>
    private async Task MarkAsTemplate(string appKey, AppKind kind = AppKind.Template)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var app = await db.Set<App>().SingleAsync(a => a.Key == appKey);
        app.Kind = kind;
        await db.SaveChangesAsync();
    }

    private async Task SetOnPartnerClosed(string value)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var owner = await db.Set<App>().SingleAsync(a => a.Key == _owner);
        var decls = JsonNode.Parse(owner.IntegrationsJson!)!.AsArray();
        decls[0]!["onPartnerClosed"] = value;
        owner.IntegrationsJson = decls.ToJsonString();
        await db.SaveChangesAsync();
    }

    /// <summary>觸發這個整合的調和（啟用中的整合再設一次啟用，不改狀態只調和）。</summary>
    private Task Reconcile() => Enable();

    private async Task<(List<bool> Events, List<bool> Checks)> ItemActiveFlags(IntegrationItems items)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var events = await db.Set<ModuleEvent>().AsNoTracking().Where(e => items.Events.Contains(e.Key)).Select(e => e.Active).ToListAsync();
        var checks = await db.Set<ModuleCheck>().AsNoTracking().Where(c => items.Checks.Contains(c.Key)).Select(c => c.Active).ToListAsync();
        return (events, checks);
    }

    [Fact]
    public async Task PartnerIsTemplate_NotInstalled_Waits_TP24()
    {
        await ImportBoth();
        await OpenPartner();
        await MarkAsTemplate(E.Stock);
        await OpenOwner();
        await Enable();

        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Waiting, integration.Reason);
        integration.Reason.Should().Contain(E.Stock).And.Contain("是範本");
        integration.Installed.Should().BeFalse();
        var items = IntegrationItems.TryParse(integration.ItemsJson)!;
        items.Fields.Should().BeEmpty();
        items.Events.Should().BeEmpty();
        items.Checks.Should().BeEmpty();
        (await DocHasIntegrationField()).Should().BeFalse();
    }

    [Fact]
    public async Task PartnerIsTemplate_Block_StillWaits_TP24a()
    {
        await ImportBoth();
        await OpenPartner();
        await MarkAsTemplate(E.Stock);
        await OpenOwner();
        await Enable();
        await SetOnPartnerClosed("block");
        await Reconcile();

        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Waiting, integration.Reason);
        integration.Installed.Should().BeFalse();
        await Doc(10);   // 201：不進 Held，來源單據照常寫入
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("block")]
    public async Task InstalledThenPartnerBecomesTemplate_Waits_TP24b(string onPartnerClosed)
    {
        await OpenBoth();
        if (onPartnerClosed == "block") await SetOnPartnerClosed("block");
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        var stock = await Stocked(100);

        await MarkAsTemplate(E.Stock);
        await Reconcile();

        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Waiting, integration.Reason);
        integration.Reason.Should().Contain("是範本");
        var items = IntegrationItems.TryParse(integration.ItemsJson)!;
        items.Events.Should().NotBeEmpty();
        items.Checks.Should().NotBeEmpty();
        var (events, checks) = await ItemActiveFlags(items);
        events.Should().HaveCount(items.Events.Count).And.OnlyContain(a => !a);
        checks.Should().HaveCount(items.Checks.Count).And.OnlyContain(a => !a);
        // 照暫停的做法：記下原本啟用的項目，整合欄位保留（SuspendAsync 不動欄位）
        items.SuspendedActive!.Events.Should().BeEquivalentTo(items.Events);
        items.SuspendedActive.Checks.Should().BeEquivalentTo(items.Checks);
        (await DocHasIntegrationField()).Should().BeTrue();

        var doc = await Doc(10, stock);
        var res = await TryMove(doc, "已過帳");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        (await Balance(stock)).Should().Be(100);
    }

    /// <summary>範本改回一般應用程式（直接寫資料庫；匯入不能改種類）：下一次調和就恢復啟用，保留的欄位與連動回來。</summary>
    [Fact]
    public async Task PartnerTemplateBecomesApp_ReconcileResumes_ActiveAgain()
    {
        await OpenBoth();
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        var stock = await Stocked(100);

        await MarkAsTemplate(E.Stock);
        await Reconcile();
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Waiting);

        await MarkAsTemplate(E.Stock, AppKind.App);
        await Reconcile();

        var integration = await Integration();
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);
        var items = IntegrationItems.TryParse(integration.ItemsJson)!;
        items.Events.Should().NotBeEmpty();
        items.Checks.Should().NotBeEmpty();
        var (events, checks) = await ItemActiveFlags(items);
        events.Should().HaveCount(items.Events.Count).And.OnlyContain(a => a);
        checks.Should().HaveCount(items.Checks.Count).And.OnlyContain(a => a);
        (await DocHasIntegrationField()).Should().BeTrue();

        var doc = await Doc(20, stock);
        await Move(doc, "已過帳");
        (await Balance(stock)).Should().Be(80);   // 連動恢復
    }

    [Fact]
    public async Task PartnerBecomesTemplate_BeforeReconcile_DoesNotRunTheLink()
    {
        await OpenBoth();
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
        var stock = await Stocked(100);

        await MarkAsTemplate(E.Stock);   // 不觸發調和：整合仍記 Active、事件與檢查仍啟用

        var doc = await Doc(10, stock);
        var res = await TryMove(doc, "已過帳");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        (await Balance(stock)).Should().Be(100);

        // 沒有品名的單據也不被整合的事件或檢查擋（對照 Active_PostingWithoutAnItem_IsRejected）
        var bare = await Doc(10);
        var bareRes = await TryMove(bare, "已過帳");
        bareRes.StatusCode.Should().Be(HttpStatusCode.OK, await Body(bareRes));
        (await StatusOfIntegration()).Should().Be(IntegrationStatus.Active);
    }

    [Fact]
    public async Task TemplatePartnerReason_IsLocalized()
    {
        await ImportBoth();
        await OpenPartner();
        await MarkAsTemplate(E.Stock);
        await OpenOwner();
        await Enable();

        var req = new HttpRequestMessage(HttpMethod.Get, $"{Apps}/{_owner}");
        req.Headers.Add("X-Locale", "en-US");
        var app = await JsonOf(await _admin.SendAsync(req));
        var reason = app.GetProperty("integrations").EnumerateArray().Single(i => i.GetProperty("code").GetString() == E.Integration)
            .GetProperty("reason").GetString();
        reason.Should().Contain(E.Stock).And.Contain("template").And.NotContain("範本");
    }
}
