using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.AutoNumbers;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentValidation;

namespace DynamicModules.Application.Dynamic.FieldService.Data;

public static partial class FieldRules
{
    /// <summary>文字欄位長度上限可以設到多大。</summary>
    public const int MaxTextFieldLength = 4000;
    /// <summary>參照帶值的對應筆數、參照守衛可列的狀態數上限。</summary>
    public const int MaxFillRows = 30, MaxGuardOptions = 50;
    public static readonly string MaxLengthError = $"長度上限只適用文字欄位，文字欄位最多 {MaxTextFieldLength}";
    /// <summary>區塊每列欄數超過政策 form.maxColumns 的生效值。</summary>
    public static string TooManyColumns(int max) => $"每列欄數最多 {max}";
    public const string FilterError = "此欄位型別不支援篩選";
    public const string SortError = "此欄位型別不支援排序";
    public const string ComputedError = "系統計算欄位不能設定必填、預設值、唯讀或長度";
    public const string AutoNumberFormatError = "自動編號格式不正確";
    public const string ResultTypeError = "結果型別必須是 number、currency 或 date";

    /// <summary>公式欄位可用的結果型別（設計器與套件驗證共用）；來源是內嵌的 shared/formula-result-types.json，前端讀同一個檔。</summary>
    public static readonly IReadOnlyList<string> FormulaResultTypes = ReadFormulaResultTypes();
    public static bool IsFormulaResultType(string? resultType) => resultType is not null && FormulaResultTypes.Contains(resultType);
    /// <summary>小數位數的技術上限（索引換算與顯示格式）；欄位 Scale 與報表量值的小數位數共用。</summary>
    public const int MaxScale = 6;
    public static readonly string ScaleError = $"小數位數只適用數值欄位，範圍 0 到 {MaxScale}";

    public const string ReferenceFixedError = "參照欄位不能設定預設值、長度、小數位、格式或排序";
    public const string RefTargetError = "參照目標不正確";
    public const string RefTargetLockedError = "參照目標建立後不能更改";
    public const string OnDeleteTargetError = "刪除方式只能用在參照動態模組的欄位";
    public const string SetNullRequiredError = "刪除時清空不能用在必填欄位";

    public const string RelationLockedError = "明細設定建立後不能更改";
    public const string ScopeError = "只有明細模組的自動編號可以在表頭內編號";
    public const string ScopeFormatError = "在表頭內編號的格式不能含日期";
    public const string ScopeLockedError = "在表頭內編號建立後不能更改";

    public const string DefaultTodayTypeError = "只有日期欄位可以預設今天";
    public const string DefaultTodayExclusiveError = "預設今天與預設值只能擇一";
    public const string ParentDefaultNotDetailError = "只有明細模組的欄位可以帶表頭的值";
    public const string ParentDefaultFieldError = "表頭欄位不存在、未啟用或型別不同";
    public const string ParentDefaultExclusiveError = "帶表頭的值不能同時設定預設值或預設今天";

    private static readonly HashSet<FieldType> ParentDefaultTypes =
    [
        FieldType.Text, FieldType.Textarea, FieldType.Integer, FieldType.Decimal, FieldType.Currency, FieldType.Percent,
        FieldType.Date, FieldType.DateTime, FieldType.Time, FieldType.Boolean, FieldType.Email, FieldType.Phone,
        FieldType.Url, FieldType.User
    ];

    /// <summary>
    /// 名稱或標籤：新增時依政策 locale.requiredText 檢查必填語系；修改時只檢查格式，必填語系由 handler 載入舊值後檢查（改了才檢查，§3.5）。
    /// <paramref name="guard"/> 為 null（樣板建立檢視）時沿用套件規則：必須有繁體中文（判斷 12）。
    /// </summary>
    public static void ValidLabel<T>(this IRuleBuilder<T, I18nText> rule, RequiredTextGuard? guard, bool isNew) =>
        rule.Custom((v, ctx) =>
        {
            var subject = MessageRef.Of(MessageText.SubjectName);
            var error = guard is null
                ? (v is not null && v.IsWellFormed(out _) && v.HasText(I18nText.FallbackLocale)
                    ? null : RequiredTextGuard.MissingMessage(subject, PackageTextScope.RequiredLocales))
                : isNew ? guard.CheckRef(v, null, subject) : guard.CheckWellFormedRef(v, subject);
            if (error is not null) ctx.AddFailure(MessageRuleExtensions.RefFailure(ctx.PropertyPath, error));
        });

    /// <summary>系統計算欄位：公式、自動編號與彙總，值由系統產生、不接受輸入。</summary>
    public const string AttachmentInDetailError = "明細模組不支援附件欄位，請放在表頭模組";

