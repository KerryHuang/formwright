using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 設計器的保存語意（s2e §4.10「設計器」、T-42）：事件編輯器看不懂的新鍵（效果的 eachWhere、ofRecord，對應的 $row、from.via，定義的 catchUp、amend）由積木包定義，
/// 請求沒帶就保留原值，帶了而且不同就 400（同 §4.3 的保存語意）。避免設計器存一次就把整合事件改壞成 itemConflict。
/// 手動動作與排程的觸發（審查 B3）同樣處理，只有排程時間 at 可改。
/// 既有的佔用與釋放效果（s2g4 C-06，審查 R6，二次複審 F2）另成一把鎖，不分事件來源：身分（代碼）不能改、不能刪，
/// 種類、目標與結構鍵（keyFieldId、keyFrom、amount、altRatio）沒帶保留、帶了不同算改；只有政策 onShort 可改。另加獨立代碼的效果照一般驗證。
/// </summary>
public static class EventPackageKeys
{
    /// <summary>回（保留新鍵後的定義, 被擋時的訊息鍵；null 是沒改到鎖住的東西）。</summary>
    public static (EventDefinition Definition, string? LockedMessageKey) Keep(EventDefinition stored, EventDefinition input)
    {
        var locked = false;
        var allocation = false;
        var effects = input.Effects.Select(fx =>
        {
            if (stored.Effects.FirstOrDefault(x => x.Code == fx.Code) is not { } old) return fx;
            var eachWhere = fx.EachWhere;
            if (eachWhere is null) eachWhere = old.EachWhere;
            else if (!Same(eachWhere, old.EachWhere)) locked = true;
            var ofRecord = fx.OfRecordFieldId;
            if (ofRecord is null) ofRecord = old.OfRecordFieldId;
            else if (ofRecord != old.OfRecordFieldId) locked = true;
            // 既有佔用與釋放的結構（審查 R6）
            if (old.IsAllocationKind && (fx.Kind != old.Kind || fx.TargetModuleKey != old.TargetModuleKey)) allocation = true;
            var keyField = fx.KeyFieldId;
            if (keyField is null) keyField = old.KeyFieldId;
            else if (keyField != old.KeyFieldId) allocation = true;
            var keyFrom = KeepKey(fx.KeyFrom, old.KeyFrom, ref allocation);
            var amount = KeepKey(fx.Amount, old.Amount, ref allocation);
            var altRatio = KeepKey(fx.AltRatio, old.AltRatio, ref allocation);
            // 佔用不鎖來源與提示（s4p3 K-10）：設計器只檢視、保存時保留，帶了不同算改
            var locksSource = fx.LocksSource;
            if (locksSource is null) locksSource = old.LocksSource;
            else if (locksSource != old.LocksSource) allocation = true;
            var inUseHint = KeepKey(fx.InUseHint, old.InUseHint, ref allocation);
            // 新增依鍵比對與命名結果（s2g5 C-08）：結構鍵，由積木包定義
            var match = KeepKey(fx.Match, old.Match, ref locked);
            var asName = KeepKey(fx.As, old.As, ref locked);
            // 明細樣板（s3c K-01）：結構鍵，由積木包定義
            var lines = KeepKey(fx.Lines, old.Lines, ref locked);
            var sets = fx.Set?.Select(s =>
            {
                var prior = old.Set?.FirstOrDefault(x => x.To == s.To);
                if (prior is { Chain: not null } or { Lookup: not null })
                {
                    // 取值鏈與查表（s3c K-02）：設計器只原樣帶回；沒帶來源視為沒帶，換回原值；帶了不同算改
                    if (s.From is null && s.Formula is null && s.Const is null && s.Chain is null && s.Lookup is null) return prior;
                    if (!Same(s, prior)) locked = true;
                    return s;
                }
                if (prior is { From.As: not null } named)
                {
                    // from.as（s2g5 C-08）：設計器不懂，沒帶來源視為沒帶，換回原值
                    if (s.From is null && s.Formula is null && s.Const is null || s.From is { As: null, Row: false, FieldId: 0 }) return named;
                    if (!Same(s, named)) locked = true;
                    return s;
                }
                if (prior is { From.ViaFieldId: { } viaId })
                {
                    // from.via：設計器送回同一個欄位、沒帶 via 視為沒帶，換回原值；帶了不同的 via 或改了欄位算改
                    if (s.From is { ViaFieldId: null } f && f.FieldId == prior.From.FieldId && f.Side == prior.From.Side) return prior;
                    if (s.From?.ViaFieldId != viaId || !Same(s, prior)) locked = true;
                    return s;
                }
                if (prior is not { From: { Row: true } } special) return s;
                // 設計器送回時不懂 $row：from 沒帶 row（欄位 Id 0）視為沒帶，換回原值
                if (s.From is { Row: false, FieldId: 0 } || s.From is null && s.Formula is null && s.Const is null) return special;
                if (!Same(s, special)) locked = true;
                return s;
            }).ToList();
            foreach (var special in old.Set?.Where(x => x.From is { Row: true } or { As: not null } || x.Chain is not null || x.Lookup is not null) ?? [])
                if (fx.Set?.Any(s => s.To == special.To) != true) locked = true;   // 拿掉 $row 的對應也算改
            return fx with { EachWhere = eachWhere, Set = sets, OfRecordFieldId = ofRecord, KeyFieldId = keyField, KeyFrom = keyFrom, Amount = amount, AltRatio = altRatio,
                LocksSource = locksSource, InUseHint = inUseHint, Match = match, As = asName, Lines = lines };
        }).ToList();
        // 既有佔用與釋放效果的身分（複審 R6，二次複審 F2 收窄）：代碼都要還在，改代碼等於刪掉舊的，不能靠換代碼繞過上面的結構鎖；
        // 另加獨立代碼的效果不算改
        if (stored.Effects.Where(x => x.IsAllocationKind).Any(old => input.Effects.All(fx => fx.Code != old.Code))) allocation = true;
        // 補連動（s2e §4.14）同樣由積木包定義：沒帶就保留，帶了而且不同算改
        var catchUp = input.CatchUp;
        if (catchUp is null) catchUp = stored.CatchUp;
        else if (!Same(catchUp, stored.CatchUp)) locked = true;
        // 變更調和（s2f §6.1）同樣由積木包定義：沒帶就保留，帶了而且不同算改
        var amend = input.Amend;
        if (amend is null) amend = stored.Amend;
        else if (!Same(amend, stored.Amend)) locked = true;
        var trigger = KeepTrigger(stored.Trigger, input.Trigger, ref locked);
        var key = allocation ? MessageText.EventAllocationEffectLocked : locked ? MessageText.EventPackageKeysLocked : null;
        return (input with { Trigger = trigger, Effects = effects, CatchUp = catchUp, Amend = amend }, key);
    }

