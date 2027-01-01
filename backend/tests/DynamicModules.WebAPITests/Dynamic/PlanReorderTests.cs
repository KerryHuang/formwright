using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p4 安全庫存補貨（設計 2026-12-05-s4p-production-purchase-planning-design.md §8、§9、§12～§16；驗收 T-P25～T-P31、T-P49～T-P52、T-P59、T-P60）。
/// 用內建採購與庫存走真實路徑；程式碼裡沒有補貨專用邏輯，計算、產出、執行紀錄全是套件宣告。
/// 供給加總走 raw SQL，整個類別進 PostgreSQL 雙跑集；同一個類別只能串行，拆成巢狀類別讓 CI 能平行。
/// </summary>
[Trait("Category", "Postgres")]
public abstract partial class PlanReorderTests : IDisposable
{
    protected const string Run = "pur-reorder-run", RunLine = "pur-reorder-line", Pr = "pur-pr", PrLine = "pur-pr-line", Po = "pur-po", PoLine = "pur-po-line";
    protected const string Buyer = InventoryRig.Buyer, Manager = InventoryRig.Manager, OnlyPurchase = "sales02";

    private protected TestApp App { get; private set; }
    private readonly List<IDisposable> _hosts = [];
    private protected R Rig { get; private set; }
    private InventoryRig? _inv;
    protected long Warehouse, Piece;

    protected PlanReorderTests(Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? services = null)
    {
        App = services is null ? Mcp.McpTestKit.NewSnapshotApp() : Mcp.McpTestKit.NewApp(services: services);
        Rig = new R(App);
    }

    /// <summary>換成接同一個資料庫的另一個主機（內建目錄不同，像更新程式後重新啟動）；舊主機留到測試結束才關（資料庫是它建的）。</summary>
    private protected void SwitchTo(TestApp host)
    {
        _hosts.Add(App);
        host.Clock.Fixed = App.Clock.Fixed;
        App = host;
        Rig = new R(host);
        _keys.Clear();
        _options = null;
    }

    public virtual void Dispose()
    {
        App.Dispose();
        foreach (var h in Enumerable.Reverse(_hosts)) h.Dispose();
    }

    private protected HttpClient Admin => Rig.Admin;
    private protected InventoryRig Inv => _inv!;

    // ---- 準備 ----

    /// <summary>開採購（與庫存）；sales01 在「採購人員」與「庫存採購」，sales02 只在「採購人員」，manager01 是兩邊主管。</summary>
    /// <param name="more">接著要開的應用程式：在寫入任何資料之前開，才走得到應用程式快照。</param>
    private protected async Task OpenAsync(bool inventory = true, object? purchaseGroupMap = null, params string[] more)
    {
        _inv = await InventoryRig.OpenAsync(Admin, inventory: inventory, purchaseGroupMap: purchaseGroupMap);
        foreach (var app in more) await Rig.OpenAsync(app);
        await MembersAsync("採購人員", Buyer, OnlyPurchase);
        Piece = await UnitIdAsync(Admin, "PC");
        if (inventory) Warehouse = await Inv.WarehouseAsync("WH-A", "主倉");
    }

    /// <summary>整組換掉群組的成員。</summary>
    private protected async Task MembersAsync(string group, params string[] users)
    {
        var id = (await JsonOf(await Admin.GetAsync($"{Base}/admin/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == group).GetProperty("id").GetInt64();
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = users }));
    }

