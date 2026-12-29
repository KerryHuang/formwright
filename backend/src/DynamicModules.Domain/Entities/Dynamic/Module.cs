using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

public class Module : AuditableEntity
{
    /// <summary>模組代碼的長度上限（技術限制：資料庫欄寬，資料表設定與 MCP 工具參數共用）。</summary>
    public const int KeyMaxLength = 40;
    /// <summary>計畫鍵的長度上限（技術限制：應用程式 id 40＋點＋計畫代碼 40）。</summary>
    public const int PlanKeyMaxLength = 81;

    public long Id { get; set; }
    public string Key { get; set; } = "";
    public string ProgramCode { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
    public string? Icon { get; set; }
    /// <summary>選單分區的分組鍵（繁中文字）；不同應用程式同名的分區在選單合成一組。寫入走 <see cref="SetSection"/>。</summary>
    public string? Section { get; set; }
    /// <summary>選單分區的多語系文字；null 的舊資料視為只有繁中（見 <see cref="SectionText"/>）。</summary>
    public I18nText? SectionI18n { get; set; }
    public long? TitleFieldId { get; set; }
    /// <summary>標題樣板（{} 內是欄位 Id，例如 {12} {13}）；null 時標題就是 TitleFieldId 那個欄位的值。見 <see cref="Modules.TitleTemplate"/>。</summary>
    public string? TitleTemplate { get; set; }
    public ModuleStatus Status { get; set; }
    public ModuleKind Kind { get; set; } = ModuleKind.Standalone;
    /// <summary>擴充模組所擴充的既有實體鍵；standalone 為 null。</summary>
    public string? HostEntityKey { get; set; }
    public int Version { get; set; }
    /// <summary>關閉時記錄頁不顯示任務、不能新增、規則不觸發；既有任務保留（任務設計 §4.4）。</summary>
    public bool TasksEnabled { get; set; } = true;
    /// <summary>
    /// 記錄主體的人員欄位（HRM 設計 §8.2，H-08）：本模組表頭的使用者欄位，或指向「本身主體人員是使用者欄位」的模組的參照欄位（只准一層，T-04）；
    /// null＝建立者。只有權限設定持有者與系統管理員能改（U-14）。
    /// </summary>
    public long? SubjectPersonFieldId { get; set; }
    /// <summary>記錄主體的部門欄位：本模組表頭指向核心部門的參照欄位；null＝主體人員現在的部門（經參照時看目標模組的主體部門）。</summary>
    public long? SubjectDepartmentFieldId { get; set; }
    /// <summary>複製記錄（s4p2 K-04）：null 或 Enabled 為 false 時記錄頁沒有「複製」。只能由套件宣告（設計器可看、不能改）。</summary>
    public ModuleCopy? Copy { get; set; }
    /// <summary>這個模組是哪個計畫的執行紀錄（s4p4 K-06，表頭與明細都記）：應用程式 id.計畫代碼；不是執行紀錄時是 null。只有套件的開啟與升版會寫。</summary>
    public string? PlanKey { get; set; }
    public List<Block> Blocks { get; set; } = [];
    public List<Rule> Rules { get; set; } = [];
    /// <summary>狀態機；沒有就是 null。includeChildren 時載入。</summary>
    public Workflow? Workflow { get; set; }

    /// <summary>
    /// 決定記錄標題的欄位：標題欄位加上標題樣板引用的欄位。這些欄位不能停用、刪除或設為隱藏，
    /// 而且使用者要全部看得到才看得到標題（fail-closed）。
    /// </summary>
    public IReadOnlyList<long> TitleFieldIds() =>
        (TitleFieldId is { } id ? new[] { id } : []).Concat(Modules.TitleTemplate.FieldIds(TitleTemplate)).Distinct().ToList();

    /// <summary>
    /// 選單分區的多語系文字；沒有分區是 null，SectionI18n 是 null 的舊資料視為 {"zh-TW": Section}。
    /// 讀取端正規化：升級前存進去的 null 或空白語系在這裡去掉，不流到 API 回應、匯出與套件升級（新驗證拒收 null 值，不溯及既有資料）。
    /// </summary>
    public I18nText? SectionText() =>
        string.IsNullOrEmpty(Section) ? null
        : SectionI18n?.Compacted() ?? new I18nText([KeyValuePair.Create(I18nText.FallbackLocale, Section)]);

    /// <summary>設定選單分區：Section 取繁中、SectionI18n 存整個物件；各語系去前後空白、丟掉空白的語系；繁中空白視同不分區，兩者都清成 null。</summary>
    public void SetSection(I18nText? text)
    {
        // Compacted 每次給新的實例，EF 才偵測得到 JSON 欄位變更
        var compact = text?.Compacted();
        var zh = compact?.Values.GetValueOrDefault(I18nText.FallbackLocale);
        if (string.IsNullOrWhiteSpace(zh))
        {
            Section = null;
            SectionI18n = null;
            return;
        }
        Section = zh;
        SectionI18n = compact;
    }

    /// <summary>metadata 異動時呼叫：版本加一並更新修改稽核。</summary>
    public void TouchVersion(string userId, DateTime now)
    {
        Version++;
        StampModified(userId, now);
    }
}
