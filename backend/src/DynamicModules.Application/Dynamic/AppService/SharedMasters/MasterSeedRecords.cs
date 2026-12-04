using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService.SharedMasters;

/// <summary>
/// 主檔出廠記錄（s2g1 C-17）：主檔第一次開啟、模組與檢查都裝好之後，以系統身分照一般新增的路徑建立。
/// 開啟主檔不是記錄寫入請求，寫入管線不會替它跑檢查，所以寫完直接呼叫檢查階段（計畫 P-20）。
/// </summary>
public class MasterSeedRecords(
    IAppRepository apps, IModuleRepository modules, RecordCreator creator, CheckStage checks, ISystemIdentity system,
    ICurrentUser user, IUnitOfWork uow, RequestLocale requestLocale, Common.Localization.IMessageCatalog messages)
{
    /// <returns>失敗時回 409（呼叫端交易回滾）；成功回 null。</returns>
    public async Task<ServiceResult?> CreateAsync(App master, AppPackageData package, CancellationToken ct)
    {
        if (package.SeedRecords is not { Count: > 0 } seeds) return null;
        var bindings = await apps.GetBindingsAsync(master.Id, ct);
        var moduleIds = master.Modules.ToDictionary(m => m.Code, m => m.ModuleId);
        var loaded = new Dictionary<string, Module>();
        using var identity = system.Enter(user.UserId);
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
            if (!loaded.TryGetValue(seed.Module, out var module))
                module = loaded[seed.Module] = (await modules.GetByIdAsync(moduleIds[seed.Module], includeChildren: true, ct))!;
            var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            var input = new Dictionary<string, JsonElement?>();
            foreach (var (code, value) in seed.Values)
            {
                // 開啟時取消勾選的欄位沒有對照，略過
                if (!bindings.Fields.TryGetValue(Qualify(seed.Module, code), out var fieldId) || !fields.TryGetValue(fieldId, out var field)) continue;
                input[field.Key] = field.Type == FieldType.Enum
                    ? JsonSerializer.SerializeToElement($"opt_{bindings.Options[Qualify(seed.Module, value!.GetValue<string>())]}")
                    : JsonSerializer.SerializeToElement(value);
            }
            var (values, errors) = await creator.ValidateAsync(module, PermissionResolver.ForSystemAdmin(), input, null, ct);
            if (errors.Count > 0)
                return ServiceResult.Conflict(MessageRef.Of(MessageText.AppSeedRecordInvalid, seed.Module, i + 1,
                    string.Join("；", errors.SelectMany(e => e.Value))));
            await creator.InsertAsync(module, values, null, null, ct);
            await uow.CommitAsync(ct);   // 下一筆的重複判斷要看得到前面的記錄
        }
        if (await checks.RunAsync(ct) is not { } failure) return null;
        var detail = failure.ErrorsIn(messages, requestLocale.For(null)).SelectMany(e => e.Value).ToList();
        return ServiceResult.Conflict(MessageRef.Of(MessageText.AppSeedRecordCheckFailed,
            detail.Count > 0 ? string.Join("；", detail) : failure.MessageIn(messages, requestLocale.For(null)) ?? ""));
    }
}
