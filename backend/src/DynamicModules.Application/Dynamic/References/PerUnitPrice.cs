using System.Globalization;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 每單位價格（Config.PerUnitOfFieldId，s2g1 C-03）。比例欄位 R 是查表取值且有基準欄位；基準欄位 S 是使用者的選擇欄位，
/// R 的查表條件引用的其他本模組欄位是依據欄位。在 <see cref="LookupFill"/> 之後呼叫（R 的新值已寫進 input）。
/// </summary>
public class PerUnitPrice(LookupReader reader)
{
    private const int DefaultScale = 2;

    /// <summary>需要知道帶值鏈預設結果的選擇欄位。</summary>
    public static IReadOnlySet<long> Selectors(Module module) =>
        Prices(module).Select(p => p.Ratio.Config.Lookup!.Baseline!.OnFieldId!.Value).ToHashSet();

    /// <param name="manual">畫面上使用者手改過的欄位鍵：值就算和保存值相同也算手改。</param>
    /// <param name="filledThisRequest">這次由參照帶值寫入的欄位鍵。</param>
    /// <param name="keepAsIs">系統照原值寫入（轉換、事件、挑選鏡像）的欄位鍵。</param>
    /// <param name="chainDefaults">帶值鏈這次替選擇欄位求出的預設值（欄位已有輸入也算）。</param>
    public async Task<IReadOnlySet<string>> ApplyAsync(
        Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous,
        IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlySet<string> filledThisRequest,
        IReadOnlyDictionary<string, JsonElement?> chainDefaults, Func<Field, bool> userCanWrite, CancellationToken ct, IReadOnlySet<string>? keepAsIs = null,
        IReadOnlySet<string>? manual = null)
    {
        var written = new HashSet<string>();
        foreach (var (price, ratio) in Prices(module))
        {
            if (keepAsIs?.Contains(price.Key) == true) continue;   // 轉換、事件、沖銷寫入的單價照原值
            var lookup = ratio.Config.Lookup!;
            var selector = LookupReader.KeyOfField(lookup.Baseline!.OnFieldId!.Value);
            var row = previous is null ? new Dictionary<string, JsonElement?>() : new Dictionary<string, JsonElement?>(previous);
            foreach (var (key, value) in input) row[key] = value;

            var filled = filledThisRequest.Contains(price.Key);
            // 使用者同一個請求手改了價格：不動
            if (!filled && userCanWrite(price) && LookupMatch.KeyOf(input.GetValueOrDefault(price.Key)) is { } typed
                && (manual?.Contains(price.Key) == true || typed != LookupMatch.KeyOf(previous?.GetValueOrDefault(price.Key))))
                continue;
            if (Number(row.GetValueOrDefault(ratio.Key)) is not { } newRatio) continue;

            var basisChanged = previous is not null && lookup.Match.Where(m => m is { EqFieldId: not null, EqParent: false })
                .Select(m => LookupReader.KeyOfField(m.EqFieldId!.Value)).Where(k => k != selector)
                .Any(k => LookupMatch.KeyOf(row.GetValueOrDefault(k)) != LookupMatch.KeyOf(previous.GetValueOrDefault(k)));

            if (previous is not null && !basisChanged)
            {
                // 規則 1：既有列換了選擇欄位，舊單價依新舊比例換算
                if (Number(previous.GetValueOrDefault(ratio.Key)) is not { } oldRatio || oldRatio == newRatio
                    || Number(previous.GetValueOrDefault(price.Key)) is not { } oldPrice) continue;
                Set(price, oldPrice * newRatio / oldRatio);
            }
            else
            {
                // 規則 2：帶入的單價是預設單位的價格，列選的不是預設單位就換算
                if (!filled || Number(input.GetValueOrDefault(price.Key)) is not { } brought
                    || chainDefaults.GetValueOrDefault(selector) is not { } fallback || LookupMatch.KeyOf(fallback) is null) continue;
                var asDefault = new Dictionary<string, JsonElement?>(row) { [selector] = fallback };
                if (Number(await reader.ValueAsync(module, ratio, lookup, asDefault, header, selfId, ct)) is not { } defaultRatio
                    || defaultRatio == newRatio) continue;
                Set(price, brought * newRatio / defaultRatio);
            }
        }
        return written;

        void Set(Field price, decimal value)
        {
            input[price.Key] = JsonSerializer.SerializeToElement(
                Math.Round(value, price.Config.Scale ?? DefaultScale, MidpointRounding.AwayFromZero));
            written.Add(price.Key);
        }
    }

    private static IEnumerable<(Field Price, Field Ratio)> Prices(Module module)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        foreach (var price in fields.Where(f => f.Config.PerUnitOfFieldId is not null))
            if (fields.FirstOrDefault(f => f.Id == price.Config.PerUnitOfFieldId) is { Config.Lookup: { ValueFieldId: not null, Baseline.OnFieldId: not null } } ratio)
                yield return (price, ratio);
    }

    /// <summary>空白或 0 回 null（換算不套用）。</summary>
    private static decimal? Number(JsonElement? v) =>
        LookupMatch.KeyOf(v) is { } text && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d != 0 ? d : null;
}