    public static bool IsComputed(FieldType type) => type is FieldType.Formula or FieldType.AutoNumber or FieldType.Rollup;

    /// <summary>依型別檢查 MaxLength、Scale、IsFilterable、IsSortable；DefaultValue 需要選項與使用者，留給 handler。</summary>
    public static void ValidateConfig<T>(FieldType type, FieldConfig? config, ValidationContext<T> ctx)
    {
        if (config is null)
        {
            ctx.AddFailure("Config", "必須提供欄位設定");
            return;
        }

        if (type == FieldType.Reference)
        {
            if (config.DefaultValue is not null || config.MaxLength is not null || config.Precision is not null
                || config.Scale is not null || config.Format is not null || config.Formula is not null || config.IsSortable)
                ctx.AddFailure("Config", ReferenceFixedError);
            return;
        }

        if (IsComputed(type))
        {
            if (config.Required || config.ReadOnly || config.DefaultValue is not null || config.MaxLength is not null)
                ctx.AddFailure("Config", ComputedError);
            if (type == FieldType.AutoNumber && !AutoNumberFormat.TryParse(config.Format, out _))
                ctx.AddFailure("Config.Format", AutoNumberFormatError);
            if (type == FieldType.Formula)
            {
                if (!IsFormulaResultType(config.ResultType))
                    ctx.AddFailure("Config.ResultType", ResultTypeError);
            }
        }

        if (config.MaxLength is { } max && !IsComputed(type))
        {
            var limit = type switch { FieldType.Text => MaxTextFieldLength, FieldType.Textarea => int.MaxValue, _ => 0 };
            if (max < 1 || max > limit) ctx.AddFailure("Config.MaxLength", MaxLengthError);
        }

        var scaleAllowed = type is FieldType.Decimal or FieldType.Currency or FieldType.Percent
            || (type == FieldType.Formula && config.ResultType != "date")
            || type == FieldType.Rollup; // 彙總的 Scale 由伺服器推得覆蓋，這裡只擋範圍
        if (config.Scale is { } scale && (!scaleAllowed || scale is < 0 or > MaxScale))
            ctx.AddFailure("Config.Scale", ScaleError);

        // 格式樣式（s3c K-10）：只給文字欄位；NonBacktracking 編譯得過、長度在技術上限內（設計 §21 可寫死清單）
        if (config.Pattern is not null)
        {
            if (type != FieldType.Text) ctx.AddFailure(Common.Behaviors.MessageRuleExtensions.TextFailure("Config.Pattern", MessageText.FieldPatternNotText));
            else if (!Domain.Text.TextPattern.IsValid(config.Pattern))
                ctx.AddFailure(Common.Behaviors.MessageRuleExtensions.TextFailure("Config.Pattern", MessageText.FieldPatternInvalid, Domain.Text.TextPattern.MaxLength));
        }

        if (config.IsFilterable && !FieldTypeCapabilities.SupportsFilter(type))
            ctx.AddFailure("Config.IsFilterable", FilterError);

        if (config.IsSortable && !FieldTypeCapabilities.SupportsSort(type))
            ctx.AddFailure("Config.IsSortable", SortError);
    }

    /// <summary>目標必須是存在的 Standalone 模組，或已登錄的實體。</summary>
    public static async Task<bool> IsValidRefTargetAsync(
        ReferenceTarget? target, IModuleRepository modules, ReferenceProviderRegistry providers, CancellationToken ct) =>
        target switch
        {
            { Kind: ReferenceTarget.ModuleKind } => await modules.GetByKeyAsync(target.Key, includeChildren: true, ct)
                is { Kind: ModuleKind.Standalone } t && !ModuleRelations.IsDetail(t),
            { Kind: ReferenceTarget.EntityKind } => providers.Get(target.Key) is not null,
            _ => false
        };

    /// <summary>明細追溯（pb1 設計 D-17）的目標：存在、獨立且是其他模組明細的模組。一般參照不能指向明細模組，只有明細追溯例外。</summary>
    public static async Task<bool> IsValidLineTraceTargetAsync(ReferenceTarget? target, IModuleRepository modules, CancellationToken ct) =>
        target is { Kind: ReferenceTarget.ModuleKind }
        && await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is { Kind: ModuleKind.Standalone } t && ModuleRelations.IsDetail(t);

