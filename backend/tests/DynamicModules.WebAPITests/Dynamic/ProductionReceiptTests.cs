using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 生產＋庫存的完工入庫（s2e 設計 §4.6、§4.11；驗收 T-S1、T-S19、T-B10(5)）。全部是生產積木包 toInventory 整合的宣告：
/// 入庫倉欄位、逐張分組的入庫倉檢查、報工完工入庫（經 via 讀工令的品項與倉）、沖銷依 ofRecord 沖回、每筆報工都算完工（布林欄位當 IF 條件）。
/// </summary>
public class ProductionReceiptTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new(seedDemoPeople: false);
    private readonly HttpClient _admin;
    private readonly Dictionary<string, (Dictionary<string, string> Keys, Dictionary<string, string> Options)> _layouts = new();
    private InventoryRig? _inv;

    public ProductionReceiptTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Workorder = "prod-workorder", ReportModule = "prod-report";

    private async Task OpenProductionAsync()
    {
        var body = new { groupMap = new[] { "viewer", "floor", "qa", "planner" }.ToDictionary(g => g, _ => (object)new { mode = "create" }) };
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/production/open", body);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task<InventoryRig> OpenInventoryAsync() => _inv = await InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false);

    private async Task<(Dictionary<string, string> Keys, Dictionary<string, string> Options)> Layout(string module)
    {
        _layouts.Remove(module);   // 開了庫存以後工令多一個整合欄位，每次重讀
        var json = await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));
        string Label(JsonElement e) => e.GetProperty("label").GetProperty("zh-TW").GetString()!;
        var fields = json.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        var keys = fields.ToDictionary(Label, f => f.GetProperty("key").GetString()!);
        var options = fields.Where(f => f.TryGetProperty("options", out _))
            .SelectMany(f => f.GetProperty("options").EnumerateArray().Select(o => (Field: Label(f), Option: o)))
            .ToDictionary(x => $"{x.Field}/{Label(x.Option)}", x => x.Option.GetProperty("value").GetString()!);
        return _layouts[module] = (keys, options);
    }

    private long? _item, _process;
    private async Task<long> Item() => _item ??= await ItemAsync(_admin, "傳動軸");
    private async Task<long> Process() => _process ??= await ProcessAsync(_admin);
    private static long Id(JsonElement rec) => rec.GetProperty("id").GetInt64();

    private async Task<JsonElement> DraftAsync(int qty = 100, int? finalSeq = 2, bool countAll = false)
    {
        var (w, _) = await Layout(Workorder);
        var values = new Dictionary<string, object?> { [w["品項"]] = await Item(), [w["品名"]] = "傳動軸", [w["工令數量"]] = qty };
        if (finalSeq is { } f) values[w["完工工序序號"]] = f;
        if (countAll) values[w["每筆報工都算完工"]] = true;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Workorder}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> TryReleaseAsync(JsonElement wo, long? warehouse)
    {
        var (w, o) = await Layout(Workorder);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(wo)}"));
        var values = new Dictionary<string, object?> { [w["狀態"]] = o["狀態/已發放"] };
        if (warehouse is not null) values[w["入庫倉"]] = warehouse;
        return await _admin.PutAsJsonAsync($"{Base}/records/{Id(wo)}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<JsonElement> ReleasedAsync(long? warehouse, int? finalSeq = 2, bool countAll = false)
    {
        var res = await TryReleaseAsync(await DraftAsync(finalSeq: finalSeq, countAll: countAll), warehouse);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> SetWarehouseAsync(JsonElement wo, long warehouse)
    {
        var (w, _) = await Layout(Workorder);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(wo)}"));
        return await _admin.PutAsJsonAsync($"{Base}/records/{Id(wo)}",
            new { values = new Dictionary<string, object?> { [w["入庫倉"]] = warehouse }, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<HttpResponseMessage> TryReportAsync(JsonElement wo, int opSeq, int good)
    {
        var (r, _) = await Layout(ReportModule);
        return await _admin.PostAsJsonAsync($"{Base}/modules/{ReportModule}/records", new
        {
            values = new Dictionary<string, object?>
            {
                [r["工令"]] = Id(wo), [r["工序序號"]] = opSeq, [r["工序"]] = await Process(), [r["良品數"]] = good, [r["不良數"]] = 0
            }
        });
    }

    private async Task<JsonElement> ReportAsync(JsonElement wo, int opSeq, int good)
    {
        var res = await TryReportAsync(wo, opSeq, good);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private Task<HttpResponseMessage> ReverseAsync(JsonElement report) => _admin.PostAsJsonAsync($"{Base}/records/{Id(report)}/reverse", new { });

    private async Task<decimal> CompletedAsync(JsonElement wo)
    {
        var (w, _) = await Layout(Workorder);
        var v = (await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(wo)}"))).GetProperty("values");
        return v.TryGetProperty(w["已完工量"], out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDecimal() : 0;
    }

    private async Task SetToInventoryAsync(bool enabled)
    {
        var res = await _admin.PutAsJsonAsync($"{Apps}/production/integrations/toInventory", new { enabled });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task FinalReport_Receives_ReverseBlockedWhileIntegrationOff_ThenReversesBack()   // T-S1
    {
        await OpenProductionAsync();
        var inv = await OpenInventoryAsync();
        var w1 = await inv.WarehouseAsync("W1", "成品倉");
        var wo = await ReleasedAsync(w1);
        var r1 = await ReportAsync(wo, 2, 10);
        (await inv.BalanceAsync(await Item(), w1)).Should().Be(10);

        await SetToInventoryAsync(false);
        var blocked = await ReverseAsync(r1);
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("整合「完工入庫」目前沒有運作");
        (await CompletedAsync(wo)).Should().Be(10, "R2 不成立");

        await SetToInventoryAsync(true);
        (await ReverseAsync(r1)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await inv.BalanceAsync(await Item(), w1)).Should().Be(0);
        (await CompletedAsync(wo)).Should().Be(0);
    }

    [Fact]
    public async Task WarehouseCheck_PerWorkOrder_CountAllReports_NegativeStock_OldWorkOrder()   // T-S19、T-B10(5)
    {
        // 先開生產：舊工令 W0 已發放、沒有入庫倉（那時還沒有這個欄位）；後開庫存
        await OpenProductionAsync();
        var w0 = await ReleasedAsync(null);
        var inv = await OpenInventoryAsync();
        var wh = await inv.WarehouseAsync("W1", "成品倉");

        // W1 沒倉發放 → 400；補倉後發放成功（W0 沒倉不影響：逐張分組）
        var draft = await DraftAsync();
        var noWh = await TryReleaseAsync(draft, null);
        noWh.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await noWh.Content.ReadAsStringAsync()).Should().Contain("生產與庫存都開著時，已發放的工令要指定入庫倉");
        (await TryReleaseAsync(draft, wh)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 非完工工序的報工：不入庫、已完工量不變
        await ReportAsync(draft, 1, 5);
        (await inv.BalanceAsync(await Item(), wh)).Should().Be(0);
        (await CompletedAsync(draft)).Should().Be(0);

        // 每筆報工都算完工（不必填完工工序序號）：兩次報工各入庫，已完工量為合計
        var all = await ReleasedAsync(wh, finalSeq: null, countAll: true);
        var a1 = await ReportAsync(all, 1, 3);
        await ReportAsync(all, 1, 4);
        (await inv.BalanceAsync(await Item(), wh)).Should().Be(7);
        (await CompletedAsync(all)).Should().Be(7);

        // 已出庫到庫存不夠時沖銷報工 → 被「庫存不可為負」擋下、R2 不成立：沖銷造成的檢查違規是單據狀態不允許，409（T-S19、修正輪 1 必修 5）
        await inv.TransitionOk(_admin, await inv.AdjustDraftAsync(wh, await Item(), -7), "adjust", "已過帳");
        var negative = await ReverseAsync(a1);
        negative.StatusCode.Should().Be(HttpStatusCode.Conflict, await negative.Content.ReadAsStringAsync());
        (await negative.Content.ReadAsStringAsync()).Should().Contain("庫存不足");

        // W0 本身：非完工工序的報工（不入庫，但報工推進工令會更新 W0）→ 400 入庫倉檢查；完工工序的報工 → 409（經 via 讀到空倉）
        var nonFinal = await TryReportAsync(w0, 1, 2);
        nonFinal.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await nonFinal.Content.ReadAsStringAsync()).Should().Contain("已發放的工令要指定入庫倉");
        (await TryReportAsync(w0, 2, 2)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        // 補倉後兩種報工都成功
        (await SetWarehouseAsync(w0, wh)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ReportAsync(w0, 1, 2);
        await ReportAsync(w0, 2, 2);
        (await inv.BalanceAsync(await Item(), wh)).Should().Be(2);
    }

    [Fact]
    public async Task ViaEffect_OtherValidationError_Stays400()   // 修正輪 1 必修 4（§5.9）：只有 via 讀空造成的必填失敗轉 409
    {
        await OpenProductionAsync();
        var inv = await OpenInventoryAsync();
        var wh = await inv.WarehouseAsync("W1", "成品倉");
        var wo = await ReleasedAsync(wh);
        // 目標模組加一條無條件「說明必填」：via 讀到的品項與倉都有值，被擋的是事件沒寫的欄位 → 一般驗證錯誤 400
        var (m, _) = await Layout("inv-move");
        (await _admin.PutAsJsonAsync($"{Base}/modules/inv-move/rules", new
        {
            rules = new[]
            {
                new { kind = "required", condition = new { all = new[] { new { field = long.Parse(m["數量（庫存單位，入正出負）"][2..]), op = "isNotEmpty" } } },
                      targets = new[] { $"field:{m["說明"][2..]}" }, message = (object?)null, active = true }
            }
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await TryReportAsync(wo, 2, 3);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 修正輪 2 必修 2：via 讀到空值、目的欄位是選填，但同一欄位有驗證規則失敗。錯誤鍵落在 via 讀空的欄位，
    /// 錯誤種類卻不是必填：仍是一般驗證錯誤 400，不轉 409。
    /// </summary>
    [Fact]
    public async Task ViaEmpty_OptionalTargetWithFailedValidation_Stays400()
    {
        var (res, text) = await ViaEmptyIntoTargetAsync(required: false);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain("要有值");
    }

    /// <summary>
    /// 修正輪 3：目的欄位必填，同欄位又有 isNotEmpty 驗證。via 讀空時兩則錯誤都源於同一個缺值（單據狀態不允許），整筆 409。
    /// </summary>
    [Fact]
    public async Task ViaEmpty_RequiredTargetWithIsNotEmptyValidation_Is409()
    {
        var (res, text) = await ViaEmptyIntoTargetAsync(required: true);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        text.Should().Contain("要有值");
    }

    /// <summary>報工建立時，事件經 via 讀工令上的空白欄位，寫進目標模組有 isNotEmpty 驗證的欄位（<paramref name="required"/>：欄位本身必填）。</summary>
    private async Task<(HttpResponseMessage Res, string Text)> ViaEmptyIntoTargetAsync(bool required)
    {
        await OpenProductionAsync();
        var a = await AddField(_admin, Workorder, "decimal");   // 工令上的空白欄位，via 讀到空值
        var target = await CreateModule(_admin);
        var copy = await AddField(_admin, target, "decimal", required ? new { required = true } : null);
        await Activate(_admin, target);
        // 新模組預設帶必填的標題欄位：以常數填上，錯誤才只落在 via 讀空的欄位
        var title = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{target}"))).GetProperty("titleFieldId").GetInt64();
        var rules = await _admin.PutAsJsonAsync($"{Base}/modules/{target}/rules", new
        {
            rules = new object[]
            {
                new
                {
                    kind = "validation", targets = new[] { $"field:{copy.Id}" }, active = true,
                    message = new Dictionary<string, string> { ["zh-TW"] = "要有值" },
                    condition = new { field = copy.Id, op = "isNotEmpty" }
                }
            }
        });
        rules.StatusCode.Should().Be(HttpStatusCode.OK, await rules.Content.ReadAsStringAsync());
        var (r, _) = await Layout(ReportModule);
        var save = await _admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "抄工令欄位" },
            sourceModuleKey = ReportModule, active = true,
            definition = new
            {
                trigger = new { on = "create" },
                effects = new[]
                {
                    new
                    {
                        code = "mk", kind = "create", targetModuleKey = target,
                        set = new object[]
                        {
                            new { to = title, @const = "T" },
                            new { to = copy.Id, from = new { side = "header", fieldId = a.Id, viaFieldId = long.Parse(r["工令"][2..]) }, allowHiddenSource = false }
                        }
                    }
                }
            }
        });
        save.StatusCode.Should().Be(HttpStatusCode.Created, await save.Content.ReadAsStringAsync());

        var res = await TryReportAsync(await ReleasedAsync(null), 1, 3);
        return (res, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ProductionOnly_NoReceiptField_ReportsStillWork()   // §4.11 只開生產：整合 Waiting，工令沒有入庫倉
    {
        await OpenProductionAsync();
        (await Layout(Workorder)).Keys.Should().NotContainKey("入庫倉");
        var wo = await ReleasedAsync(null);
        await ReportAsync(wo, 2, 10);
        (await CompletedAsync(wo)).Should().Be(10);
    }
    // ---- 修正輪 1 必修 1：from.via 的來源欄位也受事後隱藏守衛 ----

    [Fact]
    public async Task HidingViaSourceField_WithoutAllowHidden_Rejected()
    {
        await OpenProductionAsync();
        await OpenInventoryAsync();
        var (w, _) = await Layout(Workorder);
        var url = $"{Base}/modules/{Workorder}/permissions";
        var current = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await _admin.GetAsync(url))).GetRawText())!.AsObject();
        var groupId = current["groups"]!.AsArray()[0]!["groupId"]!.GetValue<long>();
        var itemId = long.Parse(w["品項"][2..]);
        var fields = current["fields"]!.AsArray();
        fields.Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = itemId, ["groupId"] = groupId, ["access"] = "hidden" });
        var body = new System.Text.Json.Nodes.JsonObject();
        foreach (var name in new[] { "groups", "users", "fields", "options" }) body[name] = current[name]!.DeepClone();
        var res = await _admin.PutAsJsonAsync(url, body);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain("allowHiddenSource").And.Contain("prod-receipt");
    }

    /// <summary>
    /// 修正輪 2 必修 1：from.via 複製的是工令上的公式 B（B 引用數字 A）。隱藏 A 時權限會連帶隱藏 B，
    /// 守衛要用公式依賴閉包判斷，沒有 allowHiddenSource 就拒絕。
    /// </summary>
    [Fact]
    public async Task HidingFieldUnderViaCopiedFormula_WithoutAllowHidden_Rejected()
    {
        await OpenProductionAsync();
        var a = await AddField(_admin, Workorder, "decimal");
        var b = await AddField(_admin, Workorder, "formula", new { formula = $"{{{a.Id}}} + 1", resultType = "number" });
        var target = await CreateModule(_admin);
        var copy = await AddField(_admin, target, "decimal");
        await Activate(_admin, target);
        var (r, _) = await Layout(ReportModule);
        var save = await _admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "抄工令公式" },
            sourceModuleKey = ReportModule, active = true,
            definition = new
            {
                trigger = new { on = "create" },
                effects = new[]
                {
                    new
                    {
                        code = "mk", kind = "create", targetModuleKey = target,
                        set = new object[] { new { to = copy.Id, from = new { side = "header", fieldId = b.Id, viaFieldId = long.Parse(r["工令"][2..]) }, allowHiddenSource = false } }
                    }
                }
            }
        });
        save.StatusCode.Should().Be(HttpStatusCode.Created, await save.Content.ReadAsStringAsync());

        var url = $"{Base}/modules/{Workorder}/permissions";
        var current = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await _admin.GetAsync(url))).GetRawText())!.AsObject();
        var groupId = current["groups"]!.AsArray()[0]!["groupId"]!.GetValue<long>();
        current["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = a.Id, ["groupId"] = groupId, ["access"] = "hidden" });
        var body = new System.Text.Json.Nodes.JsonObject();
        foreach (var name in new[] { "groups", "users", "fields", "options" }) body[name] = current[name]!.DeepClone();
        var res = await _admin.PutAsJsonAsync(url, body);
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain("allowHiddenSource");
    }
}
