using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Views;

namespace DynamicModules.Application.Dynamic.ViewService.Data;

/// <summary>
/// 檢視的顯示方式與看板設定（階段 5 設計 §6.2、§6.5）。v1 只開放 list、board；calendar 等 v2，送來一律拒收。
/// </summary>
public static class BoardRules
{
    /// <summary>這一版能建立的顯示方式。</summary>
    public static readonly IReadOnlyList<string> Supported = [ViewDisplay.List, ViewDisplay.Board];

    public const string DisplayInvalid = "顯示方式只能是 list 或 board";
    public const string ListHasConfig = "清單檢視不帶看板設定";
    public const string BoardNeedsConfig = "看板檢視要有看板設定";
    public const string BoardHasColumns = "看板檢視不用欄位清單，請傳空陣列";

    /// <summary>沒送顯示方式視同清單（既有呼叫端照舊）。</summary>
    public static string Normalize(string? display) => string.IsNullOrEmpty(display) ? ViewDisplay.List : display;

    public static bool IsBoard(string? display) => Normalize(display) == ViewDisplay.Board;

    /// <summary>可以當分欄依據的欄位：單選（含狀態流程的狀態欄）、使用者、參照（5-3）。</summary>
    /// <summary>分欄靠 RecordIndex 分組，欄位要有索引：單選、使用者欄需開啟篩選或排序，參照欄一律有索引。</summary>
    public static bool CanGroupBy(Field f) =>
        RecordIndexer.ShouldIndex(f)
        && (f.Type is FieldType.Enum or FieldType.User || f.Type == FieldType.Reference && f.Config.RefTarget is not null);

    /// <summary>
    /// 依模組 metadata 檢查顯示方式與設定；回錯誤（沒有錯為空）與要存的 ConfigJson（清單時為 null）。
    /// 看不到的欄位（<paramref name="isVisible"/>）視同不存在：分欄、卡片、顏色欄位都不能用它。
    /// </summary>
    public static (Dictionary<string, string[]> Errors, string? ConfigJson) Check(
        Module module, string? display, JsonElement? config, Func<Field, bool>? isVisible, IMessageCatalog messages, LocaleContext locale)
    {
        var errors = new Dictionary<string, string[]>();
        var kind = Normalize(display);
        var hasConfig = config is { ValueKind: not JsonValueKind.Null };
        if (!Supported.Contains(kind))
        {
            errors["Display"] = [DisplayInvalid];
            return (errors, null);
        }
        if (kind == ViewDisplay.List)
        {
            if (hasConfig) errors["Config"] = [ListHasConfig];
            return (errors, null);
        }
        if (!hasConfig)
        {
            errors["Config"] = [BoardNeedsConfig];
            return (errors, null);
        }

        var (parsed, error, tooMany) = RecordBoardConfig.Parse(config!.Value);
        if (tooMany)
        {
            errors["Config"] = [messages.Get(locale, MessageText.BoardTooManyCardFields, RecordBoardConfig.MaxCardFields)];
            return (errors, null);
        }
        if (parsed is null)
        {
            errors["Config"] = [error!];
            return (errors, null);
        }

        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Status == FieldStatus.Active && (isVisible?.Invoke(f) ?? true)).ToDictionary(f => f.Id);
        if (!fields.TryGetValue(parsed.GroupBy, out var groupBy) || !CanGroupBy(groupBy))
            errors["Config"] = [messages.Get(locale, MessageText.BoardGroupByInvalid)];
        else if (parsed.Cards.FirstOrDefault(id => !fields.ContainsKey(id)) is var badCard and not 0)
            errors["Config"] = [$"卡片欄位 {badCard} 不存在或未啟用"];
        else if (parsed.ColorBy is { } color && !(fields.TryGetValue(color, out var c) && c.Type == FieldType.Enum))
            errors["Config"] = ["顏色欄位要是啟用中的單選欄位"];
        return (errors, errors.Count > 0 ? null : parsed.Serialize());
    }

    /// <summary>看板設定引用的欄位 Id（分欄、卡片、顏色）；共用檢視不得引用呼叫端看不到的欄位時用。</summary>
    public static IEnumerable<long> ReferencedFieldIds(ListView v)
    {
        if (RecordBoardConfig.Read(v.ConfigJson) is not { } c) yield break;
        yield return c.GroupBy;
        foreach (var id in c.Cards) yield return id;
        if (c.ColorBy is { } color) yield return color;
    }
}
