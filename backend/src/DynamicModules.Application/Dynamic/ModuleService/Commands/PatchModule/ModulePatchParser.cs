using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ModuleService.Commands.PatchModule;

/// <summary>
/// 模組設定 PATCH 主體解析（比照 <c>TaskEditParser</c>）：鍵小寫開頭，沒送的不改，送 null 代表清除（name、tasksEnabled 不能 null）。
/// 表外的鍵回錯，打錯字不能靜默變成「什麼都沒改」。值是否合法（欄位存在、語系、長度）由 <see cref="ModuleSettingsApplier"/> 檢查。
/// </summary>
public static class ModulePatchParser
{
    private static readonly JsonSerializerOptions SectionOptions = new() { Converters = { new I18nTextOrStringJsonConverter() } };

    public static (ModuleSettingsChange? Change, Dictionary<string, MessageRef[]> Errors) Parse(JsonElement patch)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        if (patch.ValueKind != JsonValueKind.Object)
        {
            errors["body"] = [MessageRef.Of(MessageText.ModulePatchNotObject)];
            return (null, errors);
        }

        var change = new ModuleSettingsChange();
        foreach (var property in patch.EnumerateObject())
        {
            var value = property.Value;
            var isNull = value.ValueKind == JsonValueKind.Null;
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var ok = true;
            switch (property.Name)
            {
                case "name":
                    if (value.ValueKind == JsonValueKind.Object && TryRead(value, null, out var name)) change = change with { Name = name };
                    else ok = false;
                    break;
                case "icon":
                    if (isNull || text is not null) change = change with { Icon = new(true, text) };
                    else ok = false;
                    break;
                case "section":
                    if (isNull) change = change with { Section = new(true, null) };
                    else if (TryRead(value, SectionOptions, out var section)) change = change with { Section = new(true, section) };
                    else ok = false;
                    break;
                case "titleFieldId":
                    if (isNull) change = change with { TitleFieldId = new(true, null) };
                    else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id)) change = change with { TitleFieldId = new(true, id) };
                    else ok = false;
                    break;
                case "titleTemplate":
                    if (isNull || text is not null) change = change with { TitleTemplate = new(true, text) };
                    else ok = false;
                    break;
                case "tasksEnabled":
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) change = change with { TasksEnabled = value.GetBoolean() };
                    else ok = false;
                    break;
                default:
                    errors[property.Name] = [MessageRef.Of(MessageText.ModulePatchUnknownKey, property.Name)];
                    break;
            }
            if (!ok) errors[property.Name] = [MessageRef.Of(MessageText.ModulePatchBadType, property.Name)];
        }
        return errors.Count > 0 ? (null, errors) : (change, errors);
    }

    private static bool TryRead(JsonElement value, JsonSerializerOptions? options, out I18nText text)
    {
        try
        {
            text = value.Deserialize<I18nText>(options)!;
            return true;
        }
        catch (JsonException)
        {
            text = new I18nText();
            return false;
        }
    }
}
