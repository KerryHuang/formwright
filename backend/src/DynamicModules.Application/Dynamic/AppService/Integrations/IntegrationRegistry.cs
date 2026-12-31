using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>一個整合的宣告與登記。不可信的那一份是 null（<see cref="Damage"/> 是原因的訊息鍵），呼叫端只拿得到可信的內容。</summary>
public readonly record struct IntegrationReading(AppIntegrationDecl? Decl, IntegrationItems? Items)
{
    public string? Damage => Decl is null ? MessageText.IntegrationDeclarationUnreadable : Items is null ? MessageText.IntegrationItemsUnreadable : null;
}

/// <summary>
/// 存取整合宣告（<see cref="App.IntegrationsJson"/>）與登記（<see cref="AppIntegration.ItemsJson"/>）的唯一位置（#578）：
/// 程式其他地方不碰這兩個屬性（<c>IntegrationRegistrySourceGuardTests</c> 把關），只能經這裡拿到驗過的內容。
/// <para><see cref="Read"/> 是「可不可信」的唯一判斷：兩份各自完整，而且互相對得起來。守衛、執行、清單、匯出與升級預覽都用它；
/// <see cref="Declarations"/>、<see cref="Items"/> 只驗單獨一份，給手上只有一份、或正在改寫登記（安裝、升級途中兩份本來就對不上）的地方用。</para>
/// </summary>
public static class IntegrationRegistry
{
    /// <summary>每個應用程式最近一次解析的宣告：嚴格驗一份大的宣告要幾毫秒，一次寫入會對每個整合各讀幾次。原文相同才沿用，所以換了內容或換了資料庫都不會讀到舊的。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Json, List<AppIntegrationDecl>? Decls)> Parsed = new();

    /// <summary>應用程式的整合宣告；沒有宣告是空清單，不完整回 null。每次回新的清單，呼叫端可以增減。</summary>
    public static List<AppIntegrationDecl>? Declarations(App app)
    {
        if (app.IntegrationsJson is not { Length: > 0 } json) return IntegrationDeclarations.TryParse(app.IntegrationsJson);
        if (!Parsed.TryGetValue(app.Id, out var last) || last.Json != json) Parsed[app.Id] = last = (json, IntegrationDeclarations.TryParse(json));
        return last.Decls is null ? null : [.. last.Decls];
    }

    /// <summary>一個整合的宣告；不完整或沒有這個整合回 null。</summary>
    public static AppIntegrationDecl? Declaration(App app, string code) => Declarations(app)?.FirstOrDefault(d => d.Code == code);

    /// <summary>整合的登記；不完整回 null。</summary>
    public static IntegrationItems? Items(AppIntegration row) => IntegrationItems.TryParse(row.ItemsJson);

    public static void Save(App app, IReadOnlyCollection<AppIntegrationDecl> decls) => app.IntegrationsJson = decls.Count == 0 ? null : IntegrationDeclarations.ToJson(decls);

    public static void Save(AppIntegration row, IntegrationItems items) => row.ItemsJson = items.ToJson();

    /// <summary>
    /// 讀一個整合並判斷可不可信。除了兩份各自完整，安裝過的還要對得起來：
    /// <list type="bullet">
    /// <item>登記了宣告沒有的東西：宣告少了內容（升級拿掉項目時會同時取消登記，正常不會發生），宣告不可信。</item>
    /// <item>宣告的欄位沒登記，或整合在運作卻有自動動作、檢查、轉換沒登記：登記少了內容，登記不可信。
    /// 沒在運作的不看後三種：夥伴不在時升級，新的項目要等恢復才建。</item>
    /// </list>
    /// </summary>
    public static IntegrationReading Read(App owner, AppIntegration row)
    {
        var (decl, items) = (Declaration(owner, row.Code), Items(row));
        if (!row.Installed) return new(decl, items);
        if (items is { Unwritten: true }) items = null;   // 安裝完成一定寫過登記
        if (decl is null || items is null) return new(decl, items);

        static string NameOf(string module, string code) => $"{module}.{code}";
        var fields = decl.Fields.Select(f => NameOf(f.Module, f.Code)).ToHashSet(StringComparer.Ordinal);
        var known = items.Fields.Select(f => NameOf(f.Module, f.Code)).ToHashSet(StringComparer.Ordinal);
        var (events, checks) = (decl.Events.Select(e => e.Code).ToList(), decl.Checks.Select(c => c.Code).ToList());
        var conversions = (decl.Conversions ?? []).Select(c => c.Code).ToList();
        var declared = known.IsSubsetOf(fields) && !items.Events.Except(events).Any() && !items.Checks.Except(checks).Any()
            && !items.Conversions.Except(conversions).Any() && !items.TraceTotals.Except((decl.TraceTotals ?? []).Select(t => t.Target)).Any();
        var registered = fields.IsSubsetOf(known)
            && (!ShouldBeComplete(row) || !events.Except(items.Events).Any() && !checks.Except(items.Checks).Any() && !conversions.Except(items.Conversions).Any());
        return new(declared ? decl : null, registered ? items : null);
    }

    /// <summary>在運作的整合每個項目都登記過；因登記不可信而受阻的，修好之前仍算（調和把狀態改成受阻，不代表登記變好了）。</summary>
    private static bool ShouldBeComplete(AppIntegration row) =>
        row.Status == IntegrationStatus.Active
        || row.Status == IntegrationStatus.Blocked && row.Reason == MessageText.Get(null, MessageText.IntegrationItemsUnreadable);

    /// <summary>整合的宣告或登記不可信時回原因的訊息鍵，都可信回 null。</summary>
    public static string? Damage(App owner, AppIntegration row) => Read(owner, row).Damage;

    /// <summary>整合不可信而明確拒絕操作時的訊息（409）。</summary>
    public static MessageRef Unreadable(App owner, AppIntegration row) => MessageRef.Of(MessageText.IntegrationUnreadable, owner.NameI18n, row.Code);
}
