using System.Security.Cryptography;
using System.Text;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

/// <summary>把個人與群組權限合併成有效權限（規則見第 3 階段「已定決策」1、3、9）。純函式，不碰資料庫。</summary>
public static class PermissionResolver
{
    private static readonly PermissionAction[] AllActions = Enum.GetValues<PermissionAction>();

    /// <param name="accessModule">動作軸、資料範圍取自哪個模組的 ProgramCode 與資料範圍；明細模組傳表頭，其餘為 null（取 module 自己）。</param>
    /// <param name="sources">
    /// 彙總來源的遮罩（<see cref="RollupSourceMasks"/>）：以來源模組裡看不到的欄位為加總對象或條件的彙總一併隱藏。
    /// 沒給時，彙總一律隱藏，含無條件筆數（fail closed，#165）。
    /// </param>
    /// <param name="forAction">
    /// 要執行的動作。模組有逐動作範圍列（共用主檔模組，設計 §6）時，資料範圍取「使用者所屬群組中授予這個動作者」的範圍聯集；
    /// 沒指定時用讀取的範圍。沒有逐動作範圍列的一般模組不看它，維持所有動作共用讀取範圍。
    /// </param>
    /// <param name="parentHidden">
    /// 明細模組的表頭欄位對這位使用者是否隱藏（<see cref="ResolveDetail"/> 給）：引用隱藏表頭欄位的明細公式（<c>{$parent.id}</c>，s3c K-03）一併隱藏。
    /// 沒給時引用表頭的公式一律隱藏（不知道表頭看不看得到，fail closed）。
    /// </param>
    public static EffectivePermissions Resolve(
        Module module, PermissionInputs inputs, Module? accessModule = null, RollupSourceMask? sources = null,
        PermissionAction? forAction = null, Func<long, bool>? parentHidden = null)
    {
        module = inputs.Latest(module);
        var grantSource = accessModule is null ? module : inputs.Latest(accessModule);
        if (inputs.User.IsSystemAdmin)
        {
            var mine = ScopeExpansion.Expand([DataScope.Own], grantSource, inputs);
            if (!inputs.AiMasked) return ForSystemAdmin() with { Mine = mine };
            // MCP 通道的系統管理員：動作與範圍照管理員，只遮「不提供給 AI」與依賴它的欄位（mcp1a 計畫判斷 10 第 3 點）
            var aiOnly = AiExcluded(module);
            HideDependents(module, aiOnly, sources, pricing: true, parentHidden);
            return Build(new HashSet<PermissionAction>(AllActions), DataScope.All, RecordScope.All, aiOnly, [], []) with { Mine = mine };
        }

        var actions = Actions(grantSource.ProgramCode, inputs);
        var groups = inputs.GroupIds.ToHashSet();

        var actionScopes = ActionScopesOf(grantSource, inputs);
        var readScopes = ScopesFor(grantSource, inputs, forAction ?? PermissionAction.Read);
        var scope = DataScopeOrder.Widest(readScopes) ?? DataScope.Own;
        var records = ScopeExpansion.Expand(readScopes, grantSource, inputs);

        // 金額遮罩是整個模組一起判斷、沒有逐筆遮罩：逐動作範圍下價格的範圍沒有涵蓋這次動作的範圍（例如讀取 all、價格 own）時，
        // 解開遮罩會讓範圍外的記錄也露出金額，所以視同沒有價格權限（fail closed，審查必修 3）。一般模組沒有逐動作範圍，不受影響。
        // 「涵蓋」用偏序判斷：每個讀取範圍都要被某個價格範圍涵蓋，不可比較（例：價格本部門、讀取同群組）當不涵蓋（HRM 設計 §8.1）。
        // 個人 Pricing 沒有逐動作範圍，套用這位使用者的讀取範圍（模組層級的遮罩本來就只放行讀取範圍內的記錄），schema 回報與實際一致
        var personalPricing = inputs.UserPrivilege is { CanAmt: true } up && up.ProgramCode == grantSource.ProgramCode;
        var pricingScopes = actionScopes.Where(s => s.Action == PermissionAction.Pricing).Select(s => s.Scope).ToList();
        var pricing = actions.Contains(PermissionAction.Pricing)
            && (actionScopes.Count == 0 || personalPricing
                || pricingScopes.Count > 0 && DataScopeOrder.AllCovered(readScopes, pricingScopes));

        var access = inputs.FieldPermissions.Where(p => groups.Contains(p.GroupId)).ToList();
        var hidden = access.Where(p => p.Access == FieldAccess.Hidden).Select(p => p.FieldId).ToHashSet();
        // 限定可見的貢獻欄位：使用者的群組都不在可見列裡就隱藏（fail closed，設計 §6）；可見列只解除這一層，Hidden 仍優先
        var granted = (inputs.FieldGrants ?? []).Where(g => groups.Contains(g.GroupId)).Select(g => g.FieldId).ToHashSet();
        hidden.UnionWith(module.Blocks.SelectMany(b => b.Fields).Where(f => f.VisibilityRestricted && !granted.Contains(f.Id)).Select(f => f.Id));
        if (inputs.AiMasked) hidden.UnionWith(AiExcluded(module));
        if (!pricing)
            hidden.UnionWith(module.Blocks.SelectMany(b => b.Fields)
                .Where(f => f.Type == FieldType.Currency
                            || (f is { Type: FieldType.Rollup, Config.ResultType: "currency" })).Select(f => f.Id));
        HideDependents(module, hidden, sources, pricing, parentHidden);
        var readOnly = access.Where(p => p.Access == FieldAccess.ReadOnly).Select(p => p.FieldId)
            .Where(id => !hidden.Contains(id)).ToHashSet();

        var unselectable = inputs.OptionScopes.GroupBy(s => s.OptionId)
            .Where(g => !g.Any(s => groups.Contains(s.GroupId))).Select(g => g.Key).ToHashSet();

        return Build(actions, scope, records, hidden, readOnly, unselectable)
            with { Mine = ScopeExpansion.Expand([DataScope.Own], grantSource, inputs) };
    }

