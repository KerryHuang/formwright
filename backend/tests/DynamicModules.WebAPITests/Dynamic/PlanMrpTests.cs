using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p5 簡化 MRP（設計 2026-12-05-s4p-production-purchase-planning-design.md §8、§10；驗收 T-P32～T-P38、T-P53～T-P56、T-P61～T-P63）。
/// 用內建生產、庫存、採購、銷售走真實路徑，計算與回收全是套件宣告。沿用補貨測試（<see cref="PlanReorderTests"/>）的準備工具；
/// 供給與需求加總走 raw SQL，整個類別進 PostgreSQL 雙跑集；拆成巢狀類別讓 CI 能平行。
/// </summary>
[Trait("Category", "Postgres")]
public abstract partial class PlanMrpTests : PlanReorderTests
{
    protected const string Mrp = "prod-mrp-run", MrpLine = "prod-mrp-line", Wo = "prod-workorder", WoMaterial = "prod-wo-material", Bom = "prod-bom", BomLine = "prod-bom-line";
    protected const string Planner = "planner01";
    protected const string Suggested = "已建議", NotNeeded = "不缺", Incomplete = "有單據算不出庫存數量，未建議", UpstreamNote = "上層資料不完整，需求可能不只這些",
        NoDateNote = "需求沒有交期", OverdueNote = "已逾期", NoBomNote = "沒有生效的物料表，元件未展開";

    // ---- 準備 ----

    /// <summary>開庫存與生產（預設連採購、銷售），執行日固定在 2027-01-05。訂單自動開工令與預留預設關掉，要測的案例自己打開。</summary>
    private protected async Task OpenMrpAsync(bool sales = true, bool autoWorkorder = false, object? purchaseGroupMap = null)
    {
        App.Clock.Fixed = new DateTime(2027, 1, 5, 10, 0, 0);
        await OpenAsync(purchaseGroupMap: purchaseGroupMap, more: sales ? ["sales", "production"] : ["production"]);
        if (sales && !autoWorkorder) foreach (var e in new[] { "prod-order-to-workorder", "inv-order-reserve" }) await EventActiveAsync(e, false);
    }

    private protected async Task EventActiveAsync(string key, bool active)
    {
        var stored = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/events/{key}"))).GetRawText())!;
        var body = new JsonObject { ["key"] = key, ["active"] = active };
        foreach (var name in new[] { "name", "sourceModuleKey", "definition" }) body[name] = stored[name]!.DeepClone();
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/events/{key}", body));
    }

    private protected Task<long> MakeAsync(string name, decimal opening = 0) => ItemAsync(name, null, supply: "自製", opening: opening);
    private protected Task<long> BuyAsync(string name, decimal opening = 0, long? supplier = null) => ItemAsync(name, null, supply: "外購", opening: opening, supplier: supplier);

    /// <summary>生效的物料表；lines 是（元件、用量、損耗 %）。</summary>
    private protected async Task<long> BomAsync(long item, decimal output, params (long Item, decimal Qty, decimal Scrap)[] lines) => await BomAsync(item, output, "V1", "2026-01-01", lines);

    private protected Task<long> BomAsync(long item, decimal output, string version, string from, params (long Item, decimal Qty, decimal Scrap)[] lines) => BomAsync(item, output, version, from, null, lines);

    private protected async Task<long> BomAsync(long item, decimal output, string version, string from, long? process, params (long Item, decimal Qty, decimal Scrap)[] lines)
    {
        var rows = new List<object>();
        foreach (var x in lines) rows.Add(new { values = await ByLabelAsync(BomLine, ("元件品項", x.Item), ("用量", x.Qty), ("損耗率 %", x.Scrap)) });
        var details = new Dictionary<string, object[]> { [BomLine] = [.. rows] };
        if (process is { } p) details["prod-bom-op"] = [new { values = await ByLabelAsync("prod-bom-op", ("工序序號", 10), ("工序", p), ("標準工時", 1)) }];
        var id = await CreateAsync(Bom, await ByLabelAsync(Bom, ("產出品項", item), ("版本", version), ("生效日", from), ("產出量", output)), details);
        await SetAsync(Bom, id, ("狀態", await Rig.OptionAsync(Bom, "狀態", "生效")));
        return id;
    }

