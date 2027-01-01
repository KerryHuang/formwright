using DynamicModules.Application.Common.Localization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Common;

public sealed class ServiceResult
{
    private static readonly IReadOnlyDictionary<string, MessageRef[]> NoErrors = new Dictionary<string, MessageRef[]>();

    private ServiceResult() { }

    public bool IsSuccess { get; private init; }
    public bool IsCreated { get; private init; }
    public bool IsNotFound { get; private init; }
    public bool IsConflict { get; private init; }
    public bool IsForbidden { get; private init; }
    /// <summary>422：請求本身合法，但與先前同一把冪等金鑰的內容不同。</summary>
    public bool IsUnprocessable { get; private init; }
    public bool IsUnauthorized { get; private init; }
    /// <summary>429：被降速（例如建立 MCP 權杖時重新輸入密碼，與登入同一套限流）。</summary>
    public bool IsTooManyRequests { get; private init; }
    internal MessageRef? MessageSource { get; private init; }
    /// <summary>訊息的字串表鍵（字面值是 null）：給 MCP 執行器對照錯誤代碼用，不給使用者。</summary>
    public string? MessageKey => MessageSource?.Key;
    /// <summary>繁中，只給 log 與測試；回給使用者的文字由 WebAPI 依請求語系用 <see cref="MessageIn(IMessageCatalog, LocaleContext)"/> 解析。</summary>
    public string? Message => MessageIn(I18nText.FallbackLocale);
    /// <summary>給前端判斷用的機器代碼（如 stale）；沒有時是 null。</summary>
    public string? Code { get; private init; }
    /// <summary>與 <see cref="Code"/> 搭配的參數（如 { count }）。</summary>
    public object? Params { get; private init; }
    public object? Data { get; private init; }
    private IReadOnlyDictionary<string, MessageRef[]> ErrorRefs { get; init; } = NoErrors;
    /// <summary>繁中的欄位錯誤，只給 log 與測試；回給使用者的由 <see cref="ErrorsIn(IMessageCatalog, LocaleContext)"/> 解析。</summary>
    public IReadOnlyDictionary<string, string[]> Errors => ErrorsIn(I18nText.FallbackLocale);

    /// <summary>驗證失敗（400）：沒有其他狀態旗標，但帶有欄位錯誤。</summary>
    public bool IsInvalid => ErrorRefs.Count > 0;

    /// <summary>沿請求語系的退回鏈經 catalog 解析（語系包 i4c 計畫判斷 5）。</summary>
    public string? MessageIn(IMessageCatalog messages, LocaleContext lc) => MessageSource?.Resolve(messages, lc, translateLiteral: true);

    public IReadOnlyDictionary<string, string[]> ErrorsIn(IMessageCatalog messages, LocaleContext lc) =>
        ErrorRefs.ToDictionary(kv => kv.Key, kv => kv.Value.Select(m => m.Resolve(messages, lc)).ToArray());

    /// <summary>只認內建四語的舊路徑（給 log 與測試）。</summary>
    public string? MessageIn(string? locale, IReadOnlyList<string>? fallbacks = null) =>
        MessageSource?.Resolve(locale, translateLiteral: true, fallbacks);

    public IReadOnlyDictionary<string, string[]> ErrorsIn(string? locale, IReadOnlyList<string>? fallbacks = null) =>
        ErrorRefs.ToDictionary(kv => kv.Key, kv => kv.Value.Select(m => m.Resolve(locale, fallbacks: fallbacks)).ToArray());

    /// <summary>欄位錯誤前面補上說明：只併進本來就有錯的鍵，其他說明略過。</summary>
    public ServiceResult WithExplanations(IEnumerable<(string Key, MessageRef Message)> explanations)
    {
        var errors = new Dictionary<string, MessageRef[]>(ErrorRefs);
        foreach (var group in explanations.GroupBy(x => x.Key))
            if (errors.TryGetValue(group.Key, out var existing))
                errors[group.Key] = [.. group.Select(x => x.Message), .. existing];
        return IsInvalid ? new() { ErrorRefs = errors, Code = Code } : this;
    }

    /// <summary>欄位錯誤的鍵換一種寫法（例如分組建立時組內的列次換回原本送出的列次），訊息不變。</summary>
    public ServiceResult WithErrorKeys(Func<string, string> rename) =>
        IsInvalid ? new() { ErrorRefs = ErrorRefs.ToDictionary(kv => rename(kv.Key), kv => kv.Value), Code = Code } : this;