    /// <summary>
    /// 明細追溯的建欄規則（D-17）：設計器不能新增或改成明細追溯（只能由套件或整合宣告）；必須唯讀。不是明細追溯時回 null。
    /// <paramref name="designer"/> 是設計器送來的請求；<paramref name="wasLineTrace"/> 是修改前已是明細追溯（新增傳 false）。
    /// </summary>
    public static ServiceResult? CheckLineTrace(FieldConfig config, bool designer, bool wasLineTrace)
    {
        // 表頭追溯（s3c K-04）：同明細追溯只能由套件宣告；值由使用者挑選（一般參照的挑選、守衛照用）。
        // s3c5 起可以手選（linePick 的表頭模式），derive 只跟著 linePick 一起用（套件格式 35 把關）
        if (config.Relation == ReferenceRelation.HeaderTrace && designer && !wasLineTrace)
            return InvalidRef("Config.Relation", MessageText.FieldHeaderTraceDesignerLocked);
        if (config.Relation == ReferenceRelation.HeaderTrace)
            return config.Derive is not null && config.LinePick is null ? Invalid(LinePickKey, "只有明細追溯欄位可以設定可手選與帶入") : null;
        if (config.Relation != ReferenceRelation.LineTrace)
            return config.LinePick is null && config.Derive is null ? null : Invalid(LinePickKey, "只有明細追溯欄位可以設定可手選與帶入");
        if (designer && !wasLineTrace) return InvalidRef("Config.Relation", MessageText.FieldLineTraceDesignerLocked);
        if (CheckLineTraceValueSettings(config) is { } valueSetting) return valueSetting;
        // 可手選（s2e 設計 §4.3）：不可唯讀；沒有 linePick 的照 D-17 必須唯讀，可帶 derive 只鎖不推得（s2g1 C-19）
        if (config.LinePick is not null)
            return config.ReadOnly ? InvalidRef("Config.ReadOnly", MessageText.FieldLinePickDesignerLocked) : null;
        return config.ReadOnly ? null : InvalidRef("Config.ReadOnly", MessageText.FieldLineTraceReadOnly);
    }

    /// <summary>
    /// 明細追溯欄位不收的設定（D-17：值只能由轉換寫入）：預設值、帶入表頭欄位、帶值、參照守衛、上層過濾、帶值鏈。唯一一份清單：
    /// Key 是套件原文的設定鍵（<c>AppPackageValidator</c> 格式 13 檢查用），IsSet 判斷設計器或整合送來的設定有沒有設（審查 S3、T6 建議 9）。
    /// </summary>
    public static readonly IReadOnlyList<(string Key, Func<FieldConfig, bool> IsSet)> LineTraceValueSettings =
    [
        ("defaultValue", c => c.DefaultValue is { ValueKind: not JsonValueKind.Null }),
        ("parentDefaultField", c => c.ParentDefaultFieldId is not null),
        ("fill", c => c.Fill is not null),
        ("refGuard", c => c.RefGuard is not null),
        ("parentFilter", c => c.ParentFilter is not null),
        ("defaultChain", c => c.DefaultChain is { Count: > 0 }),
    ];

    /// <summary>設定裡有 <see cref="LineTraceValueSettings"/> 任一項時回 400；呼叫端先確認欄位是明細追溯。</summary>
    public static ServiceResult? CheckLineTraceValueSettings(FieldConfig config) =>
        LineTraceValueSettings.Any(s => s.IsSet(config)) ? InvalidRef("Config", MessageText.FieldLineTraceValueSetting) : null;

