namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>這次請求的變更原因（轉移請求的 amendReason；每個請求一份）。事件效果進入的變更狀態沒有原因。</summary>
public class AmendRequestContext : Common.IPerRequestState
{
    public string? Reason { get; set; }

    void Common.IPerRequestState.BeginRequest() => Reason = null;
}
