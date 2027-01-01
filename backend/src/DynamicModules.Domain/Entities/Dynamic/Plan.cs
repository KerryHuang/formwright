namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 計畫的客戶設定與最後一次排程（s4p4 K-07）：和套件宣告分開存，升版保留。鍵是應用程式 id.計畫代碼（同 <see cref="Module.PlanKey"/>）。
/// 沒有列＝沒設定過：不啟用，時間用套件的出廠時間。
/// </summary>
public class PlanSetting
{
    public string PlanKey { get; set; } = "";
    public long AppId { get; set; }
    public bool Active { get; set; }
    /// <summary>HH:mm（營運時區）；null 時用套件的出廠時間。</summary>
    public string? Time { get; set; }
    /// <summary>執行身分（使用者 Id）；排程以他的權限執行。</summary>
    public string? RunAsUserId { get; set; }
    /// <summary>開啟排程當時的計畫定義指紋；和現在的不同就不跑、自動關閉。</summary>
    public string? Fingerprint { get; set; }
    /// <summary>因為計畫內容變更而自動關閉（重新開啟後清掉）。</summary>
    public bool ClosedByChange { get; set; }
    /// <summary>最後一次排程的營運日（成功或失敗都算；手動執行不算）。</summary>
    public DateOnly? LastRunDate { get; set; }
    /// <summary>succeeded 或 failed。</summary>
    public string? LastResult { get; set; }
    /// <summary>GUID 字串，每次改設定換新值，避免兩位管理員互相蓋掉。</summary>
    public string RowVersion { get; set; } = "";

    public const string Succeeded = "succeeded", Failed = "failed";

    public void TouchRowVersion() => RowVersion = Guid.NewGuid().ToString();
}

/// <summary>
/// 計畫產出的單據從哪一次執行來（s4p4 K-06）：執行紀錄、產出的記錄、建立當下的標題，以及回收判定的基準（明細 Id 與最大歷程 Id，
/// 所有寫入後階段跑完、提交之前才存）。
/// </summary>
public class PlanOutput
{
    public long Id { get; set; }
    public string PlanKey { get; set; } = "";
    public long RunRecordId { get; set; }
    public long OutputModuleId { get; set; }
    public long OutputRecordId { get; set; }
    /// <summary>建立當下的標題；單據刪除後紀錄上仍看得到當時的單號（讀者仍要有權限）。</summary>
    public string Title { get; set; } = "";
    /// <summary>這張單據對應的執行紀錄明細 Id（JSON 陣列）。</summary>
    public string RunLineIdsJson { get; set; } = "[]";
    /// <summary>基準：建立當下的明細 Id（JSON 陣列）。</summary>
    public string DetailIdsJson { get; set; } = "[]";
    /// <summary>基準：表頭與明細當時最大的歷程 Id；<see cref="EvidenceLost"/> 表示之後的痕跡被清掉過，再也判斷不了有沒有人碰過。</summary>
    public long MaxHistoryId { get; set; }

    /// <summary>刪除欄位、模組或永久清除記錄時，清掉了這張單據的歷程或指著它的記錄（s4p 設計 D-115）。</summary>
    public const long EvidenceLost = -1;
}