    private static List<ModuleActionScope> ActionScopesOf(Module grantSource, PermissionInputs inputs) =>
        (inputs.ActionScopes ?? []).Where(s => s.ModuleId == grantSource.Id && inputs.GroupIds.Contains(s.GroupId)).ToList();

    /// <summary>
    /// 執行這個動作時的資料範圍（各群組範圍的聯集，還沒化簡）；不看有沒有這個動作。共用主檔看逐動作範圍列；一般模組所有動作共用讀得到的群組的範圍。
    /// 範圍是偏序（HRM 設計 §8.1）：各群組的範圍各自展開成條件項再聯集，不取 Max()；沒有任何範圍列＝本人。
    /// </summary>
    public static List<DataScope> ScopesFor(Module grantSource, PermissionInputs inputs, PermissionAction action)
    {
        var actionScopes = ActionScopesOf(grantSource, inputs);
        var scopes = actionScopes.Count > 0
            ? actionScopes.Where(s => s.Action == action).Select(s => s.Scope).ToList()
            : inputs.GroupPrivileges
                .Where(p => p.ProgramCode == grantSource.ProgramCode && p.CanRead)
                .Select(p => inputs.Scopes.FirstOrDefault(s => s.ModuleId == grantSource.Id && s.GroupId == p.GroupId)?.Scope
                             ?? DataScope.All)
                .ToList();
        return scopes.Count == 0 ? [DataScope.Own] : scopes;
    }

    /// <summary>
    /// 明細模組的有效權限：動作軸、資料範圍、Pricing 取表頭，欄位例外、選項範圍、限定可見的可見列取明細。
    /// 讀明細、簽核臨時讀取、檢查訊息遮罩、彙總來源遮罩共用這一條規則（#96：檢查訊息不得露得比讀取時多）；
    /// 不給彙總來源遮罩，明細上的彙總一律隱藏，含無條件筆數（fail closed，#165）；
    /// 給了（s2g5 審查 S5：明細上彙總子表的欄位）就和表頭一樣依來源讀取權與欄位可見性判斷。
    /// </summary>
    public static EffectivePermissions ResolveDetail(
        Module parent, Module child, PermissionInputs parentInputs, PermissionInputs childInputs, PermissionAction? forAction = null,
        RollupSourceMask? sources = null) =>
        Resolve(child, DetailInputs(parentInputs, childInputs), parent, sources, forAction,
            ParentHiddenOf(parent, childInputs.Latest(child), parentInputs, forAction));

    /// <summary>
    /// 明細公式引用的表頭欄位是否隱藏（s3c K-03）：照使用者對表頭自己的權限算。parent 不是 child 的直接表頭（子表以最上層表頭授權）時，
    /// 不知道直接上層的欄位可見性，引用一律當隱藏（fail closed）。
    /// </summary>
    private static Func<long, bool>? ParentHiddenOf(Module parent, Module child, PermissionInputs parentInputs, PermissionAction? forAction)
    {
        if (!child.Blocks.SelectMany(b => b.Fields).Any(f => f.Type == FieldType.Formula && FormulaReferences.HasParent(f.Config.Formula))) return null;
        if (ModuleRelations.ParentKeyOf(child) != parent.Key) return _ => true;
        var hidden = Resolve(parent, parentInputs, forAction: forAction).HiddenFieldIds;
        return hidden.Contains;
    }

    /// <summary>明細的權限輸入：動作軸、資料範圍、Pricing 取表頭，欄位例外、選項範圍、限定可見取明細。</summary>
    public static PermissionInputs DetailInputs(PermissionInputs parentInputs, PermissionInputs childInputs) => parentInputs with
    {
        FieldPermissions = childInputs.FieldPermissions, OptionScopes = childInputs.OptionScopes, FieldGrants = childInputs.FieldGrants,
        Newer = parentInputs.Newer is null ? childInputs.Newer : [.. parentInputs.Newer, .. childInputs.Newer ?? []]
    };

    private static HashSet<long> AiExcluded(Module module) =>
        module.Blocks.SelectMany(b => b.Fields).Where(f => f.ExcludeFromAi).Select(f => f.Id).ToHashSet();

