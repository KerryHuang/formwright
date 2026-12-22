using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Commands.InstantiateTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Design;

// mcp3c 整份定義（mcp3 設計 §7.2、§7.3）：AI 送範本格式 2 的 modules，伺服器補範本代號與名稱（T-04），
// 驗證（McpDefinitionCheck）與建立（TemplateInstantiator）都重用「從範本建立」的既有路徑，不另寫一套。

/// <summary>
/// 整份定義的參數：<c>definition</c> 只收 <c>{ "modules": [...] }</c>。形狀與 MCP 專屬收緊（§7.3 (1)）在這裡判斷，錯了是 invalid_arguments：
/// 未知屬性（AI 多送的鍵不靜默丟掉）、帶非空 <c>permissions</c>、欄位 <c>excludeFromAi: true</c>、<c>extensible</c>（只有共用主檔套件能設，範本會略過）、
/// 欄位設定的未知頂層鍵。預覽與建立同一份解析。
/// </summary>
public static class McpDefinitionArgs
{
    public const string Definition = "definition", Modules = "modules";

    /// <summary>伺服器補的範本代號與名稱（T-04；技術限制，寫死）。名稱只在驗證時用，不寫進任何資料。</summary>
    public const string PackageKey = "mcp-definition";
    private const string PackageNameZh = "AI 定義";

