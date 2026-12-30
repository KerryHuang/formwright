using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 整合欄位：安裝段、config 的符號解析與一致性比對。
public partial class IntegrationReconciler
{
    // ---- 欄位 ----
    private async Task<string?> EnsureFieldsAsync(
        AppIntegrationDecl decl, IntegrationItems old, IntegrationWorld world, IntegrationItems created, bool allowCreate, CancellationToken ct)
    {
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            var problems = new List<string>();
            var config = ConfigOf(f, world, problems);
            if (config is null) return UnboundField(f, problems);
            var existing = old.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code);
            if (existing is not null && world.Fields.TryGetValue(existing.FieldId, out var field))
            {
                if (field.Status != FieldStatus.Active) return Why(MessageText.IntegrationFieldDisabled, name);
                if (FieldConflicts(field, f, config))
                    return Why(MessageText.IntegrationFieldChanged, name);
                created.Fields.Add(existing);
                world.FieldIds[name] = existing.FieldId;
                world.FieldTypes[name] = f.Type;
                continue;
            }
            if (!allowCreate) return Why(MessageText.IntegrationFieldMissingRetry, name);
            if (!world.OwnerBlocks.TryGetValue($"{f.Module}.{f.Block}", out var blockId)) return $"unbound: 區塊 {f.Module}.{f.Block} 解析不到";
            var added = await sender.Send(new AddFieldRequest(world.ModuleKeys[f.Module], blockId, f.Type, f.Label, config), ct);
            if (!added.IsSuccess) return $"欄位 {name}：{Describe(added)}";
            var id = ((FieldResponse)added.Data!).Id;
            created.Fields.Add(new IntegrationFieldItem(f.Module, f.Code, id));
            world.FieldIds[name] = id;
            world.FieldTypes[name] = f.Type;
        }
        return null;
    }

    // ---- 一致性比對（EnsureAsync 與升級預覽共用，套件更新設計 §9.6.2 整合、Q24）----

    private static bool FieldConflicts(Field field, AppIntegrationField f, FieldConfig config) =>
        field.Type != f.Type || JsonSerializer.Serialize(field.Config.RefTarget) != JsonSerializer.Serialize(config.RefTarget);

    private static string? ConfigString(AppIntegrationField f, string name) =>
        f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("refTarget", out var t) && t.ValueKind == JsonValueKind.Object
            && t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>欄位設定解析不到的原因：彙總指出是哪個欄位或選項，其餘是夥伴模組。</summary>
    private static string UnboundField(AppIntegrationField f, List<string> problems) => problems.Count > 0
        ? $"unbound: 欄位 {f.Module}.{f.Code} 的彙總：{string.Join("；", problems.Distinct())}"
        : $"unbound: 欄位 {f.Module}.{f.Code} 的夥伴模組 {ConfigString(f, "app")}/{ConfigString(f, "key")} 解析不到";

    /// <summary>整合欄位的 config：refTarget.app 換成夥伴模組的實際鍵。解析不到回 null；彙總解析不到的欄位或選項寫進 <paramref name="problems"/>。</summary>
    private static FieldConfig? ConfigOf(AppIntegrationField f, IntegrationWorld world, List<string>? problems = null)
    {
        var node = f.Config.ValueKind == JsonValueKind.Object ? JsonNode.Parse(f.Config.GetRawText()) as JsonObject ?? new JsonObject() : new JsonObject();
        if (node["refTarget"] is JsonObject target && target["app"]?.GetValue<string>() is { } app)
        {
            target.Remove("app");
            var lineModule = $"{app}/{target["key"]?.GetValue<string>()}";
            if (!world.ModuleKeys.TryGetValue(lineModule, out var key)) return null;
            target["key"] = key;
            if ((node["linePick"] is not null || node["derive"] is not null) && !LinePickSymbols(node, lineModule, f.Module, world)) return null;
        }
        // 目標狀態守衛（s2g3）：夥伴欄位與選項代號換成 Id。任一解析不到回 null（整合 unbound），不能丟掉解析不到的選項放寬守衛
        if (node["refGuard"] is JsonObject or JsonArray)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            // 非物件的條件不能靜默丟掉（守衛會變寬鬆）：整合 unbound
            if (node["refGuard"] is JsonArray raw && raw.Any(x => x is not JsonObject)) return null;
            var conditions = node["refGuard"] is JsonArray list ? list.OfType<JsonObject>().ToList() : [(JsonObject)node["refGuard"]!];
            var converted = new JsonArray();
            foreach (var refGuard in conditions)
            {
                if (Str(refGuard["field"]) is not { } symbol || !world.FieldIds.TryGetValue(symbol, out var guardId)) return null;
                if (refGuard.ContainsKey("eq"))
                {
                    // 布林條件（tx1a §8.9）：沒有選項，只有要等於的值
                    if (refGuard["eq"] is not JsonValue eq || !eq.TryGetValue<bool>(out var wanted)) return null;
                    converted.Add(new JsonObject { ["fieldId"] = guardId, ["optionIds"] = new JsonArray(), ["eq"] = wanted });
                    continue;
                }
                var module = symbol[..symbol.LastIndexOf('.')];
                var options = new JsonArray();
                foreach (var code in refGuard["in"] as JsonArray ?? [])
                {
                    if (Str(code) is not { } c || !world.OptionIds.TryGetValue($"{module}.{c}", out var optionId)) return null;
                    options.Add(optionId);
                }
                if (options.Count == 0) return null;
                converted.Add(new JsonObject { ["fieldId"] = guardId, ["optionIds"] = options });
            }
            if (converted.Count == 0) return null;
            // 單一一般條件仍寫成物件（和舊格式一致），其餘寫陣列；FieldConfig 兩種都讀
            node["refGuard"] = node["refGuard"] is JsonObject && converted.Count == 1 && converted[0]!["eq"] is null ? converted[0]!.DeepClone() : converted;
        }
        // 隨追溯推得（s2g2）：trace、field 是擁有者的欄位（含同一個整合先宣告的），換成 Id；解析不到回 null（整合 unbound）
        if (node["derivedFrom"] is JsonObject derivedFrom)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (Str(derivedFrom["trace"]) is not { } trace || !world.FieldIds.TryGetValue(trace, out var traceId)
                || Str(derivedFrom["field"]) is not { } field || !world.FieldIds.TryGetValue(field, out var fieldId)) return null;
            node["derivedFrom"] = new JsonObject { ["traceFieldId"] = traceId, ["fieldId"] = fieldId };
        }
        // 帶值鏈（s2g5 T-G50）：ref 是擁有者同模組的參照欄位，field 是擁有者、夥伴或主檔符號，換成 Id；任一層解析不到回 null（整合 unbound，不默默拿掉一層）
        if (node["defaultChain"] is JsonArray chain)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var converted = new JsonArray();
            foreach (var link in chain)
            {
                var createOnly = link?["onCreateOnly"] is JsonValue co && co.TryGetValue<bool>(out var once) && once;
                if (link?["flagged"] is not null)
                {
                    // 目標模組的布林欄位（tx1a §8.3）：符號換成 Id，解析不到整合 unbound
                    if (Str(link["flagged"]) is not { } flaggedSymbol || !world.FieldIds.TryGetValue(flaggedSymbol, out var flaggedId)) return null;
                    converted.Add(new JsonObject { ["refFieldId"] = 0, ["parent"] = false, ["fieldId"] = 0, ["flaggedFieldId"] = flaggedId, ["onCreateOnly"] = createOnly });
                    continue;
                }
                if (Str(link?["ref"]) is not { } r || !world.FieldIds.TryGetValue($"{f.Module}.{r}", out var refId)
                    || Str(link?["field"]) is not { } source || !world.FieldIds.TryGetValue(source, out var sourceId)) return null;
                converted.Add(new JsonObject
                {
                    ["refFieldId"] = refId, ["parent"] = false, ["fieldId"] = sourceId,
                    ["asSystem"] = link?["asSystem"] is JsonValue a && a.TryGetValue<bool>(out var system) && system,
                    ["onCreateOnly"] = createOnly
                });
            }
            node["defaultChain"] = converted;
        }
        // 公式（s2g4 D-50）：同模組欄位代號換成 Id（含同一個整合先宣告的欄位）；解析不到回 null（整合 unbound）
        if (node["formula"] is JsonValue formulaNode && formulaNode.TryGetValue<string>(out var formula))
        {
            var unresolved = false;
            node["formula"] = Domain.Formulas.FormulaReferences.Replace(formula, code =>
            {
                if (world.FieldIds.TryGetValue($"{f.Module}.{code}", out var id)) return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                unresolved = true;
                return null;
            });
            if (unresolved) return null;
        }
        // 彙總（格式 40，s4p3）：來源明細參照、加總欄位與條件欄位換成 Id（含同一個整合先宣告的欄位）；解析不到回 null（整合 unbound，不默默數全部）
        if (node["rollup"] is JsonObject rollup)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            FieldConfig? Missing(string? what) { problems?.Add($"來源明細沒有欄位 {what}"); return null; }
            if (Str(rollup["sourceField"]) is not { } source || source.LastIndexOf('.') <= 0 || !world.FieldIds.TryGetValue(source, out var sourceId))
                return Missing(Str(rollup["sourceField"]));
            var sourceModule = source[..source.LastIndexOf('.')];
            var converted = new JsonObject { ["sourceFieldId"] = sourceId, ["function"] = rollup["function"]?.DeepClone() };
            if (Str(rollup["aggregateField"]) is { } aggregate)
            {
                if (!world.FieldIds.TryGetValue(aggregate.Contains('.') ? aggregate : $"{sourceModule}.{aggregate}", out var aggregateId)) return Missing(aggregate);
                converted["aggregateFieldId"] = aggregateId;
            }
            if (rollup["condition"] is { } condition)
            {
                // 選項值 opt_<代號>、fieldRef 與巢狀群組：和整合事件、檢查的條件同一段換算（D-87）
                var errors = new List<string>();
                var imported = AppEffectsCodec.ImportCondition(
                    TemplateGraph.QualifyCondition(JsonSerializer.SerializeToElement(condition), sourceModule), world.Lookups([]), errors);
                if (errors.Count > 0) { problems?.AddRange(errors.Select(e => e.StartsWith("條件", StringComparison.Ordinal) ? e : $"條件{e}")); return null; }
                converted["condition"] = JsonNode.Parse(imported.GetRawText());
            }
            node["rollup"] = converted;
        }
        return node.Deserialize<FieldConfig>(TemplateJson.Options);
    }

    /// <summary>
    /// 可手選追溯（s2e §4.3）的符號換成 Id：headerGuard 的夥伴欄位與選項、where（同轉換明細條件，可用主檔符號）、pickerFields（追溯列模組的欄位代號）、
    /// derive 的 from（夥伴欄位）與 to（擁有者欄位，含同一個整合先宣告的欄位）。任一符號解析不到回 false（整合 unbound，不默默放寬）。
    /// </summary>
    private static bool LinePickSymbols(JsonObject node, string lineModule, string ownerModule, IntegrationWorld world)
    {
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool Field(string? symbol, out long id) { id = 0; return symbol is not null && world.FieldIds.TryGetValue(symbol, out id); }
        static string ModuleOf(string symbol) => symbol[..symbol.LastIndexOf('.')];
        bool Options(JsonNode? codes, string symbol, out JsonArray ids)
        {
            ids = new JsonArray();
            foreach (var code in codes as JsonArray ?? [])
            {
                if (Str(code) is not { } c || !world.OptionIds.TryGetValue($"{ModuleOf(symbol)}.{c}", out var id)) return false;
                ids.Add(id);
            }
            return ids.Count > 0;
        }

        if (node["linePick"] is JsonObject pick)
        {
            var converted = new JsonObject();
            if (pick["headerGuard"] is JsonObject guard)
            {
                if (!Field(Str(guard["field"]), out var gid) || !Options(guard["in"], Str(guard["field"])!, out var gopts)) return false;
                converted["headerGuard"] = new JsonObject { ["fieldId"] = gid, ["optionIds"] = gopts };
            }
            if (pick["where"] is JsonObject where)
            {
                long? via = null;
                if (Str(where["via"]) is { } viaSymbol) { if (!Field(viaSymbol, out var vid)) return false; via = vid; }
                if (!Field(Str(where["field"]), out var wid)) return false;
                // 數字條件（ac2r R-01）：沒有選項；比較對象解析不到同樣整組 unbound
                if (where.ContainsKey("op"))
                {
                    var condition = new JsonObject { ["viaFieldId"] = via, ["fieldId"] = wid, ["optionIds"] = new JsonArray(), ["op"] = Str(where["op"]) ?? "" };
                    if (where["value"] is JsonValue number) condition["value"] = number.DeepClone();
                    if (where.ContainsKey("compareTo"))
                    {
                        if (!Field(Str((where["compareTo"] as JsonObject)?["field"]), out var compareId)) return false;
                        condition["compareFieldId"] = compareId;
                    }
                    converted["where"] = condition;
                }
                else
                {
                    if (!Options(where["in"], Str(where["field"])!, out var wopts)) return false;
                    converted["where"] = new JsonObject { ["viaFieldId"] = via, ["fieldId"] = wid, ["optionIds"] = wopts };
                }
            }
            if (pick["pickerFields"] is JsonArray pickers)
            {
                var ids = new JsonArray();
                foreach (var code in pickers)
                {
                    if (!Field(Str(code) is { } c ? $"{lineModule}.{c}" : null, out var pid)) return false;
                    ids.Add(pid);
                }
                converted["pickerFieldIds"] = ids;
            }
            // 格式 34（s3c4）：K-07 多選、挑選條件（field 夥伴符號、eq 擁有者欄位）、選入預設值（from 夥伴符號、to 擁有者欄位）
            if (pick["multiple"] is JsonValue multiple && multiple.TryGetValue<bool>(out var many) && many) converted["multiple"] = true;
            if (pick["remainingOnly"] is JsonValue remaining && remaining.TryGetValue<bool>(out var only) && only) converted["remainingOnly"] = true;
            if (pick["match"] is JsonArray match)
            {
                var items = new JsonArray();
                foreach (var m in match)
                {
                    if (!Field(Str(m?["field"]), out var mid) || !Field(Str(m?["eq"]), out var eqId)) return false;
                    items.Add(new JsonObject { ["fieldId"] = mid, ["eqFieldId"] = eqId });
                }
                converted["match"] = items;
            }
            if (pick["defaults"] is JsonArray defaults)
            {
                var items = new JsonArray();
                foreach (var m in defaults)
                {
                    if (!Field(Str(m?["from"]), out var from) || Str(m?["to"]) is not { } to || !to.StartsWith(ownerModule + ".", StringComparison.Ordinal)
                        || !Field(to, out var toId)) return false;
                    items.Add(new JsonObject { ["from"] = from, ["to"] = toId });
                }
                converted["defaults"] = items;
            }
            node["linePick"] = converted;
        }
        if (node["derive"] is JsonArray derive)
        {
            var maps = new JsonArray();
            foreach (var map in derive)
            {
                if (!Field(Str(map?["from"]), out var from) || Str(map?["to"]) is not { } to || !to.StartsWith(ownerModule + ".", StringComparison.Ordinal)
                    || !Field(to, out var toId)) return false;
                maps.Add(new JsonObject { ["from"] = from, ["to"] = toId });
            }
            node["derive"] = maps;
        }
        return true;
    }
}
