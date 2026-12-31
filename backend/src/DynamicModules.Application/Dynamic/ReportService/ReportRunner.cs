using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 把報表定義跑成結果：授權、載入記錄、組列、交給 <see cref="ReportCalculator"/>。數字一律照目前使用者的權限計算（spec §7）。
/// 帶出欄位以 Via 指向來源模組的參照欄位、FieldId 指向目標模組的欄位；既有實體目標只有標題可帶，FieldId 固定為 <see cref="EntityTitleFieldId"/>。
/// </summary>
public partial class ReportRunner(
    IModuleRepository modules, IRecordRepository records, IPermissionRepository permissions, IDynamicAccessGuard guard,
    ReferenceResolver resolver, FieldTypeRegistry registry, IBusinessTime time, ReportOptions options,
    AuthSettings auth, ISystemSettingRepository settings, IReportQueryRepository queries, IPolicyReader policies,
    TaskReportSource taskReports, CachedSystemPolicy systemPolicy, RequestLocale requestLocale, IMessageCatalog messages,
    ConditionViewerSource viewers, ScaleFromResolver scaleFrom)
{
    public const long EntityTitleFieldId = 0;

    private const string Ok = "ok", Empty = "empty", Missing = "missing", Restricted = "restricted";
    private const string FieldMissingState = "fieldMissing", ModuleDisabledState = "moduleDisabled", TooManyState = "tooMany";

    private static readonly ReportCell EmptyCell = new(Empty, null, null, null, null);
    private static readonly ReportCell MissingCell = new(Missing, null, null, null, null);
    private static readonly ReportCell RestrictedCell = new(Restricted, null, null, null, null);

    private static readonly Dictionary<string, FilterOperator> Operators =
        Enum.GetValues<FilterOperator>().ToDictionary(o => JsonNamingPolicy.CamelCase.ConvertName(o.ToString()));

    /// <summary>日期時間欄位的格子：Date 是營運時區的牆上日期，At 留給條件比對到時分。</summary>
    private sealed record TimedCell(DateTime At) : ReportCell(Ok, null, null, DateOnly.FromDateTime(At), null);

    /// <summary>
    /// 一個模組與目前使用者對它的權限；Perms 為 null 表示參照目標模組不可讀。<see cref="Rows"/> 是帶出目標記錄取值時套的範圍
    /// （null 用 Perms.Records）：目標是明細模組時經明細欄位回到所屬表頭判斷（#539 修正第二輪）。
    /// </summary>
    /// <param name="Rows">模組是明細或子表時取值套的範圍（經各層明細欄位回到根表頭）；表頭是 null，取用一律經 <see cref="Scope"/>。</param>
    /// <param name="Exists">同上，判斷 missing 時套的存在性範圍（各層上層記錄屬預期模組、未刪除）；null 時不限。</param>
    private sealed record Side(Module Module, EffectivePermissions? Perms, IReadOnlySet<long>? DetailRollups = null, RecordScope? Rows = null, RecordScope? Exists = null)
    {
        public IReadOnlyDictionary<long, Field> Fields { get; } = Module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        public IReadOnlySet<long> Excluded { get; } = ReportFieldEligibility.ExcludedFieldIds(Module, DetailRollups);
        /// <summary>載入這個模組的記錄時套的範圍；明細沒帶 <see cref="Rows"/> 時一筆都沒有（fail closed，#547）。</summary>
        public RecordScope Scope => Rows ?? Perms?.HeaderScope(Module) ?? RecordScope.None;
        public Field? Active(long? id) => id is { } i && Fields.TryGetValue(i, out var f) && f.Status == FieldStatus.Active ? f : null;
    }

    /// <summary>定義裡的欄位引用解析後的結果。Via、Target 只有帶出動態模組的欄位才有值；實體目標當成來源模組的參照欄位，Field 就是該參照欄位。</summary>
    /// <remarks>Restrictable：資料來源自己標記格子可能是 restricted、missing 的欄位（任務的所屬模組、任務規則）；模組來源一律 false。</remarks>
    private sealed record Bound(ReportFieldRef Ref, string Key, Side Source, Field Field, Field? Via, Side? Target, bool Restrictable = false)
    {
        public bool MayBeUnavailable => Via is not null || Field.Type == FieldType.Reference || Restrictable;
    }

    /// <summary>
    /// 一次執行的上下文：語系、使用者姓名、參照標題（key 是欄位鍵與參照鍵）、空值的顯示字（key 是欄位鍵；模組來源為空），
    /// 以及營運時區偏移（執行開始時取一次，SQL 路徑與記憶體路徑用同一個值）。
    /// </summary>
    private sealed record RunContext(
        LocaleContext Lc, IReadOnlyDictionary<string, string> UserNames, Dictionary<(string, string), string> Titles,
        IReadOnlyDictionary<string, string> Buckets, IReadOnlyDictionary<string, string> BlankLabels, TimeSpan BusinessOffset, IMessageCatalog Messages,
        DateOnly Basis = default)
    {
        public string Locale => Lc.Locale;
        public FieldDisplayContext Display => new(Lc.Locale, BusinessOffset, Lc.Fallbacks, Messages);
    }

    /// <summary>
    /// 資料來源載入並套完條件後的列，以及共用尾段（下鑽、計算、輸出）需要的上下文。RowModule 決定「每列代表什麼」。
    /// TaskIdOf 只有任務資料來源有：把列的 MainId 對回任務 Id（taskEvents 一個任務兩列）；模組來源為 null。
    /// </summary>
    private sealed record SourceRows(
        IReadOnlyDictionary<string, Bound> Bound, List<ReportRow> Rows, Side Main, Side? Child, Module RowModule,
        RunContext Ctx, ReportAppliedRange? Applied, List<string> FallbackReasons, Func<long, long>? TaskIdOf = null, WindowPlan? Windows = null)
    {
        /// <summary>列結構報表（s3b4 §8.3）用：同一份載入的資料快照，套「報表條件加這一列的條件」重新組列；其他報表為 null。</summary>
        public Func<IReadOnlyList<ReportFilter>, List<ReportRow>>? RowsFor { get; init; }

        /// <summary>載入的主、子記錄，明細列算金額位數用（任務資料來源為空）。</summary>
        public IReadOnlyList<Record> MainRecords { get; init; } = [];

        public IReadOnlyList<Record> ChildRecords { get; init; } = [];
    }

    /// <summary>Done 不為 null 時直接回它（早退、SQL 路徑的結果）；否則 Rows 交給共用尾段。</summary>
    private sealed record SourceLoad(ReportResult? Done, SourceRows? Rows);

    private static ReportResult FailResult(string state, string message, DateOnly basis, bool frozen) =>
        new(state, message, "", [], null, null, null, false, basis, null, frozen);

    /// <summary>報表的基準日：Demo 登入開啟且產生器留有產生日期時用它（Demo 資料日期停在建置那天），否則是今天。</summary>
    public async Task<DateOnly> BasisDateAsync(CancellationToken ct)
    {
        if (auth.DemoLoginEnabled
            && await settings.GetValueAsync(SystemSetting.DemoGeneratedOn, ct) is { } value
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var generatedOn))
            return generatedOn;
        return time.Today;
    }

    public async Task<ReportResult> RunAsync(ReportDefinition d, ReportRunOptions o, CancellationToken ct)
    {
        var probe = await DecimalsProbeAsync(d, o, ct);
        var result = await RunCoreAsync(d, o, ct, probe);
        return probe is null ? result : await WithAmountDecimalsAsync(d, o, result, probe, ct);
    }

    /// <summary>報表本體；<see cref="RunAsync"/> 之後再補金額位數。只要數字的內部重跑（比較期間、累計分母、位數探測）直接呼叫這支。</summary>
    private async Task<ReportResult> RunCoreAsync(ReportDefinition d, ReportRunOptions o, CancellationToken ct, DecimalsProbe? probe = null)
    {
        // 卡片自己的排序取代報表的；排序鍵也走 AllRefs，用到看不到的欄位照樣整張擋下
        if (o.SortKey is not null) d = d with { Sort = [new ReportSort(o.SortKey, o.SortDesc)] };
        d = await ExpandRunTimeOperatorsAsync(d, ct);
        var basis = await BasisDateAsync(ct);
        var frozen = basis != time.Today;
        // 沒指定語系用請求語系、指定了停用或不認得的用預設語系（D4）
        var lc = requestLocale.For(o.Locale);
        // 同一次執行只取一次營運時區偏移
        var offset = systemPolicy.BusinessOffset;

        // 列結構報表：載入一次，每個資料列在同一份資料上計算（s3b4 設計 §8.3），結果組成 Statement
        if (d.Layout is not null) return await RunStatementAsync(d, o, basis, frozen, lc, ct, probe);
        // 量值期間：下鑽換成固定窗口的一般執行；否則依窗口拆開計算（設計 §7）
        WindowPlan? windows = null;
        if (ReportDatasets.IsModule(d.Dataset) && d.Measures.Any(m => !ReportWindows.IsThisPeriod(m.Window)))
        {
            var planned = await PlanWindowsAsync(d, o, basis, ct);
            if (planned is null) return FailResult(FieldMissingState, messages.Get(lc, MessageText.ReportWindowNeedsRange), basis, frozen);
            (d, o, windows) = planned.Value;
        }

        // 1–6 由資料來源載入、組格子、套條件；不認得的資料來源 fail closed
        var load = ReportDatasets.IsModule(d.Dataset) ? await LoadModuleAsync(d, o, basis, frozen, lc, offset, windows, ct, probe)
            : ReportDatasets.IsTask(d.Dataset) ? await LoadTasksAsync(d, o, basis, frozen, lc, offset, ct)
            : new SourceLoad(FailResult(ModuleDisabledState, messages.Get(lc, ReportText.ModuleDisabled), basis, frozen), null);
        if (load.Done is { } done) return done;
        var (result, ordered, fieldColumns) = Finish(d, o, basis, frozen, lc, load.Rows!);
        // 明細列的位數在下鑽、排序之後才算：只算真的要顯示的列
        return ordered is null ? result
            : result with { DetailDecimals = await DetailDecimalsAsync(load.Rows!, ordered, fieldColumns, o.DetailRowLimit, ct) };
    }

    /// <summary>模組來源：步驟 1–6（授權、綁欄位、SQL 路徑、載入、組格子、套條件）。</summary>
    private async Task<SourceLoad> LoadModuleAsync(
        ReportDefinition d, ReportRunOptions o, DateOnly basis, bool frozen, LocaleContext lc, TimeSpan offset, WindowPlan? windows, CancellationToken ct,
        DecimalsProbe? probe = null)
    {
        SourceLoad Fail(string state, string message) => new(FailResult(state, message, basis, frozen), null);
        string T(string key, params object[] args) => messages.Get(lc, key, args);
        var disabled = () => Fail(ModuleDisabledState, T(ReportText.ModuleDisabled));
        var hiddenField = () => Fail(Restricted, HiddenMessage(lc));

        // 1. 模組存在且啟用；明細模組不能當主模組（它的權限來自表頭，單獨跑會繞過表頭範圍）
        var main = await ActiveModuleAsync(d.MainModuleKey, ct);
        if (main is null) return disabled();
        if (ModuleRelations.IsDetail(main)) return Fail(ModuleDisabledState, T(ReportText.DetailAsMain));
        Module? child = null;
        if (d.Child is not null && (child = await ActiveModuleAsync(d.Child.ModuleKey, ct)) is null) return disabled();
        if (child is not null && ModuleRelations.ParentKeyOf(child) is { } parentKey && parentKey != main.Key
            && await ActiveModuleAsync(parentKey, ct) is null) return disabled();

        var refs = AllRefs(d);
        var targets = new Dictionary<string, Module>();
        foreach (var r in refs.Where(r => r.ViaFieldId is not null))
        {
            var source = r.Source == "main" ? main : r.Source == "child" ? child : null;
            var via = source?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == r.ViaFieldId && f.Status == FieldStatus.Active);
            if (via?.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target || targets.ContainsKey(target.Key)) continue;
            var module = await ActiveModuleAsync(target.Key, ct);
            if (module is null) return disabled();
            targets[target.Key] = module;
        }

        // 2. 模組 Read；匯出時資料範圍同時要符合 PrintExport（共用主檔逐動作範圍，審查必修 2）
        // 每個模組一次執行只授權一次：帶出目標、條件檢查與格子的標題解析用同一份
        var known = new Dictionary<long, (EffectivePermissions? Read, EffectivePermissions? Export)>();
        async Task<(EffectivePermissions? Read, EffectivePermissions? Export)> AccessAsync(Module module, Module? parent)
        {
            if (known.TryGetValue(module.Id, out var hit)) return hit;
            return known[module.Id] = o.ForExport ? await guard.AuthorizeReadAndExportAsync(parent, module, ct)
                : ((parent is null ? await guard.AuthorizeAsync(module, PermissionAction.Read, ct) : await guard.AuthorizeDetailAsync(parent, module, PermissionAction.Read, ct)).Permissions, null);
        }
        async Task<EffectivePermissions?> ReadableAsync(Module module, Module? parent = null)
        {
            var (read, export) = await AccessAsync(module, parent);
            return !o.ForExport || read is null ? read : export is null ? null : read.Within(export);
        }
        // 明細或子表：授權取自根表頭，逐層都要讀得到（匯出時各層都含 PrintExport）；任一層不存在、停用或讀不到回 null
        // 每個明細模組一次執行只授權一次：條件檢查、帶出目標與格子的標題解析（BuildCellsAsync）用同一份
        var chains = new Dictionary<string, DetailAccess?>();
        async Task<DetailAccess?> ReadableChainAsync(Module detail)
        {
            if (chains.TryGetValue(detail.Key, out var chained)) return chained;
            return chains[detail.Key] = await DetailChain.OfAsync(detail, k => ActiveModuleAsync(k, ct)) is { } chain
                && await chain.AuthorizeAsync(m => ReadableAsync(m), (parent, m) => ReadableAsync(m, parent)) is { } layers ? new DetailAccess(chain, layers) : null;
        }
        // 格子的參照標題：明細與子表同上；一般模組匯出時同樣不超出列印匯出的範圍，完全沒有列印匯出權的目標只看讀取
        // （DetailChain.ReadForExport，和記錄匯出、列印一致；拿它當條件的報表在下面整張擋下）
        async Task<DetailAccess?> TitleAccessAsync(Module target)
        {
            if (ModuleRelations.IsDetail(target)) return await ReadableChainAsync(target);
            var (read, export) = await AccessAsync(target, null);
            return read is null || await DetailChain.OfAsync(target, _ => Task.FromResult<Module?>(null)) is not { } chain ? null
                : new DetailAccess(chain, [DetailChain.ReadForExport(read, export)]);
        }
        var mainPerms = await ReadableAsync(main);
        if (mainPerms is null) return Fail(Restricted, T(ReportText.NoModuleRead));
        var rollupSources = new Dictionary<long, Module?>();
        var mainSide = new Side(main, mainPerms, await ReportRollups.DetailRollupsAsync(modules, main, rollupSources, ct));
        Side? childSide = null;
        if (child is not null)
        {
            EffectivePermissions? childPerms;
            RecordScope? childScope = null;
            if (ModuleRelations.IsDetail(child))
            {
                // 子模組是明細或子表：列要逐層連回未刪除的根表頭（#547）；欄位與列範圍取自同一次授權
                var access = await ReadableChainAsync(child);
                (childPerms, childScope) = (access?.Perms, access?.Rows);
            }
            else childPerms = await ReadableAsync(child);
            if (childPerms is null) return Fail(Restricted, T(ReportText.NoChildRead));
            childSide = new Side(child, childPerms, await ReportRollups.DetailRollupsAsync(modules, child, rollupSources, ct), childScope);
        }
        var targetSides = new Dictionary<string, Side>();
        foreach (var (key, module) in targets)
        {
            // 帶出的目標是明細或子表（經明細追溯參照）：依根表頭授權（同 ReferenceResolver 的明細追溯，#539 修正第二、三輪）——
            // 根表頭與其下每一層（取自根表頭）都要可讀，欄位遮罩用目標那一層的（AuthorizeDetailAsync），取值範圍是各層交集、
            // 經每一層的明細欄位逐層回到根表頭；匯出時各層都已含 PrintExport（ReadableAsync）。任一層不存在、停用或讀不到時整個目標當不可讀（restricted）
            var rollupsOf = await ReportRollups.DetailRollupsAsync(modules, module, rollupSources, ct);
            if (!ModuleRelations.IsDetail(module))
            {
                targetSides[key] = new Side(module, await ReadableAsync(module), rollupsOf);
                continue;
            }
            targetSides[key] = await ReadableChainAsync(module) is not { } detail
                ? new Side(module, null, rollupsOf)
                : new Side(module, detail.Perms, rollupsOf, detail.Chain.OnTarget(DetailChain.Combined(detail.Layers)), detail.Chain.OnTarget(RecordScope.All));
        }

        // 3. 欄位存在且啟用
        var link = d.Child is null ? null : childSide!.Active(d.Child.LinkFieldId);
        if (d.Child is not null && link is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } } || (link is not null && link.Config.RefTarget!.Key != main.Key))
            return Fail(FieldMissingState, MissingMessage(childSide!, d.Child!.LinkFieldId, lc));

        var bound = new Dictionary<string, Bound>();
        foreach (var r in refs)
        {
            var key = ReportCalculator.KeyOf(r);
            if (bound.ContainsKey(key)) continue;
            var (b, problem) = Bind(r, key, mainSide, childSide, targetSides, lc);
            if (b is null) return Fail(FieldMissingState, problem!);
            bound[key] = b;
        }

        // 4. 看不到或不能用的欄位：任何位置都整張擋下，訊息只寫看得到的名稱
        if (link is not null && !childSide!.Perms!.CanSee(link)) return hiddenField();
        foreach (var b in bound.Values)
            if (UnusableMessage(b, lc) is { } message) return Fail(Restricted, message);

        // 條件與量值用到不可讀模組的帶出欄位，結果會是假的 empty、0% 或 null，整張擋下（spec §7、§13.2）；
        // 欄位與分組位置照常，值標無權限。範圍內單筆看不到的目標仍是逐列不符合，見 Matches。
        var layoutFilters = (d.Layout?.Lines ?? []).SelectMany(l => l.Filters ?? []).ToList();
        var conditionRefs = d.Filters.Concat(layoutFilters).Select(f => f.Field).Concat(d.Measures.Where(m => m.Condition is not null).Select(m => m.Condition!.Field)).ToList();
        var computedRefs = conditionRefs.Concat(d.Measures.Where(m => m.Field is not null).Select(m => m.Field!))
            .Concat((d.Layout?.Lines ?? []).Where(l => l.ValueField is not null).Select(l => l.ValueField!));
        if (d.PrimaryDateField is not null) computedRefs = computedRefs.Append(d.PrimaryDateField);
        if (computedRefs.Any(r => bound[ReportCalculator.KeyOf(r)].Target is { Perms: null }))
            return hiddenField();

        // 參照欄位本身放在條件裡同理：目標整個看不到時每一格都是 restricted，條件永遠不符合
        foreach (var f in conditionRefs.Select(r => bound[ReportCalculator.KeyOf(r)].Field).Where(f => f.Type == FieldType.Reference).DistinctBy(f => f.Id))
        {
            if (f.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } refTarget) continue;
            var target = await ActiveModuleAsync(refTarget.Key, ct);
            if (target is null) return disabled();
            // 目標是明細或子表（明細追溯）：和目錄、ReportModuleLoader 一樣取根表頭的授權，不看明細模組自己的授權列；
            // 格子的標題含上一層表頭的標題（ReferenceResolver），所以上一層的標題也要看得到
            var readable = ModuleRelations.IsDetail(target)
                ? await ReadableChainAsync(target) is { } detail && detail.Chain.Layers.Zip(detail.Layers).TakeLast(2).All(x => x.First.TitleVisibleTo(x.Second))
                : await ReadableAsync(target) is { } perms && target.TitleVisibleTo(perms);
            if (!readable) return hiddenField();
        }

        // 權限都過了才重驗型別，訊息只會帶看得到的名稱；公式的結果型別在存檔後可能變，對不上就明講，不回假的 empty、0% 或日期序號加總
        if (FieldWithChangedType(d, bound, offset) is { } changed)
            return Fail(FieldMissingState, T(ReportText.TypeChanged, ColumnLabel(changed, lc)));

        // 日期區間與執行上下文在載入前就定好：SQL 路徑與記憶體路徑共用
        var (_, resolved, applied) = await ResolveRangeAsync(d, o, basis, ct, windows);
        var ctx = new RunContext(lc, await UserNamesAsync(bound.Values, ct), [], BucketsOf(d), BlankLabelsOf(d, lc), offset, messages, basis);

        // 5a. 能在資料庫端聚合就不載入記錄；不能（或證明不了與記憶體路徑相同）就帶著原因走記憶體路徑
        var fallbackReasons = new List<string>();
        if (options.Engine != ReportEngineMode.MemoryOnly)
        {
            var sqlResult = d.Layout is not null
                ? await TryStatementSqlAsync(d, bound, mainSide, childSide, ctx, basis, resolved, frozen, applied, fallbackReasons, windows, ct)
                : await TrySqlAsync(d, o, bound, mainSide, childSide, ctx, basis, resolved, frozen, applied, fallbackReasons, windows, ct);
            if (sqlResult is not null) return new SourceLoad(sqlResult, null);
        }
        // 只准 SQL 的位數探測：走不了就放棄（不補零），不為了補零另外載記錄
        if (probe is { SqlOnly: true }) return Fail(FieldMissingState, "");
        if (options.Engine == ReportEngineMode.SqlOnly)
            throw new InvalidOperationException($"SqlOnly 模式下報表無法走 SQL 路徑：{string.Join(", ", fallbackReasons)}");

        // 5. 載入：多取一筆才分得出是否超過上限；超過就不回部分結果。條件要載入後才能套用，所以這個上限縮小條件也過不了，訊息要照實說
        var tooManyToLoad = () => Fail(TooManyState, T(ReportText.TooManyToLoad));
        // 縮小：只載入符合主模組精確條件的記錄（設計 §8.1）；MemoryOnly 是對照用的純記憶體路徑，不縮小
        var narrowed = options.Engine == ReportEngineMode.MemoryOnly ? null
            : await TryNarrowAsync(d, o, bound, mainSide, childSide, link, basis, offset, resolved, fallbackReasons, ct);
        if (narrowed?.FallbackReason == ReportSqlOutcome.TimeoutReason) return new SourceLoad(SqlTimeoutResult(lc, basis, frozen), null);
        IReadOnlyList<Record> mainRows = narrowed?.Main
            ?? await records.ListForReportAsync(main.Id, mainSide.Scope, options.MaxLoadRows + 1, ct);
        if (mainRows.Count > options.MaxLoadRows) return tooManyToLoad();
        IReadOnlyList<Record> childRows = [];
        if (childSide is not null)
        {
            childRows = narrowed?.Child
                ?? await records.ListForReportAsync(childSide.Module.Id, childSide.Scope, options.MaxLoadRows + 1, ct);
            if (childRows.Count > options.MaxLoadRows) return tooManyToLoad();
        }

        // 位數來源欄位只多組它的格子、不進 bound：看不到或不能用時只是不補零，不擋整張報表
        var sources = probe is null ? null : DecimalsSources(probe, bound, mainSide, childSide, targetSides, lc);
        var loaded = sources is null ? bound.Values.ToList() : [.. bound.Values.Concat(sources.Values.Where(b => !bound.ContainsKey(b.Key)))];
        var mainCells = await BuildCellsAsync(mainSide, mainRows, loaded, ctx, TitleAccessAsync, ct);
        var childCells = childSide is null
            ? new Dictionary<long, Dictionary<string, ReportCell>>()
            : await BuildCellsAsync(childSide, childRows, loaded, ctx, TitleAccessAsync, ct);

        // 6. 條件先套主模組與其帶出欄位，再過濾子記錄（spec §6.2）；日期區間作用在主要日期欄位那一邊。
        // 條件是參數：列結構報表用同一份載入的資料，對每一列各組一次「報表條件加列條件」的列
        List<ReportRow> BuildRows(IReadOnlyList<ReportFilter> filters)
        {
            bool Passes(string source, IReadOnlyDictionary<string, ReportCell> cells) =>
                filters.Where(f => f.Field.Source == source).All(f => Matches(f, cells[ReportCalculator.KeyOf(f.Field)], basis, offset))
                && (resolved is not { } window || d.PrimaryDateField!.Source != source
                    || ReportDates.Contains(window, cells[ReportCalculator.KeyOf(d.PrimaryDateField)]));

            var built = new List<ReportRow>();
            var childConditioned = filters.Any(f => f.Field.Source == "child") || (resolved is not null && d.PrimaryDateField!.Source == "child");
            var kidsByMain = childRows.Where(r => Passes("child", childCells[r.Id]))
                .ToLookup(r => LinkIdOf(r, link!));
            var blankChild = bound.Values.Where(b => b.Source == childSide).ToDictionary(b => b.Key, _ => EmptyCell);
            foreach (var m in mainRows)
            {
                var cells = mainCells[m.Id];
                if (!Passes("main", cells)) continue;
                if (childSide is null)
                {
                    built.Add(new ReportRow(m.Id, null, cells));
                    continue;
                }
                var kids = kidsByMain[m.Id].ToList();
                if (kids.Count == 0 && !childConditioned) built.Add(new ReportRow(m.Id, null, Merge(cells, blankChild)));
                foreach (var kid in kids) built.Add(new ReportRow(m.Id, kid.Id, Merge(cells, childCells[kid.Id])));
            }
            return built;
        }

        var rows = BuildRows(d.Filters);
        // 合併且套用條件後的列數才是 spec §5 的上限，這裡縮小條件有用（列結構的每一列只會比這份更少）
        if (rows.Count > options.MaxRows) return Fail(TooManyState, T(ReportText.TooMany));
        if (probe is not null) probe.Found = ScanDecimals(probe, sources!, rows, d, windows);
        return new SourceLoad(null, new SourceRows(bound, rows, mainSide, childSide, childSide?.Module ?? main, ctx, applied, fallbackReasons, Windows: windows)
        {
            RowsFor = d.Layout is null ? null : BuildRows,
            MainRecords = mainRows,
            ChildRecords = childRows,
        });
    }

    /// <summary>共用尾段（步驟 7 以後）：下鑽、計算、欄位與分組標籤。資料來源只要交出套完條件的列。</summary>
    private (ReportResult Result, IReadOnlyList<ReportRow>? Ordered, IReadOnlyList<Bound> FieldColumns) Finish(
        ReportDefinition d, ReportRunOptions o, DateOnly basis, bool frozen, LocaleContext lc, SourceRows source)
    {
        var (bound, rows, mainSide, childSide, rowModule, ctx, applied, fallbackReasons, taskIdOf, windows) = source;
        string T(string key, params object[] args) => messages.Get(lc, key, args);

        rows = MarkDue(rows, d, basis);

        // 7. 下鑽只留該分組的列；各欄位值的 key 判斷與分組相同。開了小計的報表也收前綴鍵（小計列下鑽，s3b3 D-21），沒開的鍵數對不上就是空
        var drilling = o.DrillGroupKeys is not null;
        if (o.DrillGroupKeys is { } drill)
            rows = drill.Count != d.Groups.Count && !(d.Subtotals && drill.Count >= 1 && drill.Count < d.Groups.Count)
                ? []
                : rows.Where(r => drill.Select((key, i) => ReportCalculator.KeysOf(r.Cells[ReportCalculator.KeyOf(d.Groups[i].Field)]).Contains(key)).All(x => x)).ToList();

        var multiGroup = d.Groups.Any(g => bound[ReportCalculator.KeyOf(g.Field)].Field.Type == FieldType.MultiEnum);
        Func<ReportFilter, ReportCell, bool> matches = (f, c) => Matches(f, c, basis, ctx.BusinessOffset);
        ReportCalcResult Calc(IReadOnlyList<ReportGroup> groups) => windows is null
            ? ReportCalculator.Calculate(rows, groups, d.Measures, d.Child is not null, matches, multiGroup)
            : CalculateWindowed(rows, groups, d, windows, matches, multiGroup);
        var calc = Calc(drilling ? [] : d.Groups);
        // 小計與每組內前 N 名需要上層的值：用前綴分組重算一次，不靠下層相加（去重規則與總計相同）
        var prefixes = drilling || !NeedsPrefixes(d) ? null
            : Enumerable.Range(1, d.Groups.Count - 1)
                .Select(level => Calc([.. d.Groups.Take(level)]).Groups).ToList();

        // 任務資料來源下鑽固定列任務（使用者裁決 B3），不看報表自己的明細欄
        var fieldColumns = (drilling && taskIdOf is not null ? TaskDrillColumns(d) : FieldColumnsFor(d, drilling))
            .Select(r => bound[ReportCalculator.KeyOf(r)]).ToList();
        var columns = new List<ReportColumn>();
        if (!drilling)
        {
            columns.AddRange(d.Groups.Select(g =>
            {
                var b = bound[ReportCalculator.KeyOf(g.Field)];
                return new ReportColumn(b.Key, ColumnLabel(b, lc), "group", g.Bucket is null && g.DueSoonDays is null ? ValueTypeOf(b.Field) : "text");
            }));
            columns.AddRange(d.Measures.Select(m => MeasureColumn(m, bound, mainSide, childSide, ctx.Display)));
        }
        columns.AddRange(fieldColumns.Select(b => new ReportColumn(b.Key, ColumnLabel(b, lc), "field", ValueTypeOf(b.Field))));

        var structured = drilling ? null : Structure(d, calc.Groups, prefixes, calc.Total, calc.DedupedNote, bound, ctx);
        IReadOnlyList<ReportGroupResult>? groups = structured?.Groups;
        var (detail, ordered) = fieldColumns.Count == 0 ? (null, null) : DetailRows(rows, fieldColumns, d, bound, ctx);
        IReadOnlyList<long>? taskIds = taskIdOf is null || ordered is null ? null : ordered.Select(r => taskIdOf(r.MainId)).ToList();
        var result = new ReportResult(rows.Count == 0 ? Empty : Ok, null, T(ReportText.RowMeaning, rowModule.NameI18n.Resolve(lc)), columns,
            groups, calc.Total, detail, calc.DedupedNote, basis, applied, frozen, detail?.Count,
            Engine: "memory", FallbackReasons: fallbackReasons, TaskIds: taskIds, Subtotals: structured?.Subtotals, Others: structured?.Others);
        return (result, ordered, fieldColumns);
    }

    /// <summary>日期區間：沒有主要日期欄位就沒有；固定區間（Window）優先，否則依基準日換算，只有要換算時才讀一週起始日。</summary>
    private async Task<(ReportDateRange? Range, (DateOnly, DateOnly)? Resolved, ReportAppliedRange? Applied)> ResolveRangeAsync(
        ReportDefinition d, ReportRunOptions o, DateOnly basis, CancellationToken ct, WindowPlan? windows = null)
    {
        var range = (o.RangeOverride ?? d.DateRange) is { } rangeDef && d.PrimaryDateField is not null ? rangeDef : null;
        // 只有真的要依區間換算（沒有固定區間）時才讀政策
        var weekStart = o.Window is null && range is not null
            ? PolicyCatalog.WeekStartOf(await policies.ChoiceAsync(PolicyCatalog.CalendarWeekStart, null, ct))
            : DayOfWeek.Monday;
        var fiscalStart = o.Window is null && range is { Kind: "thisYear" or "lastYear" } ? await FiscalStartMonthAsync(ct) : 1;
        (DateOnly, DateOnly)? resolved = d.PrimaryDateField is null ? null
            : o.Window is { } fixedWindow ? fixedWindow
            : range is null ? null : ReportDates.Resolve(range, basis, weekStart, fiscalStart);
        ReportAppliedRange? applied = range is null ? null : new ReportAppliedRange(resolved!.Value.Item1, resolved.Value.Item2, range.Kind, range.N);
        // 量值有窗口時：載入與篩列用涵蓋所有窗口的範圍，畫面上標示的仍是報表自己的區間
        if (windows is not null)
        {
            resolved = windows.Union;
            applied = applied is null ? null : applied with { From = windows.Base.From, To = windows.Base.To };
        }
        return (range, resolved, applied);
    }

    private async Task<int> FiscalStartMonthAsync(CancellationToken ct) =>
        await policies.IntAsync(PolicyCatalog.CalendarFiscalYearStartMonth, null, ct);

    private async Task<IReadOnlyDictionary<string, string>> UserNamesAsync(IEnumerable<Bound> bound, CancellationToken ct) =>
        bound.Any(b => b.Field.Type == FieldType.User)
            ? (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, u => u.DisplayName)
            : new Dictionary<string, string>();

    /// <summary>分組自訂的空值顯示字（鍵是欄位鍵）；同一欄位出現兩次時取第一個有設定的。</summary>
    private static Dictionary<string, string> BlankLabelsOf(ReportDefinition d, LocaleContext lc)
    {
        var labels = new Dictionary<string, string>();
        foreach (var g in d.Groups.Where(g => g.BlankLabel is not null))
            labels.TryAdd(ReportCalculator.KeyOf(g.Field), g.BlankLabel!.Resolve(lc));
        return labels;
    }

    /// <summary>
    /// 日期分組的分桶（鍵是欄位鍵）；列結構報表的欄分組也算（它是唯一用分桶的分組）。
    /// 帳齡分段（s3c K-06）的值帶上界線（<see cref="ReportAging.Encode"/>），分桶與標籤都從這裡取。
    /// </summary>
    private static Dictionary<string, string> BucketsOf(ReportDefinition d)
    {
        static string Of(string bucket, List<int>? breaks) => bucket == ReportAging.Bucket ? ReportAging.Encode(breaks ?? []) : bucket;
        var buckets = d.Groups.Where(g => g.Bucket is not null).ToDictionary(g => ReportCalculator.KeyOf(g.Field), g => Of(g.Bucket!, g.AgeBreaks));
        if (d.Layout?.ColumnGroup is { Bucket: not null } col) buckets.TryAdd(ReportCalculator.KeyOf(col.Field), Of(col.Bucket, col.AgeBreaks));
        return buckets;
    }

    private async Task<Module?> ActiveModuleAsync(string key, CancellationToken ct) =>
        await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } m && m.IsReadable() ? m : null;

    /// <summary>定義裡所有位置的欄位引用，權限判斷只看這份清單，新增位置要加在這裡。</summary>
    internal static List<ReportFieldRef> AllRefs(ReportDefinition d)
    {
        var refs = new List<ReportFieldRef>(d.Columns);
        refs.AddRange(d.Groups.Select(g => g.Field));
        refs.AddRange(d.Groups.Where(g => g.DueSoonDays is not null).Select(g => g.DueSoonDays!));
        refs.AddRange(d.Measures.Where(m => m.Field is not null).Select(m => m.Field!));
        refs.AddRange(d.Measures.Where(m => m.Condition is not null).Select(m => m.Condition!.Field));
        refs.AddRange(d.Filters.Select(f => f.Field));
        refs.AddRange(ReportLayoutRefs.Of(d.Layout));
        if (d.PrimaryDateField is not null) refs.Add(d.PrimaryDateField);
        refs.AddRange(d.Sort.Where(s => d.Measures.All(m => m.Id != s.Key))
            .Select(s => ReportFieldKeys.TryParse(s.Key)).Where(r => r is not null).Select(r => r!));
        return refs;
    }

    private (Bound?, string?) Bind(
        ReportFieldRef r, string key, Side main, Side? child, IReadOnlyDictionary<string, Side> targets, LocaleContext lc)
    {
        var source = r.Source == "main" ? main : r.Source == "child" ? child : null;
        if (source is null) return (null, messages.Get(lc, ReportText.FieldGone));
        if (r.ViaFieldId is null)
            return source.Active(r.FieldId) is { } direct
                ? (new Bound(r, key, source, direct, null, null), null)
                : (null, MissingMessage(source, r.FieldId, lc));

        if (source.Active(r.ViaFieldId) is not { Type: FieldType.Reference, Config.RefTarget: { } refTarget } via)
            return (null, MissingMessage(source, r.ViaFieldId.Value, lc));
        if (refTarget.Kind == ReferenceTarget.EntityKind)
            return r.FieldId == EntityTitleFieldId ? (new Bound(r, key, source, via, null, null), null) : (null, messages.Get(lc, ReportText.FieldGone));
        var target = targets[refTarget.Key];
        return target.Active(r.FieldId) is { } field
            ? (new Bound(r, key, source, field, via, target), null)
            : (null, MissingMessage(target, r.FieldId, lc));
    }

    private string MissingMessage(Side side, long fieldId, LocaleContext lc) =>
        side.Perms is { } p && side.Fields.TryGetValue(fieldId, out var f) && p.CanSee(f)
            ? messages.Get(lc, ReportText.FieldGoneNamed, f.LabelI18n.Resolve(lc))
            : messages.Get(lc, ReportText.FieldGone);

    private string HiddenMessage(LocaleContext lc) =>
        messages.Get(lc, ReportText.NoPermissionTo, messages.Get(lc, ReportText.HiddenField));

    private string? UnusableMessage(Bound b, LocaleContext lc)
    {
        var hidden = HiddenMessage(lc);
        string NotUsable() => messages.Get(lc, ReportText.NotUsable, b.Field.LabelI18n.Resolve(lc));
        var sourcePerms = b.Source.Perms!;
        if (b.Target is null)
        {
            if (!sourcePerms.CanSee(b.Field)) return hidden;
            return b.Source.Excluded.Contains(b.Field.Id) ? NotUsable() : null;
        }
        if (!sourcePerms.CanSee(b.Via!)) return hidden;
        if (b.Target.Perms is { } targetPerms && !targetPerms.CanSee(b.Field)) return hidden;
        if (!b.Target.Excluded.Contains(b.Field.Id)) return null;
        return b.Target.Perms is null ? hidden : NotUsable();
    }

    /// <summary>定義裡第一個對不上欄位目前型別的位置：量值種類、主要日期、分桶、條件的運算子與值形狀。全部對得上回 null。</summary>
    private Bound? FieldWithChangedType(ReportDefinition d, IReadOnlyDictionary<string, Bound> bound, TimeSpan offset)
    {
        Bound Of(ReportFieldRef r) => bound[ReportCalculator.KeyOf(r)];
        foreach (var m in d.Measures.Where(m => m.Field is not null))
        {
            var b = Of(m.Field!);
            if ((m.Kind is "sum" or "avg" or "median" && !ReportFieldEligibility.CanSum(b.Field))
                || (m.Kind is "min" or "max" && !ReportFieldEligibility.CanMinMax(b.Field))) return b;
        }
        if (d.PrimaryDateField is not null && !ReportRules.IsDateLike(Of(d.PrimaryDateField).Field)) return Of(d.PrimaryDateField);
        foreach (var g in d.Groups.Where(g => g.Bucket is not null))
            if (!ReportRules.IsDateLike(Of(g.Field).Field)) return Of(g.Field);
        foreach (var f in d.Filters.Concat(d.Measures.Where(m => m.Condition is not null).Select(m => m.Condition!)))
            if (!ConditionFits(f, Of(f.Field).Field, offset)) return Of(f.Field);
        // 列結構（s3b4）：欄分組的分桶、列條件、改用的數值欄位與展開欄位，型別事後改變一樣要明講
        if (d.Layout is { } layout)
        {
            if (layout.ColumnGroup is { Bucket: not null } col && !ReportRules.IsDateLike(Of(col.Field).Field)) return Of(col.Field);
            foreach (var line in layout.Lines ?? [])
            {
                foreach (var f in line.Filters ?? [])
                    if (!ConditionFits(f, Of(f.Field).Field, offset)) return Of(f.Field);
                if (line.ValueField is { } value)
                    foreach (var m in d.Measures)
                    {
                        var b = Of(value);
                        if ((m.Kind is "sum" or "avg" or "median" && !ReportFieldEligibility.CanSum(b.Field))
                            || (m.Kind is "min" or "max" && !ReportFieldEligibility.CanMinMax(b.Field))) return b;
                    }
            }
        }
        return null;
    }
}