    /// <summary>
    /// 範本讀取設定加兩點：未知屬性拒收；多語文字可以是字串（存成繁中，同其他設計工具的標籤）。
    /// 範本本身讀取不拒絕未知屬性（給舊版程式讀新範本用），AI 的輸入沒有這層考量。
    /// </summary>
    private static readonly JsonSerializerOptions Options = new(TemplateJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new I18nTextOrStringJsonConverter() },
    };

    /// <summary>
    /// 欄位設定可用的頂層鍵：<see cref="FieldConfig"/> 的屬性，但三個欄位 id 改用範本的代號寫法（<c>parentDefaultField</c>、<c>toleranceField</c>、
    /// <c>perUnitOf</c>，套用時才換成新欄位的 id）。直接寫 id 會指到資料庫裡既有的欄位，範本格式不收。
    /// </summary>
    private static readonly HashSet<string> ConfigKeys = BuildConfigKeys();

    private static HashSet<string> BuildConfigKeys()
    {
        var keys = TemplateJson.Options.GetTypeInfo(typeof(FieldConfig)).Properties.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        keys.ExceptWith(["parentDefaultFieldId", "toleranceFieldId", "perUnitOfFieldId"]);
        keys.UnionWith(["parentDefaultField", "toleranceField", "perUnitOf"]);
        return keys;
    }

    public static TemplatePackage? Parse(McpArgs a)
    {
        if (a.Object(Definition) is not { } definition)
        {
            if (!a.Errors.ContainsKey(Definition)) a.Fail(Definition);
            return null;
        }
        foreach (var p in definition.EnumerateObject())
            if (p.Name != Modules) a.Fail($"{Definition}.{p.Name}");
        if (!definition.TryGetProperty(Modules, out var raw) || raw.ValueKind != JsonValueKind.Array)
        {
            a.Fail($"{Definition}.{Modules}");
            return null;
        }
        List<TemplateModule>? modules;
        try
        {
            modules = raw.Deserialize<List<TemplateModule>>(Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            modules = null;
        }
        if (modules is null)
        {
            a.Fail($"{Definition}.{Modules}");
            return null;
        }
        for (var i = 0; i < modules.Count; i++)
        {
            if (modules[i] is not { } m) continue; // null 項目由 TemplateValidator 報
            if (m.Permissions.Count > 0) a.Fail($"{Modules}[{i}].permissions", McpMessages.DefinitionPermissionsNotAllowed);
            if (m.Extensible is not null) a.Fail($"{Modules}[{i}].extensible");
            for (var j = 0; j < m.Blocks.Count; j++)
            {
                if (m.Blocks[j] is not { } b) continue;
                for (var k = 0; k < b.Fields.Count; k++)
                {
                    if (b.Fields[k] is not { } f) continue;
                    var at = $"{Modules}[{i}].blocks[{j}].fields[{k}]";
                    if (f.ExcludeFromAi == true) a.Fail($"{at}.excludeFromAi", McpMessages.DefinitionAiExclusionNotAllowed);
                    if (f.Config.ValueKind != JsonValueKind.Object) continue;
                    var unknown = false;
                    foreach (var p in f.Config.EnumerateObject().Where(p => !ConfigKeys.Contains(p.Name)))
                    {
                        a.Fail($"{at}.config.{p.Name}");
                        unknown = true;
                    }
                    if (!unknown) CheckConfigTypes(a, $"{at}.config", f.Config);
                }
            }
            for (var j = 0; j < m.Rules.Count; j++)
                if (m.Rules[j] is { Condition.ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } rule)
                    CheckCondition(a, $"{Modules}[{i}].rules[{j}].condition", rule.Condition);
            for (var j = 0; j < m.Views.Count; j++)
                if (m.Views[j] is { Filter: { ValueKind: not JsonValueKind.Null } filter })
                    CheckCondition(a, $"{Modules}[{i}].views[{j}].filter", filter);
        }
        if (a.HasErrors) return null;
        return new TemplatePackage(TemplatePackage.CurrentFormatVersion, PackageKey,
            new I18nText([KeyValuePair.Create(I18nText.FallbackLocale, PackageNameZh)]), null, modules, null);
    }

    /// <summary>
    /// 工具執行時的完整參數解析：<see cref="Parse"/> 再加試算（審查 r2 M1）——實例化會丟掉的設定值（任何深度）一律拒收，
    /// 用實際轉換結果判斷，不靠逐鍵白名單（<see cref="McpDefinitionProbe"/>）。
    /// 試算的成本隨欄位數與設定葉值數成長（審查 r3 S2）：要讀設計上限政策，經 <see cref="McpDefinitionProbeRequest"/>（工具只能用 ISender）。
    /// 沒試算成的（沒有設計器新增權，或其他失敗；#275）回 <see cref="McpParsedDefinition.Refused"/>、不給定義：
    /// 沒試算過的定義不得往下送驗證或建立，呼叫端也不能靠再查一次權限來擋（兩次查詢之間權限可能變）。參數錯誤記在 <paramref name="a"/>，兩者都是 null。
    /// </summary>
    public static async Task<McpParsedDefinition> ParseAsync(McpArgs a, ISender sender, CancellationToken ct)
    {
        if (Parse(a) is not { } package) return new(null, null);
        var probe = await sender.Send(new McpDefinitionProbeRequest(package), ct);
        if (!probe.IsSuccess) return new(null, probe);
        foreach (var key in (IReadOnlyList<string>)probe.Data!) a.Fail(key);
        return new(a.HasErrors ? null : package, null);
    }

    /// <summary>
    /// 審查 r3 M2：規則條件與檢視篩選的遞迴形狀驗證，鍵集合照條件語意的權威來源 <c>Domain.Conditions.ConditionParser</c>（範本寫法：欄位用代號字串）。
    /// 群組只有單一 <c>all</c>／<c>any</c> 且是陣列；條件只收 <c>field</c>、<c>op</c>、<c>value</c>（規則的 <c>fieldRef</c> 只能放在 value 裡）；
    /// value 物件帶 <c>fieldRef</c> 時只能有這一個鍵、值是代號字串——實例化會把它重建成只有 fieldRef 的物件，其他鍵在這裡不拒收就會被靜默丟掉。
    /// 其餘語意（欄位存不存在、運算子、值的型別、深度與數量）照舊由範本驗證與存檔時的 <c>ConditionParser</c> 判斷。
    /// </summary>
    private static void CheckCondition(McpArgs a, string at, JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            a.Fail(at);
            return;
        }
        var props = node.EnumerateObject().ToList();
        if (props is [{ Name: "all" or "any" } group])
        {
            var groupAt = $"{at}.{group.Name}";
            if (group.Value.ValueKind != JsonValueKind.Array) a.Fail(groupAt);
            else
            {
                var n = 0;
                foreach (var child in group.Value.EnumerateArray()) CheckCondition(a, $"{groupAt}[{n++}]", child);
            }
            return;
        }
        foreach (var p in props)
            switch (p.Name)
            {
                case "field" or "op":
                    if (p.Value.ValueKind != JsonValueKind.String) a.Fail($"{at}.{p.Name}");
                    break;
                case "value":
                    if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("fieldRef", out _))
                        foreach (var r in p.Value.EnumerateObject())
                            if (r.Name != "fieldRef" || r.Value.ValueKind != JsonValueKind.String) a.Fail($"{at}.value.{r.Name}");
                    break;
                default:
                    a.Fail($"{at}.{p.Name}");
                    break;
            }
    }

    /// <summary>
    /// 範本寫法和 <see cref="FieldConfig"/> 不同的設定（代號引用，實例化時才換成 id）：不拿去試轉，形狀與引用交給套件驗證（<see cref="McpDefinitionCheck"/>），
    /// 實例化的轉換寬鬆（非字串的代號會被略過），所以這裡另外要求代號位置是字串。名單同 <c>TemplateInstantiator.Config</c> 會改寫的鍵。
    /// </summary>
    private static readonly string[] CodeReferenceKeys =
    [
        "fill", "refGuard", "parentFilter", "traceTotal", "toleranceField", "defaultChain", "perUnitOf", "derive", "linePick",
        "lookup", "scaleFrom", "parentDefaultField", "rollup", "fromUser",
    ];

    /// <summary>
    /// 審查 r1 M2：設定值的型別錯了（例如 <c>required: "yes"</c>）在實例化前就拒收，指到該設定；不等轉換時拋例外變成 internal_error。
    /// 和 <see cref="FieldConfig"/> 同形的鍵直接試轉；代號引用的鍵只查代號是字串（審查 r1 M1：數字不會被當成代號，而是被實例化靜默略過）。
    /// </summary>
    private static void CheckConfigTypes(McpArgs a, string at, JsonElement config)
    {
        var node = JsonNode.Parse(config.GetRawText())!.AsObject();
        foreach (var key in CodeReferenceKeys) node.Remove(key);
        try
        {
            node.Deserialize<FieldConfig>(TemplateJson.Options);
        }
        catch (JsonException ex)
        {
            a.Fail(ex.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal) ? $"{at}.{path[2..]}" : at);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or FormatException or ArgumentException)
        {
            a.Fail(at);
        }

        if (config.TryGetProperty("parentDefaultField", out var parent) && parent.ValueKind != JsonValueKind.String) a.Fail($"{at}.parentDefaultField");
        if (config.TryGetProperty("rollup", out var rollup))
        {
            if (rollup.ValueKind != JsonValueKind.Object) a.Fail($"{at}.rollup");
            else
                foreach (var p in rollup.EnumerateObject())
                    if (p.Name == "condition") CheckCondition(a, $"{at}.rollup.condition", p.Value);
                    else if (p.Value.ValueKind != JsonValueKind.String) a.Fail($"{at}.rollup.{p.Name}");
        }
    }
}