    internal static ServiceResult InvalidRef(string key, string messageKey) =>
        ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { [key] = [MessageRef.Of(messageKey)] });

    /// <summary>參照欄位的目標與刪除方式；targetOk 由 handler 查好。</summary>
    public static ServiceResult? CheckReference(FieldConfig config, bool targetOk)
    {
        if (config.RefTarget is null || !targetOk) return Invalid("Config.RefTarget", RefTargetError);
        if (config.OnDelete is not null && config.RefTarget.Kind != ReferenceTarget.ModuleKind)
            return Invalid("Config.OnDelete", OnDeleteTargetError);
        if (config.OnDelete == ReferenceOnDelete.SetNull && config.Required)
            return Invalid("Config.OnDelete", SetNullRequiredError);
        return null;
    }

    /// <summary>
    /// 參照欄位要設為明細時的檢查，依序回報第一個成立的原因。目標不存在等一般錯誤放行，交給 CheckReference。
    /// module 是欄位所在的模組（未來的明細模組）。
    /// </summary>
    /// <param name="subLines">
    /// 積木包安裝與升級（非設計器）傳 true：允許明細子表（s2g5 C-05，表頭 → 明細 → 子表，最多兩層）。設計器不能建立子表關係（結構類設定只由積木包宣告）。
    /// </param>
    public static async Task<ServiceResult?> CheckDetailAsync(
        Module module, FieldConfig config, IModuleRepository modules, IRecordRepository records, CancellationToken ct, bool subLines = false)
    {
        static ServiceResult NotDetail(string reason) => Invalid("Config.Relation", $"這個欄位不能設為明細：{reason}");

        if (config.RefTarget is null) return null;
        if (config.RefTarget.Kind == ReferenceTarget.EntityKind) return NotDetail("只能參照動態模組");
        if (config.RefTarget.Kind != ReferenceTarget.ModuleKind) return null;
        if (await modules.GetByKeyAsync(config.RefTarget.Key, includeChildren: true, ct) is not { } parent) return null;

        var parentIsDetail = ModuleRelations.IsDetail(parent);
        if (parent.Kind == ModuleKind.Extension || parent.Id == module.Id || (parentIsDetail && !subLines))
            return NotDetail("表頭模組不能是擴充模組或其他模組的明細");
        if (parentIsDetail && await FieldRules.ParentOfAsync(parent, modules, ct) is { } grand && ModuleRelations.IsDetail(grand))
            return InvalidRef("Config.Relation", MessageText.SubLineDepthExceeded);
        if (module.Blocks.SelectMany(b => b.Fields).Any(f => f is { Type: FieldType.Reference, Config.Relation: ReferenceRelation.Detail }))
            return NotDetail("這個模組已經有表頭");
        if (await records.AnyByModuleAsync(module.Id, ct)) return NotDetail("這個模組已經有資料");
        var own = await modules.ListDetailModulesAsync(module.Key, ct);
        if (own.Count > 0 && !subLines) return NotDetail("這個模組有自己的明細，不能再當明細");
        if (own.Count > 0)
        {
            if (parentIsDetail) return InvalidRef("Config.Relation", MessageText.SubLineDepthExceeded);
            foreach (var (child, _) in own)
                if ((await modules.ListDetailModulesAsync(child.Key, ct)).Count > 0) return InvalidRef("Config.Relation", MessageText.SubLineDepthExceeded);
        }
        if (await modules.IsReferencedAsync(module.Key, ct)) return NotDetail("這個模組被其他欄位參照");
        if (module.Kind == ModuleKind.Extension) return NotDetail("擴充模組不能當明細");
        return null;
    }

    /// <summary>Scope 只能是 parent，且只能用在明細模組的自動編號；表頭內編號的格式不能含日期。</summary>
    public static ServiceResult? CheckScope(Module module, FieldType type, FieldConfig config)
    {
        if (config.Scope is null) return null;
        if (config.Scope != "parent" || type != FieldType.AutoNumber || !ModuleRelations.IsDetail(module))
            return Invalid("Config.Scope", ScopeError);
        if (AutoNumberFormat.TryParse(config.Format, out var format) && format.PeriodKey(new DateTime(2000, 1, 1)).Length > 0)
            return Invalid("Config.Format", ScopeFormatError);
        return null;
    }

    /// <summary>
    /// 彙總欄位：來源、彙總對象、函數、條件依序檢查，通過時回傳寫入 ResultType、Scale 後的設定。
    /// module 是彙總欄位所在的模組（父記錄模組）。
    /// </summary>
    public static async Task<(ServiceResult? Error, FieldConfig Config)> CheckRollupAsync(
        Module module, FieldConfig config, IModuleRepository modules, FieldTypeRegistry registry, CancellationToken ct)
    {
        static (ServiceResult?, FieldConfig) Bad(FieldConfig c, string reason) =>
            (Invalid("Config.Rollup", $"彙總設定不正確：{reason}"), c);

        const string RollupOfRollup = "不能彙總另一個彙總欄位或引用它的公式";
        var cfg = config.Rollup;
        var source = cfg is null ? null : await modules.GetByFieldIdAsync(cfg.SourceFieldId, ct);
        var sourceField = source?.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == cfg!.SourceFieldId);
        if (cfg is null || source is null || sourceField is not
            { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } target }
            || target.Key != module.Key)
            return Bad(config, "來源欄位必須是指向這個模組的參照欄位");

        if (cfg.Function == RollupFunction.Count)
        {
            if (cfg.AggregateFieldId is not null) return Bad(config, "筆數不需要彙總欄位");
            // 條件與加總同一套檢查（#156 審查必修 2：原本提前返回，條件可以引用來源模組的彙總）
            return await CheckRollupConditionAsync(source, cfg, modules, registry, ct) is { } reason
                ? Bad(config, reason)
                : (null, config with { ResultType = "number", Scale = 0 });
        }
        if (cfg.AggregateFieldId is null) return Bad(config, "必須指定彙總欄位");

        var aggregate = source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == cfg.AggregateFieldId);
        if (aggregate is not { Status: FieldStatus.Active }) return Bad(config, "彙總欄位必須是來源模組的數字或日期欄位");
        if (ModuleRelations.DependsOnRollup(source, aggregate)) return Bad(config, RollupOfRollup);
        if (aggregate.Type is not (FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent
            or FieldType.Date or FieldType.Formula))
            return Bad(config, "彙總欄位必須是來源模組的數字或日期欄位");

        var isDate = aggregate.Type == FieldType.Date || (aggregate.Type == FieldType.Formula && aggregate.Config.ResultType == "date");
        if (isDate && cfg.Function == RollupFunction.Sum) return Bad(config, "加總不能用在日期欄位");

        if (await CheckRollupConditionAsync(source, cfg, modules, registry, ct) is { } conditionError) return Bad(config, conditionError);

        var isCurrency = aggregate.Type == FieldType.Currency || (aggregate.Type == FieldType.Formula && aggregate.Config.ResultType == "currency");
        return (null, config with
        {
            ResultType = isCurrency ? "currency" : isDate ? "date" : "number",
            Scale = isDate ? null : aggregate.Config.Scale ?? (aggregate.Type == FieldType.Integer ? 0 : 2)
        });
    }

    /// <summary>彙總條件：要能解析、不能引用來源模組的彙總欄位或引用它的公式；通過回 null，否則回原因。</summary>
    private static async Task<string?> CheckRollupConditionAsync(
        Module source, RollupConfig cfg, IModuleRepository modules, FieldTypeRegistry registry, CancellationToken ct)
    {
        if (cfg.Condition is not { ValueKind: JsonValueKind.Object } condition) return null;
        var parsed = ConditionParser.Parse(condition, source, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
        if (parsed.Error is not null) return $"條件不正確：{parsed.Error}";
        return parsed.Node is not null && ConditionFields.Collect(parsed.Node).Any(f => ModuleRelations.DependsOnRollup(source, f))
            ? "條件不正確：不能使用彙總欄位或引用它的公式"
            : null;
    }

    /// <summary>用該型別處理器正規化預設值；失敗回 400（鍵 Config.DefaultValue），成功回正規化後的設定。</summary>
    public static ServiceResult? CheckDefault(
        FieldTypeRegistry registry, Field field, FieldConfig config, HashSet<string> userIds, out FieldConfig normalized)
    {
        normalized = config;
        if (config.DefaultValue is null) return null;

        var active = field.Options.Where(o => o.Active).Select(o => o.Id).ToHashSet();
        var all = field.Options.Select(o => o.Id).ToHashSet();
        var sequence = field.Options.ToDictionary(o => o.Id, o => o.Sequence);
        var ctx = new FieldTypeContext(active, all, sequence, field.Config.DefaultValue, userIds);
        var probe = new Field { Id = field.Id, Type = field.Type, Config = config, Options = field.Options };
        var result = registry.Get(field.Type).Normalize(config.DefaultValue, probe, ctx);
        if (!result.IsValid)
            return ServiceResult.Invalid("Config.DefaultValue", MessageRef.Of(result));

        normalized = config with { DefaultValue = result.Value };
        return null;
    }

    /// <summary>module 是明細模組時回它的表頭模組，否則 null。</summary>
    public static async Task<Module?> ParentOfAsync(Module module, IModuleRepository modules, CancellationToken ct) =>
        ModuleRelations.ParentKeyOf(module) is { } key ? await modules.GetByKeyAsync(key, includeChildren: true, ct) : null;

    /// <summary>預設今天與帶表頭的值；parent 是明細模組的表頭，非明細模組傳 null。</summary>
    public static ServiceResult? CheckDynamicDefaults(Module module, Field field, FieldConfig config, Module? parent)
    {
        if (config.DefaultToday)
        {
            if (field.Type != FieldType.Date) return Invalid("Config.DefaultToday", DefaultTodayTypeError);
            if (config.DefaultValue is not null) return Invalid("Config.DefaultToday", DefaultTodayExclusiveError);
        }
        if (config.ParentDefaultFieldId is not { } parentFieldId) return null;

        if (parent is null || !ModuleRelations.IsDetail(module))
            return Invalid("Config.ParentDefaultFieldId", ParentDefaultNotDetailError);
        if (config.DefaultValue is not null || config.DefaultToday)
            return Invalid("Config.ParentDefaultFieldId", ParentDefaultExclusiveError);
        var source = parent.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == parentFieldId);
        if (source is not { Status: FieldStatus.Active } || source.Type != field.Type || !ParentDefaultTypes.Contains(field.Type))
            return Invalid("Config.ParentDefaultFieldId", ParentDefaultFieldError);
        return null;
    }

    public const string FillKey = "Config.Fill";

    /// <summary>
    /// 帶值設定（Config.Fill）：本欄必須是參照動態模組的欄位；每筆對應的來源欄位屬於目標模組、目的欄位屬於本模組，
    /// 型別相容、目的欄位不重複也不是系統計算欄位；lock 模式的目的欄位必須是唯讀。fieldId 為 0 表示新欄位。
    /// </summary>
    public static async Task<ServiceResult?> CheckFillAsync(
        Module module, Field field, long fieldId, FieldConfig config, IModuleRepository modules, LocaleContext lc, CancellationToken ct)
    {
        if (config.Fill is not { } fill) return null;
        var parent = fill.Map.Any(m => m.Convert is not null) ? await ParentOfAsync(module, modules, ct) : null;
        if (field.Type != FieldType.Reference || config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target)
            return Invalid(FillKey, "只有參照動態模組的欄位可以設定帶值");
        if (fill.Mode is not (FillConfig.Lock or FillConfig.Default)) return Invalid(FillKey, "帶值方式只能是 lock 或 default");
        if (fill.Map is not { Count: > 0 and <= MaxFillRows }) return Invalid(FillKey, $"帶值至少要有一筆對應，最多 {MaxFillRows} 筆");
        var source = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        if (source is null) return Invalid(FillKey, "找不到參照目標模組");

        var from = source.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var to = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
        var seen = new HashSet<long>();
        foreach (var m in fill.Map)
        {
            if (!from.TryGetValue(m.From, out var src)) return Invalid(FillKey, "來源欄位不屬於參照目標模組，或未啟用");
            if (!to.TryGetValue(m.To, out var dst) || (fieldId != 0 && dst.Id == fieldId))
                return Invalid(FillKey, "目的欄位不屬於本模組、未啟用，或是參照欄位自己");
            if (!seen.Add(m.To)) return Invalid(FillKey, "同一個目的欄位不能有兩筆對應");
            if (IsComputed(dst.Type) || dst.Type == FieldType.Reference) return Invalid(FillKey, "目的欄位不能是系統計算欄位或參照欄位");
            if (!CopyCompatible(src, dst)) return Invalid(FillKey, "來源與目的欄位型別不相容");
            if (m.Convert is { } convert && CheckFillConvert(module, parent, src, dst, convert) is { } badConvert) return Invalid(FillKey, badConvert);
            if (fill.Mode == FillConfig.Lock && !dst.Config.ReadOnly)
                return Invalid(FillKey, $"鎖定帶值的目的欄位必須先設為唯讀：{dst.LabelI18n.Resolve(lc)}");
        }
        return null;
    }

    /// <summary>帶值換算（tx1a §8.5）：來源與目的欄位是數字，因數是本模組（或表頭，明細模組用）啟用中的數字欄位，至少一個因數。</summary>
    private static string? CheckFillConvert(Module module, Module? parent, Field src, Field dst, FillConvert convert)
    {
        static bool Numeric(Field f) => f.Type is FieldType.Integer or FieldType.Decimal or FieldType.Currency;
        if (!Numeric(src) || !Numeric(dst)) return "帶值換算的來源與目的欄位必須是整數、小數或金額欄位";
        if (convert.Multiply is null && convert.Divide is null) return "帶值換算至少要有一個因數";
        foreach (var factor in new[] { convert.Multiply, convert.Divide }.OfType<FillFactor>())
        {
            var holder = factor.Parent ? parent : module;
            var field = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == factor.FieldId && f.Status == FieldStatus.Active);
            if (field is null || !(Numeric(field) || field.Type == FieldType.Formula && field.Config.ResultType is "number" or "currency"))
                return "帶值換算的因數必須是本模組（或表頭）啟用中的數字欄位";
        }
        return null;
    }

    public const string RefGuardKey = "Config.RefGuard";

    /// <summary>一個參照欄位最多幾個守衛條件（技術上限）。</summary>
    public const int MaxRefGuards = 5;

    /// <summary>
    /// 參照目標狀態守衛（Config.RefGuard）：只能設在參照動態模組的欄位；FieldId 是目標模組啟用中的下拉欄位，
    /// OptionIds 至少一個，且都屬於該欄位。
    /// </summary>
    public static async Task<ServiceResult?> CheckRefGuardAsync(Field field, FieldConfig config, IModuleRepository modules, CancellationToken ct)
    {
        if (config.RefGuard is not { } guards) return null;
        if (field.Type != FieldType.Reference || config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target)
            return Invalid(RefGuardKey, "只有參照動態模組的欄位可以設定目標狀態守衛");
        if (guards is not { Count: > 0 and <= MaxRefGuards }) return Invalid(RefGuardKey, $"守衛條件至少一個、至多 {MaxRefGuards} 個");
        var targetModule = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        if (targetModule is null) return Invalid(RefGuardKey, "找不到參照目標模組");
        foreach (var guard in guards)
        {
            if (guard.IsBoolean)
            {
                if (guard.OptionIds is { Count: > 0 }) return Invalid(RefGuardKey, "布林守衛條件不能同時指定允許的狀態");
                if (!targetModule.Blocks.SelectMany(b => b.Fields).Any(f => f.Id == guard.FieldId && f.Status == FieldStatus.Active && f.Type == FieldType.Boolean))
                    return Invalid(RefGuardKey, "布林守衛欄位必須是目標模組啟用中的布林欄位");
                continue;
            }
            if (guard.OptionIds is not { Count: > 0 and <= MaxGuardOptions } || guard.OptionIds.Distinct().Count() != guard.OptionIds.Count)
                return Invalid(RefGuardKey, $"允許的狀態至少一個、至多 {MaxGuardOptions} 個，不能重複");
            var status = targetModule.Blocks.SelectMany(b => b.Fields)
                .FirstOrDefault(f => f.Id == guard.FieldId && f.Status == FieldStatus.Active && f.Type == FieldType.Enum);
            if (status is null) return Invalid(RefGuardKey, "守衛欄位必須是目標模組啟用中的下拉欄位");
            if (guard.OptionIds.Any(id => status.Options.All(o => o.Id != id)))
                return Invalid(RefGuardKey, "允許的狀態必須是守衛欄位的選項");
        }
        return null;
    }

    public const string ParentFilterKey = "Config.ParentFilter";

    /// <summary>
    /// 上層過濾（Config.ParentFilter）：本欄參照動態模組（不是明細連到表頭的欄位）；上層是本模組（header 時是表頭模組）啟用中的
    /// 另一個參照欄位；比對欄位是參照目標模組啟用中的參照欄位，兩者參照同一個對象；不能形成循環。fieldId 為 0 表示新欄位。
    /// </summary>
    public static async Task<ServiceResult?> CheckParentFilterAsync(
        Module module, Field field, long fieldId, FieldConfig config, IModuleRepository modules, CancellationToken ct)
    {
        if (config.ParentFilter is not { } filter) return null;
        static ServiceResult Bad(string key) => ServiceResult.Invalid(ParentFilterKey, MessageRef.Of(key));
        if (field.Type != FieldType.Reference || config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target
            || config.Relation == ReferenceRelation.Detail)
            return Bad(MessageText.RefParentFilterNotAllowed);

        var own = module.Blocks.SelectMany(b => b.Fields).ToList();
        if (filter.Scope is not (null or ParentFilterConfig.HeaderScope)) return Bad(MessageText.RefParentSourceInvalid);
        var holder = filter.OnHeader ? await ParentOfAsync(module, modules, ct) : module;
        var source = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == filter.SourceFieldId);
        if (source is not { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget.Kind: ReferenceTarget.ModuleKind }
            || source.Config.Relation == ReferenceRelation.Detail || (fieldId != 0 && source.Id == fieldId))
            return Bad(MessageText.RefParentSourceInvalid);

        var candidates = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        var matching = candidates?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == filter.TargetFieldId);
        if (matching is not { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: not null })
            return Bad(MessageText.RefParentTargetInvalid);
        if (matching.Config.RefTarget != source.Config.RefTarget) return Bad(MessageText.RefParentTargetMismatch);

        // 沿本模組的上層鏈往上走，走回自己就是循環（表頭欄位的上層不會指回明細，鏈到表頭就結束）
        if (fieldId != 0 && !filter.OnHeader)
        {
            var seen = new HashSet<long>();
            for (var next = source; next is not null && seen.Add(next.Id);)
            {
                if (next.Config.ParentFilter is not { OnHeader: false } up) break;
                if (up.SourceFieldId == fieldId) return Bad(MessageText.RefParentCycle);
                next = own.FirstOrDefault(f => f.Id == up.SourceFieldId);
            }
        }
        return null;
    }

    /// <summary>兩邊型別相同；自動編號可帶進文字；公式、彙總依結果型別帶進同類欄位。選項不能帶（選項 Id 每個模組不同）；參照只有轉換可以帶（目標相同）。</summary>
    public static bool CopyCompatible(Field from, Field to, bool allowReference = false)
    {
        if (from.Type == FieldType.Reference)
            return allowReference && to.Type == FieldType.Reference && from.Config.RefTarget == to.Config.RefTarget;
        if (ParentDefaultTypes.Contains(from.Type)) return from.Type == to.Type;
        return from.Type switch
        {
            FieldType.AutoNumber => to.Type == FieldType.Text,
            FieldType.Formula or FieldType.Rollup => from.Config.ResultType switch
            {
                "date" => to.Type == FieldType.Date,
                "currency" => to.Type == FieldType.Currency,
                "number" => to.Type is FieldType.Integer or FieldType.Decimal or FieldType.Percent,
                _ => false
            },
            _ => false
        };
    }

    public const string ResultTypeMismatchError = "公式不正確：結果型別與設定不符";

    /// <summary>公式算出的型別和欄位設定的 resultType 是否相符；設計器與套件驗證共用。</summary>
    public static bool ResultTypeMatches(FormulaValueType computed, string? resultType) =>
        computed == FormulaValueType.Date ? resultType == "date" : resultType is "number" or "currency";

    /// <summary>公式欄位：解析、結果型別、循環引用依序檢查；module 需是已有 Id 的已存檔模組。</summary>
    /// <param name="parent">module 是明細模組時的表頭模組（<see cref="FormulaParentAsync"/>）；公式才能用 <c>{$parent.id}</c>（s3c K-03）。</param>
    public static ServiceResult? CheckFormula(Module module, long fieldId, FieldConfig config, Module? parent = null)
    {
        var parsed = FormulaParser.Parse(config.Formula, module, parent);
        if (parsed.Error is not null) return Invalid("Config.Formula", $"公式不正確：{parsed.Error}");
        if (!ResultTypeMatches(parsed.Type, config.ResultType)) return Invalid("Config.ResultType", ResultTypeMismatchError);
        if (fieldId != 0 && FormulaGraph.HasCycle(module, fieldId, parsed.FieldRefs))
            return Invalid("Config.Formula", "公式有循環引用");
        // 表頭的彙總在明細之後才算：明細公式引用它（或依賴它的表頭公式）會形成循環或讀到舊值，一律擋（s3c §10.3）
        if (parent is not null && parent.Blocks.SelectMany(b => b.Fields)
                .Any(f => parsed.ParentRefs.Contains(f.Id) && ModuleRelations.DependsOnRollup(parent, f)))
            return InvalidRef("Config.Formula", MessageText.FormulaParentCycle);
        return null;
    }

    /// <summary>明細模組的表頭模組（含欄位），給公式解析 <c>{$parent.id}</c>；不是明細模組回 null。</summary>
    public static async Task<Module?> FormulaParentAsync(Module module, IModuleRepository modules, CancellationToken ct) =>
        ModuleRelations.ParentKeyOf(module) is { } key ? await modules.GetByKeyAsync(key, includeChildren: true, ct) : null;

    /// <summary>
    /// 引用 field 的明細公式（<c>{$parent.id}</c>，s3c K-03）：表頭欄位停用或改成依賴彙總前要看。回第一個找到的公式欄位與所在模組。
    /// </summary>
    public static async Task<Field?> DetailFormulaUsingAsync(Module header, long fieldId, IModuleRepository modules, CancellationToken ct) =>
        (await RecordService.DetailWriter.ReadableDetailModulesAsync(modules, header, ct))
            .SelectMany(c => c.Blocks.SelectMany(b => b.Fields))
            .FirstOrDefault(f => f is { Type: FieldType.Formula, Status: FieldStatus.Active } && FormulaGraph.ParentRefsOf(f).Contains(fieldId));

    public static ServiceResult Invalid(string key, MessageRef message) => ServiceResult.Invalid(key, message);

    /// <summary>讀不到或清單是空的就拋例外，不退回寫死的後備值。</summary>
    private static IReadOnlyList<string> ReadFormulaResultTypes()
    {
        using var stream = typeof(FieldRules).Assembly.GetManifestResourceStream("formula-result-types.json")
            ?? throw new InvalidOperationException("缺少內嵌資源 formula-result-types.json");
        var types = JsonSerializer.Deserialize<string[]>(stream);
        return types is { Length: > 0 }
            ? Array.AsReadOnly(types)
            : throw new InvalidOperationException("formula-result-types.json 沒有任何結果型別");
    }
}
