using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ImportService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.WorkCalendarService;

/// <summary>匯入預覽與確認的一列：Change 是 add（新增例外日）、update（覆蓋）、remove（和預設班別相同，移除例外日）。</summary>
public sealed record CalendarImportChange(int Line, string Date, string Kind, string Name, string Change);

public sealed record CalendarImportError(int Line, string Message);

/// <summary>
/// Unchanged：和現有例外日相同；Skipped：和預設班別相同、沒有名稱，也沒有例外日可移除。
/// Fingerprint：檔案內容、檔案日期上的例外日、預設班別與存檔語系的雜湊；確認時帶回，不同就要重新預覽（審查 r2 #3）。
/// </summary>
public sealed record CalendarImportResponse(
    IReadOnlyList<CalendarImportChange> Changes, IReadOnlyList<CalendarImportError> Errors, int Unchanged, int Skipped, string Fingerprint);

/// <summary>
/// 日曆 CSV 匯入（HRM 設計 §6.2）：欄位「日期、是否放假（是／否或 2／0）、名稱」；表頭第二欄是「星期」時視為政府資料開放平臺
/// 「行政機關辦公日曆表」（西元日期、星期、是否放假、備註），取第 1、3、4 欄。同日期覆蓋。
/// 政府檔列出全年每一天，所以和預設班別的週型態相同、又沒有名稱的列不存成例外日；若那天原本有例外日，視為改回照班別（移除）。
/// </summary>
public sealed class CalendarImportPlanner(
    IWorkCalendarRepository repo, IPolicyReader policies, IMessageCatalog messages, RequestLocale locale)
{
    public const string FileKey = "file";
    public const string Add = "add", Update = "update", Remove = "remove";
    /// <summary>確認時指紋不符（預覽後日曆或檔案變了）的機器代碼，前端據此重新預覽。</summary>
    public const string StaleCode = "calendarImportStale";

    private static readonly string[] DateFormats = ["yyyyMMdd", "yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d", "yyyy/M/d"];

    public sealed record Plan(CalendarImportResponse Response, IReadOnlyList<(DateOnly Date, string? Kind, string Name)> Writes);

    public async Task<(Plan? Plan, ServiceResult? Failure)> PlanAsync(byte[] content, CancellationToken ct)
    {
        if (content.Length == 0) return Fail("請選擇檔案");
        var maxBytes = await policies.IntAsync(PolicyCatalog.ImportMaxFileBytes, null, ct);
        if (content.Length > maxBytes) return (null, ServiceResult.Invalid(FileKey, ImportMessages.FileTooLarge(maxBytes)));
        var csv = CsvReader.Read(content, await policies.IntAsync(PolicyCatalog.ImportMaxRows, null, ct));
        if (csv.Error is { } error) return Fail(error);
        if (csv.Rows.Count == 0) return (null, ServiceResult.Invalid(FileKey, MessageRef.Of(MessageText.CalendarImportNoRows)));

        var schedules = await repo.ListSchedulesAsync(ct);
        if (schedules.FirstOrDefault(s => s.IsDefault) is not { } defaultSchedule)
            return (null, ServiceResult.Conflict(MessageRef.Of(MessageText.WorkScheduleNotFound)));
        var spec = WorkCalendarLoader.ToSpec(defaultSchedule);

        var header = csv.Header;
        var gov = header.Count >= 4 && header[1].Contains("星期", StringComparison.Ordinal);
        var (holidayCol, nameCol) = gov ? (2, 3) : (1, 2);

        var lc = locale.Current;
        var errors = new List<CalendarImportError>();
        var parsed = new List<(int Line, DateOnly Date, string Kind, string Name)>();
        var seen = new HashSet<DateOnly>();
        foreach (var row in csv.Rows)
        {
            string? reason = null;
            object[] reasonArgs = [];
            var cells = row.Cells;
            var dateText = Cell(cells, 0);
            var holidayText = Cell(cells, holidayCol);
            var name = Cell(cells, nameCol);
            if (!DateOnly.TryParseExact(dateText, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                reason = MessageText.CalendarImportDate;
            else if (KindOf(holidayText) is not { } kind) reason = MessageText.CalendarImportHoliday;
            else if (name.Length > WorkScheduleRules.MaxDayNameLength)
            {
                reason = MessageText.CalendarImportNameTooLong;
                reasonArgs = [WorkScheduleRules.MaxDayNameLength];
            }
            else if (!seen.Add(date)) reason = MessageText.CalendarImportDuplicate;
            else parsed.Add((row.Line, date, kind, name));
            if (reason is not null)
                errors.Add(new CalendarImportError(row.Line,
                    messages.Get(lc, MessageText.CalendarImportInvalidRow, row.Line, messages.Get(lc, reason, reasonArgs))));
        }

        var existing = await repo.GetDaysTrackedAsync(parsed.Select(p => p.Date).ToList(), ct);
        var storeLocale = locale.SystemDefault.Locale;   // 寫進資料的文字用系統預設語系（後端規範）
        var changes = new List<CalendarImportChange>();
        var writes = new List<(DateOnly, string?, string)>();
        int unchanged = 0, skipped = 0;
        foreach (var (line, date, kind, name) in parsed)
        {
            var patternWork = spec.PatternOf(date.DayOfWeek) == WeekDayKinds.Work;
            var differs = (kind == CalendarDayKinds.Holiday) == patternWork;
            var current = existing.GetValueOrDefault(date);
            var dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!differs && name.Length == 0)
            {
                if (current is null) { skipped++; continue; }
                changes.Add(new CalendarImportChange(line, dateText, kind, name, Remove));
                writes.Add((date, null, name));
                continue;
            }
            if (current is not null && current.Kind == kind && (current.NameI18n.Values.GetValueOrDefault(storeLocale) ?? "") == name)
            {
                unchanged++;
                continue;
            }
            changes.Add(new CalendarImportChange(line, dateText, kind, name, current is null ? Add : Update));
            writes.Add((date, kind, name));
        }
        var fingerprint = Fingerprint(content, defaultSchedule, storeLocale, existing.Values);
        return (new Plan(new CalendarImportResponse(changes, errors, unchanged, skipped, fingerprint), writes), null);
    }

    /// <summary>預覽結果所依賴的全部輸入：檔案位元組、預設班別（週型態決定「和班別相同」）、存檔語系（比對名稱）、檔案日期上現有的例外日。</summary>
    private static string Fingerprint(byte[] content, WorkSchedule schedule, string storeLocale, IEnumerable<WorkCalendarDay> days)
    {
        var state = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schedule = new { schedule.Id, schedule.Code, schedule.WeekPattern },
            storeLocale,
            days = days.OrderBy(d => d.Date).Select(d => new
            {
                date = d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                d.Kind,
                name = d.NameI18n.Values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList(),
            }),
        });
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(content);
        hash.AppendData(state);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string Cell(IReadOnlyList<string> cells, int index) => index < cells.Count ? cells[index].Trim() : "";

    private static string? KindOf(string text) => text switch
    {
        "是" or "2" => CalendarDayKinds.Holiday,
        "否" or "0" => CalendarDayKinds.Workday,
        _ => null,
    };

    private static (Plan?, ServiceResult?) Fail(string message) => (null, ServiceResult.Invalid(FileKey, message));
}

