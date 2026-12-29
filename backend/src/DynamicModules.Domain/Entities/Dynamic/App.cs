using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

public enum AppStatus { Open, Closed }

/// <summary>
/// 已開啟的應用程式：只是帳，記錄「哪個套件、哪些模組、現在開或關」。開啟後模組與設定都屬於客戶，
/// 執行期沒有任何程式依賴套件檔（開啟時的原文另存在 <see cref="AppBaseline"/>，只有升級預覽與套用會讀）；
/// Module 本身不指向應用程式，所以沒有應用程式的模組不受影響。
/// </summary>
public class App : AuditableEntity
{
    public long Id { get; set; }
    /// <summary>= manifest.id，全站唯一。</summary>
    public string Key { get; set; } = "";
    /// <summary>manifest.kind：一般應用程式或共用主檔。</summary>
    public AppKind Kind { get; set; } = AppKind.App;
    public I18nText NameI18n { get; set; } = new();
    public string? Icon { get; set; }
    /// <summary>manifest.version。升級的判斷依據（套件更新設計 §7.2）：候選新版的版號比它大才算有新版，相同是最新，較小不支援降版。</summary>
    public string PackageVersion { get; set; } = "";
    public int FormatVersion { get; set; }
    /// <summary>builtIn 或 imported。</summary>
    public string Source { get; set; } = "";
    public AppStatus Status { get; set; }
    /// <summary>manifest.requires 的副本（JSON）；相依判斷的依據之一。</summary>
    public AppRequires Requires { get; set; } = new();
    /// <summary>GUID 字串，每次寫入換新值，避免兩位管理員同時開關。</summary>
    public string RowVersion { get; set; } = "";
    public List<AppModule> Modules { get; set; } = [];
    public List<AppReport> Reports { get; set; } = [];
    /// <summary>開啟當時 integrations 的原文副本（JSON 陣列）；調和只看它，不看目錄，所以目錄換版不影響已開啟的應用程式。</summary>
    public string? IntegrationsJson { get; set; }
    /// <summary>開啟當時 feeds 的原文副本（JSON 陣列，tx1a §8.8）；外部資料來源的執行與匯出只看它。沒有時是 null。</summary>
    public string? FeedsJson { get; set; }
    /// <summary>開啟當時 structures 的原文副本（JSON 陣列，s4p2 K-02）；結構的生效檢查與展開只看它，代號經應用程式的代號對照解析。沒有時是 null。</summary>
    public string? StructuresJson { get; set; }
    /// <summary>開啟當時 plans 的原文副本（JSON 陣列，s4p4 K-06）；計畫的執行、設定與守衛只看它。沒有時是 null。</summary>
    public string? PlansJson { get; set; }

    public void TouchRowVersion() => RowVersion = Guid.NewGuid().ToString();
}

/// <summary>套件宣告的相依：其他應用程式的模組、既有實體，以及共用主檔（requires.masters，格式 6）。</summary>
public class AppRequires
{
    public List<AppRequirement> Apps { get; set; } = [];
    public List<string> Entities { get; set; } = [];
    public List<AppRequirement> Masters { get; set; } = [];
}

public class AppRequirement
{
    public string Id { get; set; } = "";
    public List<string> Modules { get; set; } = [];
}

/// <summary>套件內模組代號對實際模組；Code 開啟後永遠不變，其他套件靠它引用。</summary>
public class AppModule
{
    public long AppId { get; set; }
    public string Code { get; set; } = "";
    public long ModuleId { get; set; }
}

/// <summary>套件內報表代號對實際報表；匯出重建 reports[]，刪除應用程式時一併刪除報表。</summary>
public class AppReport
{
    public long AppId { get; set; }
    public long ReportId { get; set; }
    public string Code { get; set; } = "";
}

/// <summary>
/// 開啟時的代號對照：套件內的限定欄位名 &lt;模組代號&gt;.&lt;欄位代號&gt; 對實際欄位。外鍵 cascade，欄位被刪對照列就跟著消失，
/// 整合靠它解析夥伴的符號，匯出靠它保留原始代號。
/// </summary>
public class AppField
{
    public long AppId { get; set; }
    public string Name { get; set; } = "";
    public long FieldId { get; set; }
}

/// <summary>&lt;模組代號&gt;.&lt;選項代號&gt; 對實際選項。</summary>
public class AppOption
{
    public long AppId { get; set; }
    public string Name { get; set; } = "";
    public long OptionId { get; set; }
}

/// <summary>&lt;模組代號&gt;.&lt;區塊代號&gt; 對實際區塊；整合要把欄位加進擁有者既有的區塊。</summary>
public class AppBlock
{
    public long AppId { get; set; }
    public string Name { get; set; } = "";
    public long BlockId { get; set; }
}

/// <summary>
/// 應用程式宣告的一個整合（可選相依）的執行狀態。Status 只是上一次調和的結果，守衛每次重算；
/// ItemsJson 登記整合建立的欄位、事件、檢查（見設計 §4）。
/// </summary>
public class AppIntegration
{
    public long AppId { get; set; }
    public string Code { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Installed { get; set; }
    public string Status { get; set; } = "";
    public string? Reason { get; set; }
    public string ItemsJson { get; set; } = "{}";
}

/// <summary>
/// 升級的基準（套件更新設計 §5）：開啟時（或上一次套用升級後）的套件原文與開啟選擇，一個應用程式一列、不留歷史。
/// 只有升級預覽與套用會讀；開啟後的執行期不讀它。刪除應用程式時隨外鍵 cascade 刪除。
/// </summary>
public class AppBaseline
{
    public long AppId { get; set; }
    /// <summary>套件原文：內建的是目錄檔（去 BOM）、匯入的是收到的原文；v1 範本檔例外，存開啟當下升級後的 v2（§5.2）。</summary>
    public string PackageJson { get; set; } = "";
    /// <summary>套件群組代號 → 群組 id（JSON 物件）；開啟時略過或沒列出的代號值為 null（§5.3）。</summary>
    public string GroupMapJson { get; set; } = "{}";
    /// <summary>開啟時取消勾選的限定欄位名（JSON 字串陣列）。</summary>
    public string ExcludedFieldsJson { get; set; } = "[]";
    /// <summary>上一次升級列出、可以勾卻沒勾的項目（JSON 陣列，§9.2）；pkg1c 起才寫入。</summary>
    public string SkippedJson { get; set; } = "[]";
    /// <summary>寫入基準的時間（牆上時間，取 IBusinessTime.Now）。</summary>
    public DateTime CapturedTime { get; set; }
}

/// <summary>匯入的套件；Json 是收到的原文（每次讀取才升級，不回寫）。</summary>
public class AppPackage : AuditableEntity
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public string Version { get; set; } = "";
    public string Json { get; set; } = "";
}
