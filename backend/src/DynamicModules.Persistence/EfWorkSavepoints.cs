using DynamicModules.Application.Common;
using DynamicModules.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence;

/// <summary>交易內的 savepoint；回滾時一併撤回寫入日誌在建立之後的項目（複審 R9-a），讓之後的檢查看到的前後值與資料庫一致。</summary>
public class EfWorkSavepoints(DynamicDbContext db, IWriteJournal journal) : IWorkSavepoints
{
    public async Task<IWorkSavepoint> CreateAsync(CancellationToken ct)
    {
        var tx = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("savepoint 必須在請求的交易內建立");
        var name = "sp_" + Guid.NewGuid().ToString("N");
        await tx.CreateSavepointAsync(name, ct);
        return new Handle(db, journal, journal.Checkpoint, name);
    }

    private sealed class Handle(DynamicDbContext db, IWriteJournal journal, int checkpoint, string name) : IWorkSavepoint
    {
        public async Task RollbackAsync(CancellationToken ct)
        {
            await db.Database.CurrentTransaction!.RollbackToSavepointAsync(name, ct);
            db.ChangeTracker.Clear();
            journal.RollbackTo(checkpoint);
        }

        public Task ReleaseAsync(CancellationToken ct) => db.Database.CurrentTransaction!.ReleaseSavepointAsync(name, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