/// <summary>含試算的解析結果：試算過的定義，或試算被拒的結果；都是 null 是參數錯誤。</summary>
public sealed record McpParsedDefinition(TemplatePackage? Package, ServiceResult? Refused);

/// <summary>
/// 試算（審查 r2 M1、r3 S2）：回會被實例化丟掉的設定值的參數鍵（<c>modules[i].blocks[j].fields[k].config.&lt;路徑&gt;</c>）。
/// 結構壞了（null、代號重複）或超過設計上限政策（模組、欄位、選項、規則、檢視數，和 <see cref="McpDefinitionCheck"/> 同一份）就不試算、回空，
/// 交給驗證回報；試算中途可取消。唯讀、純記憶體運算。
/// 要設計器新增權（同預覽與建立；由 <c>DesignerAccessBehavior</c> 判斷，#275），沒權限的權杖不花試算的成本。
/// </summary>
public sealed record McpDefinitionProbeRequest(TemplatePackage Package) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Add;
}

public sealed class McpDefinitionProbeHandler(PackageLimitReader limits) : IRequestHandler<McpDefinitionProbeRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(McpDefinitionProbeRequest request, CancellationToken ct)
    {
        var p = request.Package;
        if (TemplateValidator.Validate(p).Count > 0 || (await limits.ModuleErrorsAsync(p.Modules, ct)).Count > 0)
            return ServiceResult.Success(Array.Empty<string>());
        return ServiceResult.Success(McpDefinitionProbe.IgnoredConfigPaths(p, ct).Select(x =>
        {
            var at = $"{McpDefinitionArgs.Modules}[{x.Module}].blocks[{x.Block}].fields[{x.Field}].config";
            return x.Path.Length == 0 ? at : $"{at}.{x.Path}";
        }).ToList());
    }
}

