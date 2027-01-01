using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class DeletionRepository(DynamicDbContext db) : IDeletionRepository
{
    public Task<List<Module>> ListModulesAsync(CancellationToken ct) =>
        db.Set<Module>().AsNoTracking().Include(m => m.Blocks).ThenInclude(b => b.Fields).ThenInclude(f => f.Options)
            .Include(m => m.Rules).Include(m => m.Workflow).OrderBy(m => m.Id).ToListAsync(ct);

    public Task<List<ListView>> ListViewsAsync(CancellationToken ct) =>
        db.Set<ListView>().AsNoTracking().OrderBy(v => v.Id).ToListAsync(ct);

    public Task<List<Report>> ListReportsAsync(CancellationToken ct) =>
        db.Set<Report>().AsNoTracking().OrderBy(r => r.Id).ToListAsync(ct);

    public Task<List<Conversion>> ListConversionsAsync(CancellationToken ct) =>
        db.Set<Conversion>().AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);

    public Task<List<ModuleEvent>> ListEventsAsync(CancellationToken ct) =>
        db.Set<ModuleEvent>().AsNoTracking().OrderBy(e => e.Id).ToListAsync(ct);

    public Task<List<ModuleCheck>> ListChecksAsync(CancellationToken ct) =>
        db.Set<ModuleCheck>().AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);

    public Task<List<ModuleLedger>> ListLedgersAsync(CancellationToken ct) =>
        db.Set<ModuleLedger>().AsNoTracking().OrderBy(l => l.Id).ToListAsync(ct);

    public Task<List<TaskRule>> ListTaskRulesAsync(CancellationToken ct) =>
        db.Set<TaskRule>().AsNoTracking().Include(r => r.Tasks).OrderBy(r => r.Id).ToListAsync(ct);

    public async Task<int> DeactivateTaskRulesReferencingAsync(long moduleId, IReadOnlySet<long> fieldIds, CancellationToken ct)
    {
        var hit = (await db.Set<TaskRule>().Include(r => r.Tasks).Where(r => r.ModuleId == moduleId && r.Active).ToListAsync(ct))
            .Where(r => Domain.Rules.TaskRuleReferences.FieldIdsOf(r).Overlaps(fieldIds)).ToList();
        foreach (var rule in hit) rule.Active = false;
        return hit.Count;
    }

    public async Task<List<DashboardLayoutSource>> ListDashboardLayoutsAsync(CancellationToken ct)
    {
        var dashboards = await db.Set<Dashboard>().AsNoTracking().OrderBy(d => d.Id)
            .Select(d => new { d.Id, d.NameI18n, d.OwnerUserId, d.LayoutJson }).ToListAsync(ct);
        var personal = await db.Set<DashboardPersonalVersion>().AsNoTracking()
            .OrderBy(p => p.DashboardId).ThenBy(p => p.UserId)
            .Select(p => new { p.DashboardId, p.UserId, p.LayoutJson }).ToListAsync(ct);
        var names = dashboards.ToDictionary(d => d.Id, d => d.NameI18n);
        return
        [
            .. dashboards.Select(d => new DashboardLayoutSource(d.Id, d.NameI18n, d.OwnerUserId, false, d.LayoutJson)),
            .. personal.Select(p => new DashboardLayoutSource(p.DashboardId, names.GetValueOrDefault(p.DashboardId) ?? new I18nText(), p.UserId, true, p.LayoutJson)),
        ];
    }

    public Task<int> CountRecordsAsync(long moduleId, bool deleted, CancellationToken ct) =>
        db.Set<Record>().CountAsync(r => r.ModuleId == moduleId && r.DeleteFlag == deleted, ct);

    public Task<int> CountIndexRowsByModuleAsync(long moduleId, CancellationToken ct) =>
        db.Set<RecordIndex>().CountAsync(i => db.Set<Record>().Any(r => r.Id == i.RecordId && r.ModuleId == moduleId), ct);

    public Task<int> CountHistoryRowsByModuleAsync(long moduleId, CancellationToken ct) =>
        db.Set<RecordHistory>().CountAsync(h => db.Set<Record>().Any(r => r.Id == h.RecordId && r.ModuleId == moduleId), ct);

    public Task<int> CountIndexRowsByFieldsAsync(IReadOnlyCollection<long> fieldIds, CancellationToken ct)
    {
        var ids = fieldIds.ToList();
        return db.Set<RecordIndex>().CountAsync(i => ids.Contains(i.FieldId), ct);
    }

    public Task<int> CountHistoryRowsByFieldsAsync(IReadOnlyCollection<long> fieldIds, CancellationToken ct)
    {
        var ids = fieldIds.ToList();
        return db.Set<RecordHistory>().CountAsync(h => h.FieldId != null && ids.Contains(h.FieldId.Value), ct);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountLiveRecordsWithValueAsync(
        long moduleId, IReadOnlyCollection<string> fieldKeys, CancellationToken ct)
    {
        var counts = new Dictionary<string, int>();
        if (fieldKeys.Count == 0) return counts;
        // 只讀 ValuesJson 串流；有值才算，空值定義見 IsEmpty
        var rows = db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && !r.DeleteFlag)
            .Select(r => r.ValuesJson).AsAsyncEnumerable();
        await foreach (var json in rows.WithCancellation(ct))
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var key in fieldKeys)
                if (doc.RootElement.TryGetProperty(key, out var v) && !StoredValue.IsEmpty(v))
                    counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts;
    }

    public async Task<List<Record>> ListRecordsWithKeysAsync(long moduleId, IReadOnlyCollection<string> fieldKeys, CancellationToken ct)
    {
        var found = new Dictionary<long, Record>();
        foreach (var key in fieldKeys)
        {
            var pattern = $"%\"{key}\"%";
            var rows = await db.Set<Record>().Where(r => r.ModuleId == moduleId && EF.Functions.Like(r.ValuesJson, pattern)).ToListAsync(ct);
            foreach (var r in rows) found[r.Id] = r;
        }
        return found.Values.OrderBy(r => r.Id).ToList();
    }

    public async Task PurgeModuleAsync(long moduleId, CancellationToken ct)
    {
        // program 代碼與欄位都依模組 ID 從資料庫推導，不採信呼叫端傳入的物件；系統代碼一律拒絕（權限軸設計 §7.4、§25 審查修正）
        var module = await db.Set<Module>().AsNoTracking().Where(m => m.Id == moduleId).Select(m => new { m.Id, m.ProgramCode }).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException($"要清除的模組 {moduleId} 不存在");
        if (SystemProgramCodes.All.Contains(module.ProgramCode))
            throw new InvalidOperationException($"系統權限代碼 {module.ProgramCode} 不能經模組清除刪除");
        AuthorizationWriteScope.Demand(AuthorizationBatchEntry.PurgeModule, moduleIds: [module.Id], programCodes: [module.ProgramCode]);
        var recordIds = db.Set<Record>().Where(r => r.ModuleId == module.Id).Select(r => r.Id);
        // 任務對模組的外鍵是 Restrict，留言、參與者、附件的 Cascade 不靠 SQLite 外鍵設定：依序明確刪除（檔案由 ModuleRemover 刪）
        var taskIds = db.Set<TaskItem>().Where(t => t.ModuleId == module.Id).Select(t => t.Id);
        var commentIds = db.Set<TaskComment>().Where(c => taskIds.Contains(c.TaskId)).Select(c => c.Id);
        await db.Set<Notification>().Where(n => n.SourceType == "task" && n.SourceId != null && taskIds.Contains(n.SourceId.Value)).ExecuteDeleteAsync(ct);
        await db.Set<TaskCommentAttachment>().Where(a => commentIds.Contains(a.CommentId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskComment>().Where(c => taskIds.Contains(c.TaskId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskParticipant>().Where(p => taskIds.Contains(p.TaskId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskItem>().Where(t => t.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        // 簽核：子表對實例的 Cascade 同樣不靠 SQLite 外鍵設定，依序明確刪除；流程對模組的外鍵是 Restrict
        var instanceIds = db.Set<ApprovalInstance>().Where(i => i.ModuleId == module.Id).Select(i => i.Id);
        var flowIds = db.Set<ApprovalFlow>().Where(f => f.ModuleId == module.Id).Select(f => f.Id);
        await db.Set<Notification>().Where(n => n.SourceType == "approval" && n.SourceId != null && instanceIds.Contains(n.SourceId.Value)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalAction>().Where(a => instanceIds.Contains(a.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalTask>().Where(t => instanceIds.Contains(t.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalStageRun>().Where(s => instanceIds.Contains(s.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalInstanceFlow>().Where(x => instanceIds.Contains(x.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalInstance>().Where(i => i.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalFlowVersion>().Where(v => flowIds.Contains(v.FlowId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalFlow>().Where(f => f.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        // 任務規則對模組的外鍵是 Restrict；規則的任務範本與觸發記錄一起刪（Task.RuleId 沒有外鍵，已產生的任務留著）
        var ruleIds = db.Set<TaskRule>().Where(r => r.ModuleId == module.Id).Select(r => r.Id);
        await db.Set<TaskRuleRun>().Where(r => ruleIds.Contains(r.RuleId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskRuleTask>().Where(t => ruleIds.Contains(t.RuleId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskRule>().Where(r => r.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        await PlanEvidence.LoseReferrersAsync(db, db.Set<RecordIndex>().Where(i => recordIds.Contains(i.RecordId)), ct);
        await db.Set<RecordHistory>().Where(h => recordIds.Contains(h.RecordId)).ExecuteDeleteAsync(ct);
        await db.Set<RecordAmendment>().Where(a => recordIds.Contains(a.RecordId)).ExecuteDeleteAsync(ct);
        await db.Set<RecordIndex>().Where(i => recordIds.Contains(i.RecordId)).ExecuteDeleteAsync(ct);
        await db.Set<Record>().Where(r => r.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        await db.Set<NumberSequence>().Where(n => n.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        // 期間鎖定成員資格跟著模組刪除，鎖定組變空仍保留（s3b 設計 §4.8）；外鍵是 Restrict，要在刪欄位與模組之前
        await db.Set<PeriodLockMember>().Where(m => m.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        await db.Set<ModuleDataScope>().Where(s => s.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        await PurgeFieldsAsync(await db.Set<Field>().AsNoTracking().Where(f => f.ModuleId == module.Id).Select(f => f.Id).ToListAsync(ct), ct);
        await db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == module.ProgramCode).ExecuteDeleteAsync(ct);
        await db.Set<UserProgramPrivilege>().Where(p => p.ProgramCode == module.ProgramCode).ExecuteDeleteAsync(ct);
        await db.Set<DynamicProgram>().Where(p => p.ProgramCode == module.ProgramCode).ExecuteDeleteAsync(ct);
    }

    public async Task PurgeFieldsAsync(IReadOnlyCollection<long> fieldIds, CancellationToken ct)
    {
        var ids = fieldIds.ToList();
        // 選項依欄位 ID 從資料庫推導，不採信呼叫端（權限軸設計 §7.4、§25 審查修正）
        var optionIds = await db.Set<FieldOption>().AsNoTracking().Where(o => ids.Contains(o.FieldId)).Select(o => o.Id).ToListAsync(ct);
        AuthorizationWriteScope.Demand(AuthorizationBatchEntry.PurgeFields, fieldIds: ids, optionIds: optionIds);
        await PlanEvidence.LoseFieldHistoryAsync(db, ids, ct);
        await db.Set<RecordHistory>().Where(h => h.FieldId != null && ids.Contains(h.FieldId.Value)).ExecuteDeleteAsync(ct);
        await db.Set<RecordIndex>().Where(i => ids.Contains(i.FieldId)).ExecuteDeleteAsync(ct);
        await db.Set<FieldPermission>().Where(p => ids.Contains(p.FieldId)).ExecuteDeleteAsync(ct);
        await db.Set<FieldOptionScope>().Where(s => optionIds.Contains(s.OptionId)).ExecuteDeleteAsync(ct);
        await db.Set<NumberSequence>().Where(n => ids.Contains(n.FieldId)).ExecuteDeleteAsync(ct);
    }

    public async Task RunCleanupAsync(CleanupTarget target, Func<Task> body, CancellationToken ct)
    {
        List<long> moduleIds = target.ModuleId is { } m ? [m] : [];
        var programCodes = await db.Set<Module>().AsNoTracking().Where(x => moduleIds.Contains(x.Id)).Select(x => x.ProgramCode).ToListAsync(ct);
        var targetFields = target.FieldIds.ToList();
        var fieldIds = await db.Set<Field>().AsNoTracking()
            .Where(f => moduleIds.Contains(f.ModuleId) || targetFields.Contains(f.Id)).Select(f => f.Id).ToListAsync(ct);
        var optionIds = await db.Set<FieldOption>().AsNoTracking().Where(o => fieldIds.Contains(o.FieldId)).Select(o => o.Id).ToListAsync(ct);

        await AuthorizationWriteScope.RunAsync(
            AuthorizationPermit.Cleanup(moduleIds, programCodes, fieldIds.Concat(targetFields), optionIds),
            () => AuthorizationSaveChangesInterceptor.HasPendingGuardChanges(db), body);

        // 刪掉的授權列一定隨上層一起消失：只刪 FieldPermission、不刪欄位，會讓原本被隱藏的群組看得到
        if (moduleIds.Count > 0 && await db.Set<Module>().AsNoTracking().AnyAsync(x => moduleIds.Contains(x.Id), ct))
            throw new InvalidOperationException("清除許可結束時目標模組仍存在，已回滾");
        if (targetFields.Count > 0 && await db.Set<Field>().AsNoTracking().AnyAsync(f => targetFields.Contains(f.Id), ct))
            throw new InvalidOperationException("清除許可結束時目標欄位仍存在，已回滾");
    }
}
