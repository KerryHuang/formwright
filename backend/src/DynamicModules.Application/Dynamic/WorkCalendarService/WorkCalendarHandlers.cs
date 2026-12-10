using System.Globalization;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Calendars;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.WorkCalendarService;

/// <summary>班別輸入驗證與回應組裝（HRM 設計 §6.1）。</summary>
public static partial class WorkScheduleRules
{
    /// <summary>休息時段上限（技術限制，可寫死清單 §24）。</summary>
    public const int MaxBreaks = 3;

    /// <summary>例外日名稱長度上限（技術限制，可寫死清單 §24）。</summary>
    public const int MaxDayNameLength = 100;

    [GeneratedRegex(CodeFormats.ItemCode)]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d$")]
    private static partial Regex TimePattern();

    public static bool IsValidCode(string? code) => code is not null && CodePattern().IsMatch(code);

    public static bool IsValidTime(string? text) => text is not null && TimePattern().IsMatch(text);

    public static string Format(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>時間、休息時段、週型態的錯誤（欄位鍵 → 訊息）；不含代號、名稱與預設班別的規則。</summary>
    public static Dictionary<string, MessageRef[]> ShapeErrors(WorkScheduleInput input)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        if (!IsValidTime(input.Start)) errors["start"] = [MessageRef.Of(MessageText.WorkScheduleTimeFormat)];
        if (!IsValidTime(input.End)) errors["end"] = [MessageRef.Of(MessageText.WorkScheduleTimeFormat)];
        var breaks = input.Breaks ?? [];
        if (breaks.Count > MaxBreaks) errors["breaks"] = [MessageRef.Of(MessageText.WorkScheduleBreaksMax, MaxBreaks)];
        else if (breaks.Any(b => b is null || !IsValidTime(b.Start) || !IsValidTime(b.End)))
            errors["breaks"] = [MessageRef.Of(MessageText.WorkScheduleTimeFormat)];
        else if (errors.Count == 0)
        {
            var spec = ToSpec(0, "", input);
            var offsets = spec.BreakOffsets().OrderBy(b => b.From).ToList();
            // 休息不能是 0 分鐘或整天（起迄相同），要整段落在班內
            if (breaks.Any(b => b.Start == b.End) || offsets.Any(b => b.To > spec.Length))
                errors["breaks"] = [MessageRef.Of(MessageText.WorkScheduleBreakOutside)];
            else if (offsets.Zip(offsets.Skip(1)).Any(p => p.Second.From < p.First.To))
                errors["breaks"] = [MessageRef.Of(MessageText.WorkScheduleBreakOverlap)];
        }
        if (input.WeekPattern is not { Count: 7 } pattern || pattern.Any(p => !WeekDayKinds.All.Contains(p)))
            errors["weekPattern"] = [MessageRef.Of(MessageText.WorkScheduleWeekPattern)];
        return errors;
    }

    public static WorkScheduleSpec ToSpec(long id, string code, WorkScheduleInput input) =>
        new(id, code, WorkCalendarLoader.ParseTime(input.Start), WorkCalendarLoader.ParseTime(input.End),
            (input.Breaks ?? []).Select(b => new WorkBreak(WorkCalendarLoader.ParseTime(b.Start), WorkCalendarLoader.ParseTime(b.End))).ToList(),
            input.WeekPattern ?? []);

    public static void Apply(WorkSchedule s, WorkScheduleInput input)
    {
        s.NameI18n = input.Name;   // 整個重新指派，EF 才偵測得到 JSON 欄位變更
        s.Start = WorkCalendarLoader.ParseTime(input.Start);
        s.End = WorkCalendarLoader.ParseTime(input.End);
        s.Breaks = (input.Breaks ?? []).Select(b => new WorkScheduleBreak { Start = b.Start, End = b.End }).ToList();
        s.WeekPattern = [.. input.WeekPattern];
        s.IsDefault = input.IsDefault;
        s.Active = input.Active;
        s.SortOrder = input.SortOrder;
    }

