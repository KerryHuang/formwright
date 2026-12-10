using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService;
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
                    if (f.Config.ValueKind == JsonValueKind.Object)
                        foreach (var p in f.Config.EnumerateObject().Where(p => !ConfigKeys.Contains(p.Name)))
                            a.Fail($"{at}.config.{p.Name}");
                }
            }
        }
        return a.HasErrors ? null : new TemplatePackage(TemplatePackage.CurrentFormatVersion, PackageKey,
            new I18nText([KeyValuePair.Create(I18nText.FallbackLocale, PackageNameZh)]), null, modules, null);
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
/// 預覽與建立共用的驗證（§7.2）：① <c>TemplateValidator</c>（格式、代號、引用；加上匯入範本的「明細追溯不收」）② 大小上限沿用設計上限政策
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

        var invalid = TemplateValidator.Validate(p);
        foreach (var e in invalid)
        {
            // 「代號: 原因」：冒號前是路徑（T-11）；沒有路徑的（範本層級、循環依賴）放在 definition
            var at = e.IndexOf(": ", StringComparison.Ordinal);
            Add(at > 0 ? e[..at] : RootKey, MessageRef.Literal(at > 0 ? e[(at + 2)..] : e));
        }
        // 明細追溯只能由應用程式套件宣告（同匯入範本）；前段有錯（含 null 項目）就不往下查
        if (invalid.Count == 0)
            foreach (var m in p.Modules)
                foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => TemplateGraph.RelationOf(f.Config) == ReferenceRelation.LineTrace))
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

        var r = await instantiator.InstantiateAsync(package, new Dictionary<string, InstantiateModuleInput>(), new HashSet<string>(), ct);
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
