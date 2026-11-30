using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ModuleService;

/// <summary>一項模組設定的修改：<see cref="Sent"/> 為 false 代表不改；為 true 時 <see cref="Value"/> 的 null 代表清除。</summary>
public readonly record struct Setting<T>(bool Sent, T Value)
{
    public static implicit operator Setting<T>(T value) => new(true, value);
}

/// <summary>模組設定的一次修改（#162）：PUT 對映成每欄都送（任務開關 null 仍是沒送），PATCH 只送主體裡有的鍵。</summary>
public record ModuleSettingsChange(
    Setting<I18nText> Name = default, Setting<string?> Icon = default, Setting<I18nText?> Section = default,
    Setting<long?> TitleFieldId = default, Setting<string?> TitleTemplate = default, Setting<bool> TasksEnabled = default)
{
    public bool IsEmpty => this == new ModuleSettingsChange();
}

/// <summary>欄位錯誤用的鍵名：PUT 沿用大寫開頭，PATCH 用小寫開頭（與任務 PATCH 一致）。</summary>
public sealed record ModuleSettingsKeys(string Name, string Section, string TitleFieldId, string TitleTemplate)
{
    public static readonly ModuleSettingsKeys Put = new("Name", "Section", "TitleFieldId", "TitleTemplate");
    public static readonly ModuleSettingsKeys Patch = new("name", "section", "titleFieldId", "titleTemplate");
}
