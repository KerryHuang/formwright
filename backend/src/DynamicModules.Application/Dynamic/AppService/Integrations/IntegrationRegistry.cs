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
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Json, StoredDeclarations Read)> Parsed = new();

    private static StoredDeclarations Stored(App app)
    {
        if (app.IntegrationsJson is not { Length: > 0 } json) return new([], null);
        if (!Parsed.TryGetValue(app.Id, out var last) || last.Json != json) Parsed[app.Id] = last = (json, IntegrationDeclarations.Read(json));
        return last.Read;
    }

    /// <summary>應用程式的整合宣告；沒有宣告是空清單，有任何一個不可信回 null（要整份才能做的事：下載匯出、改寫）。每次回新的清單，呼叫端可以增減。</summary>
    public static List<AppIntegrationDecl>? Declarations(App app) => Stored(app) is { Damaged: null } read ? [.. read.Decls] : null;

    /// <summary>只要可信的那幾個；不可信的由 <see cref="Damage"/> 逐個回報。</summary>
    public static List<AppIntegrationDecl> Readable(App app) => [.. Stored(app).Decls];

    /// <summary>不可信的那幾個；都可信回 null，整份讀不懂是空清單。</summary>
    public static IReadOnlyList<DamagedDeclaration>? Damaged(App app) => Stored(app).Damaged;

    /// <summary>一個整合的宣告；不完整或沒有這個整合回 null。別的整合壞了不影響它。</summary>
    public static AppIntegrationDecl? Declaration(App app, string code) => Stored(app).Decls.FirstOrDefault(d => d.Code == code);

    /// <summary>宣告的原文裡有沒有這個代號；讀不出來時只能這樣找。</summary>
    public static bool Mentions(App app, string code) => app.IntegrationsJson?.Contains($"\"{code}\"", StringComparison.Ordinal) == true;

    /// <summary>整合的登記；不完整回 null。</summary>
    public static IntegrationItems? Items(AppIntegration row) => IntegrationItems.TryParse(row.ItemsJson);

    public static void Save(App app, IReadOnlyCollection<AppIntegrationDecl> decls) => app.IntegrationsJson = decls.Count == 0 ? null : IntegrationDeclarations.ToJson(decls);

    /// <summary>
    /// 換掉其中幾個整合的宣告（升級）。其他不可信的宣告原文照留，讀起來仍是不可信，不會因為這次改寫變成「沒有宣告」；連代號都沒有的留著也對不到任何整合，拿掉。
    /// </summary>
    public static void Replace(App app, IReadOnlyCollection<AppIntegrationDecl> replaced)
    {
        var stored = Stored(app);
        var next = stored.Decls.Select(d => replaced.FirstOrDefault(x => x.Code == d.Code) ?? d).ToList();
        next.AddRange(replaced.Where(x => next.All(d => d.Code != x.Code)));
        var kept = (stored.Damaged ?? []).Where(d => d.Code is not null && next.All(x => x.Code != d.Code)).ToList();
        if (kept.Count == 0) { Save(app, next); return; }
        var json = System.Text.Json.Nodes.JsonNode.Parse(IntegrationDeclarations.ToJson(next))!.AsArray();
        foreach (var d in kept) json.Add(System.Text.Json.Nodes.JsonNode.Parse(d.Raw.GetRawText()));
        app.IntegrationsJson = json.ToJsonString();
    }

    /// <summary>
    /// 只有宣告不可信、登記還完整（或還沒安裝過）：用新版的宣告換掉就能恢復，升級不擋（#578）。登記也讀不出來時分不出哪些欄位、自動動作是整合的，不行。
    /// </summary>
    public static bool Rebuildable(App owner, AppIntegration row) =>
        Read(owner, row).Decl is null && (!row.Installed || Items(row) is { Unwritten: false });

    public static void Save(AppIntegration row, IntegrationItems items) => row.ItemsJson = items.ToJson();

    /// <summary>
    /// 刪除群組：從每個整合登記的通知群組扣掉它，之後重用同一個 Id 的群組才不會收到通知。客戶改過的標記不加也不拿掉，扣完是空的就是不通知。
    /// 登記讀不出來的不碰，照原樣留給調和回報。呼叫端負責提交。
    /// </summary>
    public static void ForgetGroup(IEnumerable<AppIntegration> rows, long groupId)
    {
        foreach (var row in rows)
        {
            if (Items(row) is not { Unwritten: false } items) continue;
            // 每個清單都要扣，不能找到一個就停
            var removed = items.NotifyEdited.Values.Concat(items.NotifyGroups.Values).Sum(groups => groups.RemoveAll(g => g == groupId));
            if (removed > 0) Save(row, items);
        }
    }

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