    private long? _customer;

    /// <summary>已確認的訂單；lines 是（品項、數量、交期或 null）。</summary>
    private protected async Task<long> OrderAsync(params (long Item, decimal Qty, string? Due)[] lines)
    {
        _customer ??= await Inv.CustomerAsync("晨曦家具");
        var rows = new List<object>();
        foreach (var x in lines) rows.Add(new { values = await ByLabelAsync(R.OrderLine, ("品項", x.Item), ("數量", x.Qty), ("單價", 100), ("交期", x.Due)) });
        var id = await CreateAsync(R.Order, await ByLabelAsync(R.Order, ("客戶", _customer)), new() { [R.OrderLine] = [.. rows] });
        await SetAsync(R.Order, id, ("狀態", await Rig.OptionAsync(R.Order, "狀態", "已確認")));
        return id;
    }

    /// <summary>手開的工令草稿。</summary>
    private protected async Task<long> WorkorderAsync(long item, decimal qty, string? start = null, string? due = null, long? forOrder = null, long? order = null) =>
        await CreateAsync(Wo, await ByLabelAsync(Wo, [("品項", item), ("品名", "手開"), ("工令數量", qty), ("預計開工", start), ("交期", due), ("完工工序序號", 1),
            .. forOrder is null ? [] : new (string, object?)[] { ("為訂單（參考）", forOrder) }, .. order is null ? [] : new (string, object?)[] { ("來源訂單", order) }]));

    private protected async Task MoveWoAsync(long wo, string status) =>
        await SetAsync(Wo, wo, ("狀態", await Rig.OptionAsync(Wo, "狀態", status)), ("入庫倉", Warehouse), ("完工工序序號", 1));

    /// <summary>改用料列的一個欄位。</summary>
    private protected async Task SetLineAsync(long header, string line, long row, params (string Label, object? Value)[] values) =>
        await OkAsync(await PutRowsAsync(header, line, new { id = row, rowVersion = await RowVersionAsync(header, line, row), values = await ByLabelAsync(line, values) }));

    private protected async Task<string?> RowVersionAsync(long header, string line, long row) =>
        (await Rig.GetAsync(header)).GetProperty("details").GetProperty(line).EnumerateArray().Single(r => R.Id(r) == row).GetProperty("rowVersion").GetString();

    private protected async Task<HttpResponseMessage> PutRowsAsync(long header, string line, params object[] rows) =>
        await Admin.PutAsJsonAsync($"{Base}/records/{header}", new
        {
            values = new { }, rowVersion = (await Rig.GetAsync(header)).GetProperty("rowVersion").GetString(), details = new Dictionary<string, object[]> { [line] = rows }
        });

    // ---- 執行與讀取 ----

    private protected async Task<HttpResponseMessage> PostMrpAsync(HttpClient? c = null, string? acknowledge = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{Mrp}/records") { Content = JsonContent.Create(new { values = new { } }) };
        if (acknowledge is not null) req.Headers.Add("X-Acknowledge", acknowledge);
        return await (c ?? Admin).SendAsync(req);
    }

    /// <summary>執行成功；要回收時用 <paramref name="acknowledge"/> 帶確認鍵。</summary>
    private protected async Task<MrpResult> MrpAsync(HttpClient? c = null, string? acknowledge = null) => await ReadMrpAsync(R.Id(await R.OkAsync(await PostMrpAsync(c, acknowledge))));

    /// <summary>先拿 409 的確認鍵、再確認執行。</summary>
    private protected async Task<MrpResult> ConfirmedMrpAsync() => await MrpAsync(acknowledge: (await ConfirmKeyAsync()).Key);