    public static WorkScheduleResponse ToResponse(WorkSchedule s) =>
        new(s.Id, s.Code, s.NameI18n, Format(s.Start), Format(s.End), s.Breaks.Select(b => new WorkBreakInput(b.Start, b.End)).ToList(),
            s.WeekPattern, s.IsDefault, s.Active, s.SortOrder,
            Math.Round((decimal)WorkCalendarLoader.ToSpec(s).DailyWork.Ticks / TimeSpan.TicksPerHour, 2, MidpointRounding.AwayFromZero));

    public static CalendarDayResponse ToResponse(WorkCalendarDay d) =>
        new(d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Kind, d.NameI18n);
}

public class GetWorkCalendarHandler(IWorkCalendarRepository repo, IPolicyReader policies, IBusinessTime time)
    : IRequestHandler<GetWorkCalendarRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetWorkCalendarRequest request, CancellationToken ct) =>
        ServiceResult.Success(new WorkCalendarResponse(
            (await repo.ListSchedulesAsync(ct)).Select(WorkScheduleRules.ToResponse).ToList(),
            (await repo.ListDaysAsync(request.From, request.To, ct)).Select(WorkScheduleRules.ToResponse).ToList(),
            WorkScheduleRules.MaxBreaks,
            time.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            (await policies.ChoiceAsync(PolicyCatalog.CalendarWeekStart, null, ct)).ToLowerInvariant()));
}

/// <summary>新增與修改共用：代號、名稱、形狀；預設班別的規則由各 handler 處理。</summary>
public sealed class WorkScheduleValidator(IWorkCalendarRepository repo, RequiredTextGuard requiredText)
{
    public async Task<Dictionary<string, MessageRef[]>> ValidateAsync(WorkSchedule? existing, WorkScheduleInput input, CancellationToken ct)
    {
        var errors = WorkScheduleRules.ShapeErrors(input);
        var code = input.Code?.Trim();
        if (existing is not null)
        {
            if (code != existing.Code) errors["code"] = [MessageRef.Of(MessageText.WorkScheduleCodeLocked)];
        }
        else if (!WorkScheduleRules.IsValidCode(code)) errors["code"] = [MessageRef.Of(MessageText.WorkScheduleCodeInvalid)];
        else if (await repo.ScheduleCodeExistsAsync(code!, ct)) errors["code"] = [MessageRef.Of(MessageText.WorkScheduleCodeExists)];
        if (requiredText.CheckRef(input.Name, existing?.NameI18n, MessageRef.Of(MessageText.SubjectName)) is { } nameError) errors["name"] = [nameError];
        // 預設班別一定是啟用的（簽核期限與沒指定班別的計算都用它）
        if (input.IsDefault && !input.Active) errors["active"] = [MessageRef.Of(MessageText.WorkScheduleDefaultLocked)];
        return errors;
    }

    /// <summary>這一筆要成為預設：其他預設的取消（最多一筆）。</summary>
    public async Task TakeDefaultAsync(WorkSchedule target, CancellationToken ct)
    {
        foreach (var other in await repo.ListDefaultSchedulesTrackedAsync(ct))
            if (!ReferenceEquals(other, target)) other.IsDefault = false;
    }
}

public class CreateWorkScheduleHandler(
    IWorkCalendarRepository repo, WorkScheduleValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<CreateWorkScheduleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateWorkScheduleRequest request, CancellationToken ct)
    {
        var input = request.Input;
        if (await validator.ValidateAsync(null, input, ct) is { Count: > 0 } errors) return ServiceResult.Invalid(errors);
        var s = new WorkSchedule { Code = input.Code.Trim() };
        WorkScheduleRules.Apply(s, input);
        s.StampCreated(user.UserId, time.Now);
        if (s.IsDefault) await validator.TakeDefaultAsync(s, ct);
        repo.AddSchedule(s);
        await uow.CommitAsync(ct);
        return ServiceResult.Created(WorkScheduleRules.ToResponse(s));
    }
}

