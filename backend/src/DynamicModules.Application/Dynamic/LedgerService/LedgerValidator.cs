using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.LedgerService;

/// <summary>分錄設定的結構驗證（設計 §6.1、§6.4）；錯誤鍵是 LedgerInput 的屬性名（camelCase）與 moduleKey。</summary>
public class LedgerValidator(IModuleRepository modules, ILedgerRepository ledgers, RequestLocale requestLocale, Common.Localization.IMessageCatalog messages)
{
    private static readonly FieldType[] Numeric = [FieldType.Integer, FieldType.Decimal, FieldType.Currency];

    public async Task<ServiceResult?> ValidateAsync(Module module, LedgerInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        void Err(string key, string message) => errors.TryAdd(key, [message]);

        if (!module.IsWritable() || module.Kind != ModuleKind.Standalone || ModuleRelations.IsDetail(module))
            Err("moduleKey", "流水帳必須是啟用中的獨立模組，不能是明細或擴充模組");
        if (module.Workflow is not null) Err("moduleKey", "有狀態流程的模組不能設為流水帳（流水帳建立後不能修改，狀態轉移沒有意義）");

        var details = (await modules.ListDetailModulesAsync(module.Key, ct)).Select(d => d.Child).ToList();
        var own = ActiveFields(module);
        var all = own.Values.Concat(details.SelectMany(ActiveFields).Select(kv => kv.Value)).ToDictionary(f => f.Id);

        var rev = own.GetValueOrDefault(input.ReversalFieldId);
        if (rev is not { Type: FieldType.Reference } || rev.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt || rt.Key != module.Key
            || rev.Config.Relation == ReferenceRelation.Detail || !rev.Config.ReadOnly || rev.Config.Required
            || rev.Config.OnDelete is not (null or ReferenceOnDelete.Restrict))
            Err("reversalFieldId", "沖銷欄位必須是本模組指向自己、設為唯讀、非必填、刪除時禁止（restrict）的參照欄位");

        var negate = input.Negate ?? [];
        foreach (var id in negate)
            if (!all.TryGetValue(id, out var f) || !Numeric.Contains(f.Type)) { Err("negate", "取負號的欄位必須是本模組或其明細模組的整數、小數或金額欄位"); break; }
        foreach (var pair in input.Swap ?? [])
        {
            // 一對必須在同一個模組：本模組，或同一個明細模組（明細列上互為相反的一對欄位）
            var home = details.Select(ActiveFields).Prepend(own).FirstOrDefault(m => pair is { Count: 2 } && m.ContainsKey(pair[0]) && m.ContainsKey(pair[1]));
            if (pair is not { Count: 2 } || pair[0] == pair[1] || home is null
                || home[pair[0]].Type != home[pair[1]].Type || !Numeric.Contains(home[pair[0]].Type))
            {
                Err("swap", "互換的欄位必須是本模組內、同型別的兩個不同數字欄位");
                break;
            }
        }
        var used = negate.Concat((input.Swap ?? []).SelectMany(p => p)).ToList();
        if (used.Distinct().Count() != used.Count) Err("negate", "同一個欄位不能同時出現在多處（取負號、互換）");

        // 一般參照的刪除行為必須 restrict；明細到表頭的參照例外（AddField 強制 Cascade，表頭不可刪所以不會執行）
        foreach (var m in details.Prepend(module))
            foreach (var f in ActiveFields(m).Values.Where(f => f is { Type: FieldType.Reference } && f.Config.Relation != ReferenceRelation.Detail))
                if (f.Config.OnDelete is not (null or ReferenceOnDelete.Restrict))
                {
                    Err("moduleKey", $"參照欄位「{f.LabelI18n.Resolve(requestLocale.Current)}」的刪除行為必須是禁止（restrict）；流水帳不能被連帶清空或刪除");
                    break;
                }

        // 分錄不能是彙總的父記錄（重算會改寫它）；明細彙總到表頭是允許的
        var detailKeys = details.Select(d => d.Key).ToHashSet();
        foreach (var f in own.Values.Where(f => f.Type == FieldType.Rollup && f.Config.Rollup is not null))
            if (await modules.GetByFieldIdAsync(f.Config.Rollup!.SourceFieldId, ct) is { } src && !detailKeys.Contains(src.Key))
            {
                Err("moduleKey", $"彙總欄位「{f.LabelI18n.Resolve(requestLocale.Current)}」會由其他模組的記錄重算，流水帳不能有這類欄位");
                break;
            }

        if (input.Balance is { } balance) await CheckBalanceAsync(module, own, balance, Err, ct);
        if (input.Allocation is { } allocation) await CheckAllocationAsync(module, own, allocation, Err, ct);

        return errors.Count > 0 ? ServiceResult.Invalid(errors) : null;
    }

