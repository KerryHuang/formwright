using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentValidation;

namespace DynamicModules.Application.Dynamic.ModuleService;

/// <summary>
/// 模組設定的守衛與套用，PUT（整份覆蓋）與 PATCH（部分更新）共用（#162，TD-01）。只檢查、只寫 <see cref="ModuleSettingsChange"/>
/// 裡有送的欄位，EF 因此只更新那幾欄（加版本與修改者），兩個改不同欄位的 PATCH 不互蓋。
/// </summary>
public class ModuleSettingsApplier(
    IModuleRepository modules, IRecordRepository records, IPermissionRepository permissions, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    Dynamic.LedgerService.ImmutableDataGuard immutable, TitleRewriteGuard fixedRecords,
    Dynamic.ApprovalService.PendingApprovalGuard pending, RequiredTextGuard requiredText, RequestLocale requestLocale,
    IMessageCatalog messages, AuditContext audit, PlanService.PlanFieldGuard plans)
{
    public async Task<ServiceResult> ApplyAsync(string key, ModuleSettingsChange change, ModuleSettingsKeys keys, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(key, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        if (change.IsEmpty)
        {
            audit.Skip(); // 沒有變更：不加版本、不寫稽核
            return ServiceResult.Success(module.ToResponse());
        }
        if (TextErrors(change, keys) is { } invalid) return invalid;
        if (change.Name.Sent && requiredText.CheckRef(change.Name.Value, module.NameI18n, MessageRef.Of(MessageText.SubjectName)) is { } nameError)
            return ServiceResult.Invalid(keys.Name, nameError);

        // 換標題欄位或標題樣板會重寫全部既有記錄的 Title；Closed 的資料唯讀、已固定的記錄不能改，其餘欄位（名稱、圖示、區段）照常可改
        var titleChanged = (change.TitleFieldId.Sent && module.TitleFieldId != change.TitleFieldId.Value)
            || (change.TitleTemplate.Sent && module.TitleTemplate != change.TitleTemplate.Value);
        if (titleChanged && ClosedDataGuard.Reject(module) is { } closed) return closed;
        if (titleChanged && await immutable.RejectAsync(module, ct) is { } ledgerFrozen) return ledgerFrozen;
        // 執行紀錄的標題不能用會依讀者遮住的欄位或可以改的備註（s4p4 U-47）：標題不經欄位遮罩
        if (titleChanged && PlanService.PlanRunGuard.IsRunLog(module))
        {
            var used = (change.TitleTemplate is { Sent: true, Value: { } text } ? TitleTemplate.Tokens(text).Select(t => long.TryParse(t, out var id) ? id : 0) : [])
                .Append(change.TitleFieldId.Sent ? change.TitleFieldId.Value ?? 0 : 0).ToHashSet();
            if ((await plans.ListAsync(ct)).Any(p => p.Protected.Overlaps(used)))
                return PlanService.PlanRunGuard.Restricted(module, MessageText.PlanSettingTitle, keys.TitleFieldId)!;
        }
        if (titleChanged && await pending.RejectValueRewriteAsync(module, ct) is { } pendingApproval) return pendingApproval;
        List<Record> rows = titleChanged ? await records.ListAllByModuleAsync(module.Id, ct) : [];
        if (titleChanged && await fixedRecords.RejectAsync(module, rows, ct) is { } fixedRecord) return fixedRecord;

        if (change.TitleFieldId.Sent && await TitleFieldErrorAsync(module, change.TitleFieldId.Value, ct) is { } titleError)
            return ServiceResult.Invalid(keys.TitleFieldId, titleError);
        if (change.TitleTemplate is { Sent: true, Value: { } template })
        {
            if (module.Kind == ModuleKind.Extension) return ServiceResult.Invalid(keys.TitleTemplate, ExtensionTitle);
            if (module.TitleTemplate != template && await TemplateErrorAsync(module, template, ct) is { } templateError)
                return ServiceResult.Invalid(keys.TitleTemplate, templateError);
        }

        if (change.Name.Sent) module.NameI18n = change.Name.Value;
        if (change.Icon.Sent) module.Icon = change.Icon.Value;
        if (change.Section.Sent) module.SetSection(change.Section.Value);
        if (change.TitleFieldId.Sent) module.TitleFieldId = change.TitleFieldId.Value;
        if (change.TitleTemplate.Sent) module.TitleTemplate = change.TitleTemplate.Value;
        if (titleChanged)
            foreach (var record in rows)
                record.Title = RecordValueProcessor.TitleOf(module, RecordValueProcessor.Parse(record.ValuesJson), requestLocale.SystemDefault);
        if (change.TasksEnabled.Sent) module.TasksEnabled = change.TasksEnabled.Value;
        module.TouchVersion(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(module.ToResponse());
    }

    private const string ExtensionTitle = "擴充模組的標題取自既有資料";

    /// <summary>名稱與分區的格式檢查，用和 <c>UpdateModuleValidator</c> 同一組規則（PATCH 沒有強型別請求可掛 validator）。</summary>
    private ServiceResult? TextErrors(ModuleSettingsChange change, ModuleSettingsKeys keys)
    {
        var validator = new InlineValidator<ModuleSettingsChange>();
        if (change.Name.Sent) validator.RuleFor(x => x.Name.Value).ValidModuleName(requiredText, isNew: false);
        if (change.Section.Sent)
            validator.RuleFor(x => x.Section.Value)
                .ValidModuleSection(() => messages.Get(requestLocale.Current, MessageText.ModuleSectionZhRequired));
        var failures = validator.Validate(change).Errors;
        return failures.Count == 0 ? null : ServiceResult.Invalid(failures.ToMessageRefs(
            property => property.StartsWith(nameof(ModuleSettingsChange.Name), StringComparison.Ordinal) ? keys.Name : keys.Section));
    }

    private async Task<string?> TitleFieldErrorAsync(Module module, long? titleFieldId, CancellationToken ct)
    {
        if (module.Kind == ModuleKind.Extension) return titleFieldId is null ? null : ExtensionTitle;
        if (titleFieldId is not { } titleId)
            return module.Status is ModuleStatus.Active or ModuleStatus.Closed ? "啟用中的模組必須有記錄標題欄位" : null;
        var title = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == titleId);
        if (title is null) return "記錄標題欄位不存在";
        if (title is not { Status: FieldStatus.Active, Type: FieldType.Text or FieldType.AutoNumber })
            return "記錄標題欄位必須是啟用中的文字或自動編號欄位";
        if (module.TitleFieldId != titleId
            && (await permissions.LoadModuleRowsAsync(module, ct)).FieldPermissions
                .Any(p => p.FieldId == titleId && p.Access == FieldAccess.Hidden))
            return "記錄標題欄位不能是有隱藏例外的欄位";
        return null;
    }

    /// <summary>樣板語法、欄位存在、啟用中、型別，以及不能是有隱藏例外的欄位（隱藏會讓看不到的人連標題都看不到）。</summary>
    private async Task<string?> TemplateErrorAsync(Module module, string template, CancellationToken ct)
    {
        var (parts, error) = TitleTemplate.Parse(template);
        if (error is not null) return error;
        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id.ToString(CultureInfo.InvariantCulture));
        var used = new List<Field>();
        foreach (var token in parts.Where(p => p.Token is not null).Select(p => p.Token!).Distinct())
        {
            if (!fields.TryGetValue(token, out var f)) return $"標題樣板引用了不存在的欄位 {token}";
            var label = f.LabelI18n.Resolve(requestLocale.Current);
            if (f.Status != FieldStatus.Active) return $"標題樣板不能引用已停用的欄位 {label}";
            if (!TitleTemplate.AllowedTypes.Contains(f.Type)) return $"標題樣板不能引用 {label}（{TitleTemplate.AllowedTypesText}）";
            used.Add(f);
        }
        var hidden = (await permissions.LoadModuleRowsAsync(module, ct)).FieldPermissions
            .Where(p => p.Access == FieldAccess.Hidden).Select(p => p.FieldId).ToHashSet();
        return used.FirstOrDefault(f => hidden.Contains(f.Id)) is { } h
            ? $"標題樣板不能引用有隱藏例外的欄位 {h.LabelI18n.Resolve(requestLocale.Current)}"
            : null;
    }
}
