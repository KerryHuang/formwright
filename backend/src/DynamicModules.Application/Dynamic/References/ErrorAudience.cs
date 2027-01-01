using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 寫入途中的錯誤文字給誰看（vg1 U4）：驗證照執行的身分判斷，錯誤能說出哪些欄位看收到它的人。
/// 事件效果、自動轉移等系統身分的寫入，錯誤會原樣回給原操作者，所以改看他對那筆記錄與欄位的可見性；看不到或判斷不了就只說整筆的通用訊息。
/// 沒有操作者時：排程的內部執行只寫進執行紀錄，帶完整內容；其他（遺失身分、資料饋送）一律當成看不到。
/// </summary>
public sealed class ErrorAudience(IRecordGate gate, ISystemIdentity system)
{
    /// <param name="record">寫入前已經存在的那一筆；新增時 null，改看模組與上一層。</param>
    /// <param name="perms">執行的人對這個模組的權限；不是系統身分時就以它判斷。</param>
    /// <param name="above">新明細列的上一層：那張單看不到時，新列的欄位也不說。</param>
    public ErrorReader Of(Module module, Record? record, EffectivePermissions perms, ErrorReader? above = null) =>
        !system.Active ? ErrorReader.Fixed(perms) : new ErrorReader(perms, async ct =>
        {
            if (above is not null && !await above.SeesRecordAsync(ct)) return null;
            if (record is not null) return await gate.SeeForMessageAsync(module, record, ct) is { } seen ? seen.CanSee : null;
            return await gate.OpenForMessageAsync(module, ct) is { } view ? view.CanSee : null;
        });

    /// <summary>
    /// 寫入階段與守衛用（#637）：那時已經離開系統身分，手上也沒有執行者的權限，一律看原操作者。
    /// <paramref name="recordId"/> 是寫入前已經存在的那一筆（這次剛刪除的也算）；新增的給 null，只看模組。
    /// </summary>
    public ErrorReader OfOperator(Module module, long? recordId) => new(null, async ct =>
    {
        if (recordId is { } id)
            return await gate.SeeForMessageAsync(module, new Record { Id = id, ModuleId = module.Id }, ct, includeDeleted: true) is { } seen ? seen.CanSee : null;
        return await gate.OpenForMessageAsync(module, ct) is { } view ? view.CanSee : null;
    });

    public ErrorReader OfOperator(Module module, JournalEntry entry) => OfOperator(module, entry.Kind == JournalKind.Added ? null : entry.RecordId);
}

/// <summary>收到錯誤的人看得到什麼（<see cref="ErrorAudience"/>）；真的要組錯誤時才查，成功的寫入不多查。</summary>
public sealed class ErrorReader
{
    private readonly EffectivePermissions? _perms;
    private readonly Func<CancellationToken, Task<Func<Field, bool>?>>? _look;
    private Task<Func<Field, bool>?>? _seen;

    internal ErrorReader(EffectivePermissions? perms, Func<CancellationToken, Task<Func<Field, bool>?>>? look) => (_perms, _look) = (perms, look);

    /// <summary>就照 <paramref name="perms"/> 判斷：執行的人就是收到錯誤的人，或呼叫端已經併好送值的人的權限（簽核）。</summary>
    public static ErrorReader Fixed(EffectivePermissions perms) => new(perms, null);

    /// <summary>看得到這筆記錄（新增時是這個模組與上一層）。</summary>
    public async Task<bool> SeesRecordAsync(CancellationToken ct) => _look is null || await SeenAsync(ct) is not null;

    public async Task<bool> SeesAsync(Field field, CancellationToken ct) =>
        _perms?.CanSee(field) != false && (_look is null || await SeenAsync(ct) is { } seen && seen(field));

    /// <summary>訊息裡的欄位名稱；看不到時是不透露名稱的替代字（#637）。</summary>
    public async Task<object> LabelAsync(Field field, CancellationToken ct) =>
        await SeesAsync(field, ct) ? field.LabelI18n : MessageRef.Of(MessageText.HiddenFieldName);

    private Task<Func<Field, bool>?> SeenAsync(CancellationToken ct) => _seen ??= _look!(ct);
}
