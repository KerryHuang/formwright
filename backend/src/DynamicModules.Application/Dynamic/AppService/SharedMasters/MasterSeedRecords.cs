using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService.SharedMasters;

/// <summary>
/// 主檔出廠記錄（s2g1 C-17）：主檔第一次開啟、模組與檢查都裝好之後，以系統身分照一般新增的路徑建立。
/// 開啟主檔不是記錄寫入請求，寫入管線不會替它跑檢查，所以寫完直接呼叫檢查階段（計畫 P-20）。
/// 參照欄位（格式 33，#509）寫 {by, value}：依陣列順序建立，解析成目標模組裡 by 欄位等於 value 的那一筆（必須剛好一筆）；
/// 找不到就整個開啟失敗（409，呼叫端交易回滾），不留空值。
/// </summary>
public class MasterSeedRecords(
    IAppRepository apps, IModuleRepository modules, IRecordRepository records, RecordCreator creator, CheckStage checks, ISystemIdentity system,
    ICurrentUser user, IUnitOfWork uow, RequestLocale requestLocale, Common.Localization.IMessageCatalog messages)
{
    /// <returns>失敗時回 409（呼叫端交易回滾）；成功回 null。</returns>
    public async Task<ServiceResult?> CreateAsync(App master, AppPackageData package, CancellationToken ct)
    {
        if (package.SeedRecords is not { Count: > 0 } seeds) return null;
        var bindings = await apps.GetBindingsAsync(master.Id, ct);
        var moduleIds = master.Modules.ToDictionary(m => m.Code, m => m.ModuleId);
        var loaded = new Dictionary<string, Module>();
        async Task<Module> Load(string code) => loaded.TryGetValue(code, out var m) ? m
            : loaded[code] = (await modules.GetByIdAsync(moduleIds[code], includeChildren: true, ct))!;
        using var identity = system.Enter(user.UserId);
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
            var module = await Load(seed.Module);
            var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            var input = new Dictionary<string, JsonElement?>();
            foreach (var (code, value) in seed.Values)
            {
                // 開啟時取消勾選的欄位沒有對照，略過
                if (!bindings.Fields.TryGetValue(Qualify(seed.Module, code), out var fieldId) || !fields.TryGetValue(fieldId, out var field)) continue;
                if (field.Type == FieldType.Reference)
                {
                    var (by, wanted) = AppPackageValidator.SeedReference(value) ?? ("", "");
                    if (await ResolveAsync(package, seed.Module, code, by, wanted, bindings, moduleIds, Load, ct) is not { } id)
                        return ServiceResult.Conflict(MessageRef.Of(MessageText.AppSeedRecordRefMissing, seed.Module, i + 1, code, by, wanted));
                    input[field.Key] = JsonSerializer.SerializeToElement(id);
                    continue;
                }
                input[field.Key] = field.Type == FieldType.Enum
                    ? JsonSerializer.SerializeToElement($"opt_{bindings.Options[Qualify(seed.Module, value!.GetValue<string>())]}")
                    : JsonSerializer.SerializeToElement(value);
            }
            var (values, errors, denied) = await creator.ValidateAsync(module, PermissionResolver.ForSystemAdmin(), input, null, ct);
            if (denied is not null) return denied;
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

    /// <summary>
    /// 參照欄位的出廠值解析成記錄 Id：目標是套件宣告的本積木包模組，by 欄位有對照（開啟時沒被排除），
    /// 目標模組裡 by 等於 value 的未刪除記錄剛好一筆。任何一項不成立回 null（呼叫端讓開啟失敗，不寫空值）。
    /// </summary>
    private async Task<long?> ResolveAsync(AppPackageData package, string module, string code, string by, string wanted,
        AppBindings bindings, Dictionary<string, long> moduleIds, Func<string, Task<Module>> load, CancellationToken ct)
    {
        var declared = package.Modules.FirstOrDefault(m => m?.Code == module)?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f?.Code == code);
        if (by.Length == 0 || declared is null || AppPackageValidator.SeedReferenceTarget(declared) is not { } target || !moduleIds.ContainsKey(target)
            || !bindings.Fields.TryGetValue(Qualify(target, by), out var byFieldId)) return null;
        var targetModule = await load(target);
        if (targetModule.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == byFieldId) is not { } byField) return null;
        var found = await records.ListWhereValuesInAsync(targetModule.Id, [new FieldValueIn(byField.Key, [wanted])], RecordScope.All, ct);
        return found.Count == 1 ? found[0].Id : null;
    }
}
