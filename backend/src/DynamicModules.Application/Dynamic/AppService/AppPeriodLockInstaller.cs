using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 套件宣告的期間鎖定組（格式 25，s3b 設計 §4.8）：開啟時建立（鎖定日空白，不替客戶鎖任何期間）；升級時只補預覽裡勾選的新鎖定組
/// （連同它的成員與授權）與既有鎖定組勾選的新成員。既有鎖定組上的授權是客戶的授權決定，升級只列出、不補（同其他權限類項目，Q5）；
/// 鎖定日、歷程、客戶自己加的成員與授權、AllowOpenRecords 不被覆蓋。
/// 代號經應用程式的對照列解析（模組代號、<c>模組.欄位</c>、<c>模組.選項</c>）；群組只收已對到的套件群組，對不到的略過。
/// 呼叫端在交易內、應用程式與對照列已存檔之後呼叫，負責存檔。
/// </summary>
public sealed class AppPeriodLockInstaller(IAppRepository apps, IPeriodLockRepository repository, ICurrentUser user, IBusinessTime time, IUnitOfWork uow)
{
    /// <param name="selected">升級勾選的比對項目 id（<c>periodLock:代號</c>、<c>periodLockMember:代號:模組</c>）；開啟時是 null，全部建立。</param>
    public async Task InstallAsync(
        App app, IReadOnlyList<AppPeriodLock>? declared, IReadOnlyDictionary<string, long> groupIds, CancellationToken ct,
        IReadOnlySet<string>? selected = null)
    {
        bool Picked(string id) => selected is null || selected.Contains(id);
        if (declared is not { Count: > 0 }) return;
        var bindings = await apps.GetBindingsAsync(app.Id, ct);
        var moduleIds = app.Modules.ToDictionary(m => m.Code, m => m.ModuleId, StringComparer.Ordinal);
        var existing = await repository.ListByAppTrackedAsync(app.Id, ct);
        foreach (var pl in declared)
        {
            var group = existing.FirstOrDefault(g => g.Code == pl.Code) ?? await repository.GetTrackedAsync(pl.Code, ct);
            if (group is not null && group.AppId != app.Id) continue;   // 代號被客戶自建的鎖定組用掉：不覆蓋（開啟計畫已提示）
            var created = group is null;
            if (group is null)
            {
                if (!Picked($"periodLock:{pl.Code}")) continue;
                group = new PeriodLockGroup { Code = pl.Code, NameI18n = pl.Name.Compacted(), AllowOpenRecords = pl.AllowOpenRecords, AppId = app.Id };
                group.StampCreated(user.UserId, time.Now);
                repository.Add(group);
                await uow.CommitAsync(ct);
            }
            var members = await repository.ListMembersTrackedAsync(group.Id, ct);
            foreach (var m in pl.Members)
            {
                if (!created && !Picked($"periodLockMember:{pl.Code}:{m.Module}")) continue;
                if (!moduleIds.TryGetValue(m.Module, out var moduleId) || members.Any(x => x.ModuleId == moduleId)
                    || !bindings.Fields.TryGetValue($"{m.Module}.{m.DateField}", out var fieldId)) continue;
                var states = m.OpenStates.Select(s => bindings.Options.TryGetValue($"{m.Module}.{s}", out var id) ? id : (long?)null).OfType<long>().ToList();
                repository.AddMember(new PeriodLockMember { GroupId = group.Id, ModuleId = moduleId, DateFieldId = fieldId, OpenStateOptionIds = states });
            }
            if (!created && selected is not null) continue;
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
