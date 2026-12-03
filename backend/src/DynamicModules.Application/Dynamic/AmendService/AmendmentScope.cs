using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>這次請求開啟（與結束）的變更紀錄，給同一請求後段（調和、回應）讀。每個請求一份。</summary>
public class AmendmentScope
{
    private readonly Dictionary<long, RecordAmendment> _opened = [];

    public void Opened(long recordId, RecordAmendment amendment) => _opened[recordId] = amendment;

    public RecordAmendment? OpenedFor(long recordId) => _opened.GetValueOrDefault(recordId);
}
