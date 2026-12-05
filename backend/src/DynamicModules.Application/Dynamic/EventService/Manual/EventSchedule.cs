using System.Globalization;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>排程觸發的時間（s2g4 C-10）：HH:mm，營運時區。</summary>
public static class EventSchedule
{
    public static bool TryParseAt(string? at, out TimeOnly time)
    {
        time = default;
        return at is { Length: 5 } && TimeOnly.TryParseExact(at, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }
}
