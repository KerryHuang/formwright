using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 核心部門當參照目標（HRM 設計 §7.1，H-04）：鍵是部門 Id 字串、標題是請求語系的部門名稱；候選依組織樹先序排列（同層依 SortOrder、Code），
/// 帶深度給挑選器縮排，只列啟用中的。停用的已存值照常有標題，由 <see cref="InactiveAsync"/> 標出。
/// </summary>
public sealed class DepartmentReferenceProvider(IOrganizationRepository org, RequestLocale locale) : IReferenceProvider
{
    public const string Key = "department";

    public string EntityKey => Key;

    public I18nText Name { get; } = new([
        KeyValuePair.Create("zh-TW", "部門"), KeyValuePair.Create("en-US", "Department"),
        KeyValuePair.Create("th", "แผนก"), KeyValuePair.Create("vi", "Phòng ban")]);

    public bool CanHostExtension => false;

    public async Task<LightPage> LightAsync(string? keyword, int page, int size, CancellationToken ct)
    {
        var all = await org.ListAsync(ct);
        var lc = locale.Current;
        var children = all.ToLookup(d => d.ParentId);
        var ids = all.Select(d => d.Id).ToHashSet();
        var ordered = new List<(Domain.Entities.Dynamic.Department Dept, int Depth)>();
        var visited = new HashSet<long>();
        void Walk(long? parent, int depth)
        {
            foreach (var d in children[parent])
            {
                if (!visited.Add(d.Id)) continue;
                ordered.Add((d, depth));
                Walk(d.Id, depth + 1);
            }
        }
        Walk(null, 0);
        // 上級不存在的（理論上不會有）當樹根，不漏列
        foreach (var d in all.Where(d => d.ParentId is { } p && !ids.Contains(p))) if (visited.Add(d.Id)) ordered.Add((d, 0));

        var k = keyword?.Trim();
        var rows = ordered.Where(x => x.Dept.Active).Select(x => (x.Dept, x.Depth, Title: x.Dept.NameI18n.Resolve(lc)))
            .Where(x => string.IsNullOrEmpty(k) || x.Title.Contains(k, StringComparison.OrdinalIgnoreCase)
                || x.Dept.Code.Contains(k, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var items = rows.Skip((page - 1) * size).Take(size)
            .Select(x => new LightItem(KeyOf(x.Dept.Id), x.Title) { Depth = x.Depth }).ToList();
        return new LightPage(items, rows.Count);
    }

    public async Task<IReadOnlyDictionary<string, string>> TitlesAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var lc = locale.Current;
        return (await org.ListAsync(ct)).Where(d => keys.Contains(KeyOf(d.Id))).ToDictionary(d => KeyOf(d.Id), d => d.NameI18n.Resolve(lc));
    }

    public async Task<IReadOnlySet<string>> InactiveAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        (await org.ListAsync(ct)).Where(d => !d.Active && keys.Contains(KeyOf(d.Id))).Select(d => KeyOf(d.Id)).ToHashSet();

    private static string KeyOf(long id) => id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>核心工作時段（班別）當參照目標（HRM 設計 §7.1）：鍵是班別 Id 字串、標題是請求語系的名稱；候選只列啟用中的，依 SortOrder、Code。</summary>
public sealed class WorkScheduleReferenceProvider(IWorkCalendarRepository calendar, RequestLocale locale) : IReferenceProvider
{
    public const string Key = "workSchedule";

    public string EntityKey => Key;

    public I18nText Name { get; } = new([
        KeyValuePair.Create("zh-TW", "班別"), KeyValuePair.Create("en-US", "Shift"),
        KeyValuePair.Create("th", "กะการทำงาน"), KeyValuePair.Create("vi", "Ca làm việc")]);

    public bool CanHostExtension => false;

    public async Task<LightPage> LightAsync(string? keyword, int page, int size, CancellationToken ct)
    {
        var lc = locale.Current;
        var k = keyword?.Trim();
        var rows = (await calendar.ListSchedulesAsync(ct)).Where(s => s.Active)
            .Select(s => (s.Id, s.Code, Title: s.NameI18n.Resolve(lc)))
            .Where(x => string.IsNullOrEmpty(k) || x.Title.Contains(k, StringComparison.OrdinalIgnoreCase)
                || x.Code.Contains(k, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var items = rows.Skip((page - 1) * size).Take(size).Select(x => new LightItem(KeyOf(x.Id), x.Title)).ToList();
        return new LightPage(items, rows.Count);
    }

    public async Task<IReadOnlyDictionary<string, string>> TitlesAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var lc = locale.Current;
        return (await calendar.ListSchedulesAsync(ct)).Where(s => keys.Contains(KeyOf(s.Id)))
            .ToDictionary(s => KeyOf(s.Id), s => s.NameI18n.Resolve(lc));
    }

    public async Task<IReadOnlySet<string>> InactiveAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        (await calendar.ListSchedulesAsync(ct)).Where(s => !s.Active && keys.Contains(KeyOf(s.Id))).Select(s => KeyOf(s.Id)).ToHashSet();

    private static string KeyOf(long id) => id.ToString(CultureInfo.InvariantCulture);
}
