using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 套件退役欄位（格式 39 起一般積木包的 <c>"active": false</c>，fl1 I-02）的完整性守衛（審查 P1-06）：開啟或升版途中記下這次停用的欄位，
/// 全部套用完、交易提交前才檢查它們是否仍被啟用中的事件、檢查或分錄設定引用——事件的讀取與寫入目的（set 的 to）都算（審查 N5：
/// 寫進停用欄位的值存檔時被忽略，事件回成功卻漏寫）；不在中途擋，同一次升版先停用舊公式、再換事件是合法流程。
/// 一個請求內累積（升版的主檔與應用程式各套一次），由請求的最後一步判一次（審查 N6）。
/// </summary>
public sealed class RetiredFieldGuard(IModuleRepository modules, IEventRepository events, ICheckRepository checks, ILedgerRepository ledgers)
{
    private readonly HashSet<long> _retired = [];

    public void Retired(long fieldId) => _retired.Add(fieldId);

    /// <summary>這次退役的欄位仍被讀取就回 400（第一筆）；沒有或都沒被讀取回 null。檢查後清空記錄。</summary>
    public async Task<ServiceResult?> RejectAsync(CancellationToken ct)
    {
        if (_retired.Count == 0) return null;
        var retired = _retired.ToHashSet();
        _retired.Clear();
        var readers = new List<(Domain.ValueObjects.I18nText Name, HashSet<long> Inputs)>();
        foreach (var e in (await events.ListAsync(ct)).Where(e => e.Active)) readers.Add((e.NameI18n, EffectReferences.Of(e, "").FieldIds));
        foreach (var c in (await checks.ListAsync(ct)).Where(c => c.Active)) readers.Add((c.NameI18n, EffectReferences.Of(c)));
        var all = await modules.ListWithFieldsAsync(ct);
        foreach (var l in await ledgers.ListAsync(ct))
            if (all.FirstOrDefault(m => m.Id == l.ModuleId) is { } owner) readers.Add((owner.NameI18n, EffectReferences.Of(l)));
        var fields = all.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)).ToDictionary(f => f.Id);
        foreach (var (name, inputs) in readers)
            if (inputs.FirstOrDefault(retired.Contains) is var id and > 0 && fields.TryGetValue(id, out var field))
                return ServiceResult.Invalid("package", MessageRef.Of(MessageText.PackageRetiredFieldInUse, field.LabelI18n, name));
        return null;
    }
}
