using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

/// <param name="SystemKeys">略過唯讀的欄位鍵；值由系統填入（事件效果），人送的那幾個另記在 <see cref="ByOperator"/>。只供內部使用，HTTP 的請求本文是另一個型別。</param>
/// <param name="Details">鍵是明細模組的 Module.Key；只送新增、修改、刪除的列，沒列出的既有列不動。</param>
public record UpdateRecordRequest(
    long Id, Dictionary<string, JsonElement?> Values, string RowVersion, Dictionary<string, List<DetailRowInput>>? Details = null,
    IReadOnlySet<string>? SystemKeys = null)
    : IRequest<ServiceResult>, IRecordWriteRequest
{
    /// <summary>進入變更狀態的原因（s2f 設計 §4.2 第 3 條）；其他請求忽略。</summary>
    public string? AmendReason { get; init; }

    /// <summary>有給時收集表頭「必填卻沒有值」的欄位鍵（事件效果分辨錯誤種類用，同 CreateRecordRequest.RequiredMissing）；只供內部程式使用。</summary>
    [JsonIgnore]
    public ISet<string>? RequiredMissing { get; init; }

    /// <summary>以系統身分寫入、但值是人送來的部分（簽核人改可編輯欄位，vg1 設計 §7.3）；只供內部程式使用。</summary>
    [JsonIgnore]
    public OperatorInput? ByOperator { get; init; }

    /// <summary>
    /// 這次送的表頭欄位裡，人手填的那些鍵（值就算和保存值相同也算手填）；寫不進去的欄位不採認。只供內部程式使用。
    /// </summary>
    [JsonIgnore]
    public IReadOnlySet<string>? ManualKeys { get; init; }

    /// <summary>
    /// 同一次操作的前一步已經合法存下、這次只要保留的表頭欄位鍵（匯入分兩步寫同一列，匯入設計 §5.4）；只供內部程式使用。
    /// 帶值不蓋掉它們，不看這一步還能不能寫：權限在存下的那一步驗過了。不放進 <see cref="Values"/> 重送：那會被當成這次要改的欄位，受唯讀與已記帳的鎖。
    /// </summary>
    [JsonIgnore]
    public IReadOnlySet<string>? KeptKeys { get; init; }
}

/// <summary>
/// 人送來的值：<paramref name="Keys"/> 是欄位鍵（同時在 SystemKeys 裡，所以照樣略過唯讀），<paramref name="HiddenFieldIds"/> 是送的人在這一筆看不到的欄位。
/// 挑選條件、參照與帶值都以送的人判斷，不因為寫入本身用系統身分就當成系統產生的值。
/// </summary>
public sealed record OperatorInput(IReadOnlySet<string> Keys, IReadOnlySet<long> HiddenFieldIds);

/// <summary>明細列：沒有 Id 是新增；有 Id 而 Delete 為 false 是修改（Values 只帶改動的欄位）；有 Id 而 Delete 為 true 是軟刪除。</summary>
/// <param name="SystemKeys">值由系統填入（單據轉換）的欄位鍵，不受唯讀限制。只供內部使用：JsonIgnore，用戶端送的不會被採用。</param>
/// <param name="Details">這一列的子表列（s2g5 C-05：明細的明細，子表模組代號 → 列）；子表只能經表頭存檔寫入。</param>
public record DetailRowInput(
    long? Id, Dictionary<string, JsonElement?>? Values, string? RowVersion, [property: JsonPropertyName("_delete")] bool Delete = false,
    [property: JsonIgnore] IReadOnlySet<string>? SystemKeys = null,
    HashSet<string>? ManualKeys = null, Dictionary<string, List<DetailRowInput>>? Details = null);
