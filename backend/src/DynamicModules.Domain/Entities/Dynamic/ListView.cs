using System.Text.Json;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 清單檢視；OwnerUserId 為 null 是共用檢視，否則是該使用者的個人檢視。
/// Display 是顯示方式（<see cref="ViewDisplay"/>）；ConfigJson 是看板或日曆的設定（帶 version），清單時為 null（階段 5 設計 §6.2）。
/// </summary>
public class ListView : AuditableEntity
{
    public long Id { get; set; }
    public long ModuleId { get; set; }
    public string? OwnerUserId { get; set; }
    public I18nText NameI18n { get; set; } = new();
    public List<long> Columns { get; set; } = [];
    public JsonElement? Filter { get; set; }
    public List<ViewSort> Sort { get; set; } = [];
    public bool IsDefault { get; set; }
    public string Display { get; set; } = ViewDisplay.List;
    public string? ConfigJson { get; set; }

    /// <summary>「只看我負責的」（HRM 設計 §8.5，H-09）：再套一層本人範圍的主體判斷，不論群組範圍。</summary>
    public bool MineOnly { get; set; }
}

/// <summary>檢視的顯示方式（階段 5 設計 §6.2）：值域一次定好，calendar 由 v2 實作。</summary>
public static class ViewDisplay
{
    public const string List = "list";
    public const string Board = "board";
    public const string Calendar = "calendar";

    public static readonly IReadOnlyList<string> All = [List, Board, Calendar];
}
