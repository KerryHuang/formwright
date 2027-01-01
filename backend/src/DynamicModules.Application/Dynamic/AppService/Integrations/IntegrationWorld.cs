using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 一個整合的符號空間：擁有者的代號用原樣，夥伴的加 &lt;應用程式 id&gt;/ 前綴，全部解析成實際的鍵與 Id。
/// 來源是開啟時存下的對照表（Dynamic_AppField／AppOption／AppBlock），不是任何目錄。
/// </summary>
internal sealed class IntegrationWorld
{
    public Dictionary<string, string> ModuleKeys { get; } = new();
    public Dictionary<string, Module> OwnerModules { get; } = new();
    /// <summary>模組符號（擁有者代號或夥伴符號）→ 模組 Id；夥伴觸發事件的來源用（s2e §4.10）。</summary>
    public Dictionary<string, long> ModuleIds { get; } = new();
    public Dictionary<string, long> FieldIds { get; } = new();
    public Dictionary<string, FieldType> FieldTypes { get; } = new();
    public Dictionary<string, long> OptionIds { get; } = new();
    public Dictionary<string, long> OwnerBlocks { get; } = new();
    public Dictionary<long, Field> Fields { get; } = new();
    /// <summary>擁有者的套件群組代號 → 開啟時對應的群組 Id（升級基準的群組對應；略過的、之後刪掉的群組不列）。事件 amend.notify 用（s2f §6.1）。</summary>
    public Dictionary<string, long> GroupIds { get; } = new(StringComparer.Ordinal);
    /// <summary>此刻還在的群組；事件現況裡不在這裡面的通知對象是失效的（#544，舊版刪群組時沒清）。</summary>
    public IReadOnlySet<long> LiveGroups { get; private set; } = new HashSet<long>();

    public AppReportCodec.Lookups Lookups(HashSet<string> used) => new(
        code => ModuleKeys.GetValueOrDefault(code),
        name => FieldIds.TryGetValue(name, out var id) ? Use(used, name, id) : null,
        name => OptionIds.TryGetValue(name, out var id) ? id : null,
        name => FieldTypes.TryGetValue(name, out var type) ? type : null,
        code => GroupIds.TryGetValue(code, out var id) ? id : null);

    /// <summary>轉換的符號解析用（<see cref="AppFlowInstaller.ConversionInputOf(Data.AppConversion, TemplateService.Data.TemplateIdMap)"/>，pb1 D-15）。</summary>
    public TemplateService.Data.TemplateIdMap IdMap() => new(FieldIds, new Dictionary<string, string>(), OptionIds, OwnerBlocks, ModuleKeys);

    private static long Use(HashSet<string> used, string name, long id)
    {
        used.Add(name);
        return id;
    }

    /// <summary>用到的欄位若不是啟用的（夥伴的設計者停用了它），回第一個名稱；整合不能靜默地用停用的欄位。</summary>
    public string? InactiveSymbol(IEnumerable<string> names) =>
        names.FirstOrDefault(n => FieldIds.TryGetValue(n, out var id) && Fields.TryGetValue(id, out var f) && f.Status != FieldStatus.Active);

