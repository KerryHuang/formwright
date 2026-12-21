using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>這次請求裡被打開「入帳後仍可補」的欄位 Id（欄位新增、修改的 handler 記下）：資格不符時決定回「這個欄位不能勾」還是「這個欄位不能被引用」。</summary>
public sealed class AnnotationChangeContext
{
    private readonly HashSet<long> _flagged = [];

    public void Flagged(long fieldId) => _flagged.Add(fieldId);

    public bool WasFlagged(long fieldId) => _flagged.Contains(fieldId);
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
        if (request is not (ITransactionalRequest and IDesignerRequest) || transaction.TransactionDepth != 1
            || response is not ServiceResult { IsSuccess: true }) return response;
        await uow.CommitAsync(ct);
        if (await eligibility.FirstViolationAsync(ct) is not { } v) return response;
        return (TRes)(object)(v.Intrinsic || changes.WasFlagged(v.Field.Id)
            ? ServiceResult.Invalid(ConfigKey, v.Reason)
            : ServiceResult.Invalid(ReverseKey, MessageRef.Of(MessageText.AnnotationReverse, v.Field.LabelI18n)));
    }

    /// <summary>勾了不符資格的欄位：錯誤鍵同欄位設定的其他錯誤。</summary>
    public const string ConfigKey = "Config.EditableAfterBooking";

    /// <summary>新的公式、事件、彙總等引用了註記欄位：錯誤掛在整份定義上。</summary>
    public const string ReverseKey = "_definition";
}
