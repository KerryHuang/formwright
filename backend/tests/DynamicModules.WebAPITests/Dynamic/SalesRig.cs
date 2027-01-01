using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb2 銷售積木包測試的共用工具：開啟客戶開發 crm、銷售 sales、生產 production、品質管理 quality（群組對到測試種子群組，銷售查詢 viewer 新建），
/// 讀整合狀態、欄位鍵、選項值，建報價與訂單。模組鍵固定（sales-*、crm-*、prod-*、quality-*）。
/// </summary>
internal sealed class SalesRig(TestApp app)
{
    public const string Apps = Base + "/apps";
    public const string Quote = "sales-quote", QuoteLine = "sales-quote-line", Order = "sales-order", OrderLine = "sales-order-line";
    public const string Opportunity = "crm-opportunity", Workorder = "prod-workorder", Quality = "quality-issue";
    public const string OppToQuote = "sales-opportunity-to-quote", QuoteToOrder = "sales-quote-to-order";

    public HttpClient Admin { get; } = app.AsUser();

    private Dictionary<string, long> GroupIds()
    {
        using var scope = app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id);
    }

    private object MapOf(params (string Code, string? Group)[] map)
    {
        var ids = GroupIds();
        return new
        {
            groupMap = map.ToDictionary(m => m.Code, m => m.Group is null ? (object)new { mode = "create" } : new { mode = "map", groupId = ids[m.Group] })
        };
    }

    /// <param name="map">覆寫預設的群組對照；Group 是 null 表示新建。</param>
    public async Task<JsonElement> OpenAsync(string id, params (string Code, string? Group)[] map)
    {
        var body = map.Length > 0 ? MapOf(map) : id switch
        {
            "crm" => MapOf(("sales", "sales"), ("manager", "sales-manager")),
            "sales" => MapOf(("sales", "sales"), ("manager", "sales-manager"), ("viewer", null)),
            "production" => MapOf(("viewer", "sales"), ("floor", "floor"), ("qa", "qa"), ("planner", "planner")),
            // pb4 D-16：品質管理人員對品保、回報對現場、查詢對生管
            "quality" => MapOf(("qa", "qa"), ("reporter", "floor"), ("viewer", "planner")),
            _ => throw new ArgumentException(id)
        };
        // 業務部是開啟步驟的一部分：直接寫入若不歸給開啟動作，主機就脫離快照、每個測試都真的開一次（#603）
        return await AppSnapshots.OpenPackageAsync(Admin, $"{Apps}/packages/{id}/open", body,
            before: ("業務部", () => AppSnapshots.OwnWrite(app, EnsureSalesDepartment)));
    }

    /// <summary>
    /// hr1b（HRM 設計 §8）：測試種子沒有部門，銷售主管的「本部門含下級」會等同本人，看不到業務的單。
    /// 建業務部：主管 manager01、成員 sales01～03；已存在就不動。
    /// </summary>
    public void EnsureSalesDepartment() => EnsureSalesDepartment(app);

    public static void EnsureSalesDepartment(TestApp app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        if (db.Set<Department>().Any(d => d.Code == "sales")) return;
        var dept = new Department { Code = "sales", NameI18n = new DynamicModules.Domain.ValueObjects.I18nText(new Dictionary<string, string> { ["zh-TW"] = "業務部" }), ManagerUserId = "manager01", CreatedUserId = "admin" };
        db.Set<Department>().Add(dept);
        db.SaveForTests();
        foreach (var user in new[] { "sales01", "sales02", "sales03" })
            if (!db.Set<UserDepartment>().Any(m => m.UserId == user))
                db.Set<UserDepartment>().Add(new UserDepartment { UserId = user, DepartmentId = dept.Id });
        db.SaveForTests();
    }

    public async Task CloseAsync(string id) =>
        (await Admin.PostAsJsonAsync($"{Apps}/{id}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

    public T Db<T>(Func<DynamicDbContext, T> body)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    /// <summary>整合代號不是全系統唯一（唯一鍵是積木包＋代號；品質管理、庫存、生產都有 fromSales），同時比積木包。</summary>
    public string IntegrationStatusOf(string appKey, string code) => Db(db =>
    {
        var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == appKey).Id;
        return db.Set<AppIntegration>().AsNoTracking().Single(x => x.AppId == appId && x.Code == code).Status;
    });

    /// <summary>
    /// 模擬管理員收回群組在模組上的動作權限：走權限 API（整份讀出、改指定群組的動作、整份存回），權限之後若加快取也照正式路徑失效。
    /// 動作全部收掉的群組列整列拿掉。
    /// </summary>
    public async Task RevokeAsync(string moduleKey, string groupKey, params string[] actions)
    {
        var url = $"{Base}/modules/{moduleKey}/permissions";
        var current = JsonNode.Parse((await OkAsync(await Admin.GetAsync(url), HttpStatusCode.OK)).GetRawText())!.AsObject();
        var groups = current["groups"]!.AsArray();
        var groupId = GroupIds()[groupKey];
        var row = groups.Single(g => g!["groupId"]!.GetValue<long>() == groupId)!;
        var privileges = row["privileges"]!.AsObject();
        foreach (var action in actions)
        {
            privileges[action]!.GetValue<bool>().Should().BeTrue($"收回前 {groupKey} 在 {moduleKey} 要先有 {action}，否則這個案例證明不了任何事");
            privileges[action] = false;
        }
        if (privileges.All(p => !p.Value!.GetValue<bool>())) groups.Remove(row);
        var body = new JsonObject();
        foreach (var name in new[] { "groups", "users", "fields", "options" }) body[name] = current[name]!.DeepClone();
        await OkAsync(await Admin.PutAsJsonAsync(url, body), HttpStatusCode.OK);
    }

    public async Task<List<JsonElement>> FieldsAsync(string moduleKey) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/modules/{moduleKey}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();

    public async Task<Dictionary<string, string>> KeysAsync(string moduleKey) => await FieldsByLabel(Admin, moduleKey);

    public async Task<string> OptionAsync(string moduleKey, string fieldLabel, string optionLabel) =>
        (await FieldsAsync(moduleKey)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == fieldLabel)
            .GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == optionLabel).GetProperty("value").GetString()!;

    public static async Task<JsonElement> OkAsync(HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.Created)
    {
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    public async Task<JsonElement> GetAsync(long id) => await OkAsync(await Admin.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK);

    public static long Id(JsonElement record) => record.GetProperty("id").GetInt64();

    /// <summary>改狀態（或其他欄位）；回傳回應，由呼叫端判斷。</summary>
    public async Task<HttpResponseMessage> PutAsync(HttpClient c, long id, Dictionary<string, object?> values)
    {
        var current = await GetAsync(id);
        return await c.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    public async Task<JsonElement> MoveAsync(long id, string moduleKey, string statusField, string optionLabel, HttpClient? c = null) =>
        await OkAsync(await PutAsync(c ?? Admin, id,
            new Dictionary<string, object?> { [(await KeysAsync(moduleKey))[statusField]] = await OptionAsync(moduleKey, statusField, optionLabel) }), HttpStatusCode.OK);

    public static string ConvertUrl(long source, string conversion) => $"{Base}/records/{source}/conversions/{conversion}/convert";

    /// <summary>品項 A-100「六角螺絲」，單位盒、參考售價 120（PB2-08 的前置）。</summary>
    public async Task<long> A100Async() => await ItemAsync(Admin, "六角螺絲", no: "A-100", price: 120, unit: "盒", supply: "外購");

    /// <summary>已核准的報價單：客戶晨曦機械，一列品項 <paramref name="item"/> 數量 <paramref name="qty"/>。回傳（報價 id、第 1 列 id）。</summary>
    public async Task<(long Quote, long Line)> ApprovedQuoteAsync(long item, decimal qty, long? customer = null)
    {
        var q = await KeysAsync(Quote);
        var ql = await KeysAsync(QuoteLine);
        customer ??= await PartnerAsync(Admin, "晨曦機械");
        var created = await OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Quote}/records", new
        {
            values = new Dictionary<string, object> { [q["客戶"]] = customer },
            details = new Dictionary<string, object[]> { [QuoteLine] = [new { values = new Dictionary<string, object> { [ql["品項"]] = item, [ql["數量"]] = qty } }] }
        }));
        await MoveAsync(Id(created), Quote, "狀態", "待核准");
        await MoveAsync(Id(created), Quote, "狀態", "已核准");
        return (Id(created), created.GetProperty("details").GetProperty(QuoteLine)[0].GetProperty("id").GetInt64());
    }

    /// <summary>報價轉訂單（全部數量），回傳新訂單。</summary>
    public async Task<JsonElement> QuoteToOrderAsync(long quote, long line, decimal qty) =>
        await OkAsync(await Admin.PostAsJsonAsync(ConvertUrl(quote, QuoteToOrder), new { lines = new[] { new { sourceLineId = line, quantity = qty } } }));

    /// <summary>已確認的訂單（由報價轉出再確認）。</summary>
    public async Task<long> ConfirmedOrderAsync()
    {
        var (quote, line) = await ApprovedQuoteAsync(await A100Async(), 5);
        var order = await QuoteToOrderAsync(quote, line, 5);
        await MoveAsync(Id(order), Order, "狀態", "已確認");
        return Id(order);
    }

    /// <summary>商機：名稱、客戶、負責業務 sales01，推到指定階段（依序經過中間階段）。</summary>
    public async Task<long> OpportunityAsync(string name, long customer, string stage)
    {
        var op = await KeysAsync(Opportunity);
        var created = await OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Opportunity}/records", new
        {
            values = new Dictionary<string, object> { [op["名稱"]] = name, [op["客戶"]] = customer, [op["負責業務"]] = "sales01" }
        }));
        foreach (var s in new[] { "需求確認", "提案報價", "議價" })
        {
            await MoveAsync(Id(created), Opportunity, "階段", s);
            if (s == stage) break;
        }
        return Id(created);
    }

    /// <summary>工令：自製實物品項、數量 10；<paramref name="order"/> 有值時填來源訂單。</summary>
    public async Task<HttpResponseMessage> CreateWorkorderAsync(HttpClient c, long? order = null)
    {
        var w = await KeysAsync(Workorder);
        var values = new Dictionary<string, object>
        {
            [w["品項"]] = await ItemAsync(Admin, "傳動軸"), [w["品名"]] = "傳動軸", [w["工令數量"]] = 10
        };
        // s2e-a：來源訂單改唯讀、由來源訂單明細推得；給了訂單就挑它的第 1 列
        if (order is { } o) values[w["來源訂單明細"]] = await FirstOrderLineAsync(o);
        return await c.PostAsJsonAsync($"{Base}/modules/{Workorder}/records", new { values });
    }

    /// <summary>訂單第 1 列（依 Id）的 Id。</summary>
    public async Task<long> FirstOrderLineAsync(long order) =>
        (await GetAsync(order)).GetProperty("details").GetProperty(OrderLine).EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt64()).Min();

    public async Task AddMemberAsync(string groupName, string userId)
    {
        var groups = await JsonOf(await Admin.GetAsync($"{Base}/admin/groups"));
        var group = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == groupName);
        var put = await Admin.PutAsJsonAsync($"{Base}/admin/groups/{group.GetProperty("id").GetInt64()}/members", new { userIds = new[] { userId } });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    public async Task<List<(string Module, string Field)>> RelatedTabsAsync(long id) =>
        (await OkAsync(await Admin.GetAsync($"{Base}/records/{id}/related"), HttpStatusCode.OK)).EnumerateArray()
            .Select(t => (t.GetProperty("moduleName").GetProperty("zh-TW").GetString()!, t.GetProperty("fieldLabel").GetProperty("zh-TW").GetString()!)).ToList();

    public static string Text(string body) => System.Text.RegularExpressions.Regex.Unescape(body);
}