    /// <summary>
    /// 彙總與公式不洩漏看不到的值：對來源模組沒有讀取權（#156）、加總對象看不到、條件引用看不到欄位、條件解析失敗、或來源模組找不到的彙總一併隱藏
    /// （fail closed，mcp1a 第五輪審查必修 7、9）。公式引用任一隱藏欄位（含隱藏的公式）或金額結果但無 Pricing，就一併隱藏，
    /// 含停用但值仍讀得到的公式（必修 8）。畫面通道與 MCP 通道相同（#74、#75）。
    /// </summary>
    private static void HideDependents(Module module, HashSet<long> hidden, RollupSourceMask? sources, bool pricing, Func<long, bool>? parentHidden = null)
    {
        foreach (var f in module.Blocks.SelectMany(b => b.Fields))
        {
            if (f is not { Type: FieldType.Rollup, Config.Rollup: { } rollup }) continue;
            var countAll = rollup.AggregateFieldId is null && rollup.Condition is null;
            // 沒給來源遮罩就不知道讀不讀得到來源：一律隱藏，含無條件筆數彙總（fail closed，#165）
            if (sources is null)
            {
                hidden.Add(f.Id);
                continue;
            }
            // 對來源模組沒有讀取權、或路徑不明（來源找不到、來源參照停用）：一律隱藏，含無條件筆數彙總
            // （#156，使用者 2026-11-29 裁決；路徑不明的部分是審查必修 3）
            if (sources.Unreadable(f.Id) || sources.HiddenFor(f.Id) is not { } sourceHidden)
            {
                hidden.Add(f.Id);
                continue;
            }
            // 讀得到來源模組的無條件筆數彙總不看欄位可見性（#83 已知限制）
            if (countAll) continue;
            // 只看這個彙總自己路徑（來源模組、是否經明細參照）的隱藏欄位（#157）
            if (rollup.AggregateFieldId is { } agg && sourceHidden.Contains(agg)) hidden.Add(f.Id);
            else if (!sources.ConditionRefs.TryGetValue(f.Id, out var refs) || refs is null || refs.Overlaps(sourceHidden))
                hidden.Add(f.Id);
        }
        bool Leaks(Field f) => FormulaGraph.RefsOf(f).Overlaps(hidden) || (f.Config.ResultType == "currency" && !pricing)
            || (FormulaReferences.HasParent(f.Config.Formula) && (parentHidden is null || FormulaGraph.ParentRefsOf(f).Any(parentHidden)));
        foreach (var f in FormulaGraph.EvaluationOrder(module))
            if (Leaks(f)) hidden.Add(f.Id);
        // 停用的公式不在計算順序裡，但存過的值仍會由記錄與歷程回傳：連同啟用的公式反覆掃到沒有新增為止（引用鏈可能經過停用的公式）
        var formulas = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula).ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var f in formulas)
                if (!hidden.Contains(f.Id) && Leaks(f)) changed = hidden.Add(f.Id);
        } while (changed);
    }

    /// <summary>系統管理員的有效權限：全部動作、資料範圍 All、沒有隱藏或唯讀欄位（設計器預覽也用它）。</summary>
    public static EffectivePermissions ForSystemAdmin() =>
        Build(new HashSet<PermissionAction>(AllActions), DataScope.All, RecordScope.All, [], [], []);

    /// <summary>設計器（DYN00000）只需要動作軸。</summary>
    public static IReadOnlySet<PermissionAction> ResolveProgram(string programCode, PermissionInputs inputs) =>
        inputs.User.IsSystemAdmin ? new HashSet<PermissionAction>(AllActions) : Actions(programCode, inputs);

    private static HashSet<PermissionAction> Actions(string programCode, PermissionInputs inputs)
    {
        var rows = inputs.GroupPrivileges.Where(p => p.ProgramCode == programCode).Cast<ProgramPrivilege>().ToList();
        if (inputs.UserPrivilege is { } u && u.ProgramCode == programCode) rows.Add(u);
        return AllActions.Where(a => rows.Any(r => Has(r, a))).ToHashSet();
    }

    private static bool Has(ProgramPrivilege p, PermissionAction a) => a switch
    {
        PermissionAction.Read => p.CanRead,
        PermissionAction.Add => p.CanAdd,
        PermissionAction.Edit => p.CanEdit,
        PermissionAction.Delete => p.CanDelete,
        PermissionAction.PrintExport => p.CanPrint,
        PermissionAction.Pricing => p.CanAmt,
        _ => p.CanApprove
    };

    private static EffectivePermissions Build(
        HashSet<PermissionAction> actions, DataScope scope, RecordScope records,
        HashSet<long> hidden, HashSet<long> readOnly, HashSet<long> unselectable)
    {
        static string J<T>(IEnumerable<T> xs) => string.Join(",", xs.Order());
        var canonical = $"a:{J(actions.Select(a => (int)a))}|s:{(int)scope}|o:{records.Canonical()}"
                        + $"|h:{J(hidden)}|r:{J(readOnly)}|u:{J(unselectable)}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..8].ToLowerInvariant();
        return new EffectivePermissions(actions, scope, records, hidden, readOnly, unselectable, hash);
    }
}