    /// <summary>維度上限：技術限制（組鍵的 SQL 連結數），寫死。</summary>
    public const int MaxDims = 3;

    /// <summary>
    /// 設計器存檔沿用的既有佔用定義（設計器不送 allocation，結構沿用現值）：次數量欄位也要過同一條索引驗證（#535），
    /// 既有未索引的舊定義在重新存檔時擋下；套件來源照宣告驗，不走這裡。
    /// </summary>
    public static ServiceResult? CheckRetainedAlt(Module module, LedgerAllocation? retained) =>
        retained?.AltFieldId is { } alt && AltProblem(ActiveFields(module).GetValueOrDefault(alt)) is { } problem
            ? ServiceResult.Invalid("allocation.alt", MessageRef.Of(problem))
            : null;

    /// <summary>次數量欄位不合格的原因；型別對、只差索引時另外說要開哪個設定（#545）。</summary>
    private static string? AltProblem(Field? f) =>
        Quantity(f) ? null : IntegerOrDecimal(f) ? MessageText.LedgerAltIndex : MessageText.LedgerAltField;

    private static bool IntegerOrDecimal(Field? f) => f is { Type: FieldType.Integer or FieldType.Decimal };

    private static bool Quantity(Field? f) => IntegerOrDecimal(f) && Application.Dynamic.RecordService.RecordIndexer.ShouldIndex(f!);

    private static bool Dimension(Field? f) =>
        f is { Type: FieldType.Reference, Config.RefTarget.Kind: ReferenceTarget.ModuleKind } && f.Config.Relation is null or ReferenceRelation.Lookup;

    /// <summary>餘額（s2g4 C-06）：數量是本模組可篩選（有索引）的整數或小數；維度 1～3 個、本模組的一般參照、不重複；排除條件看維度指向模組的是非或下拉欄位。</summary>
    private async Task CheckBalanceAsync(Module module, Dictionary<long, Field> own, LedgerBalance b, Action<string, string> err, CancellationToken ct)
    {
        if (!Quantity(own.GetValueOrDefault(b.QtyFieldId))) err("balance.qty", Text(MessageText.LedgerQtyField));
        var dims = b.Dims ?? [];
        if (dims.Count is 0 or > MaxDims || dims.Distinct().Count() != dims.Count || dims.Any(id => !Dimension(own.GetValueOrDefault(id))))
        {
            err("balance.dims", Text(MessageText.LedgerDims, MaxDims));
            return;
        }
        if (b.UnitFieldId is { } unit)
        {
            var main = await modules.GetByKeyAsync(own[dims[0]].Config.RefTarget!.Key, includeChildren: true, ct);
            if (main?.Blocks.SelectMany(x => x.Fields).FirstOrDefault(f => f.Id == unit && f.Status == FieldStatus.Active) is not { Type: FieldType.Reference })
                err("balance.unit", Text(MessageText.LedgerUnitField));
        }
        var codes = new HashSet<string>();
        foreach (var x in b.Exclude ?? [])
        {
            if (x is null || !System.Text.RegularExpressions.Regex.IsMatch(x.Code ?? "", CodeFormats.ItemCode) || !codes.Add(x.Code!))
            {
                err("balance.exclude", Text(MessageText.LedgerExcludeCode));
                continue;
            }
            if (!dims.Contains(x.ViaFieldId)) { err("balance.exclude", Text(MessageText.LedgerExcludeVia)); continue; }
            var target = await modules.GetByKeyAsync(own[x.ViaFieldId].Config.RefTarget!.Key, includeChildren: true, ct);
            var field = target?.Blocks.SelectMany(f => f.Fields).FirstOrDefault(f => f.Id == x.FieldId && f.Status == FieldStatus.Active);
            var ok = field switch
            {
                _ when x.Before is not null => x.Before == LedgerExclude.BeforeToday
                    && (field is { Type: FieldType.Date } || field is { Type: FieldType.Formula, Config.ResultType: "date" }),
                { Type: FieldType.Boolean } => x.EqualsValue.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
                { Type: FieldType.Enum } => x.EqualsValue.ValueKind == System.Text.Json.JsonValueKind.String
                                           && field.Options.Any(o => $"opt_{o.Id}" == x.EqualsValue.GetString()),
                _ => false
            };
            if (!ok) err("balance.exclude", Text(MessageText.LedgerExcludeField));
            else if (x.OnlyIf is { } onlyIf && !await OnlyIfValidAsync(target!, onlyIf, ct)) err("balance.exclude", Text(MessageText.LedgerOnlyIfInvalid));
            else if (x.SoonDays is { } soon && (x.Before is null || !await SoonDaysValidAsync(target!, soon, ct))) err("balance.exclude", Text(MessageText.LedgerExcludeField));
        }
        // 依序建議（s2g5 C-06）：排序鍵的 via 是維度、field 是維度指向模組的啟用欄位，1 到 5 個
        if (b.Suggest is { } suggest)
        {
            if (suggest.Order is not { Count: > 0 and <= 5 }) { err("balance.suggest", Text(MessageText.LedgerSuggestKey)); return; }
            foreach (var k in suggest.Order)
            {
                if (k is null || !dims.Contains(k.ViaFieldId)
                    || await modules.GetByKeyAsync(own[k.ViaFieldId].Config.RefTarget!.Key, includeChildren: true, ct) is not { } target
                    || !target.Blocks.SelectMany(x => x.Fields).Any(f => f.Id == k.FieldId && f.Status == FieldStatus.Active))
                {
                    err("balance.suggest", Text(MessageText.LedgerSuggestKey));
                    break;
                }
                if (k.OnlyIf is { } onlyIf && !await OnlyIfValidAsync(target, onlyIf, ct))
                {
                    err("balance.suggest", Text(MessageText.LedgerOnlyIfInvalid));
                    break;
                }
            }
            // HTTP 入口直接綁 Domain 型別：null 元素、缺集合都要回驗證錯誤，不能走到解參考（最終審查 F契3）
            foreach (var fill in suggest.Fill ?? [])
                if (fill is null || fill.Dims is null || fill.When is null || fill.When.Any(w => w is null))
                    err("balance.suggest", Text(MessageText.LedgerSuggestFill, fill?.DimFieldId ?? 0));
                else if (!await FillValidAsync(own, dims, fill, ct))
                    err("balance.suggest", Text(MessageText.LedgerSuggestFill, fill.DimFieldId));
        }
    }

