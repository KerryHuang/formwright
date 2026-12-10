using DynamicModules.Application.Common;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence;

public class UnitOfWork(DynamicDbContext db, IWriteJournal journal) : IUnitOfWork
{
    /// <summary>
    /// 資料庫忙碌（SQLITE_BUSY／LOCKED，多半是別的行程占著寫入鎖）轉成可重試的 <see cref="DatabaseBusyException"/>（API 回 503），
    /// 而不是未處理的例外（500）。
    /// 儲存成功後把這次儲存對記錄的增量寫進請求的寫入日誌（設計 §3.3）；新增的記錄要等儲存後才有 Id。
    /// </summary>
    public void Discard() => db.ChangeTracker.Clear();

    public bool DiscardIfSaved()
    {
        if (db.ChangeTracker.HasChanges()) return false;
        db.ChangeTracker.Clear();
        return true;
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        // 偵測變更只在這裡做一次（pf1 §8）：追蹤的實體多時（開啟應用程式累積上千個欄位，JSON 欄位以序列化比較）每次全掃很貴，
        // 原本 Entries、SaveChanges 各自再掃一次。掃過之後到存檔結束前關掉自動偵測，中間沒有程式改實體，存的內容與原本相同；
        // 授權攔截器照它自己的規則明確再偵測一次，不受影響。
        var tracker = db.ChangeTracker;
        tracker.DetectChanges();
        var autoDetect = tracker.AutoDetectChangesEnabled;
        tracker.AutoDetectChangesEnabled = false;
        List<Pending> pending;
        try
        {
            pending = tracker.Entries<Record>()
                .Where(e => e.State is EntityState.Added or EntityState.Modified)
                .Select(e => new Pending(
                    e.Entity, e.State == EntityState.Added ? JournalKind.Added : JournalKind.Modified,
                    e.State == EntityState.Added ? null : (string)e.OriginalValues[nameof(Record.ValuesJson)]!,
                    e.State == EntityState.Added ? false : (bool)e.OriginalValues[nameof(Record.DeleteFlag)]!,
                    journal.IsMarkedSilent(e.Entity)))
                .ToList();
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && DatabaseBusy.Is(ex))
        {
            throw new DatabaseBusyException(DatabaseBusyException.DefaultMessage, ex);
        }
        finally
        {
            tracker.AutoDetectChangesEnabled = autoDetect;
        }
        foreach (var p in pending)
        {
            if (p.Silent) journal.ClearSilent(p.Entity);   // 靜默只管這一次儲存；同一請求之後對同一物件的寫入要正常觸發
            journal.Add(seq => new JournalEntry(
                seq, p.Entity.Id, p.Entity.ModuleId, p.Kind, p.BeforeValues, p.BeforeDeleted,
                p.Entity.ValuesJson, p.Entity.DeleteFlag, p.Silent, p.Entity.OwnerUserId));
        }
    }

    private sealed record Pending(Record Entity, JournalKind Kind, string? BeforeValues, bool BeforeDeleted, bool Silent);
}