public class UpdateWorkScheduleHandler(
    IWorkCalendarRepository repo, WorkScheduleValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<UpdateWorkScheduleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateWorkScheduleRequest request, CancellationToken ct)
    {
        var s = await repo.GetScheduleTrackedAsync(request.Id, ct);
        if (s is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.WorkScheduleNotFound));
        var input = request.Input;
        var errors = await validator.ValidateAsync(s, input, ct);
        // 預設只能由另一筆接手，不能直接取消（簽核期限與公式永遠有預設班別可用）
        if (s.IsDefault && !input.IsDefault) errors.TryAdd("isDefault", [MessageRef.Of(MessageText.WorkScheduleDefaultUnset)]);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        WorkScheduleRules.Apply(s, input);
        s.StampModified(user.UserId, time.Now);
        if (s.IsDefault) await validator.TakeDefaultAsync(s, ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(WorkScheduleRules.ToResponse(s));
    }
}

public class DeleteWorkScheduleHandler(IWorkCalendarRepository repo, IEventRepository events, IUnitOfWork uow, EntityReferenceGuard references)
    : IRequestHandler<DeleteWorkScheduleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteWorkScheduleRequest request, CancellationToken ct)
    {
        var s = await repo.GetScheduleTrackedAsync(request.Id, ct);
        if (s is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.WorkScheduleNotFound));
        if (s.IsDefault) return ServiceResult.Conflict(MessageRef.Of(MessageText.WorkScheduleDefaultLocked));
        // 公式以代號引用班別：刪了公式會變空白，擋下。停用的公式欄位與事件都算（隨時可能重新啟用）；以解析出的班別參數判斷，
        // 切不出 token 的運算式保守當成有引用。參照欄位的引用另由 EntityReferenceGuard 擋（hr1a §7.1）
        var formulas = (await repo.ListFormulaExpressionsAsync(ct))
            .Concat((await events.ListAsync(ct)).SelectMany(EventService.EffectReferences.FormulasOf));
        var quoted = $"\"{s.Code}\"";
        var used = formulas.Count(e => FormulaParser.ScheduleCodes(e) is { } codes
            ? codes.Contains(s.Code)
            : e.Contains(quoted, StringComparison.Ordinal));
        if (used > 0) return ServiceResult.Conflict(MessageRef.Of(MessageText.WorkScheduleInUse, s.Code, used));
        if (await references.BlockIfReferencedAsync(WorkScheduleReferenceProvider.Key, s.Id, MessageText.WorkScheduleReferenced,
                EntityReferenceGuard.WorkScheduleCode, ct) is { } blocked) return blocked;
        repo.RemoveSchedule(s);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}

public class SetCalendarDayHandler(
    IWorkCalendarRepository repo, IUnitOfWork uow, ICurrentUser user, IBusinessTime time) : IRequestHandler<SetCalendarDayRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SetCalendarDayRequest request, CancellationToken ct)
    {
        var kind = string.IsNullOrWhiteSpace(request.Kind) ? null : request.Kind.Trim();
        if (kind is not null && !CalendarDayKinds.All.Contains(kind))
            return ServiceResult.Invalid("kind", MessageRef.Of(MessageText.CalendarDayKindInvalid));
        if (request.Name?.Values.Values.Any(v => v.Length > WorkScheduleRules.MaxDayNameLength) == true)
            return ServiceResult.Invalid("name", MessageRef.Of(MessageText.CalendarImportNameTooLong, WorkScheduleRules.MaxDayNameLength));
        var existing = (await repo.GetDaysTrackedAsync([request.Date], ct)).GetValueOrDefault(request.Date);
        if (kind is null)
        {
            if (existing is not null) repo.RemoveDay(existing);
            await uow.CommitAsync(ct);
            return ServiceResult.Success();
        }
        var day = existing ?? new WorkCalendarDay { Date = request.Date };
        day.Kind = kind;
        day.NameI18n = request.Name ?? new I18nText();
        if (existing is null)
        {
            day.StampCreated(user.UserId, time.Now);
            repo.AddDay(day);
        }
        else day.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(WorkScheduleRules.ToResponse(day));
    }
}