    /// <summary>沒確認就 409；回確認鍵與訊息。</summary>
    private protected async Task<(string Key, string Message)> ConfirmKeyAsync(HttpClient? c = null, string? acknowledge = null)
    {
        var res = await PostMrpAsync(c, acknowledge);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, R.Text(text));
        text.Should().Contain("\"PlanRecycleConfirm\"");
        return (JsonDocument.Parse(text).RootElement.GetProperty("params").GetProperty("warnings").GetString()!, R.Text(text));
    }

    private protected sealed record MrpResult(long Id, Dictionary<string, JsonElement> Header, Dictionary<long, MrpRow> Rows)
    {
        public int Int(string label) => Header[label].GetInt32();
    }

    private protected sealed record MrpRow(int? Level, string? Method, decimal? Demand, decimal? OnHand, decimal? OpenPo, decimal? OpenPr, decimal? OpenWo, decimal? Total, decimal? Net,
        decimal? Qty, long? Unit, decimal? UnitQty, string? Date, string Outcome, string Notes, string? Doc);

    private Dictionary<string, string>? _labels;

    private protected async Task<MrpResult> ReadMrpAsync(long id, HttpClient? c = null)
    {
        var (h, l) = (await KeysAsync(Mrp), await KeysAsync(MrpLine));
        _labels ??= (await Rig.FieldsAsync(MrpLine)).Concat(await Rig.FieldsAsync(Mrp)).Where(f => f.TryGetProperty("options", out _)).SelectMany(f => f.GetProperty("options").EnumerateArray())
            .ToDictionary(o => o.GetProperty("value").GetString()!, o => o.GetProperty("label").GetProperty("zh-TW").GetString()!);
        var record = await JsonOf(await (c ?? Admin).GetAsync($"{Base}/records/{id}"));
        var values = record.GetProperty("values");
        var rows = new Dictionary<long, MrpRow>();
        if (record.GetProperty("details").TryGetProperty(MrpLine, out var details))
            foreach (var v in details.EnumerateArray().Select(x => x.GetProperty("values")))
            {
                JsonElement? Get(string label) => v.TryGetProperty(l[label], out var x) && x.ValueKind != JsonValueKind.Null ? x : null;
                decimal? Num(string label) => Get(label) is { ValueKind: JsonValueKind.Number } x ? x.GetDecimal() : null;
                rows[Get("品項")!.Value.GetInt64()] = new MrpRow((int?)Num("層"), Get("供應方式")?.GetString(), Num("總需求"), Num("現有"), Num("在途採購"), Num("未轉請購"), Num("工令未完工"),
                    Num("供給合計"), Num("淨需求"), Num("建議量（庫存單位）"), Get("建議單位")?.GetInt64(), Num("建議數量"), Get("需求日")?.GetString()?[..10],
                    _labels[Get("處理結果")!.Value.GetString()!], string.Join("、", Get("說明")?.EnumerateArray().Select(o => _labels[o.GetString()!]) ?? []), Get("產出單號")?.GetString());
            }
        return new MrpResult(id, h.Where(k => values.TryGetProperty(k.Value, out _)).ToDictionary(k => k.Key, k => values.GetProperty(k.Value)), rows);
    }

    /// <summary>某模組目前的記錄：標籤 → 值，另有 id。</summary>
    private protected async Task<List<Dictionary<string, JsonElement>>> AllAsync(string module)
    {
        var keys = await KeysAsync(module);
        return [.. (await ListAsync(module)).Select(r =>
        {
            var v = r.GetProperty("values");
            var map = keys.Where(k => v.TryGetProperty(k.Value, out var x) && x.ValueKind != JsonValueKind.Null).ToDictionary(k => k.Key, k => v.GetProperty(k.Value));
            map["id"] = r.GetProperty("id");
            return map;
        })];
    }

    private protected async Task<Dictionary<string, JsonElement>?> WoOfAsync(long item) => (await AllAsync(Wo)).SingleOrDefault(w => w["品項"].GetInt64() == item);

    /// <summary>請購明細：品項 → 數量（所有請購單）。</summary>
    private protected async Task<List<(long Pr, long Item, decimal Qty, long Unit)>> RequisitionedAsync()
    {
        var result = new List<(long, long, decimal, long)>();
        foreach (var pr in (await ListAsync(Pr)).Select(R.Id))
            result.AddRange((await LinesOfAsync(pr, PrLine)).Select(l => (pr, l["品項"].GetInt64(), l["數量"].GetDecimal(), l["單位"].GetInt64())));
        return result;
    }

    private protected async Task<bool> AliveAsync(long id) => (await Admin.GetAsync($"{Base}/records/{id}")).StatusCode == HttpStatusCode.OK;
}
