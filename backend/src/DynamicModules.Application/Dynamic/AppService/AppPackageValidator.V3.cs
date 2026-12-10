using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 3 的引用層：workflows、conversions、reports、config.fill 的代號都要在套件內找得到。
// 這裡只做「存在」的檢查（純函式）；欄位型別、群組權限這類要看資料庫的檢查，開啟時由既有的設計器指令負責，失敗整批回滾。
public static partial class AppPackageValidator
{
    private static void V3References(
        AppPackageData p, Dictionary<string, TemplateField> fields, HashSet<string> groupCodes, MasterScope scope, List<string> errors)
    {
        var modules = p.Modules.ToDictionary(m => m.Code, m => m);
        // 「模組代號.選項代號」→ 擁有它的欄位限定名（選項代號在模組內唯一）
        var optionOwner = p.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)
                .SelectMany(f => f.Options.Select(o => (Key: $"{m.Code}.{o.Code}", Owner: Qualify(m.Code, f.Code)))))
            .DistinctBy(x => x.Key).ToDictionary(x => x.Key, x => x.Owner);

        bool Field(string? name, string? inModule = null) =>
            name is not null && fields.ContainsKey(name) && (inModule is null || SplitQualified(name)!.Value.Module == inModule);

        // 轉換目標可以是 requires.masters 的主檔模組（§4.5）：目標上的欄位寫主檔符號，解析交給 MasterScope
        string? MasterModule(string? symbol) =>
            MasterScope.Parse(symbol) is { Tail: null } s && scope.Declares(s.App) ? symbol : null;
        // Error 是主檔符號解析失敗的原因（例如不是基本欄位也不是本套件貢獻的欄位）；一般欄位找不到時是 null，由呼叫端給訊息
        (bool Ok, TemplateField? Def, string? Error) TargetField(string? name, string target)
        {
            if (!target.Contains('/')) return (Field(name, target), name is not null && fields.TryGetValue(name, out var f) ? f : null, null);
            if (MasterScope.Parse(name) is not { Tail: not null } s || $"{s.App}/{s.Module}" != target) return (false, null, null);
            var (def, error) = scope.Field(name!);
            return (error is null, def, error);
        }
        string Why(string? error, string fallback) => error ?? fallback;

        // ---- workflows ----
        var workflowOf = new Dictionary<string, AppWorkflow>();
        for (var i = 0; i < p.Workflows.Count; i++)
        {
            var w = p.Workflows[i];
            var at = $"workflows[{i}]";
            if (w is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (w.Module is null || !modules.TryGetValue(w.Module, out var module)) { errors.Add($"{at}.module: 模組 {w.Module} 不在積木包內"); continue; }
            if (!workflowOf.TryAdd(w.Module, w)) { errors.Add($"{at}: 模組 {w.Module} 已有狀態機"); continue; }
            var status = Qualify(w.Module, w.StatusField);
            if (!Field(status) || fields[status].Type != FieldType.Enum) { errors.Add($"{at}.statusField: {status} 必須是本模組的單選下拉欄位"); continue; }
            var options = fields[status].Options.Select(o => o.Code).ToHashSet();
            if (!options.Contains(w.Initial ?? "")) errors.Add($"{at}.initial: 選項 {w.Initial} 不是 {status} 的選項");
            var states = w.States.Select(s => s?.Option ?? "").ToList();
            foreach (var s in states.Where(s => !options.Contains(s))) errors.Add($"{at}.states: 選項 {s} 不是 {status} 的選項");
            if (states.Distinct().Count() != states.Count) errors.Add($"{at}.states: 狀態重複");
            if (!states.Contains(w.Initial ?? "")) errors.Add($"{at}.initial: 起始狀態必須在 states 內");
            foreach (var t in w.Transitions)
            {
                if (t is null) { errors.Add($"{at}.transitions: 不能有 null"); continue; }
                if (!states.Contains(t.From ?? "") || !states.Contains(t.To ?? "") || t.From == t.To)
                    errors.Add($"{at}.transitions: {t.From} → {t.To} 的兩端必須是 states 內不同的狀態");
                foreach (var g in t.Groups)
                    if (!groupCodes.Contains(g)) errors.Add($"{at}.transitions: 群組 {g} 沒有在 groups 宣告");
            }
            _ = module;
        }

        // ---- conversions ----
        var conversionCodes = new HashSet<string>();
        for (var i = 0; i < p.Conversions.Count; i++)
        {
            var c = p.Conversions[i];
            var at = $"conversions[{i}]";
            if (c is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (!AppId().IsMatch(c.Code ?? "")) errors.Add($"{at}.code: 格式錯誤（小寫英文、數字、連字號，2 到 40 字，英文開頭）");
            else if (!conversionCodes.Add(c.Code!)) errors.Add($"{at}.code: 轉換代碼重複 {c.Code}");
            CheckText(c.Name, $"{at}.name", errors, p.FormatVersion);
            if (!modules.ContainsKey(c.Source ?? "")) { errors.Add($"{at}: 來源或目標模組不在積木包內"); continue; }
            if (MasterModule(c.Target) is { } masterTarget)
            {
                var sp = MasterScope.Parse(masterTarget)!.Value;
                if (scope.ModuleError(sp.App, sp.Module) is { } masterError) { errors.Add($"{at}.target: {masterError}"); continue; }
            }
            else if (!modules.ContainsKey(c.Target ?? "")) { errors.Add($"{at}: 來源或目標模組不在積木包內"); continue; }
            if (c.SourceStates.Count > 0)
            {
                if (!workflowOf.TryGetValue(c.Source!, out var wf)) errors.Add($"{at}.sourceStates: 來源模組 {c.Source} 沒有狀態機");
                else
                {
                    var owner = Qualify(c.Source, wf.StatusField);
                    foreach (var s in c.SourceStates.Where(s => !wf.States.Any(x => x.Option == s)))
                        errors.Add($"{at}.sourceStates: {s} 不是 {c.Source} 狀態機裡的狀態 (欄位 {owner})");
                }
            }
            if (c.Header is null) { errors.Add($"{at}.header: 缺少表頭設定"); continue; }
            var source = TargetField(c.Header.SourceField, c.Target!);
            if (!source.Ok) errors.Add($"{at}.header.sourceField: {Why(source.Error, $"{c.Header.SourceField} 必須是目標模組 {c.Target} 的欄位")}");
            CheckCopies(c.Header.Copy, c.Source, c.Target, $"{at}.header.copy",
                (name, module) => module == c.Target ? TargetField(name, c.Target!).Ok : Field(name, module), errors);
            var setTargets = new HashSet<string>();
            foreach (var set in c.Header.Set ?? [])
            {
                if (set is null) { errors.Add($"{at}.header.set: 不能有 null"); continue; }
                // 和開啟時建立轉換的檢查一致（ConversionValidator）：一個欄位只設一次，不和追溯欄位、複製的目的欄位重疊
                if (!setTargets.Add(set.To ?? "") || set.To == c.Header.SourceField || c.Header.Copy.Any(x => x?.To == set.To))
                    errors.Add($"{at}.header.set: 欄位 {set.To} 重複，或與追溯欄位、複製的目的欄位相同");
                var (ok, def, why) = TargetField(set.To, c.Target!);
                if (!ok) errors.Add($"{at}.header.set: {Why(why, $"欄位 {set.To} 必須是目標模組 {c.Target} 的欄位")}");
                else if (def is not null && def.Type != FieldType.Enum) errors.Add($"{at}.header.set: 固定值只能寫入下拉欄位，{set.To} 不是");
                else if (def is not null && def.Options.All(o => o.Code != set.Option)) errors.Add($"{at}.header.set: {set.Option} 不是 {set.To} 的選項代號");
            }
            if (c.Lines is { } lines)
            {
                if (!modules.ContainsKey(lines.SourceModule ?? "") || !modules.ContainsKey(lines.TargetModule ?? ""))
                    errors.Add($"{at}.lines: 來源或目標明細模組不在積木包內");
                else
                {
                    if (!Field(lines.SourceLineField, lines.TargetModule))
                        errors.Add($"{at}.lines.sourceLineField: {lines.SourceLineField} 必須是目標明細模組 {lines.TargetModule} 的欄位");
                    if (lines.Quantity is null || !Field(lines.Quantity.From, lines.SourceModule) || !Field(lines.Quantity.To, lines.TargetModule))
                        errors.Add($"{at}.lines.quantity: 數量欄位必須分別是來源與目標明細模組的欄位");
                    CheckCopies(lines.Copy, lines.SourceModule, lines.TargetModule, $"{at}.lines.copy", Field, errors);
                    // 子表（格式 22，fix2 N12）：必填鍵缺漏由 V22 回報；這裡驗模組代號與欄位所屬，開啟時才不會解析失敗
                    if (lines.SubLines is { SourceModule: { } ssm, TargetModule: { } stm, Copy: { } subCopy } sub)
                    {
                        if (!modules.ContainsKey(ssm) || !modules.ContainsKey(stm))
                            errors.Add($"{at}.lines.subLines: 來源或目標子表模組不在積木包內");
                        else
                        {
                            CheckCopies(subCopy, ssm, stm, $"{at}.lines.subLines.copy", Field, errors);
                            if (sub.SourceField is { } subTrace && !Field(subTrace, stm))
                                errors.Add($"{at}.lines.subLines.sourceField: {subTrace} 必須是目標子表模組 {stm} 的欄位");
                            if (sub.Quantity is { } subQty && (!Field(subQty.From, ssm) || !Field(subQty.To, stm)))
                                errors.Add($"{at}.lines.subLines.quantity: 數量欄位必須分別是來源與目標子表模組的欄位");
                        }
                    }
                }
            }
        }

        // ---- config.fill ----
        foreach (var m in p.Modules)
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Reference))
            {
                if (ConfigObject(f.Config, "fill") is not { } fill) continue;
                var at = $"{m.Code}.{f.Code}.fill";
                var mode = ConfigString(fill, "mode");
                if (mode is not ("lock" or "default")) errors.Add($"{at}.mode: 必須是 lock 或 default");
                var rtApp = ConfigObject(f.Config, "refTarget") is { } rt0 ? ConfigString(rt0, "app") : null;
                var target = ConfigObject(f.Config, "refTarget") is { } rt && ConfigString(rt, "kind") == "module" ? ConfigString(rt, "key") : null;
                if (rtApp is not null && scope.Declares(rtApp) && target is not null)
                    target = $"{rtApp}/{target}";   // 主檔模組：來源欄位寫主檔符號
                else if (rtApp is not null || target is null || !modules.ContainsKey(target))
                {
                    errors.Add($"{at}: 帶值只能用在指向本積木包模組或 requires.masters 主檔模組的參照欄位");
                    continue;
                }
                if (!fill.TryGetProperty("map", out var map) || map.ValueKind != System.Text.Json.JsonValueKind.Array || map.GetArrayLength() == 0)
                {
                    errors.Add($"{at}.map: 至少要有一組對應");
                    continue;
                }
                foreach (var entry in map.EnumerateArray())
                {
                    var from = ConfigString(entry, "from");
                    var to = ConfigString(entry, "to");
                    var resolved = TargetField(from, target);
                    if (!resolved.Ok) errors.Add($"{at}.map: 來源欄位 {Why(resolved.Error, $"{from} 必須是 {target} 的欄位（<模組代號>.<欄位代號>）")}");
                    if (!Field(Qualify(m.Code, to))) errors.Add($"{at}.map: 目的欄位 {to} 不在 {m.Code}");
                    if (entry.ValueKind == System.Text.Json.JsonValueKind.Object && entry.TryGetProperty("convert", out var convert))
                        FillConvertCheck($"{at}.map[{to}].convert", m, to, convert, fields, errors);
                }
            }

        Format18FieldReferences(p, fields, scope, TargetField, errors);
        Format19FieldReferences(p, fields, scope, TargetField, errors);
        FromUserReferences(p, errors);

        // ---- config.refGuard ----
        foreach (var m in p.Modules)
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => RefGuardsOf(f.Config).Any()))
            foreach (var (guard, suffix) in RefGuardsOf(f.Config))
            {
                var at = $"{m.Code}.{f.Code}.refGuard{suffix}";
                var isBool = RefGuardIsBoolean(guard, at, errors);
                var guardType = isBool ? FieldType.Boolean : FieldType.Enum;
                var target = f.Type == FieldType.Reference && ConfigObject(f.Config, "refTarget") is { } rt && ConfigString(rt, "kind") == "module"
                    ? ConfigString(rt, "key") : null;
                if (target is null) { errors.Add($"{at}: 目標狀態守衛只能用在指向動態模組的參照欄位"); continue; }
                var statusField = ConfigString(guard, "field");
                var split = SplitQualified(statusField);
                var statusType = split is null ? null : modules.GetValueOrDefault(split.Value.Module)?.Blocks.SelectMany(b => b.Fields)
                    .FirstOrDefault(x => x.Code == split.Value.Field)?.Type;
                var externalApp = ConfigString(ConfigObject(f.Config, "refTarget")!.Value, "app");
                if (externalApp is not null && scope.Declares(externalApp))
                {
                    // 主檔模組的守衛：field 寫主檔符號，in 是該欄位的選項代號（主檔定義未知時只檢查前綴）
                    var (guardOk, guardDef, guardWhy) = TargetField(statusField, $"{externalApp}/{target}");
                    if (!guardOk) errors.Add($"{at}.field: {Why(guardWhy, $"必須是 {externalApp}/{target} 的下拉欄位（<主檔 id>/<模組代號>.<欄位代號>）")}");
                    else if (guardDef is not null && guardDef.Type != guardType) errors.Add($"{at}.field: {statusField} 不是{(isBool ? "布林" : "下拉")}欄位");
                    if (isBool) { }
                    else if (!guard.TryGetProperty("in", out var masterIn) || masterIn.ValueKind != System.Text.Json.JsonValueKind.Array || masterIn.GetArrayLength() == 0)
                        errors.Add($"{at}.in: 至少要列一個允許的狀態（選項代號）");
                    else if (guardDef is not null)
                        foreach (var option in masterIn.EnumerateArray())
                            if (option.ValueKind != System.Text.Json.JsonValueKind.String || guardDef.Options.All(o => o.Code != option.GetString()))
                                errors.Add($"{at}.in: 狀態 {option} 不是 {statusField} 的選項代號");
                    continue;
                }
                if (externalApp is not null) { errors.Add($"{at}: 目標狀態守衛只能用在指向本積木包模組或 requires.masters 主檔模組的參照欄位"); continue; }
                if (split is null || split.Value.Module != target || statusType != guardType)
                    errors.Add($"{at}.field: 必須是 {target} 的{(isBool ? "布林" : "下拉")}欄位（<模組代號>.<欄位代號>）");
                if (isBool) continue;
                if (!guard.TryGetProperty("in", out var allowed) || allowed.ValueKind != System.Text.Json.JsonValueKind.Array || allowed.GetArrayLength() == 0)
                    errors.Add($"{at}.in: 至少要列一個允許的狀態（選項代號）");
                else if (split is not null)
                    foreach (var option in allowed.EnumerateArray())
                        if (option.ValueKind != System.Text.Json.JsonValueKind.String || !(optionOwner.TryGetValue($"{split.Value.Module}.{option.GetString()}", out var owner) && owner == statusField))
                            errors.Add($"{at}.in: 狀態 {option} 不是 {target} 的選項代號");
            }

        // ---- reports ----
        var reportCodes = new HashSet<string>();
        var masterErrors = new List<string>();
        var lookups = MasterLookups(scope, masterErrors,
            code => modules.ContainsKey(code) ? code : null,
            name => Field(name) ? 1 : null,
            name => optionOwner.ContainsKey(name) ? 1 : null,
            AppReportCodec.TypesOf(p.Modules));
        for (var i = 0; i < p.Reports.Count; i++)
        {
            var r = p.Reports[i];
            var at = $"reports[{i}]";
            if (r is null) { errors.Add($"{at}: 不能是 null"); continue; }
            if (!Code().IsMatch(r.Code ?? "")) errors.Add($"{at}.code: 格式錯誤");
            else if (!reportCodes.Add(r.Code!)) errors.Add($"{at}.code: 報表代號重複 {r.Code}");
            // 名稱上限和報表 API 一樣（所有格式，名稱多語設計 §8）；格式 10 以前只收字串或只有繁中的物件
            if (r.Name is not null && p.FormatVersion < LocaleCodeFormatVersion && r.Name.Values.Keys.Any(k => k != I18nText.FallbackLocale))
                errors.Add($"{at}.name: formatVersion {LocaleCodeFormatVersion} 才支援多語報表名稱");
            else CheckText(r.Name, $"{at}.name", errors, p.FormatVersion, ReportRules.MaxNameLength);
            foreach (var g in r.ShareWith)
                if (!groupCodes.Contains(g)) errors.Add($"{at}.shareWith: 群組 {g} 沒有在 groups 宣告");
            if (r.Definition is null) { errors.Add($"{at}.definition: 缺少報表定義"); continue; }
            // 量值名稱（格式 11 起）：舊讀取器不認得 label，格式 10 以下帶了整份拒絕；文字規則同報表名稱（要有繁中、100 字）
            for (var j = 0; j < r.Definition.Measures.Count; j++)
            {
                if (r.Definition.Measures[j]?.Label is not { } label) continue;
                var lat = $"{at}.definition.measures[{j}].label";
                if (p.FormatVersion < MeasureLabelFormatVersion) errors.Add($"{lat}: formatVersion {MeasureLabelFormatVersion} 才支援量值名稱");
                else CheckText(label, lat, errors, p.FormatVersion, ReportRules.MaxNameLength);
            }
            if (r.Definition.Subtotals && r.Definition.Groups.Count < 2) errors.Add($"{at}.definition.subtotals: 需要兩個以上的分組");
            if (r.Definition.TopN is { } topN)
            {
                if (r.Definition.Measures.All(m => m?.Id != topN.By)) errors.Add($"{at}.definition.topN.by: 必須是本報表的量值 Id");
                if (topN.Scope is not (ReportTopN.Scopes.All or ReportTopN.Scopes.PerParent)) errors.Add($"{at}.definition.topN.scope: 只能是 all 或 perParent");
                else if (topN.Scope == ReportTopN.Scopes.PerParent && r.Definition.Groups.Count < 2) errors.Add($"{at}.definition.topN.scope: perParent 需要兩個以上的分組");
                if (topN.N < 1) errors.Add($"{at}.definition.topN.n: 必須是正整數");
            }
            var (converted, convertErrors) = AppReportCodec.ToDefinition(r.Definition, lookups);
            foreach (var e in convertErrors) errors.Add($"{at}.definition: {e}");
            // 量值期間與列結構（格式 27，s3b4）：與存檔驗證同一套規則；列數上限取技術範圍的上界（靜態驗證不讀資料庫）。
            // 政策 report.maxStatementLines 的列數檢查在 PackageLimitReader（匯入、開啟、升級預覽共用，升級時既有報表列數沒增加照過）
            if (converted is not null && p.FormatVersion >= ReportWindowLayoutFormatVersion)
                foreach (var e in ReportRules.CheckWindowsAndLayout(converted, DynamicModules.Domain.Policies.PolicyCatalog.ReportMaxStatementLines.Max))
                    errors.Add($"{at}.definition: {e.Resolve("zh-TW")}");
            foreach (var e in masterErrors.Distinct()) errors.Add($"{at}.definition: {e}");
            masterErrors.Clear();
        }
    }

    private static void CheckCopies(
        List<AppCopy> copies, string? sourceModule, string? targetModule, string at, Func<string?, string?, bool> field, List<string> errors)
    {
        foreach (var copy in copies)
        {
            if (copy is null) { errors.Add($"{at}: 不能有 null"); continue; }
            if (!field(copy.From, sourceModule)) errors.Add($"{at}: 來源欄位 {copy.From} 必須是 {sourceModule} 的欄位");
            if (!field(copy.To, targetModule)) errors.Add($"{at}: 目的欄位 {copy.To} 必須是 {targetModule} 的欄位");
        }
    }
}
