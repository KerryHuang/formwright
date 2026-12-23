namespace DynamicModules.Application.Common.Behaviors;

/// <summary>
/// 寫入回應裡要等寫入後階段（事件、後盾、自動轉移）跑完才算得準的部分：例如這次修改才產生事件事實時，事實在 handler 回傳之後才寫入，
/// 回應的編輯等級要在那之後再算（fl1 第四次複審 M5）。
/// handler 以自己的請求物件為鍵登記改寫，<see cref="RecordEffectsBehavior{TReq, TRes}"/> 在所有階段成功後套用並移除、失敗時丟掉；
/// 巢狀寫入（事件效果經 mediator 再送請求）各用自己的鍵，不互相蓋掉。
/// </summary>
public sealed class WriteResponseRefresh
{
    private readonly Dictionary<object, Func<ServiceResult, CancellationToken, Task<ServiceResult>>> _pending = new(ReferenceEqualityComparer.Instance);

    public void After(object request, Func<ServiceResult, CancellationToken, Task<ServiceResult>> refresh) => _pending[request] = refresh;

    public async Task<ServiceResult> ApplyAsync(object request, ServiceResult response, CancellationToken ct) =>
        _pending.Remove(request, out var refresh) ? await refresh(response, ct) : response;

    public void Discard(object request) => _pending.Remove(request);
}
