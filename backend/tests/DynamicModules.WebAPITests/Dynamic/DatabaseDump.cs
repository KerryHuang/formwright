using System.Reflection;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整個資料庫的內容快照，給「同一份套件、同一個起始資料庫，兩種做法結果相同」的比對用（pf1 設計 §6）：
/// 模型裡每張表的每一列序列化成一行文字、排序後比。時間（DateTime、DateTimeOffset）與隨機產生的欄位（雜湊、鹽、權杖、Guid、位元組）不比；
/// Id 照比（同樣的寫入順序配到同樣的 Id），參照與排序值也照比。
/// </summary>
internal static class DatabaseDump
{
    private static readonly MethodInfo SetMethod = typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!;
    private static readonly MethodInfo NoTracking = typeof(EntityFrameworkQueryableExtensions).GetMethod(nameof(EntityFrameworkQueryableExtensions.AsNoTracking))!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] RandomNames = ["Hash", "Salt", "Secret", "Token", "RowVersion", "Stamp", "Nonce", "RequestId"];
    // 每台主機各自產生的設定值（執行個體識別、匯入時刻）
    private static readonly HashSet<string> RandomSettings = ["system.instanceId", "permissionAxes.importedOn"];
    // 自動產生的群組鍵（CreateGroup 隨機配發）
    private static readonly System.Text.RegularExpressions.Regex GeneratedGroupKey = new("^g-[a-z0-9]{8}$");

    public static SortedDictionary<string, List<string>> Of(TestApp app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var type in db.Model.GetEntityTypes().Where(t => t.BaseType is null && !t.IsOwned() && !t.HasSharedClrType))
        {
            var properties = type.GetProperties().Where(Compared).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
            var query = (IQueryable<object>)NoTracking.MakeGenericMethod(type.ClrType)
                .Invoke(null, [SetMethod.MakeGenericMethod(type.ClrType).Invoke(db, null)])!;
            var rows = query.ToList()
                .Where(row => row is not SystemSetting setting || !RandomSettings.Contains(setting.Key))
                .Select(row => JsonSerializer.Serialize(properties.ToDictionary(p => p.Name, p => Value(row, p)), Json))
                .Order(StringComparer.Ordinal).ToList();
            result[type.GetTableName() ?? type.ClrType.Name] = rows;
        }
        return result;
    }

    private static object? Value(object row, IProperty p)
    {
        var value = p.PropertyInfo!.GetValue(row);
        return row is PermissionGroup && p.Name == nameof(PermissionGroup.Key) && value is string key && GeneratedGroupKey.IsMatch(key) ? "g-(generated)" : value;
    }

    private static bool Compared(IProperty p)
    {
        if (p.PropertyInfo is null) return false;
        var t = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;
        if (t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(byte[]) || t == typeof(Guid)) return false;
        return !RandomNames.Any(n => p.Name.Contains(n, StringComparison.Ordinal));
    }

    /// <summary>兩份快照不同的表與列（最多列出幾筆），相同時回空字串。</summary>
    public static string Diff(SortedDictionary<string, List<string>> a, SortedDictionary<string, List<string>> b, int max = 10)
    {
        var lines = new List<string>();
        foreach (var table in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
        {
            var left = a.GetValueOrDefault(table) ?? [];
            var right = b.GetValueOrDefault(table) ?? [];
            if (left.SequenceEqual(right)) continue;
            lines.Add($"{table}：{left.Count} 列 vs {right.Count} 列");
            lines.AddRange(left.Except(right).Take(max).Select(r => "  - " + r));
            lines.AddRange(right.Except(left).Take(max).Select(r => "  + " + r));
        }
        return string.Join("\n", lines);
    }
}