    /// <summary>
    /// 自動分配（s2g5 §10.4）：dim 所在模組是子表（明細的明細），dim 指向最後一個維度的模組、qty 是子表的數字欄位；
    /// need 是子表所屬明細列的數字欄位；dims 依序是明細列或表頭指向前面維度模組的參照；when 是明細列或表頭的布林或選項欄位。
    /// </summary>
    private async Task<bool> FillValidAsync(Dictionary<long, Field> own, List<long> dims, LedgerFill fill, CancellationToken ct)
    {
        static Field? Active(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
        static string? TargetOf(Field? f) => f is { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } t } ? t.Key : null;
        if (await modules.GetByFieldIdAsync(fill.DimFieldId, ct) is not { } sub
            || ModuleRelations.ParentKeyOf(sub) is not { } lineKey || await modules.GetByKeyAsync(lineKey, includeChildren: true, ct) is not { } line
            || ModuleRelations.ParentKeyOf(line) is not { } headerKey || await modules.GetByKeyAsync(headerKey, includeChildren: true, ct) is not { } header
            || ModuleRelations.IsDetail(header))
            return false;
        if (TargetOf(Active(sub, fill.DimFieldId)) != own[dims[^1]].Config.RefTarget!.Key) return false;
        if (Active(sub, fill.QtyFieldId) is not { Type: FieldType.Integer or FieldType.Decimal }) return false;
        if (Active(line, fill.NeedFieldId) is not { Type: FieldType.Integer or FieldType.Decimal or FieldType.Formula } need
            || (need.Type == FieldType.Formula && need.Config.ResultType == "date")) return false;
        if (fill.Dims.Count != dims.Count - 1) return false;
        for (var i = 0; i < fill.Dims.Count; i++)
            if (TargetOf(Active(line, fill.Dims[i]) ?? Active(header, fill.Dims[i])) != own[dims[i]].Config.RefTarget!.Key) return false;
        foreach (var w in fill.When)
        {
            var field = Active(line, w.FieldId) ?? Active(header, w.FieldId);
            var ok = field switch
            {
                { Type: FieldType.Boolean } => w.EqualsValue.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
                { Type: FieldType.Enum } => w.EqualsValue.ValueKind == System.Text.Json.JsonValueKind.String && field.Options.Any(o => $"opt_{o.Id}" == w.EqualsValue.GetString()),
                _ => false
            };
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>
    /// 成立前提（s2g5 審查 R8）：Ref 是維度目標模組啟用中的參照動態模組欄位；Field 是它指向模組啟用中的布林（比較值布林）或選項欄位（比較值是它的選項）。
    /// </summary>
    private async Task<bool> OnlyIfValidAsync(Module dimTarget, LedgerOnlyIf onlyIf, CancellationToken ct)
    {
        if (dimTarget.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == onlyIf.RefFieldId && f.Status == FieldStatus.Active)
                is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } refTarget }
            || await modules.GetByKeyAsync(refTarget.Key, includeChildren: true, ct) is not { } next) return false;
        return next.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == onlyIf.FieldId && f.Status == FieldStatus.Active) switch
        {
            { Type: FieldType.Boolean } => onlyIf.EqualsValue.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
            { Type: FieldType.Enum } f => onlyIf.EqualsValue.ValueKind == System.Text.Json.JsonValueKind.String
                                          && f.Options.Any(o => $"opt_{o.Id}" == onlyIf.EqualsValue.GetString()),
            _ => false
        };
    }

    /// <summary>快到期門檻（最終審查 F前2）：Ref 是目標模組啟用中的參照動態模組欄位；Field 是它指向模組啟用中的整數或小數欄位。</summary>
    private async Task<bool> SoonDaysValidAsync(Module dimTarget, LedgerSoonDays soon, CancellationToken ct) =>
        dimTarget.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == soon.RefFieldId && f.Status == FieldStatus.Active)
            is { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } refTarget }
        && await modules.GetByKeyAsync(refTarget.Key, includeChildren: true, ct) is { } next
        && next.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == soon.FieldId && f.Status == FieldStatus.Active && f.Type is FieldType.Integer or FieldType.Decimal);

    /// <summary>佔用（s2g4 C-06）：被佔用的是另一本有餘額的分錄；維度依序對應餘額的前幾個維度（s2g5 起可以較少）、指向同一個模組；數量、次數量是本模組的數字欄位。</summary>
    private async Task CheckAllocationAsync(Module module, Dictionary<long, Field> own, LedgerAllocationInput a, Action<string, string> err, CancellationToken ct)
    {
        if (a.Guard?.Severity is not (LedgerGuard.Warn or LedgerGuard.Block)) err("allocation.guard", Text(MessageText.LedgerGuardSeverity));
        if (!Quantity(own.GetValueOrDefault(a.QtyFieldId))) err("allocation.qty", Text(MessageText.LedgerQtyField));
        // 次數量與數量一樣靠索引加總（#535）：必須可篩選或可排序，否則釋放時會漏算
        if (a.AltFieldId is { } alt && AltProblem(own.GetValueOrDefault(alt)) is { } problem)
            err("allocation.alt", Text(problem));
        var balanceModule = a.BalanceModuleKey == module.Key ? null : await modules.GetByKeyAsync(a.BalanceModuleKey ?? "", includeChildren: true, ct);
        var balance = balanceModule is null ? null : (await ledgers.GetByModuleAsync(balanceModule.Id, ct))?.Definition.Balance;
        if (balanceModule is null || balance is null) { err("allocation.balanceModuleKey", Text(MessageText.LedgerBalanceMissing)); return; }
        var balanceFields = ActiveFields(balanceModule);
        var dims = a.Dims ?? [];
        var ok = dims.Count >= 1 && dims.Count <= balance.Dims.Count && dims.Distinct().Count() == dims.Count;
        for (var i = 0; ok && i < dims.Count; i++)
            ok = Dimension(own.GetValueOrDefault(dims[i])) && balanceFields.GetValueOrDefault(balance.Dims[i]) is { } bf
                 && own[dims[i]].Config.RefTarget!.Key == bf.Config.RefTarget?.Key;
        if (!ok) err("allocation.dims", Text(MessageText.LedgerAllocationDimsPrefix));   // 審查 S4：D-98 放寬成前綴，訊息跟著改
    }

    private string Text(string key, params object[] args) => messages.Get(requestLocale.Current, key, args);

    private static Dictionary<long, Field> ActiveFields(Module m) =>
        m.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
}
