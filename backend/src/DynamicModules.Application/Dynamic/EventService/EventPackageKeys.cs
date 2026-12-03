using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 設計器的保存語意（s2e §4.10「設計器」、T-42）：事件編輯器看不懂的新鍵（效果的 eachWhere、對應的 $row）由積木包定義，
/// 請求沒帶就保留原值，帶了而且不同就 400（同 §4.3 的保存語意）。避免設計器存一次就把整合事件改壞成 itemConflict。
/// </summary>
public static class EventPackageKeys
{
    public const string LockedMessage = "逐列條件、$row 這類設定由積木包定義，不能在設計器修改";

    /// <summary>回（保留新鍵後的定義, 是否改到新鍵）。</summary>
    public static (EventDefinition Definition, bool Locked) Keep(EventDefinition stored, EventDefinition input)
    {
        var locked = false;
        var effects = input.Effects.Select(fx =>
        {
            if (stored.Effects.FirstOrDefault(x => x.Code == fx.Code) is not { } old) return fx;
            var eachWhere = fx.EachWhere;
            if (eachWhere is null) eachWhere = old.EachWhere;
            else if (!Same(eachWhere, old.EachWhere)) locked = true;
            var sets = fx.Set?.Select(s =>
            {
                if (old.Set?.FirstOrDefault(x => x.To == s.To) is not { From: { Row: true } } special) return s;
                // 設計器送回時不懂 $row：from 沒帶 row（欄位 Id 0）視為沒帶，換回原值
                if (s.From is { Row: false, FieldId: 0 } || s.From is null && s.Formula is null && s.Const is null) return special;
                if (!Same(s, special)) locked = true;
                return s;
            }).ToList();
            foreach (var special in old.Set?.Where(x => x.From is { Row: true }) ?? [])
                if (fx.Set?.Any(s => s.To == special.To) != true) locked = true;   // 拿掉 $row 的對應也算改
            return fx with { EachWhere = eachWhere, Set = sets };
        }).ToList();
        return (input with { Effects = effects }, locked);
    }

    private static bool Same<T>(T a, T b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}