    public static async Task<(IntegrationWorld? World, string? Problem)> LoadAsync(
        App owner, Data.AppIntegrationDecl decl, List<App> appList, IAppRepository apps, IModuleRepository modules, IPermissionRepository permissions,
        CancellationToken ct)
    {
        var world = new IntegrationWorld();
        async Task<string?> Add(App app, string prefix, IReadOnlyCollection<string>? only)
        {
            var bindings = await apps.GetBindingsAsync(app.Id, ct);
            if (bindings.Fields.Count == 0)
                return $"積木包 {app.Key} 是在整合功能之前開啟的，缺少欄位對照，請重建";
            var members = app.Modules.Where(m => only is null || only.Contains(m.Code)).ToList();
            var loaded = (await modules.GetByIdsAsync(members.Select(m => m.ModuleId).ToList(), ct)).ToDictionary(m => m.Id);
            foreach (var member in members)
            {
                if (!loaded.TryGetValue(member.ModuleId, out var module)) return $"模組 {prefix}{member.Code} 不存在";
                world.ModuleKeys[prefix + member.Code] = module.Key;
                world.ModuleIds[prefix + member.Code] = module.Id;
                if (prefix == "") world.OwnerModules[member.Code] = module;
                foreach (var field in module.Blocks.SelectMany(b => b.Fields)) world.Fields[field.Id] = field;
            }
            bool Mine(string name) => only is null || only.Contains(name[..name.IndexOf('.')]);
            foreach (var (name, id) in bindings.Fields.Where(x => Mine(x.Key)))
            {
                world.FieldIds[prefix + name] = id;
                if (world.Fields.TryGetValue(id, out var f)) world.FieldTypes[prefix + name] = f.Type;
            }
            foreach (var (name, id) in bindings.Options.Where(x => Mine(x.Key))) world.OptionIds[prefix + name] = id;
            // 夥伴貢獻給主檔的欄位（名稱含 /，例：庫存貢獻的 item/item.lotControlled）用主檔符號原樣放進來（s2g5 T-G50）：
            // 整合欄位的帶值鏈要讀它們；只認 with 宣告的夥伴，擁有者自己的貢獻本來就在主檔對照外
            if (prefix != "")
                foreach (var (name, id) in bindings.Fields.Where(x => x.Key.Contains('/')))
                    if (world.FieldIds.TryAdd(name, id) && await modules.GetByFieldIdAsync(id, ct) is { } holder
                        && (await modules.GetByIdAsync(holder.Id, includeChildren: true, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id) is { } contributed)
                    {
                        world.Fields[id] = contributed;
                        world.FieldTypes[name] = contributed.Type;
                    }
            // 夥伴自己的整合新增在它模組上的欄位（s2g4 ⚠️2，設計 §15.3 D-49）：例如銷售對庫存的整合加在訂單上的出貨倉、訂單明細的已預留量，
            // 庫存的整合要讀寫它們。只認已安裝的整合登記的欄位（含 FieldId），套件宣告本身不算數。
            // 擁有者自己其他整合加的欄位同樣放進來（s3c4：三方整合的 derivedFrom 追溯會計對庫存整合加的出貨明細追溯）
            // 同一個欄位有多筆登記（欄位改由另一個整合宣告、原本的整合這次沒一起升級，#557）時用最後建立、還在的那個，不看整合代號順序
            var registered = (await apps.ListIntegrationsAsync(ct)).Where(r => r.AppId == app.Id && r.Installed)
                .SelectMany(r => IntegrationRegistry.Items(r)?.Fields ?? [])
                .OrderByDescending(x => world.Fields.ContainsKey(x.FieldId)).ThenByDescending(x => x.FieldId);
            foreach (var item in registered)
                // 登記的 id 指到別的模組（#578）就不採用，符號解析不到、由調和擋下，不去讀寫別的欄位
                if (Mine(item.Module + ".") && await RightPlaceAsync(item) && world.FieldIds.TryAdd($"{prefix}{item.Module}.{item.Code}", item.FieldId)
                    && world.Fields.TryGetValue(item.FieldId, out var added))
                    world.FieldTypes[$"{prefix}{item.Module}.{item.Code}"] = added.Type;
            async Task<bool> RightPlaceAsync(IntegrationFieldItem item) =>
                world.Fields.TryGetValue(item.FieldId, out var f) ? f.ModuleId == world.ModuleIds.GetValueOrDefault(prefix + item.Module)
                    : await modules.GetByFieldIdAsync(item.FieldId, ct) is null;
            if (prefix == "") foreach (var (name, id) in bindings.Blocks) world.OwnerBlocks[name] = id;
            return null;
        }

        if (await Add(owner, "", null) is { } ownerProblem) return (null, ownerProblem);
        world.LiveGroups = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
        if (await apps.GetBaselineAsync(owner.Id, ct) is { } baseline)
        {
            // 刪掉的群組已從安裝的事件移除（#544）：宣告解析出來也要拿掉，否則整合會被判成「定義被改過」
            foreach (var (code, id) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long?>>(baseline.GroupMapJson) ?? [])
                if (id is { } groupId && world.LiveGroups.Contains(groupId)) world.GroupIds[code] = groupId;
        }
        foreach (var w in decl.With)
        {
            var partner = appList.FirstOrDefault(a => a.Key == w.Id);
            if (partner is null) return (null, $"夥伴 {w.Id} 不存在");
            if (await Add(partner, $"{w.Id}/", w.Modules) is { } partnerProblem) return (null, partnerProblem);
        }
        // 主檔符號（<主檔 id>/<模組>.<欄位>）：轉換明細條件經參照看主檔的下拉欄位（D-09，例如 item/item.itemType）。
        // 照開啟時存下的主檔對照解析（同升級預覽的 MasterSymbols）；夥伴、擁有者的符號優先，主檔不在就留給轉換判 unbound
        // 可手選追溯的 linePick.where 同樣可能用主檔符號（s2e §4.3）
        var pickWhere = decl.Fields.Select(f => TemplateService.TemplateGraph.ConfigObject(f.Config, "linePick") is { } pick
            && TemplateService.TemplateGraph.ConfigObject(pick, "where") is { } where ? TemplateService.TemplateGraph.ConfigString(where, "field") : null);
        // 履約來源的適用條件同樣可能用主檔符號（s2e §4.12，例如 item/item.itemType）
        var traceWhere = (decl.TraceTotals ?? []).Select(t => t?.Where?.Field);
        // 事件的逐列條件同樣可能用主檔符號（s2e §4.10，例如 item/item.supplyType）
        var eachWhere = decl.Events.Where(e => e is not null).SelectMany(e => e.Effects.Where(fx => fx is not null))
            .SelectMany(fx => fx.EachWhere ?? []).Where(w => w is not null).Select(w => w.Field);
        // 整合欄位的帶值鏈同樣可能用主檔符號（s2g5 T-G50，例如 item/item.lotControlled）
        var chainFields = decl.Fields.SelectMany(f => TemplateService.TemplateGraph.ConfigArray(f.Config, "defaultChain") is { } chain
            ? chain.EnumerateArray().Select(l => l.ValueKind == System.Text.Json.JsonValueKind.Object ? TemplateService.TemplateGraph.ConfigString(l, "field") : null)
            : []);
        var masterIds = (decl.Conversions ?? []).SelectMany(c => (c.Lines?.AnyOf ?? []).Select(w => w.Field).Prepend(c.Lines?.Where?.Field)
                .Concat((c.Lines?.GroupBy ?? []).Select(g => g?.Field))).Concat(pickWhere).Concat(traceWhere).Concat(eachWhere).Concat(chainFields).OfType<string>()
            .Select(f => f.IndexOf('/') is > 0 and var slash ? f[..slash] : null).OfType<string>()
            // 整合的參照欄位也可以直接指向 requires.masters 的主檔模組（§10；套件驗證已放行）
            .Concat(decl.Fields.Select(f => TemplateService.TemplateGraph.ConfigObject(f.Config, "refTarget") is { } t
                ? TemplateService.TemplateGraph.ConfigString(t, "app") : null).OfType<string>())
            .Where(id => decl.With.All(w => w.Id != id)).ToHashSet(StringComparer.Ordinal);
        var masters = appList.Where(a => a.Kind == AppKind.Master && masterIds.Contains(a.Key)).ToList();
        if (masters.Count > 0)
        {
            var seeds = await new SharedMasters.MasterSymbols(apps, modules).SeedsAsync(masters, ct);
            foreach (var (name, m) in seeds.Modules) world.ModuleKeys.TryAdd(name, m.Key);
            foreach (var (name, id) in seeds.Fields) world.FieldIds.TryAdd(name, id);
            foreach (var (name, id) in seeds.Options) world.OptionIds.TryAdd(name, id);
        }
        return (world, null);
    }
}
