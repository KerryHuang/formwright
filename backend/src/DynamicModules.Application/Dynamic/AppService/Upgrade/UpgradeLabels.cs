using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 比對項目裡由好幾個名稱組成的標題（走查 W1、票 #158）：「模組：狀態」「模組.欄位：群組」這類，逐語系組字。
/// </summary>
public static class UpgradeLabels
{
    /// <summary>
    /// 名稱的一段：<see cref="Name"/> 沒有任何文字（或找不到物件）時用 <see cref="Code"/>。
    /// </summary>
    public readonly record struct Part(I18nText? Name, string Code);

    /// <summary>
    /// 任一段名稱有的語系（加上 <paramref name="locale"/> 與繁中）各組一份；某段缺該語系時照那個語系自己的退回鏈（<paramref name="fallbacksFor"/>）退回。
    /// </summary>
    public static I18nText Compose(IReadOnlyList<Part> parts, Func<IReadOnlyList<string>, string, string> join,
        string locale = I18nText.FallbackLocale, Func<string, IReadOnlyList<string>>? fallbacksFor = null)
    {
        var locales = parts.Select(p => p.Name).OfType<I18nText>().SelectMany(t => t.Values.Keys).Append(I18nText.FallbackLocale).Append(locale)
            .Distinct(StringComparer.Ordinal);
        return new I18nText(locales.Select(l => KeyValuePair.Create(l,
            join(parts.Select(p => p.Name?.Resolve(l, fallbacksFor?.Invoke(l)) is { Length: > 0 } text ? text : p.Code).ToList(), l))));
    }

    /// <summary>「前段：後段」，中文用全形冒號。</summary>
    public static string Colon(string head, string tail, string locale) =>
        $"{head}{(locale.StartsWith("zh", StringComparison.Ordinal) ? "：" : ": ")}{tail}";

    /// <summary>
    /// 權限類項目與分錄沒有自己的名稱，用它指向的物件組標題（票 #158）；其他項目回 null。
    /// 名稱先找 <paramref name="packages"/> 排前面的那份（客戶現況），沒有才往後找（新版套件），都沒有用代號。
    /// </summary>
    /// <param name="masterModules">貢獻的模組（主檔/模組）→ 主檔模組現在的名稱；套件本身不帶主檔模組的名稱。</param>
    /// <param name="groups">群組 id → 名稱（負數是這次將新建的）。</param>
    public static Func<UpgradeItem, I18nText?> ForUnnamed(IReadOnlyList<AppPackageData> packages,
        IReadOnlyDictionary<string, I18nText> masterModules, IReadOnlyDictionary<long, I18nText> groups,
        string locale, Func<string, IReadOnlyList<string>> fallbacksFor)
    {
        var modules = new Dictionary<string, I18nText>(masterModules, StringComparer.Ordinal);
        var fields = new Dictionary<string, I18nText>(StringComparer.Ordinal);
        var options = new Dictionary<string, I18nText>(StringComparer.Ordinal);
        foreach (var p in packages)
        {
            foreach (var m in p.Modules) modules.TryAdd(m.Code, m.Name);
            var owned = p.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (Module: m.Code, Field: f)))
                .Concat(p.Contributions.SelectMany(c => c.Fields.Select(f => (Module: $"{c.Master}/{c.Module}", Field: f))));
            foreach (var (module, f) in owned)
            {
                fields.TryAdd($"{module}.{f.Code}", f.Label);
                foreach (var o in f.Options) options.TryAdd($"{module}.{o.Code}", o.Label);
            }
        }

        return item =>
        {
            if (item.Module is not { } module) return null;
            var target = item.Id[(item.Id.IndexOf(':') + 1)..];
            var moduleName = new Part(modules.GetValueOrDefault(module), module);
            Part Group() => new(groups.GetValueOrDefault(item.GroupId!.Value), item.GroupId!.Value.ToString());
            I18nText Of(Func<IReadOnlyList<string>, string, string> join, params Part[] parts) => Compose(parts, join, locale, fallbacksFor);
            switch (item.Section)
            {
                case "permissions":
                    return Of((t, l) => Colon(t[0], t[1], l), moduleName, Group());
                case "fieldAccess":
                    // 識別是 fieldAccess:模組.欄位:群組
                    var field = target[..target.LastIndexOf(':')];
                    return Of((t, l) => Colon($"{t[0]}.{t[1]}", t[2], l),
                        moduleName, new Part(fields.GetValueOrDefault(field), field[(field.LastIndexOf('.') + 1)..]), Group());
                case "optionScopes":
                    return Of((t, l) => Colon(t[0], t[1], l),
                        moduleName, new Part(options.GetValueOrDefault(target), target[(target.LastIndexOf('.') + 1)..]));
                case "ledgers":
                    return Of((t, _) => t[0], moduleName);
                default:
                    return null;
            }
        };
    }
}
