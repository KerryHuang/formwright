using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>內建銷售＋生產的訂單與工令共用夾具（<see cref="OrderToWorkorderTests"/>、<see cref="OrderAmendTests"/>）。</summary>
public abstract class OrderWorkorderKit : IDisposable
{
    protected const string Event = "prod-order-to-workorder";
    protected readonly TestApp _app = new();
    private protected readonly R _sales;
    protected readonly HttpClient _admin;

    /// <param name="configure">主機啟動前要換的設定（攔截器、服務）。</param>
    protected OrderWorkorderKit(Action<TestApp>? configure = null)
    {
        configure?.Invoke(_app);
        _sales = new R(_app);
        _admin = _sales.Admin;
    }

    public void Dispose() => _app.Dispose();

    protected async Task OpenAsync()
    {
        await _sales.OpenAsync("sales");
        await _sales.OpenAsync("production");
    }

    protected sealed record Line(long? Item, decimal Qty, string? Name = null);

    protected async Task<(long Order, List<long> Lines)> DraftOrderAsync(params Line[] lines)
    {
        var o = await _sales.KeysAsync(R.Order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var unit = await UnitIdAsync(_admin);
        var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = await PartnerAsync(_admin, "晨曦機械") },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = lines.Select(x =>
                {
                    var v = new Dictionary<string, object> { [ol["數量"]] = x.Qty, [ol["單價"]] = 100, [ol["交期"]] = "2030-03-01" };
                    if (x.Item is { } i) v[ol["品項"]] = i;
                    if (x.Name is { } n) v[ol["品名"]] = n;
                    if (x.Item is null) v[ol["單位"]] = unit;   // 手打品名的列沒有品項可帶單位
                    return (object)new { values = v };
                }).ToArray()
            }
        }));
        var order = await _sales.GetAsync(R.Id(created));
        return (R.Id(created), order.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Select(R.Id).Order().ToList());
    }

    protected async Task<HttpResponseMessage> ConfirmAsync(long order, HttpClient? c = null) =>
        await _sales.PutAsync(c ?? _admin, order,
            new Dictionary<string, object?> { [(await _sales.KeysAsync(R.Order))["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "已確認") });

    protected List<(long Id, JsonElement Values)> Workorders() => _sales.Db(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == R.Workorder).Id;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.ModuleId == moduleId && !r.DeleteFlag).OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.ValuesJson }).ToList().Select(r => (r.Id, JsonDocument.Parse(r.ValuesJson).RootElement.Clone())).ToList();
    });

    protected async Task<(long Make, long Buy, long Service)> ItemsAsync() =>
        (await ItemAsync(_admin, "齒輪箱", no: "MK-1", supply: "自製"), await ItemAsync(_admin, "軸承", no: "BY-1", supply: "外購"),
         await ItemAsync(_admin, "安裝服務", no: "SV-1", type: "服務"));
}