public class PreviewCalendarImportHandler(CalendarImportPlanner planner) : IRequestHandler<PreviewCalendarImportRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PreviewCalendarImportRequest request, CancellationToken ct)
    {
        var (plan, failure) = await planner.PlanAsync(request.Content, ct);
        return failure ?? ServiceResult.Success(plan!.Response);
    }
}

public class ImportCalendarHandler(
    CalendarImportPlanner planner, IWorkCalendarRepository repo, IUnitOfWork uow, ICurrentUser user, IBusinessTime time, RequestLocale locale)
    : IRequestHandler<ImportCalendarRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ImportCalendarRequest request, CancellationToken ct)
    {
        var (plan, failure) = await planner.PlanAsync(request.Content, ct);
        if (failure is not null) return failure;
        // 交易內重新規劃後比對預覽的指紋：不同（或沒帶）就不寫，要使用者看過新的預覽再確認
        if (!string.Equals(request.Fingerprint, plan!.Response.Fingerprint, StringComparison.Ordinal))
            return ServiceResult.Conflict(MessageRef.Of(MessageText.CalendarImportStale), CalendarImportPlanner.StaleCode);
        var existing = await repo.GetDaysTrackedAsync(plan.Writes.Select(w => w.Date).ToList(), ct);
        var storeLocale = locale.SystemDefault.Locale;
        foreach (var (date, kind, name) in plan.Writes)
        {
            var current = existing.GetValueOrDefault(date);
            if (kind is null)
            {
                if (current is not null) repo.RemoveDay(current);
                continue;
            }
            var day = current ?? new WorkCalendarDay { Date = date };
            day.Kind = kind;
            day.NameI18n = name.Length == 0 ? new I18nText() : new I18nText([KeyValuePair.Create(storeLocale, name)]);
            if (current is null)
            {
                day.StampCreated(user.UserId, time.Now);
                repo.AddDay(day);
            }
            else day.StampModified(user.UserId, time.Now);
        }
        await uow.CommitAsync(ct);
        return ServiceResult.Success(plan.Response);
    }
}
