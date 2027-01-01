using DynamicModules.Domain.Authorization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ImportService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ImportService;

/// <summary>
/// 一列的結果：<paramref name="Input"/> 是建立時要送的原始輸入（檔案有填的格子，不是驗證後含公式與預設值的值）；Errors 的鍵是欄位 key 或 _record（還沒加 rows[] 前綴）。
/// <paramref name="Target"/> 有值時建立後再轉到那個狀態，<paramref name="Later"/> 是建立時存不進去、到那一步才送的欄位（匯入設計 §5.4）。
/// </summary>
public sealed record ImportRowPlan(
    int Line, Dictionary<string, string[]> Errors, Dictionary<string, JsonElement?> Input, long? Target, Dictionary<string, JsonElement?> Later);

public sealed record ImportPlan(Module Module, List<ImportColumn> Columns, List<ImportRowPlan> Rows);

/// <summary>
/// 預覽與確認共用（決策 6）：檔案檢查、欄位對應、預查使用者與參照標題、逐列解析並走 POST records 的同一套驗證。不寫入任何東西。
/// </summary>
public class ImportPlanner(
    IModuleRepository modules, Common.Visibility.IRecordGate gate, IPermissionRepository permissions, IDynamicAccessGuard guard,
    ReferenceProviderRegistry providers, RecordCreator creator, IPolicyReader policies, CachedSystemPolicy systemPolicy, DynamicModules.Application.Common.RequestLocale requestLocale,
    Common.LocaleRegistry registry, Common.Localization.IMessageCatalog messages, PeriodLockService.PeriodLockGuard periodLock,
    ImportStatusPlanner statuses, Common.Time.IBusinessTime time)
{
    public const string FileKey = "file";
    public const string ComputedColumn = "系統計算的欄位";
    public const string ReadOnlyColumn = "唯讀欄位";
    public const string UnknownColumn = "找不到這個欄位";
    public const string AmbiguousColumn = "對到多個欄位，請改用欄位代碼";
    private const int LookupPageSize = 100;
    /// <summary>一次查幾個標題（技術限制：查詢參數的個數）。</summary>
    private const int TitlesPerQuery = 200;

    /// <returns>Plan 為 null 時 Failure 是要直接回的結果（404、403、檔案層級的 400）。</returns>
    public async Task<(ImportPlan? Plan, ServiceResult? Failure)> PlanAsync(string moduleKey, byte[] content, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(moduleKey, includeChildren: true, ct);
        if (module is null || ModuleRelations.IsDetail(module))
            return (null, ServiceResult.NotFound(RecordMapper.ModuleNotFound));
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return (null, blocked);
        var access = await guard.AuthorizeAsync(module, PermissionAction.Add, ct);
        if (access.Permissions is not { } perms) return (null, access.Denied);
        if (PlanService.PlanRunGuard.IsRunLog(module)) return (null, PlanService.PlanMessages.Immutable());
        if (module.Kind == ModuleKind.Extension) return FileError("擴充模組不支援匯入");
        if (content.Length == 0) return FileError("請選擇檔案");
        var maxBytes = await policies.IntAsync(PolicyCatalog.ImportMaxFileBytes, null, ct);
        if (content.Length > maxBytes) return (null, ServiceResult.Invalid(FileKey, ImportMessages.FileTooLarge(maxBytes)));
        var csv = CsvReader.Read(content, await policies.IntAsync(PolicyCatalog.ImportMaxRows, null, ct));
        if (csv.Error is { } error) return FileError(error);

        // 只比對讀者看得到的啟用欄位：隱藏欄位當作不存在，不洩漏
        var fields = module.Blocks.OrderBy(b => b.Sequence).ThenBy(b => b.Id)
            .SelectMany(b => b.Fields.OrderBy(f => f.Sequence).ThenBy(f => f.Id))
            .Where(f => f.Status == FieldStatus.Active && perms.CanSee(f)).ToList();
        var columns = new List<ImportColumn>();
        var mapped = new List<(int Index, Field Field)>();
        // 狀態欄另外處理：看得到但不能寫的人照樣解析，填了初始以外的狀態要逐列報錯，不能默默略過（§5.4）
        (int Index, Field Field, bool Writable)? status = null;
        var seen = new HashSet<long>();
        for (var i = 0; i < csv.Header.Count; i++)
        {
            var header = csv.Header[i].Trim();
            // 欄位代碼優先；標籤（任一語系）對到不只一個欄位時不猜，整欄略過
            var byLabel = fields
                .Where(f => f.LabelI18n.Values.Values.Any(l => l.Trim().Equals(header, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToList();
            var field = fields.FirstOrDefault(f => f.Key == header) ?? (byLabel.Count == 1 ? byLabel[0] : null);
            if (field is null && byLabel.Count > 1)
            {
                columns.Add(new ImportColumn(header, null, AmbiguousColumn));
                continue;
            }
            if (field is null)
            {
                columns.Add(new ImportColumn(header, null, UnknownColumn));
                continue;
            }
            if (!seen.Add(field.Id)) return FileError($"欄位「{field.LabelI18n.Resolve(requestLocale.Current)}」重複");
            if (FieldRules.IsComputed(field.Type)) columns.Add(new ImportColumn(header, null, ComputedColumn));
            else
            {
                // 凍結的貢獻欄位不當成一般唯讀而略過：照樣帶進去，有值時由寫入管線整批 409（共用主檔設計 §7）
                var frozen = perms.Frozen.ContainsKey(field.Id);
                var writable = frozen || perms.CanWrite(field) && !field.Config.ReadOnly;
                columns.Add(writable ? new ImportColumn(header, field.Key, null) : new ImportColumn(header, null, ReadOnlyColumn));
                if (field.Id == module.Workflow?.StatusFieldId && !frozen) status = (i, field, writable);
                else if (writable) mapped.Add((i, field));
            }
        }

        // 是否欄位：每個已安裝語系（含已停用，Q2）匯出的是／否文字，同一份語系快照
        var words = BooleanWords.From(registry.ContextsFor(systemPolicy.DefaultLocale)
            .Select(lc => (messages.Get(lc, ReportText.Yes), messages.Get(lc, ReportText.No))));
        var lookups = new ImportLookups(await UsersAsync(ct), await ReferenceTitlesAsync(mapped, csv.Rows, ct), systemPolicy.BusinessOffset, words);
        var rows = new List<ImportRowPlan>();
        ImportStatusAccess? transitions = null;
        foreach (var row in csv.Rows)
        {
            var input = new Dictionary<string, JsonElement?>();
            var parseErrors = new Dictionary<string, string[]>();
            foreach (var (index, field) in mapped)
            {
                // 空白格視同沒填：不送這個鍵，和 POST records 沒帶欄位一樣套預設值、必填照常檢查
                var text = Cell(row, index);
                if (text.Trim().Length == 0) continue;
                var (value, parseError) = FieldImportParser.Parse(field, text, lookups);
                if (parseError is not null) parseErrors[field.Key] = [parseError];
                else input[field.Key] = value;
            }
            long? target = null;
            if (status is { } column && Cell(row, column.Index) is var state && state.Trim().Length > 0)
            {
                var (option, stateError) = FieldImportParser.Parse(column.Field, state, lookups);
                if (stateError is not null) parseErrors[column.Field.Key] = [stateError];
                else if (module.Workflow!.StateOf(new Dictionary<string, JsonElement?> { [column.Field.Key] = option }) is { } to && to != module.Workflow.InitialOptionId)
                {
                    transitions ??= await statuses.AccessAsync(module, ct);
                    var rejected = column.Writable ? ImportStatusPlanner.Reject(module, transitions, to) : MessageRef.Of(MessageText.WorkflowNotPermitted);
                    if (rejected is null) target = to;
                    else parseErrors[column.Field.Key] = [rejected.Resolve(messages, requestLocale.Current)];
                }
            }
            Dictionary<string, JsonElement?> values, later = [];
            Dictionary<string, string[]> errors;
            ServiceResult? denied;
            try
            {
                if (target is { } next)
                    (input, later, values, errors, denied) = await statuses.PlanAsync(module, perms, transitions!, input, next, ct);
                else (values, errors, denied) = await creator.ValidateAsync(module, perms, input, null, ct);
            }
            catch (FrozenFieldException locked)
            {
                return (null, ImportMessages.Frozen(locked).ForRow(row.Line));
            }
            if (denied is not null) return (null, denied.ForRow(row.Line));
            // 解析失敗的欄位沒有送進驗證，以解析錯誤為準
            foreach (var (key, parseError) in parseErrors) errors[key] = parseError;
            // 期間鎖定第一道（s3b 設計 §4.6、T-PL10）：日期落在鎖定期間照逐列錯誤回報，鍵為依據欄位
            if (!errors.ContainsKey(RecordValueProcessor.RecordErrorKey) && await periodLock.DateErrorAsync(module, values, ct) is { } period)
                errors.TryAdd(period.Key, [period.Message.Resolve(messages, requestLocale.Current)]);
            rows.Add(new ImportRowPlan(row.Line, errors, input, target, later));
        }
        return (new ImportPlan(module, columns, rows), null);
    }

    private static (ImportPlan?, ServiceResult?) FileError(string message) =>
        (null, ServiceResult.Invalid(new Dictionary<string, string[]> { [FileKey] = [message] }));

    /// <summary>少於表頭欄數的列，缺的欄視為空字串。</summary>
    private static string Cell(CsvRow row, int index) => index < row.Cells.Count ? row.Cells[index] : "";

    /// <summary>
    /// 只收啟用中的帳號（停用者不能被新指派）。UserId 對自己一定收；DisplayName 只收唯一的——兩人同名時用名字對應不明確，
    /// 該名字查不到（回「找不到使用者」），改填 UserId 即可。
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> UsersAsync(CancellationToken ct)
    {
        var users = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).ToList();
        var map = users.ToDictionary(u => u.UserId, u => u.UserId);
        foreach (var g in users.GroupBy(u => u.DisplayName).Where(g => g.Count() == 1))
            map.TryAdd(g.Key, g.Single().UserId);
        return map;
    }

    /// <summary>每個參照欄位只查一次：這一欄出現過的相異文字 → 標題完全相等的鍵；目標是模組時，標題找不到的再比自動編號（§5.7）。</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, IReadOnlyList<string>>>> ReferenceTitlesAsync(
        List<(int Index, Field Field)> mapped, IReadOnlyList<CsvRow> rows, CancellationToken ct)
    {
        var result = new Dictionary<long, IReadOnlyDictionary<string, IReadOnlyList<string>>>();
        foreach (var (index, field) in mapped.Where(m => m.Field is { Type: FieldType.Reference, Config.RefTarget: not null }))
        {
            var titles = rows.Select(r => FieldImportParser.StripInjectionApostrophe(Cell(r, index).Trim()))
                .Where(t => t.Length > 0).Distinct().ToList();
            result[field.Id] = titles.Count == 0
                ? new Dictionary<string, IReadOnlyList<string>>()
                : await TitleKeysAsync(field.Config.RefTarget!, titles, ct);
        }
        return result;
    }

    private async Task<Dictionary<string, IReadOnlyList<string>>> TitleKeysAsync(
        ReferenceTarget target, List<string> titles, CancellationToken ct)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>();
        if (target.Kind == ReferenceTarget.EntityKind)
        {
            if (providers.Get(target.Key) is not { } provider) return map;
            foreach (var title in titles)
            {
                var keys = await EntityKeysAsync(provider, title, title, ct);
                // 實體標題常是「編號 名稱」，provider 的關鍵字只比對單一欄位：整串查不到時改用第一段再比一次標題
                if (keys.Count == 0 && title.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var first, _, ..])
                    keys = await EntityKeysAsync(provider, title, first, ct);
                map[title] = keys;
            }
            return map;
        }

        // 讀者對目標模組沒有 Read：每個標題都當作找不到，不洩漏資料
        var targetModule = await modules.GetByKeyAsync(target.Key, includeChildren: true, ct);
        if (!targetModule.IsWritable()) return map;
        // 目標可以是明細或子表（明細追溯、手選來源明細）：照根表頭授權，列要逐層連回未刪除的根表頭（#547）
        if (await gate.OpenAsync(targetModule!, ct) is not { OwnRows: var view }) return map;
        // 看不到標題時只比看得到的編號
        var byTitle = new Dictionary<string, SortedSet<long>>();
        foreach (var chunk in view.TitleVisible ? titles.Chunk(TitlesPerQuery) : [])
            for (var page = 1; ; page++)
            {
                var (found, total) = await view.PageAsync(new RecordQuery(targetModule!.Id, null, [], null, time.Today, page, TitlesPerQuery, Titles: chunk), ct);
                foreach (var row in found)
                    if (row.Title is { } title) (byTitle.TryGetValue(title, out var known) ? known : byTitle[title] = []).Add(row.Id);
                if (found.Count == 0 || page * TitlesPerQuery >= total) break;
            }
        foreach (var (title, ids) in byTitle) map[title] = Keys(ids);
        var unmatched = titles.Where(t => map.GetValueOrDefault(t) is not { Count: > 0 }).ToList();
        if (unmatched.Count == 0) return map;
        foreach (var (text, ids) in await FieldValueLookup.FindAsync(view, [.. NumberFields(targetModule!)], unmatched, time.Today, ct)) map[text] = Keys(ids);
        return map;

        static List<string> Keys(IEnumerable<long> ids) => [.. ids.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))];
    }

    /// <summary>能認出一筆記錄的自動編號欄位；表頭內的列次（1、2、3…）每張單都重複，不算。</summary>
    private static IEnumerable<Field> NumberFields(Module module) => module.Blocks.SelectMany(b => b.Fields)
        .Where(f => f is { Type: FieldType.AutoNumber, Status: FieldStatus.Active } && f.Config.Scope != RecordAutoNumbers.ParentScope);

    private static async Task<List<string>> EntityKeysAsync(IReferenceProvider provider, string title, string keyword, CancellationToken ct)
    {
        var keys = new List<string>();
        for (var page = 1; ; page++)
        {
            var result = await provider.LightAsync(keyword, page, LookupPageSize, ct);
            keys.AddRange(result.Items.Where(i => i.Title == title).Select(i => i.Key));
            if (result.Items.Count == 0 || page * LookupPageSize >= result.Total) break;
        }
        return keys;
    }
}