/// <summary>模組代碼已存在（§7.2 第 4 步）：範本代號與代碼。</summary>
public sealed record McpDefinitionConflict(string Code, string Key);

/// <summary>驗證結果：錯誤的鍵是「模組代號」或「模組代號.欄位代號」（照 <c>TemplateValidator</c>，T-11），沒有前綴的放在 <c>definition</c>。</summary>
public sealed record McpDefinitionReport(IReadOnlyDictionary<string, List<MessageRef>> Errors, IReadOnlyList<McpDefinitionConflict> Conflicts)
{
    public bool Valid => Errors.Count == 0 && Conflicts.Count == 0;
}

/// <summary>
/// 預覽與建立共用的驗證（§7.2）：① 套件驗證 <see cref="AppPackageValidator.Validate"/>（含 <c>TemplateValidator</c> 的格式、代號、引用，
/// 加上欄位設定的巢狀形狀與帶值等代號引用；再加匯入範本的「明細追溯不收」）② 大小上限沿用設計上限政策
/// （<see cref="PackageLimitReader"/>，T-05）④ 模組代碼已存在。③ MCP 收緊的權限與「不提供給 AI」在參數解析就拒收；
/// 定義只能以代號引用定義自己的欄位，所以預覽時沒有 AI 看不到的欄位可引用，建立後再對新欄位的設定複驗一次（見建立命令）。
/// </summary>
public sealed class McpDefinitionCheck(PackageLimitReader limits, IModuleRepository modules)
{
    public const string RootKey = McpDefinitionArgs.Definition;

