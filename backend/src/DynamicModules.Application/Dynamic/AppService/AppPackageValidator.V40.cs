using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 40（s4p3，設計 §12.1）：轉換明細的 limit（K-09）、佔用效果的 locksSource 與 不鎖來源的 claim 的 inUseHint（K-10）。
// 39 以下帶了整份拒絕、40 起的值型別都在 AppJson.Format40Keys 依原始 JSON 檢查；這裡驗效果種類的搭配。
// 格式 40 起整合欄位也可以是彙總（rollup）：檢查只能讀本模組欄位，表頭要數「有填某個整合追溯的明細列」時用它。
public static partial class AppPackageValidator
{
    public const int AllocationSourceFormatVersion = 40;

    private static void Format40Structure(AppPackageData p, List<string> errors)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (At: $"events[{e.Code}]", Event: e))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => (g.Events ?? []).Where(e => e is not null).Select(e => (At: $"integrations[{g.Code}].events[{e.Code}]", Event: e))));
        foreach (var (at, e) in events)
            foreach (var fx in e.Effects.Where(x => x is not null))
            {
                var fat = $"{at}.effects[{fx.Code}]";
                if (fx.LocksSource is not null && fx.Kind is not (EventEffect.ClaimKind or EventEffect.ReleaseKind))
                    errors.Add($"{fat}.locksSource: 只能用在 claim、release 效果");
                if (fx.InUseHint is { } hint)
                {
                    if (fx.Kind != EventEffect.ClaimKind) errors.Add($"{fat}.inUseHint: 只能用在 claim 效果");
                    else if (fx.LocksSource != false) errors.Add($"{fat}.inUseHint: 只能用在 locksSource: false 的 claim 效果");
                    else if (hint.Values.Count == 0 || hint.Values.Values.Any(string.IsNullOrWhiteSpace)) errors.Add($"{fat}.inUseHint: 每個語系都要有文字");
                }
            }
        foreach (var c in p.Conversions.Where(c => c is not null).Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Conversions ?? []).Where(c => c is not null)))
            if (c.Lines is { Limit: { } limit } && !ConversionLines.IsValidLimit(limit))
                errors.Add($"conversions[{c.Code}].lines.limit: 只能是 always 或 onConvert");
    }

    /// <summary>整合欄位的彙總（格式 40）：型別要是 rollup 才能設 config.rollup，40 以下由型別檢查擋下。</summary>
    private static bool IntegrationRollupAllowed(AppIntegrationField f, int formatVersion) =>
        f.Type == FieldType.Rollup && formatVersion >= AllocationSourceFormatVersion;

    /// <summary>
    /// 整合彙總欄位的形狀：sourceField 是積木包內指向擁有者模組的明細參照（限定欄位名）；aggregateField（count 可省略）與 condition 的欄位
    /// 是來源明細模組的欄位，可以是本整合先宣告的欄位（<paramref name="earlier"/>）。解析不到一律報錯（不默默變成數全部）。
    /// 條件和一般模組的彙總同一套寫法與檢查（選項值 opt_&lt;代號&gt;，D-87），再用開啟時的同一段換算走一次：驗證過就換算得了。
    /// </summary>
    private static void IntegrationRollup(string at, AppIntegrationField f, IntegrationOwner owner,
        IEnumerable<AppIntegrationField> earlier, List<string> errors)
    {
        var has = f.Config.ValueKind == System.Text.Json.JsonValueKind.Object && f.Config.TryGetProperty("rollup", out _);
        if (f.Type != FieldType.Rollup)
        {
            if (has) errors.Add($"{at}: 只有彙總欄位能設 config.rollup");
            return;
        }
        if (ConfigObject(f.Config, "rollup") is not { } rollup) { errors.Add($"{at}: 彙總欄位要有 config.rollup 物件"); return; }
        foreach (var inner in rollup.EnumerateObject().Where(x => !RollupKeys.Contains(x.Name)))
            errors.Add($"{at}: config.rollup 不認得 \"{inner.Name}\"");
        var source = ConfigString(rollup, "sourceField");
        var sourceModule = source is null || source.LastIndexOf('.') <= 0 ? null : source[..source.LastIndexOf('.')];
        var fields = owner.Fields;
        if (source is null || sourceModule is null || !owner.HasField(source) || owner.Seen && (fields[source] is not { } sourceField
            || RelationOf(sourceField.Config) != Domain.Entities.Dynamic.ReferenceRelation.Detail
            || ConfigObject(sourceField.Config, "refTarget") is not { } target || ConfigString(target, "key") != f.Module || ConfigString(target, "app") is not null))
        {
            errors.Add($"{at}: config.rollup.sourceField 要是積木包內指向 {f.Module} 的明細參照（<模組>.<欄位>）");
            return;
        }
        var function = ConfigString(rollup, "function");
        if (function is not ("sum" or "count" or "min" or "max")) errors.Add($"{at}: config.rollup.function 只能是 sum、count、min、max");
        var columns = fields.Where(x => x.Key.StartsWith(sourceModule + ".", StringComparison.Ordinal)).ToDictionary(x => x.Key, x => x.Value);
        foreach (var own in earlier.Where(x => x is not null && x.Module == sourceModule && x.Code is not null))
            columns.TryAdd(Qualify(sourceModule, own.Code), new TemplateField(own.Code, own.Type, own.Label, own.Config, []));
        bool Known(string name) => (name.Contains('.') ? name : Qualify(sourceModule, name)) is var full
            && (columns.ContainsKey(full) || !owner.Seen && owner.HasField(full) && full.StartsWith(sourceModule + ".", StringComparison.Ordinal));
        if (ConfigString(rollup, "aggregateField") is { } aggregate) { if (!Known(aggregate)) errors.Add($"{at}: config.rollup.aggregateField {aggregate} 不是 {sourceModule} 的欄位"); }
        else if (function != "count") errors.Add($"{at}: config.rollup 除了 count 都要有 aggregateField");
        if (function == "count" && rollup.TryGetProperty("aggregateField", out _)) errors.Add($"{at}: config.rollup.function 是 count 時不能寫 aggregateField");
        if (rollup.TryGetProperty("condition", out var condition))
        {
            if (condition.ValueKind != System.Text.Json.JsonValueKind.Object) { errors.Add($"{at}: config.rollup.condition 要是條件物件"); return; }
            var qualified = QualifyCondition(condition, sourceModule);
            var problems = new List<string>();
            // 看不到來源明細的欄位型別：只換算一次，確認寫法讀得懂
            if (!owner.Seen)
            {
                AppEffectsCodec.ImportCondition(qualified, new AppReportCodec.Lookups(_ => null, name => Known(name) ? 1 : null, _ => 1, _ => null), problems);
                errors.AddRange(problems.Distinct().Select(x => $"{at}: {x}"));
                return;
            }
            TemplateService.TemplateValidator.ValidateCondition(qualified, columns, "config.rollup.condition 的條件", problems, strict: true);
            if (problems.Count == 0) ParseRollupCondition(qualified, columns, problems);
            errors.AddRange(problems.Distinct().Select(x => $"{at}: {x}"));
        }
    }

    /// <summary>
    /// 換算後交給開啟時用的同一個條件解析器（#565）：運算子、值的形狀、層數與個數上限都以解析器為準，不另寫一份。
    /// 來源明細欄位換成暫時的模組（同 <see cref="TemplateService.TemplateValidator.FormulaResultTypeMismatch"/> 的做法），選項一律換成同一個暫時 Id。
    /// </summary>
    private static void ParseRollupCondition(System.Text.Json.JsonElement qualified, Dictionary<string, TemplateField> columns, List<string> problems)
    {
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        var block = new Domain.Entities.Dynamic.Block();
        foreach (var (name, c) in columns)
        {
            var id = ids[name] = ids.Count + 1L;
            var target = ConfigObject(c.Config, "refTarget");
            var key = target is { } t ? ConfigString(t, "key") : null;
            var app = target is { } a ? ConfigString(a, "app") : null;
            var field = new Domain.Entities.Dynamic.Field
            {
                Id = id, Type = c.Type, Status = c.Active == false ? Domain.Entities.Dynamic.FieldStatus.Inactive : Domain.Entities.Dynamic.FieldStatus.Active,
                Config = new Domain.ValueObjects.FieldConfig
                {
                    ResultType = c.Config.ValueKind == System.Text.Json.JsonValueKind.Object ? ConfigString(c.Config, "resultType") : null,
                    RefTarget = key is null ? null : new Domain.ValueObjects.ReferenceTarget(ConfigString(target!.Value, "kind") ?? "", app is null ? key : $"{app}/{key}")
                }
            };
            field.Options.Add(new Domain.Entities.Dynamic.FieldOption { Id = 1, Sequence = 1 });
            block.Fields.Add(field);
        }
        var converted = AppEffectsCodec.ImportCondition(qualified, new AppReportCodec.Lookups(_ => null,
            name => ids.TryGetValue(name, out var id) ? id : null, _ => 1, name => columns.TryGetValue(name, out var c) ? c.Type : null), problems);
        if (problems.Count > 0) return;
        var parsed = Domain.Conditions.ConditionParser.Parse(converted, new Domain.Entities.Dynamic.Module { Blocks = [block] },
            Domain.FieldTypes.FieldTypeRegistry.CreateDefault(), Domain.Conditions.ConditionUsage.Rule, new HashSet<string>());
        if (parsed.Error is not { } error) return;
        // 解析器訊息裡的「欄位 {Id}」換回限定名
        var names = ids.ToDictionary(x => x.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), x => x.Key);
        problems.Add("config.rollup.condition 的條件不正確：" + System.Text.RegularExpressions.Regex.Replace(error, @"(?<=^欄位 )\d+",
            m => names.GetValueOrDefault(m.Value, m.Value)));
    }
}
