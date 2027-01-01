using System.Text.Json;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using MediatR;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>一次產生用的共用資料：今天、送指令的 ISender、「生產」套件的 id 對照、群組 id。</summary>
public sealed class DemoContext(DateOnly today, ISender sender, TemplateIdMap ids, IReadOnlyDictionary<string, long> groupIds)
{
    public DateOnly Today { get; } = today;
    public ISender Sender { get; } = sender;
    public TemplateIdMap Ids { get; } = ids;
    public IReadOnlyDictionary<string, long> GroupIds { get; } = groupIds;

    /// <summary>每一步開始前呼叫：整個產生過程共用同一個 scope，要把「每個請求一份」的狀態（寫入日誌、事件額度、追蹤中的實體）歸零，讓每一步都像獨立的請求。</summary>
    public Action? BeginStep { get; init; }

    /// <summary>這個 scope 的警告確認：要示範「確認後再執行」的步驟放進確認鍵，做完要清掉（s4p5 MRP 重跑）。</summary>
    public Common.WriteAcknowledgement? Acknowledgement { get; init; }

    /// <summary>「客戶開發」應用程式的對照（模組代碼與其他應用程式可能重名，所以另放一份）；沒有開啟時是 null。</summary>
    public DemoContext? Crm { get; set; }

    /// <summary>「銷售」應用程式的對照（報價單、訂單；模組代碼 order 等與其他應用程式可能重名，所以另放一份）；沒有開啟時是 null。</summary>
    public DemoContext? Sales { get; set; }

    /// <summary>共用主檔往來對象與聯絡人的對照（符號 partner/partner.name 之類）；沒有任何開啟的應用程式用到主檔時是 null。</summary>
    public DemoContext? Masters { get; set; }

    /// <summary>「採購」應用程式的對照（採購單 po、po-line）；沒有開啟時是 null。</summary>
    public DemoContext? Purchase { get; set; }

    /// <summary>「庫存」應用程式的對照（模組代碼 shipment 等與生產重名，所以另放一份）；沒有開啟時是 null。</summary>
    public DemoContext? Inventory { get; set; }

    /// <summary>「設備保養」積木包的對照（報修 repair、保養紀錄 care、更換零件 part，以及它貢獻在設備主檔上的欄位 equipment/equipment.lastCareDate 之類）；沒有開啟時是 null。</summary>
    public DemoContext? Maintenance { get; set; }

    /// <summary>「品質管理」積木包的對照（品質異常 quality、檢驗 insp-item、inspection、insp-line，含整合欄位 quality.workOrder、quality.order）；沒有開啟時是 null。</summary>
    public DemoContext? Quality { get; set; }

    /// <summary>「設計案」範本的對照（模組代號 design-case、design-drawing）；沒有開啟時是 null。</summary>
    public DemoContext? DesignCase { get; set; }

    /// <summary>「活動報名」範本的對照（模組代號 event、registration）；沒有開啟時是 null。</summary>
    public DemoContext? EventRegistration { get; set; }

    /// <summary>「會計」積木包的對照（科目 account、銀行帳戶 bank、手動傳票 journal、journal-line、銀行收支 bank-entry）；沒有開啟時是 null。</summary>
    public DemoContext? Accounting { get; set; }

    /// <summary>限定名 &lt;模組代號&gt;.&lt;欄位代號&gt; → Field.Key。</summary>
    public string Key(string qualified) => Ids.FieldKeys[qualified];

    /// <summary>選項值 "opt_&lt;id&gt;"。</summary>
    public JsonElement Opt(string module, string code) => JsonSerializer.SerializeToElement(OptValue(module, code));

    /// <summary>多選值：選項值陣列。</summary>
    public JsonElement Opts(string module, params string[] codes) =>
        JsonSerializer.SerializeToElement(codes.Select(c => OptValue(module, c)).ToArray());

    /// <summary>記錄值：鍵換成 Field.Key；值是 JsonElement 時原樣放，其他值序列化。</summary>
    public Dictionary<string, JsonElement?> Values(string module, params (string Code, object? Value)[] items) =>
        items.ToDictionary(i => Key($"{module}.{i.Code}"),
            i => (JsonElement?)(i.Value is JsonElement e ? e : JsonSerializer.SerializeToElement(i.Value)));

    private string OptValue(string module, string code) => $"opt_{Ids.OptionIds[$"{module}.{code}"]}";
}
