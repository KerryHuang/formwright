using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TemplateService.Data;

// 第 8 階段決策 1 的範本格式（formatVersion 1、2）。範本內以代號互相引用，套用時才配發 id。
// 集合屬性在 JSON 缺漏時視為空清單；Config 缺漏時視為空物件。

/// <summary>
/// 1：語系鍵只收四語（同套件格式 2–9）。
/// 2：語系鍵改只驗代碼格式、欄位可帶 excludeFromAi（同套件格式 10，名稱多語設計 §8.1、§9 第 5 點）。
/// 範本讀取器不拒絕未知屬性，舊版程式讀到格式 2 會因版號整份擋下，不會靜默丟掉旗標；匯出一律寫目前版本。
/// </summary>
public record TemplatePackage(
    int FormatVersion, string Key, I18nText Name, I18nText? Description,
    List<TemplateModule> Modules, List<string>? Warnings)
{
    public const int CurrentFormatVersion = 2;
    public const int MinFormatVersion = 1;

    public List<TemplateModule> Modules { get; init; } = Modules ?? [];
}

/// <summary>
/// Section 是選單分區：JSON 可以是字串（只有繁中）或多語系物件，見 <see cref="SectionTextJsonConverter"/>。
/// TitleField 只有擴充模組可以是 null（標題取自既有資料）。
/// TitleTemplate 是標題樣板，例如 <c>{no} {name}</c>，{} 內是本模組的欄位代號；有值時記錄標題照樣板組成。
/// Extensible 只有主檔套件的模組可以設（接受其他應用程式貢獻欄位）。兩者都是應用程式套件格式 6 才有。
/// TasksEnabled 只有 false 有意義，省略＝開；應用程式套件格式 7 才有，模組範本也適用（任務設計 §4.4）。
/// </summary>
public record TemplateModule(
    string Code, string Key, I18nText Name, string? Icon,
    [property: JsonConverter(typeof(SectionTextJsonConverter))] I18nText? Section, ModuleKind Kind,
    string? HostEntityKey, string? TitleField, List<TemplateBlock> Blocks, List<TemplateRule> Rules,
    List<TemplateView> Views, List<TemplatePermission> Permissions, bool? Extensible = null, string? TitleTemplate = null,
    bool? TasksEnabled = null, TemplateSubject? Subject = null)
{
    public List<TemplateBlock> Blocks { get; init; } = Blocks ?? [];
    public List<TemplateRule> Rules { get; init; } = Rules ?? [];
    public List<TemplateView> Views { get; init; } = Views ?? [];
    public List<TemplatePermission> Permissions { get; init; } = Permissions ?? [];

    /// <summary>格式 37（s4p2 K-04）：複製記錄。Reset 是本模組表頭欄位代號，複製時清空。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TemplateCopy? Copy { get; init; }
}

/// <summary>模組的複製記錄設定（格式 37，K-04）：Enabled 開啟記錄頁「複製」；Reset 是複製時清空的表頭欄位代號。</summary>
public record TemplateCopy(bool Enabled, List<string>? Reset)
{
    public List<string>? Reset { get; init; } = Reset is { Count: > 0 } ? Reset : null;
}

/// <summary>Columns 在 JSON 缺漏時為 null：開啟時用新區塊的欄數（政策 form.defaultColumns）；超過 form.maxColumns 時夾到上限。</summary>
public record TemplateBlock(string Code, I18nText Label, bool Collapsed, List<TemplateField> Fields, int? Columns = null)
{
    public List<TemplateField> Fields { get; init; } = Fields ?? [];
}

/// <summary>
/// Config 是 FieldConfig 的 JSON，但 formula、選項、rollup、parentDefaultField 用代號；替換在套用時做。
/// Active 是 false 代表客戶停用了這個欄位（應用程式套件格式 6，只用在主檔模組與貢獻欄位）；省略時為啟用。
/// ExcludeFromAi 是「不提供給 AI」旗標（應用程式套件格式 10、範本格式 2；名稱多語設計 §8.1）：省略等於 false，匯出只寫 true；
/// 套用時寫入 true 要權限設定，只加不減（重新套用不清掉既有的 true）。
/// </summary>
public record TemplateField(
    string Code, FieldType Type, I18nText Label, JsonElement Config, List<TemplateOption> Options, bool? Active = null, bool? ExcludeFromAi = null)
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    public JsonElement Config { get; init; } = Config.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? EmptyObject : Config;
    public List<TemplateOption> Options { get; init; } = Options ?? [];
}

public record TemplateOption(string Code, I18nText Label, string? Color);

/// <summary>Targets 是 field:代號、block:代號 或 *；Options 是選項代號（選項限制用）。</summary>
public record TemplateRule(RuleKind Kind, List<string> Targets, JsonElement Condition, List<string> Options, I18nText? Message, bool Active)
{
    public List<string> Targets { get; init; } = Targets ?? [];
    public List<string> Options { get; init; } = Options ?? [];
}

/// <summary>
/// Display 省略＝list；board 時 Board 必填、Columns 為空（套件格式 29 起，階段 5 設計 §6.6）。
/// MineOnly：「只看我負責的」（套件格式 31 起，HRM 設計 §8.5）。
/// </summary>
public record TemplateView(I18nText Name, List<string> Columns, JsonElement? Filter, List<TemplateSort> Sort, bool IsDefault,
    string? Display = null, TemplateBoard? Board = null, bool? MineOnly = null)
{
    public List<string> Columns { get; init; } = Columns ?? [];
    public List<TemplateSort> Sort { get; init; } = Sort ?? [];
}

/// <summary>
/// 記錄主體（資料範圍依據，套件格式 31 起，HRM 設計 §8.2）：本模組表頭欄位代號。Person 是使用者欄位，或參照欄位（目標模組的主體人員是使用者欄位，只准一層）；
/// Department 是部門參照欄位。兩者都省略等於沒宣告。
/// </summary>
public record TemplateSubject(string? Person = null, string? Department = null);

/// <summary>看板設定，欄位用代號（同檢視的看板設定，§6.2）：分欄、卡片欄位（最多 6 個）、顏色、隱藏空欄、欄排序 count|title。</summary>
public record TemplateBoard(string GroupBy, List<string>? CardFields = null, string? ColorBy = null, bool? HideEmptyColumns = null, string? ColumnOrder = null);

public record TemplateSort(string Field, string Order);

/// <summary>Group 是權限群組的 Key（如 sales）。</summary>
public record TemplatePermission(string Group, PrivilegesDto Privileges, DataScope? Scope);