    public async Task<McpDefinitionReport> CheckAsync(TemplatePackage p, CancellationToken ct)
    {
        var errors = new Dictionary<string, List<MessageRef>>(StringComparer.Ordinal);
        void Add(string key, MessageRef message)
        {
            if (!errors.TryGetValue(key, out var list)) errors[key] = list = [];
            list.Add(message);
        }

        // 先跑範本驗證：結構壞了（null 項目、代號重複）就只回這些，不進套件驗證（它的引用層假設代號唯一，審查 r2 M2）。
        // 結構沒問題才用套件驗證（結構層含欄位設定的巢狀鍵與形狀，引用層含 TemplateValidator 與帶值、守衛等代號引用），
        // 範本自己的驗證不查這些，實例化又寬鬆（解析不了的帶值整組略過），AI 的輸入要從嚴（C-04、C-11）
        var templateErrors = TemplateValidator.Validate(p);
        var validation = templateErrors.Count > 0 ? new AppValidation(templateErrors, []) : AppPackageValidator.Validate(AsPackage(p));
        for (var i = 0; i < validation.Errors.Count; i++)
        {
            // 「代號: 原因」：冒號前是路徑（T-11）；沒有路徑的（範本層級、循環依賴）放在 definition。有鍵的訊息本身帶路徑，照用以便依語系解析
            var e = validation.Errors[i];
            var at = e.IndexOf(": ", StringComparison.Ordinal);
            var message = validation.ErrorRefs[i] is { Key: not null } keyed ? keyed : MessageRef.Literal(at > 0 ? e[(at + 2)..] : e);
            Add(at > 0 ? e[..at] : RootKey, message);
        }
        // 明細追溯只能由應用程式套件宣告（同匯入範本）；前段有錯（含 null 項目）就不往下查
        if (validation.Errors.Count == 0)
            foreach (var m in p.Modules)
                foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => ReferenceRelations.IsTrace(TemplateGraph.RelationOf(f.Config))))
                    Add($"{m.Code}.{f.Code}", TemplateMessages.LineTraceNotSupported($"{m.Code}.{f.Code}.config.relation"));
        foreach (var e in await limits.ModuleErrorsAsync(p.Modules, ct))
        {
            var at = e.IndexOf(": ", StringComparison.Ordinal);
            Add(e[..at], MessageRef.Literal(e[(at + 2)..]));
        }

        var conflicts = new List<McpDefinitionConflict>();
        foreach (var m in p.Modules.Where(m => m is { Key.Length: > 0 }).DistinctBy(m => m.Key))
            if (await modules.KeyExistsAsync(m.Key, ct)) conflicts.Add(new McpDefinitionConflict(m.Code, m.Key));
        return new McpDefinitionReport(errors, conflicts);
    }

    /// <summary>
    /// 整份定義包成只有模組的應用程式套件（目前格式）給套件驗證用，不寫進任何資料。定義用到的既有實體（參照欄位的目標、擴充模組的
    /// hostEntityKey，審查 r2 M3）列進 requires.entities，和定義本身一致；沒有 requires.apps，所以參照其他積木包的模組（refTarget.app）會被拒（C-11）。
    /// 只在範本驗證通過後呼叫（模組與欄位都不是 null）。
    /// </summary>
    private static AppPackageData AsPackage(TemplatePackage p)
    {
        var referenced = p.Modules.SelectMany(m => m.Blocks).SelectMany(b => b.Fields)
            .Where(f => f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("refTarget", out var t)
                && t.ValueKind == JsonValueKind.Object && t.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
                && k.GetString() == ReferenceTarget.EntityKind && t.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
            .Select(f => f.Config.GetProperty("refTarget").GetProperty("key").GetString()!);
        var hosts = p.Modules.Select(m => m.HostEntityKey).OfType<string>().Where(k => k.Length > 0);
        var entities = referenced.Concat(hosts).Distinct(StringComparer.Ordinal).ToList();
        var manifest = new AppManifest(McpDefinitionArgs.PackageKey, "1.0.0", p.Name, null, null, null, new AppManifestRequires(null, entities));
        return new AppPackageData(AppPackageData.FormatName, AppPackageData.CurrentFormatVersion, manifest, null, p.Modules,
            null, null, null, null, null, null, null, null);
    }
}

/// <summary>
/// <c>preview_module_definition</c> 的查詢（唯讀，§7.2）：只跑驗證，不寫任何東西。要設計器新增權（同建立；由 <c>DesignerAccessBehavior</c> 判斷），
/// 沒權限的人探不到模組代碼存不存在。
/// </summary>
public sealed record PreviewModuleDefinitionRequest(TemplatePackage Package) : IRequest<ServiceResult>, IDesignerRequest
{
    public PermissionAction RequiredDesignerAction => PermissionAction.Add;
}

public sealed class PreviewModuleDefinitionHandler(McpDefinitionCheck check, IMessageCatalog messages, RequestLocale locale)
    : IRequestHandler<PreviewModuleDefinitionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PreviewModuleDefinitionRequest request, CancellationToken ct)
    {
        var report = await check.CheckAsync(request.Package, ct);
        return ServiceResult.Success(new
        {
            valid = report.Valid,
            errors = report.Errors.ToDictionary(kv => kv.Key, kv => kv.Value.Select(m => m.Resolve(messages, locale.Current)).ToList()),
            conflicts = report.Conflicts.Select(c => new { code = c.Code, key = c.Key, message = McpMessages.DefinitionModuleKeyExists(c.Key).Resolve(messages, locale.Current) }),
            summary = request.Package.Modules.Where(m => m is not null).Select(Summary),
        });
    }

    /// <summary>每個模組：代號、代碼、名稱、區塊數、欄位清單（代號、標籤、型別、是否必填）、規則數、檢視數（§7.2）。</summary>
    private static object Summary(TemplateModule m)
    {
        var fields = m.Blocks.Where(b => b is not null).SelectMany(b => b.Fields).Where(f => f is not null).ToList();
        return new
        {
            code = m.Code, key = m.Key, name = m.Name, blocks = m.Blocks.Count,
            fields = fields.Select(f => new
            {
                code = f.Code, label = f.Label, type = f.Type.ToString().ToLowerInvariant(),
                required = f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True,
            }),
            rules = m.Rules.Count, views = m.Views.Count,
        };
    }
}