    /// <summary>
    /// 匯入逐列寫入時，內層請求的失敗結果標上檔案行號（匯入設計 §5.8）：欄位錯誤的鍵加 <c>rows[行號].</c> 前綴，並在整筆層級註明後面的列還沒檢查；
    /// 其他狀態在訊息前加行號。狀態、代碼、參數與附帶資料都不變。
    /// </summary>
    public ServiceResult ForRow(int line)
    {
        if (IsSuccess) return this;
        var prefix = $"rows[{line}].";
        var errors = ErrorRefs.ToDictionary(kv => prefix + kv.Key, kv => kv.Value);
        if (IsInvalid)
        {
            var whole = prefix + Dynamic.RecordService.RecordValueProcessor.RecordErrorKey;
            errors[whole] = [.. errors.GetValueOrDefault(whole) ?? [], MessageRef.Of(MessageText.ImportRestUnchecked)];
        }
        return new()
        {
            IsNotFound = IsNotFound, IsConflict = IsConflict, IsForbidden = IsForbidden, IsUnprocessable = IsUnprocessable,
            IsUnauthorized = IsUnauthorized, IsTooManyRequests = IsTooManyRequests,
            MessageSource = IsInvalid ? MessageSource : MessageRef.Of(MessageText.ImportRowFailed, line, (MessageSource ?? MessageRef.Literal("")).AsArgument()),
            ErrorRefs = errors, Code = Code, Params = Params, Data = Data
        };
    }

    public static ServiceResult Success(object? data = null) => new() { IsSuccess = true, Data = data };

    public static ServiceResult Created(object data) => new() { IsSuccess = true, IsCreated = true, Data = data };

    public static ServiceResult NotFound(MessageRef? message) => new() { IsNotFound = true, MessageSource = message };

    /// <summary>404 並帶機器代碼（例如 <c>localePackPreviewExpired</c>）：回應多一個 <c>code</c>。</summary>
    public static ServiceResult NotFound(MessageRef? message, string code) => new() { IsNotFound = true, MessageSource = message, Code = code };

    public static ServiceResult Conflict(MessageRef? message, string? code = null, object? @params = null) =>
        new() { IsConflict = true, MessageSource = message, Code = code, Params = @params };

    /// <summary>RowVersion 不符：資料已被其他人修改（code stale）。</summary>
    public static ServiceResult Stale() => Conflict(MessageRef.Of(MessageText.Stale), "stale");

    /// <summary>409 並帶額外資料；WebAPI 把 data 的屬性展開到 message 旁邊。</summary>
    public static ServiceResult ConflictWith(MessageRef? message, object data, string? code = null) =>
        new() { IsConflict = true, MessageSource = message, Data = data, Code = code };

    public static ServiceResult Unprocessable(MessageRef? message) => new() { IsUnprocessable = true, MessageSource = message };

    /// <summary>422 並帶代碼與參數（例如測試信寄不出去的階段與回應碼）。</summary>
    public static ServiceResult Unprocessable(MessageRef? message, string code, object? @params = null) =>
        new() { IsUnprocessable = true, MessageSource = message, Code = code, Params = @params };

    public static ServiceResult Forbidden() => new() { IsForbidden = true, MessageSource = MessageRef.Of(MessageText.Forbidden) };

    /// <summary>403 並說明原因（例如「你以主管身分只能改負責人」）。</summary>
    public static ServiceResult Forbidden(MessageRef message) => new() { IsForbidden = true, MessageSource = message };

    /// <summary>403 並帶機器代碼（例如 <c>permissionAdminRequired</c>，權限軸設計 §10）：回應多一個 <c>code</c>。</summary>
    public static ServiceResult Forbidden(MessageRef message, string code) =>
        new() { IsForbidden = true, MessageSource = message, Code = code };

    public static ServiceResult Unauthorized(MessageRef? message) => new() { IsUnauthorized = true, MessageSource = message };

    /// <summary>429 並帶機器代碼。</summary>
    public static ServiceResult TooManyRequests(MessageRef message, string code) =>
        new() { IsTooManyRequests = true, MessageSource = message, Code = code };

    public static ServiceResult Invalid(IDictionary<string, string[]> errors) =>
        new() { ErrorRefs = errors.ToDictionary(kv => kv.Key, kv => kv.Value.Select(MessageRef.Literal).ToArray()) };

    public static ServiceResult Invalid(IDictionary<string, MessageRef[]> errors) =>
        new() { ErrorRefs = new Dictionary<string, MessageRef[]>(errors) };

    public static ServiceResult Invalid(string key, MessageRef message) =>
        new() { ErrorRefs = new Dictionary<string, MessageRef[]> { [key] = [message] } };

    /// <summary>單一欄位錯誤、字面訊息（等同 <c>Invalid(key, MessageRef.Literal(message))</c>）。</summary>
    public static ServiceResult Invalid(string key, string message) => Invalid(key, MessageRef.Literal(message));

    /// <summary>400 並帶代碼（例如 <c>smtpPlaintextAuth</c>）：回應多一個 <c>code</c>，欄位錯誤照常。</summary>
    public static ServiceResult Invalid(string key, MessageRef message, string code) =>
        new() { ErrorRefs = new Dictionary<string, MessageRef[]> { [key] = [message] }, Code = code };
}