    private protected async Task<long> CreateAsync(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null, HttpClient? c = null) =>
        R.Id(await R.OkAsync(await (c ?? Admin).PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details })));

    private protected async Task<Dictionary<string, object?>> ByLabelAsync(string module, params (string Label, object? Value)[] values)
    {
        var f = await KeysAsync(module);
        return values.ToDictionary(v => f[v.Label], v => v.Value);
    }

    private protected readonly Dictionary<string, Dictionary<string, string>> _keys = [];
    private protected async Task<Dictionary<string, string>> KeysAsync(string module) =>
        _keys.TryGetValue(module, out var k) ? k : _keys[module] = await Rig.KeysAsync(module);

    private protected async Task<long> UnitAsync(string code, string name, int decimals = 0, bool active = true) =>
        await CreateAsync("master-unit", await ByLabelAsync("master-unit", ("代碼", code), ("名稱", name), ("小數位", decimals), ("啟用", active)));

    /// <summary>一個實物品項；supply 是「自製」「外購」或 null（未填），units 是換算明細。</summary>
    private protected async Task<long> ItemAsync(string name, decimal? min, decimal? lot = null, string? supply = "外購", long? supplier = null,
        long? stockUnit = null, long? purchaseUnit = null, decimal opening = 0, params (long Unit, decimal Ratio)[] units)
    {
        var values = await ByLabelAsync(ItemModule, ("品號", "T-" + Guid.NewGuid().ToString("N")[..8]), ("名稱", name), ("庫存單位", stockUnit ?? Piece),
            ("最低量", min), ("補貨量", lot), ("主要供應商", supplier), ("預設採購單位", purchaseUnit));
        if (supply is not null) values[(await KeysAsync(ItemModule))["供應方式"]] = await Rig.OptionAsync(ItemModule, "供應方式", supply);
        var rows = new List<object>();
        foreach (var u in units) rows.Add(new { values = await ByLabelAsync("master-item-uom", ("單位", u.Unit), ("換算率", u.Ratio)) });
        var id = await CreateAsync(ItemModule, values, units.Length == 0 ? null : new() { ["master-item-uom"] = [.. rows] });
        if (opening > 0) await Inv.OpeningAsync(Warehouse, id, opening);
        return id;
    }

    private protected async Task SetAsync(string module, long id, params (string Label, object? Value)[] values) =>
        await OkAsync(await Rig.PutAsync(Admin, id, await ByLabelAsync(module, values)));

    private protected static async Task<string> OkAsync(HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    // ---- 執行與讀取 ----

    private protected Task<HttpResponseMessage> PostRunAsync(HttpClient? c = null, Dictionary<string, object?>? values = null) =>
        (c ?? Admin).PostAsJsonAsync($"{Base}/modules/{Run}/records", new { values = values ?? [] });

    private protected async Task<Result> RunAsync(HttpClient? c = null) => await ReadRunAsync(R.Id(await R.OkAsync(await PostRunAsync(c))));

    private protected sealed record Result(long Id, Dictionary<string, JsonElement> Header, Dictionary<long, Row> Rows);

    /// <summary>結果明細的一列；選項欄位的值是 zh-TW 標籤。</summary>
    private protected sealed record Row(decimal? Min, decimal? Available, decimal? OpenPo, decimal? OpenPr, decimal? Total, decimal? Qty, long? Unit, decimal? UnitQty,
        string Outcome, string Notes, string? Pr);

    private Dictionary<string, string>? _options;

    private protected async Task<Result> ReadRunAsync(long id, HttpClient? c = null)
    {
        var h = await KeysAsync(Run);
        var l = await KeysAsync(RunLine);
        _options ??= (await Rig.FieldsAsync(RunLine)).Concat(await Rig.FieldsAsync(Run)).Where(f => f.TryGetProperty("options", out _))
            .SelectMany(f => f.GetProperty("options").EnumerateArray())
            .ToDictionary(o => o.GetProperty("value").GetString()!, o => o.GetProperty("label").GetProperty("zh-TW").GetString()!);
        var record = await JsonOf(await (c ?? Admin).GetAsync($"{Base}/records/{id}"));
        var values = record.GetProperty("values");
        var header = h.Where(k => values.TryGetProperty(k.Value, out _)).ToDictionary(k => k.Key, k => values.GetProperty(k.Value));
        var rows = new Dictionary<long, Row>();
        if (record.GetProperty("details").TryGetProperty(RunLine, out var details))
            foreach (var v in details.EnumerateArray().Select(x => x.GetProperty("values")))
            {
                JsonElement? Get(string label) => v.TryGetProperty(l[label], out var x) && x.ValueKind != JsonValueKind.Null ? x : null;
                decimal? Num(string label) => Get(label) is { ValueKind: JsonValueKind.Number } x ? x.GetDecimal() : null;
                rows[Get("品項")!.Value.GetInt64()] = new Row(Num("最低量"), Num("可用量"), Num("未進貨採購量"), Num("未轉請購量"), Num("供給合計"), Num("建議量（庫存單位）"),
                    Get("建議單位")?.GetInt64(), Num("建議數量"), _options[Get("處理結果")!.Value.GetString()!],
                    string.Join("、", Get("說明")?.EnumerateArray().Select(o => _options[o.GetString()!]) ?? []), Get("請購單號")?.GetString());
            }
        return new Result(id, header, rows);
    }

    private protected string OptionLabel(JsonElement v) => _options![v.GetString()!];

    /// <summary>某模組目前的全部記錄。</summary>
    private protected async Task<List<JsonElement>> ListAsync(string module, HttpClient? c = null) =>
        [.. (await JsonOf(await (c ?? Admin).GetAsync($"{Base}/modules/{module}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()];

    /// <summary>一張單據的明細：品項 → 標籤取值。</summary>
    private protected async Task<List<Dictionary<string, JsonElement>>> LinesOfAsync(long id, string line)
    {
        var keys = await KeysAsync(line);
        return [.. (await Rig.GetAsync(id)).GetProperty("details").GetProperty(line).EnumerateArray().Select(r =>
        {
            var v = r.GetProperty("values");
            var map = keys.Where(k => v.TryGetProperty(k.Value, out var x) && x.ValueKind != JsonValueKind.Null).ToDictionary(k => k.Key, k => v.GetProperty(k.Value));
            map["id"] = r.GetProperty("id");
            return map;
        })];
    }

    private protected async Task NothingHappenedAsync(int runs = 0, int requisitions = 0)
    {
        (await ListAsync(Run)).Should().HaveCount(runs, "沒有留下執行紀錄");
        (await ListAsync(Pr)).Should().HaveCount(requisitions, "沒有建請購單");
    }

    /// <summary>被擋：狀態碼與錯誤碼；回傳訊息。</summary>
    private protected static async Task<string> RejectedAsync(HttpResponseMessage res, HttpStatusCode status, string code)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(status, R.Text(text));
        text.Should().Contain($"\"{code}\"");
        return R.Text(text);
    }

    // ---- 權限 ----

    /// <summary>建一個只有 <paramref name="users"/> 的群組。</summary>
    private protected async Task<long> GroupAsync(string name, params string[] users)
    {
        var id = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/admin/groups", new { name, locale = "zh-TW" })));
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = users }));
        return id;
    }

    /// <summary>
    /// 群組在模組上的授權整列換掉（actions 空的就是拿掉），並設定這個群組看不到／唯讀的欄位。
    /// 別的積木包貢獻到主檔的欄位預設限定可見，自訂群組要用 <paramref name="visible"/> 另外給；不給時不動既有的可見授予。
    /// </summary>
    private protected async Task GrantAsync(string module, long group, string[] actions, string scope = "all", string[]? hidden = null, string[]? readOnly = null, string[]? visible = null)
    {
        var url = $"{Base}/modules/{module}/permissions";
        var current = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await Admin.GetAsync(url))).GetRawText())!.AsObject();
        var body = new System.Text.Json.Nodes.JsonObject();
        foreach (var name in new[] { "groups", "users", "fields", "options" }) body[name] = current[name]!.DeepClone();
        // 明細模組的動作權限沿用表頭，只能存欄位權限
        if (module is RunLine or PrLine or PoLine or "master-item-uom") (body["groups"], body["users"]) = (new System.Text.Json.Nodes.JsonArray(), new System.Text.Json.Nodes.JsonArray());
        foreach (var list in new[] { body["groups"]!.AsArray(), body["fields"]!.AsArray() })
            foreach (var row in list.Where(x => x!["groupId"]?.GetValue<long>() == group).ToList()) list.Remove(row);
        if (actions.Length > 0)
            body["groups"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                groupId = group, scope,
                privileges = new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }.ToDictionary(a => a, actions.Contains),
            }));
        var ids = (await Rig.FieldsAsync(module)).ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("id").GetInt64());
        foreach (var (label, access) in (hidden ?? []).Select(l => (l, "hidden")).Concat((readOnly ?? []).Select(l => (l, "readOnly"))))
            body["fields"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { fieldId = ids[label], groupId = group, access }));
        if (visible is not null) body["fieldGrants"] = JsonSerializer.SerializeToNode(visible.Select(l => new { fieldId = ids[l], groupIds = new[] { group } }));
        await OkAsync(await Admin.PutAsJsonAsync(url, body));
    }

    // ---- 單據 ----

    private protected async Task<HttpResponseMessage> TryDeleteAsync(long id) =>
        await Admin.DeleteAsync($"{Base}/records/{id}?rowVersion={(await Rig.GetAsync(id)).GetProperty("rowVersion").GetString()}");

    private protected async Task DeleteRecordAsync(long id) => await OkAsync(await TryDeleteAsync(id));

    /// <summary>已確認的採購單，一列一個品項。</summary>
    private protected async Task<long> ConfirmedPoAsync(long supplier, long item, decimal qty)
    {
        var draft = await Inv.PoDraftAsync(supplier, item, qty);
        await Inv.ConfirmPoAsync(Admin, draft, App.AsUser(Manager), Manager);
        return R.Id(draft);
    }

    /// <summary>請購單草稿（一列）。</summary>
    private protected async Task<long> PrAsync(long item, decimal qty, long? supplier = null, HttpClient? c = null) =>
        await CreateAsync(Pr, [], new() { [PrLine] = [new { values = await ByLabelAsync(PrLine, ("品項", item), ("數量", qty), ("供應商", supplier)) }] }, c);

    private protected async Task MovePrAsync(long pr, string status) => await R.OkAsync(
        await Rig.PutAsync(Admin, pr, new() { [(await KeysAsync(Pr))["狀態"]] = await Rig.OptionAsync(Pr, "狀態", status) }), HttpStatusCode.OK);

    /// <summary>請購轉採購，回新建的採購單 Id（依供應商拆單）。</summary>
    private protected async Task<List<long>> ToPoAsync(long pr, params (long Line, decimal Qty)[] lines)
    {
        var before = (await ListAsync(Po)).Select(R.Id).ToHashSet();
        var res = await Admin.PostAsJsonAsync(R.ConvertUrl(pr, "pur-pr-to-po"),
            new { values = new { }, lines = lines.Select(l => new { sourceLineId = l.Line, quantity = l.Qty }) });
        res.IsSuccessStatusCode.Should().BeTrue(R.Text(await res.Content.ReadAsStringAsync()));
        return [.. (await ListAsync(Po)).Select(R.Id).Where(id => !before.Contains(id)).Order()];
    }

    /// <summary>進貨過帳一個批號（品項要先開批號與效期控管）。</summary>
    private protected async Task LotAsync(long supplier, long warehouse, long item, string no, DateOnly expiry, decimal qty)
    {
        var (h, l, s) = (await Inv.F("receipt"), await Inv.F("receipt-line"), await Inv.F("receipt-lot"));
        var receipt = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Inv.Key("receipt")}/records", new
        {
            values = new Dictionary<string, object> { [h["供應商"]] = supplier, [h["入庫倉"]] = warehouse },
            details = new Dictionary<string, object[]>
            {
                [Inv.Key("receipt-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = qty },
                    details = new Dictionary<string, object[]> { [Inv.Key("receipt-lot")] = [new { values = new Dictionary<string, object>
                        { [s["批號"]] = no, [s["效期"]] = expiry.ToString("yyyy-MM-dd"), [s["數量（庫存單位）"]] = qty } }] }
                }]
            }
        }));
        await Inv.TransitionOk(Admin, receipt, "receipt", "已過帳");
    }

    private protected T Db<T>(Func<DynamicModules.Domain.Data.DynamicDbContext, T> body) => Rig.Db(body);
}
