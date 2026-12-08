using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.DataFeedService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 23（s2ha，tx1a §8.8）：外部資料來源 feeds[]。只收本套件自己的模組（主檔套件與應用程式套件），22 以下帶了整份拒絕（AppJson）。
public static partial class AppPackageValidator
{
    /// <summary>每個套件最多幾個外部資料來源、每個來源最多幾個對應與鍵欄位（技術上限，防止無界陣列）。</summary>
    public const int MaxFeeds = 5, MaxFeedMap = 20, MaxFeedKey = 5;

    /// <summary>來源代號：最多 30 字，寫入記錄時的系統身分（「feed:流水號.代號」）才放得進使用者代碼欄（50 字，技術限制）。</summary>
    private static readonly System.Text.RegularExpressions.Regex FeedCode = new("^[a-z][a-z0-9-]{1,29}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static void FeedStructure(AppPackageData p, List<string> errors)
    {
        if (p.Feeds is not { Count: > 0 } feeds) return;
        if (p.FormatVersion < TaxFormatVersion) { errors.Add($"feeds: formatVersion {TaxFormatVersion} 才支援 feeds"); return; }
        if (p.Manifest.IsTemplate) { errors.Add("feeds: 範本積木包不能帶外部資料來源"); return; }
        if (feeds.Count > MaxFeeds) { errors.Add($"feeds: 最多 {MaxFeeds} 個"); return; }
        var own = p.Modules.Where(m => m is not null).ToDictionary(m => m.Code, StringComparer.Ordinal);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < feeds.Count; i++)
        {
            if (feeds[i] is not { } feed) { errors.Add($"feeds[{i}]: 不能是 null"); continue; }
            var at = $"feeds[{feed.Code ?? i.ToString(System.Globalization.CultureInfo.InvariantCulture)}]";
            if (!FeedCode.IsMatch(feed.Code ?? "")) errors.Add($"{at}.code: 格式錯誤（小寫英文、數字、連字號，2 到 30 字，英文開頭）");
            else if (!codes.Add(feed.Code!)) errors.Add($"{at}.code: 重複");
            if (feed.Provider is null || !DataFeedProviderCatalog.Outputs.TryGetValue(feed.Provider, out var outputs))
            {
                errors.Add($"{at}.provider: 不認得的來源「{feed.Provider}」（可用：{string.Join("、", DataFeedProviderCatalog.Outputs.Keys)}）");
                continue;
            }
            if (feed.Module is null || !own.TryGetValue(feed.Module, out var target))
            {
                errors.Add($"{at}.module: 必須是本積木包自己的模組");
                continue;
            }
            var fields = Fields(target);
            if (fields.Values.Any(f => ConfigString(f.Config, "relation") == "detail")) { errors.Add($"{at}.module: 不能是明細模組"); continue; }
            if (feed.Map.Count is 0 or > MaxFeedMap) errors.Add($"{at}.map: 要有 1 到 {MaxFeedMap} 個欄位");
            var lookupModules = new HashSet<string>(StringComparer.Ordinal);
            var multiplies = new List<(string At, FeedFieldRef Ref)>();
            foreach (var (code, raw) in feed.Map)
            {
                var mat = $"{at}.map.{code}";
                if (!fields.TryGetValue(code, out var field)) { errors.Add($"{mat}: {feed.Module} 沒有這個欄位"); continue; }
                if (field.Type is FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment)
                    errors.Add($"{mat}: 計算、自動編號與附件欄位不能寫入");
                if (FeedMapping.Parse(code, raw) is not { } mapping) { errors.Add($"{mat}: 要寫來源欄位名，或 {{ value?, lookup?, multiply? }}"); continue; }
                if (!outputs.Contains(mapping.Value)) errors.Add($"{mat}: 來源 {feed.Provider} 沒有輸出欄位「{mapping.Value}」");
                if (mapping.Lookup is { } lookupText)
                {
                    var lookup = FeedFieldRef.Parse(lookupText, p.Manifest.Id);
                    if (lookup is null || !own.TryGetValue(lookup.Module, out var lm) || !Fields(lm).ContainsKey(lookup.Field))
                        errors.Add($"{mat}.lookup: 要寫本積木包的「模組.欄位」");
                    else if (field.Type != FieldType.Reference || ConfigObject(field.Config, "refTarget") is not { } rt
                             || ConfigString(rt, "key") != lookup.Module || ConfigString(rt, "app") is not null)
                        errors.Add($"{mat}.lookup: 目標欄位必須是參照 {lookup.Module} 的參照欄位");
                    else lookupModules.Add(lookup.Module);
                }
                else if (field.Type == FieldType.Reference) errors.Add($"{mat}: 參照欄位要用 lookup 依代碼找記錄");
                if (mapping.Multiply is { } multiplyText)
                {
                    if (!IsNumberField(field)) errors.Add($"{mat}.multiply: 目標欄位必須是數字欄位");
                    if (FeedFieldRef.Parse(multiplyText, p.Manifest.Id) is not { } m || !own.TryGetValue(m.Module, out var mm)
                        || !IsNumberField(Fields(mm).GetValueOrDefault(m.Field)))
                        errors.Add($"{mat}.multiply: 要寫本積木包的數字欄位「模組.欄位」");
                    else multiplies.Add(($"{mat}.multiply", m));
                }
            }
            foreach (var (mat, m) in multiplies.Where(x => !lookupModules.Contains(x.Ref.Module)))
                errors.Add($"{mat}: 模組 {m.Module} 要在同一個來源的 lookup 裡用到，才知道乘哪一筆");
            if (feed.Key.Count is 0 or > MaxFeedKey) errors.Add($"{at}.key: 要有 1 到 {MaxFeedKey} 個欄位");
            foreach (var key in feed.Key.Where(k => k is null || !feed.Map.ContainsKey(k)))
                errors.Add($"{at}.key: {key} 必須是 map 裡的欄位");
            if (feed.Key.Distinct(StringComparer.Ordinal).Count() != feed.Key.Count) errors.Add($"{at}.key: 不能重複");
            if (feed.Base is null && DataFeedProviderCatalog.QuoteBases.TryGetValue(feed.Provider, out var quote))
                errors.Add($"{at}.base: 來源 {feed.Provider} 只提供以 {quote} 為本位幣的報價，必須宣告本位幣所在（flagged、value）");
            if (feed.Base is { } b)
            {
                var flagged = b.Flagged is null ? null : FeedFieldRef.Parse(b.Flagged, p.Manifest.Id);
                var value = b.Value is null ? null : FeedFieldRef.Parse(b.Value, p.Manifest.Id);
                if (flagged is null || value is null || flagged.Module != value.Module || !own.TryGetValue(flagged.Module, out var bm)
                    || Fields(bm).GetValueOrDefault(flagged.Field) is not { Type: FieldType.Boolean }
                    || Fields(bm).GetValueOrDefault(value.Field) is not { Type: FieldType.Text })
                    errors.Add($"{at}.base: flagged 要寫本積木包同一模組的布林欄位、value 寫它的文字欄位");
            }
        }

        static Dictionary<string, TemplateField> Fields(TemplateModule m) =>
            m.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null)
                .GroupBy(f => f.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }
}
