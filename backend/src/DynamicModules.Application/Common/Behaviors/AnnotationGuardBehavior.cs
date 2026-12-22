using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>這次請求裡被打開「入帳後仍可補」的欄位 Id（欄位新增、修改的 handler 記下）：資格不符時決定回「這個欄位不能勾」還是「這個欄位不能被引用」。</summary>
public sealed class AnnotationChangeContext
{
    private readonly HashSet<long> _flagged = [];
    private int _deferred;

    public void Flagged(long fieldId) => _flagged.Add(fieldId);

    public bool WasFlagged(long fieldId) => _flagged.Contains(fieldId);

    /// <summary>
    /// 開啟套件期間不在中途判定，開啟結束由開啟端自己判一次（<see cref="AnnotationGuard.RejectAsync"/>）。
    /// 經 OpenAppRequest 或 GenerateDemoDataRequest（兩者都是交易請求）時，裡面的設計請求交易深度大於 1，behavior 本來就不判，這裡只是多一道保險；
    /// 真正需要的是沒有外層交易、直接呼叫 <c>AppOpener</c> 的情境（例如測試直接跑 <c>DemoStructure.BuildAsync</c>）：
    /// 那時裡面每個設計請求都是最外層，套件先勾欄位、後停用引用它的公式，中途判定會誤擋（fl1 I-09，審查建議 3）。
    /// 那種呼叫沒有外層交易可回滾，結尾判定失敗只回 400、不撤銷已存的部分；可回滾的路徑（開啟請求）見 AnnotationPackageGuardTests。
    /// </summary>
    public IDisposable Defer()
    {
        _deferred++;
        return new Release(this);
    }

    public bool Deferred => _deferred > 0;

    private sealed class Release(AnnotationChangeContext owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner._deferred--;
        }
    }
}

/// <summary>資格判定與錯誤組法，給 <see cref="AnnotationGuardBehavior{TReq,TRes}"/> 與開啟套件的結尾共用。</summary>
public static class AnnotationGuard
{
    /// <summary>勾了不符資格的欄位：錯誤鍵同欄位設定的其他錯誤。</summary>
    public const string ConfigKey = "Config.EditableAfterBooking";

    /// <summary>新的公式、事件、彙總等引用了註記欄位：錯誤掛在整份定義上。</summary>
    public const string ReverseKey = "_definition";

    /// <summary>先把這次的改動存進交易，再判全系統；有不符回 400，沒有回 null。</summary>
    public static async Task<ServiceResult?> RejectAsync(
        IUnitOfWork uow, AnnotationEligibility eligibility, AnnotationChangeContext changes, CancellationToken ct)
    {
        await uow.CommitAsync(ct);
        if (await eligibility.FirstViolationAsync(ct) is not { } v) return null;
        return v.Intrinsic || changes.WasFlagged(v.Field.Id)
            ? ServiceResult.Invalid(ConfigKey, v.Reason)
            : ServiceResult.Invalid(ReverseKey, MessageRef.Of(MessageText.AnnotationReverse, v.Field.LabelI18n));
    }
}

/// <summary>
/// 入帳後仍可補的資格守衛（fl1 §4.3）掛在設計請求的存檔之後：最外層交易內、成功的設計器請求（含套件開啟、升版、匯入與 MCP 設計工具，
/// 它們都經這些請求）存檔後跑一次 <see cref="AnnotationEligibility.FirstViolationAsync"/>，有不符就 400 整筆回滾。
/// 放在最外層才判斷：套件升版一個請求內先改欄位、後停用引用它的公式，中間狀態不算。
/// </summary>
public class AnnotationGuardBehavior<TReq, TRes>(
    AfterCommitActions transaction, IUnitOfWork uow, AnnotationEligibility eligibility, AnnotationChangeContext changes)
    : IPipelineBehavior<TReq, TRes> where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        var response = await next();
        if (request is not (ITransactionalRequest and IDesignerRequest) || transaction.TransactionDepth != 1 || changes.Deferred
            || response is not ServiceResult { IsSuccess: true }) return response;
        return await AnnotationGuard.RejectAsync(uow, eligibility, changes, ct) is { } rejected ? (TRes)(object)rejected : response;
    }
}
