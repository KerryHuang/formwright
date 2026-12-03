using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.EventService;

public record EventInput(string Key, I18nText Name, string SourceModuleKey, bool Active, EventDefinition Definition);

public record EventResponse(
    string Key, I18nText Name, string SourceModuleKey, bool Active, EventDefinition Definition, IReadOnlyList<string> Warnings)
{
    /// <summary>由哪個積木包的整合建立（s2e §4.10，設計器標「由「{0}」的整合建立」）；一般事件為 null。</summary>
    public I18nText? IntegrationApp { get; init; }
}

public static class EventMapping
{
    public static EventResponse ToResponse(this ModuleEvent e, string sourceModuleKey, IReadOnlyList<string>? warnings = null) =>
        new(e.Key, e.NameI18n, sourceModuleKey, e.Active, e.Definition, warnings ?? []);
}