/// <summary>
/// <c>create_modules_from_definition</c>（§7.2）：權限探測（設計器新增）→ 同一份驗證 → <see cref="TemplateInstantiator.InstantiateAsync"/>
/// （<c>app: null</c>、不改代碼、不排除欄位）。全部在外殼的交易內，任何一步失敗整筆回滾、不留半成品；模組狀態是草稿（<c>CreateModuleHandler</c> 現況），
/// 不啟用、不設權限。每個巢狀設計器指令各寫一列子稽核（§8、T-02）。
/// </summary>
public sealed class CreateModulesFromDefinitionCommand(ISender sender, McpDefinitionCheck check, TemplateInstantiator instantiator,
    IModuleRepository modules, McpAiVisibility visibility, IMessageCatalog messages, RequestLocale locale) : McpDesignCommand(sender)
{
    public override string Tool => "create_modules_from_definition";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDefinitionArgs.Parse(a) is not { } package) return Invalid(a);
        if (await Sender.Send(new McpDesignAccessProbe(PermissionAction.Add, []), ct) is { IsSuccess: false } denied) return denied;

        var report = await check.CheckAsync(package, ct);
        if (report.Errors.Count > 0) return ServiceResult.Invalid(report.Errors.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()));
        if (report.Conflicts is [var first, ..])
            return ServiceResult.Conflict(McpMessages.DefinitionModuleKeyExists(first.Key), "moduleKeyExists", new { module = first.Code, key = first.Key });

        ServiceResult r;
        try
        {
            r = await instantiator.InstantiateAsync(package, new Dictionary<string, InstantiateModuleInput>(), new HashSet<string>(), ct);
        }
        catch (TemplateFieldConfigException ex)
        {
            // 審查 r1 M2 的保險：參數解析與套件驗證沒擋到的值型別錯（轉換只在記憶體裡做，沒有發出失敗的 SQL），回失敗結果讓外殼整批回滾
            var key = $"{ex.Field}.config";
            return ServiceResult.Invalid(key, McpMessages.InvalidArgument(key));
        }
        if (!r.IsSuccess) return r;
        var created = (InstantiateTemplateResponse)r.Data!;

        // §7.3 (2) 複驗：新欄位的設定不能引用 AI 看不到的欄位。定義只能以代號引用自己的欄位（都不是 AI 看不到的），
        // 這裡照逐項工具同一份判斷再查一次，擋住任何能直接指到既有欄位 id 的寫法（fail closed，整筆回滾）
        var names = created.Ids!.FieldIds.ToDictionary(kv => kv.Value, kv => kv.Key);
        var result = new List<object>();
        foreach (var m in created.Modules)
        {
            var module = (await modules.GetByKeyAsync(m.Key, includeChildren: true, ct))!;
            foreach (var f in module.Blocks.SelectMany(b => b.Fields))
                foreach (var (property, ids) in McpDesignReferences.ChangedConfigRefs(null, f.Config))
                    if (await visibility.AnyHiddenAsync(ids, ct))
                        return McpDesignResults.Masked($"{names.GetValueOrDefault(f.Id, f.Key)}.config.{property}");
            result.Add(new { code = m.Code, key = m.Key, id = m.Id, status = JsonNamingPolicy.CamelCase.ConvertName(module.Status.ToString()) });
        }
        return ServiceResult.Created(new
        {
            modules = result, warnings = created.Warnings, nextStep = McpMessages.DefinitionNextStep.Resolve(messages, locale.Current),
        });
    }
}