    /// <summary>
    /// 手動動作與排程的觸發（s2g4b 審查 B3）由積木包定義：觸發種類不能改成或改離 action／schedule；from、orderBy 沒帶保留、帶了不同算改，
    /// to、watch 帶了算改；只有排程時間 at 是政策（沒帶保留）。
    /// </summary>
    private static EventTrigger KeepTrigger(EventTrigger stored, EventTrigger input, ref bool locked)
    {
        if (!stored.IsManual && !input.IsManual) return input;
        if (input.On != stored.On) locked = true;
        if (input.FromStates is { } from && !from.Order().SequenceEqual((stored.FromStates ?? []).Order())) locked = true;
        if (input.OrderBy is { } orderBy && !orderBy.SequenceEqual(stored.OrderBy ?? [])) locked = true;
        if (input.ToState != stored.ToState || input.Watch is { Count: > 0 }) locked = true;
        return input with
        {
            FromStates = input.FromStates ?? stored.FromStates, OrderBy = input.OrderBy ?? stored.OrderBy, Watch = stored.Watch,
            At = input.At ?? stored.At
        };
    }

    private static T? KeepKey<T>(T? input, T? stored, ref bool locked) where T : class
    {
        if (input is null) return stored;
        if (!Same(input, stored)) locked = true;
        return input;
    }

    private static bool Same<T>(T a, T b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}
