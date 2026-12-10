using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 套件宣告的期間鎖定組（格式 24，s3b 設計 §4.8）：開啟時建立（鎖定日空白，不替客戶鎖任何期間）；升級時只補新的鎖定組、
/// 既有鎖定組新的成員與授權，鎖定日、歷程、客戶自己加的成員與授權、AllowOpenRecords 不被覆蓋。
/// 代號經應用程式的對照列解析（模組代號、<c>模組.欄位</c>、<c>模組.選項</c>）；群組只收已對到的套件群組，對不到的略過。
/// 呼叫端在交易內、應用程式與對照列已存檔之後呼叫，負責存檔。
/// </summary>
public sealed class AppPeriodLockInstaller(IAppRepository apps, IPeriodLockRepository repository, ICurrentUser user, IBusinessTime time, IUnitOfWork uow)
{
    public async Task InstallAsync(App app, IReadOnlyList<AppPeriodLock>? declared, IReadOnlyDictionary<string, long> groupIds, CancellationToken ct)
    {
        if (declared is not { Count: > 0 }) return;
        var bindings = await apps.GetBindingsAsync(app.Id, ct);
        var moduleIds = app.Modules.ToDictionary(m => m.Code, m => m.ModuleId, StringComparer.Ordinal);
        var existing = await repository.ListByAppTrackedAsync(app.Id, ct);
        foreach (var pl in declared)
        {
            var group = existing.FirstOrDefault(g => g.Code == pl.Code) ?? await repository.GetTrackedAsync(pl.Code, ct);
            if (group is not null && group.AppId != app.Id) continue;   // 代號被客戶自建的鎖定組用掉：不覆蓋（開啟計畫已提示）
            if (group is null)
            {
                group = new PeriodLockGroup { Code = pl.Code, NameI18n = pl.Name.Compacted(), AllowOpenRecords = pl.AllowOpenRecords, AppId = app.Id };
                group.StampCreated(user.UserId, time.Now);
                repository.Add(group);
                await uow.CommitAsync(ct);
            }
            var members = await repository.ListMembersTrackedAsync(group.Id, ct);
            foreach (var m in pl.Members)
            {
                if (!moduleIds.TryGetValue(m.Module, out var moduleId) || members.Any(x => x.ModuleId == moduleId)
                    || !bindings.Fields.TryGetValue($"{m.Module}.{m.DateField}", out var fieldId)) continue;
                var states = m.OpenStates.Select(s => bindings.Options.TryGetValue($"{m.Module}.{s}", out var id) ? id : (long?)null).OfType<long>().ToList();
                repository.AddMember(new PeriodLockMember { GroupId = group.Id, ModuleId = moduleId, DateFieldId = fieldId, OpenStateOptionIds = states });
            }
            var grants = await repository.ListGrantsTrackedAsync(group.Id, ct);
            foreach (var code in pl.LockGroups.Concat(pl.UnlockGroups).Distinct())
            {
                if (!groupIds.TryGetValue(code, out var userGroupId) || grants.Any(g => g.UserGroupId == userGroupId)) continue;
                repository.AddGrant(new PeriodLockGrant
                {
                    GroupId = group.Id, UserGroupId = userGroupId, CanLock = pl.LockGroups.Contains(code), CanUnlock = pl.UnlockGroups.Contains(code),
                });
            }
        }
        await uow.CommitAsync(ct);
    }
}
