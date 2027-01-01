using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
/// 計畫產出的單據從哪一次執行來（s4p4 K-06）：執行紀錄、產出的記錄、建立當下的標題，以及回收判定的基準（<see cref="PlanBaseline"/>，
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
    /// <summary>回收判定的基準（<see cref="PlanBaseline"/> 的 JSON）。只有明細 Id 陣列的是舊版存的，不能用來判斷，那張單據一律保留。</summary>
    public string DetailIdsJson { get; set; } = "[]";
    /// <summary>只剩一個用途：<see cref="EvidenceLost"/> 表示指著它的東西被清掉過，再也判斷不了有沒有用過。舊版存的是歷程 Id，新版存 0。</summary>
    public long MaxHistoryId { get; set; }

    /// <summary>永久清除記錄、刪除欄位、區塊或模組時，清掉了指著這張單據的參照（s4p 設計 D-115）。</summary>
    public const long EvidenceLost = -1;
}

/// <summary>
/// 產出完成那一刻的樣子（s4p 設計 D-115）：回收前用同一支查詢重取一份，<see cref="Stamp"/> 差一點就保留。
/// 帶版本號：讀不懂的、舊版只存明細 Id 的都回 null，當成無法判斷。快照的內容改了就要換版本號，舊的才不會拿來比。
/// </summary>
public sealed record PlanBaseline(IReadOnlyList<long> Details, string Stamp)
{
    private const int Version = 2;

    /// <param name="details">當時的明細 Id。</param>
    /// <param name="trace">表頭與全部明細的快照，順序固定（<see cref="Repositories.Dynamic.IPlanRepository.ListTraceAsync"/>）。</param>
    public static PlanBaseline Of(IEnumerable<long> details, IEnumerable<string> trace) =>
        new(details.Order().ToList(), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', trace)))));

    public string ToJson() => JsonSerializer.Serialize(new { v = Version, details = Details, stamp = Stamp });

    public static PlanBaseline? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("v", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var version) && version == Version
                && root.TryGetProperty("stamp", out var stamp) && stamp.GetString() is { Length: > 0 } text && root.TryGetProperty("details", out var details)
                ? new PlanBaseline(details.EnumerateArray().Select(x => x.GetInt64()).ToList(), text) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }
}
