using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 鎖定組（s3b 設計 §4.1、§4.2）：一組一起月結的模組。<see cref="LockedThrough"/> 是鎖定日，依據欄位的日期小於或等於它的記錄就是已鎖定；
/// null 表示還沒鎖過。<see cref="AppId"/> 是宣告它的套件（客戶自建為 null）；<see cref="Code"/> 全系統唯一。
/// </summary>
public class PeriodLockGroup : AuditableEntity
{
    public long Id { get; set; }
    public string Code { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
    public DateOnly? LockedThrough { get; set; }
    /// <summary>有未完成記錄時仍可鎖定（出廠 false＝擋下，主控裁決 U-03）。</summary>
    public bool AllowOpenRecords { get; set; }
    public long? AppId { get; set; }
    public string RowVersion { get; set; } = Guid.NewGuid().ToString();
}

/// <summary>成員：鎖定組裡的一個非明細模組，依 <see cref="DateFieldId"/>（該模組自己的日期或日期時間欄位）判斷期間。</summary>
public class PeriodLockMember
{
    public long Id { get; set; }
    public long GroupId { get; set; }
    public long ModuleId { get; set; }
    public long DateFieldId { get; set; }
    /// <summary>鎖前檢查的未完成狀態（狀態欄位的選項 Id）；空清單表示只看進行中的簽核。</summary>
    public List<long> OpenStateOptionIds { get; set; } = [];
}

/// <summary>授權（§4.7）：群組可以鎖定、解鎖，或兩者都可以。群組刪除時一併刪除（不會被新群組繼承）。</summary>
public class PeriodLockGrant
{
    public long Id { get; set; }
    public long GroupId { get; set; }
    public long UserGroupId { get; set; }
    public bool CanLock { get; set; }
    public bool CanUnlock { get; set; }
}

/// <summary>歷程（D-08）：只增不改。FromDate、ToDate 是動作前後的鎖定日；define 時兩者相同。</summary>
public class PeriodLockHistory
{
    public long Id { get; set; }
    public long GroupId { get; set; }
    public string Action { get; set; } = "";
    public DateOnly? FromDate { get; set; }
    public DateOnly? ToDate { get; set; }
    public string? Reason { get; set; }
    public string UserId { get; set; } = "";
    public DateTime CreatedTime { get; set; }
    public string? OperationId { get; set; }

    public const string Lock = "lock", Unlock = "unlock", Define = "define";

    /// <summary>原因的長度上限（技術限制，資料庫欄位長度）。</summary>
    public const int ReasonMaxLength = 500;
}
