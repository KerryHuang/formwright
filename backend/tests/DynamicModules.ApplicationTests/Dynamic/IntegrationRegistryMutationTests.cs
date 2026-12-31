using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.ApplicationTests.Common;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #578 變異測試（純函式層窮舉）：拿內建積木包真實的整合宣告與對應的登記，逐節點刪鍵、改 null、改空陣列、改錯型別、整份 []／缺。
/// 判準：讀取一律不丟例外；沒被判成損壞的宣告，匯入同一份積木包也會收（和匯入驗證對齊）。登記的每個必要節點壞掉都要判成損壞。
/// </summary>
public class IntegrationRegistryMutationTests
{
    private static readonly string[] Kinds = ["remove", "null", "empty", "type"];

    /// <summary>登記裡歷來就可能沒有的鍵（後來的格式才加，或沒有東西時本來就不寫）：缺鍵是合法的舊格式。</summary>
    private static readonly HashSet<string> Optional = ["conversions", "traceTotals", "conversionIds", "suspendedActive", "skippedFromStates", "notifyGroups", "rewire"];

    private static readonly IReadOnlyDictionary<string, JsonObject> Packages = Load();

    public static TheoryData<string, string> Integrations()
    {
        var data = new TheoryData<string, string>();
        foreach (var (id, p) in Packages)
            foreach (var g in p["integrations"]!.AsArray()) data.Add(id, (string)g!["code"]!);
        return data;
    }

    [Fact]
    public void TheMutatedPackages_AreTheBuiltInOnes_578() => Integrations().Count.Should().BeGreaterThan(10);

    [Theory]
    [MemberData(nameof(Integrations))]
    public void Untouched_IsTrusted_578(string app, string code)
    {
        var (owner, row) = Healthy(app, code);
        IntegrationRegistry.Damage(owner, row).Should().BeNull();
        row.Status = IntegrationStatus.Suspended;
        IntegrationRegistry.Damage(owner, row).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Integrations))]
    public void Declaration_EveryNodeMutation_IsDamagedOrStillImportable_578(string app, string code)
    {
        var package = Packages[app];
        var index = package["integrations"]!.AsArray().ToList().FindIndex(g => (string)g!["code"]! == code);
        var (owner, row) = Healthy(app, code);
        var healthy = JsonNode.Parse(owner.IntegrationsJson!)!;
        var accepted = new List<string>();
        var count = 0;
        foreach (var path in Paths(healthy[0]!))
            foreach (var kind in Kinds)
            {
                var mutated = healthy.DeepClone();
                if (!Mutate(mutated[0]!, path, kind)) continue;
                count++;
                owner.IntegrationsJson = mutated.ToJsonString();
                var damage = FluentActions.Invoking(() => IntegrationRegistry.Damage(owner, row)).Should().NotThrow($"{string.Join('.', path)} {kind}").Subject;
                if (damage is not null) continue;
                var copy = package.DeepClone().AsObject();
                copy["integrations"]!.AsArray()[index] = mutated[0]!.DeepClone();
                if (ImportError(copy) is { } error) accepted.Add($"{string.Join('.', path)} {kind}：{error}");
            }
        count.Should().BeGreaterThan(20);
        Assert.True(accepted.Count == 0, "匯入會擋的內容，讀取時也要判成損壞：\n" + string.Join('\n', accepted));
    }

    [Theory]
    [MemberData(nameof(Integrations))]
    public void Registration_EveryNodeMutation_IsDamaged_578(string app, string code)
    {
        var (owner, row) = Healthy(app, code);
        var healthy = JsonNode.Parse(row.ItemsJson)!;
        var trusted = new List<string>();
        foreach (var path in Paths(healthy))
            foreach (var kind in Kinds)
            {
                var mutated = healthy.DeepClone();
                if (!Mutate(mutated, path, kind)) continue;
                row.ItemsJson = mutated.ToJsonString();
                var damage = FluentActions.Invoking(() => IntegrationRegistry.Damage(owner, row)).Should().NotThrow($"{string.Join('.', path)} {kind}").Subject;
                if (damage is null && !LegacyShape(path, kind) && !(path is ["conversions"] && kind == "remove" && healthy["conversions"]!.AsArray().Count == 0)) trusted.Add($"{string.Join('.', path)} {kind}");
            }
        Assert.True(trusted.Count == 0, "登記壞掉仍被當成可信：\n" + string.Join('\n', trusted));
    }

    /// <summary>
    /// 不算損壞的只有三種：後來才加的鍵整個沒有（登記過轉換的不能沒有 conversions）、對照表整個沒有內容（舊資料沒記）、以及沒有任何判斷依賴的履約來源清單（升級後到下一次調和之前本來就是空的）。
    /// 暫停紀錄沒有內容代表「整合沒有自己停用過東西」，恢復時只會少打開，不會多放行。
    /// </summary>
    private static bool LegacyShape(string[] path, string kind) => path switch
    {
        [var key] when Optional.Contains(key) && key != "conversions" => kind is "remove" or "empty" || key == "suspendedActive" && kind == "null",
        ["suspendedActive", var list] => kind == "empty" || list == "conversions" && kind == "remove",
        ["suspendedActive", _, _] => kind == "remove",
        ["traceTotals", _] or ["conversionIds", _] or ["skippedFromStates", _] or ["notifyGroups", _] => kind is "remove" || path[0] is "skippedFromStates" or "notifyGroups" && kind == "empty",
        ["skippedFromStates" or "notifyGroups", _, _] => kind == "remove",
        _ => false
    };

    [Theory]
    [MemberData(nameof(Integrations))]
    public void WholeDocument_GoneOrEmpty_IsDamaged_578(string app, string code)
    {
        var (owner, row) = Healthy(app, code);
        var (items, declared) = (row.ItemsJson, owner.IntegrationsJson);
        foreach (var json in new[] { "", " ", "null", "[]", "{}", "1", "\"x\"", "{", "[{}]" })
        {
            row.ItemsJson = json;
            IntegrationRegistry.Damage(owner, row).Should().Be(MessageText.IntegrationItemsUnreadable, json);
        }
        row.ItemsJson = items;
        foreach (var json in new[] { null, "", "null", "[]", "{}", "[null]", "[{}]", "[1]", "[" })
        {
            owner.IntegrationsJson = json;
            IntegrationRegistry.Damage(owner, row).Should().Be(MessageText.IntegrationDeclarationUnreadable, json);
        }
        owner.IntegrationsJson = declared;
        IntegrationRegistry.Damage(owner, row).Should().BeNull();
    }

    /// <summary>還沒安裝的整合登記是 {}；停用、暫停時照新宣告還沒補建的項目不算損壞，欄位升級時就會建，缺了才算。</summary>
    [Fact]
    public void NotInstalledOrPaused_KeepsItsLegitimateGaps_578()
    {
        var (owner, row) = Healthy("quality", Integrations().Select(x => x).First(x => (string)x[0] == "quality")[1].ToString()!);
        var items = IntegrationItems.TryParse(row.ItemsJson)!;
        (row.Installed, row.ItemsJson, row.Status) = (false, "{}", IntegrationStatus.Waiting);
        IntegrationRegistry.Damage(owner, row).Should().BeNull();

        row.Installed = true;
        IntegrationRegistry.Damage(owner, row).Should().Be(MessageText.IntegrationItemsUnreadable, "安裝過的登記一定寫了 fields、events、checks");

        row.ItemsJson = (items with { Events = [] }).ToJson();
        row.Status = IntegrationStatus.Suspended;
        IntegrationRegistry.Damage(owner, row).Should().BeNull("夥伴不在時升級，新的自動動作要等恢復才建");
        row.Status = IntegrationStatus.Active;
        IntegrationRegistry.Damage(owner, row).Should().Be(items.Events.Count > 0 ? MessageText.IntegrationItemsUnreadable : null);
    }

    // ---- 夾具 ----

    private static Dictionary<string, JsonObject> Load()
    {
        var dir = Path.Combine(BuiltinServerTextTests.RepoRoot(), "backend", "apps");
        return Directory.EnumerateFiles(dir, "*.app.json").Select(f => JsonNode.Parse(File.ReadAllText(f))!.AsObject())
            .Where(p => p["integrations"] is JsonArray { Count: > 0 }).ToDictionary(p => (string)p["manifest"]!["id"]!);
    }

    /// <summary>積木包開啟後存的宣告（只留這個整合），以及照宣告安裝完成的登記。</summary>
    private static (App Owner, AppIntegration Row) Healthy(string app, string code)
    {
        var parsed = AppJson.Parse(Encoding.UTF8.GetBytes(Packages[app].ToJsonString()));
        parsed.Errors.Should().BeEmpty();
        var decl = parsed.V2!.Integrations.Single(g => g.Code == code);
        var id = 100L;
        var items = new IntegrationItems(decl.Fields.Select(f => new IntegrationFieldItem(f.Module, f.Code, ++id)).ToList(),
            decl.Events.Select(e => e.Code).ToList(), decl.Checks.Select(c => c.Code).ToList(), (decl.Conversions ?? []).Select(c => c.Code).ToList())
        {
            ConversionIds = (decl.Conversions ?? []).ToDictionary(c => c.Code, _ => ++id),
            TraceTotals = (decl.TraceTotals ?? []).Select(t => t.Target).ToList(),
            SuspendedActive = new IntegrationSuspendedItems(decl.Events.Select(e => e.Code).ToList(), [], []),
            SkippedFromStates = decl.Events.Take(1).ToDictionary(e => e.Code, _ => new List<long> { ++id }),
            NotifyGroups = decl.Events.Take(1).ToDictionary(e => e.Code, _ => new List<long> { ++id })
        };
        return (new App { Id = 1, Key = app, NameI18n = parsed.V2.Manifest.Name, IntegrationsJson = IntegrationDeclarations.ToJson([decl]) },
            new AppIntegration { AppId = 1, Code = code, Installed = true, Enabled = true, Status = IntegrationStatus.Active, ItemsJson = items.ToJson() });
    }

    private static string? ImportError(JsonObject package)
    {
        var parsed = AppJson.Parse(Encoding.UTF8.GetBytes(package.ToJsonString()));
        if (!parsed.Ok) return parsed.Errors[0];
        // 只看整合自己的錯：計畫的夥伴、流程的自動轉移、欄位的手選設定這些是別的段落引用整合時在驗，手上只有宣告看不出來
        return AppPackageValidator.Validate(parsed.V2!).Errors.FirstOrDefault(e => e.StartsWith("integrations[", StringComparison.Ordinal));
    }

    /// <summary>每個節點的路徑；陣列只取第一個與最後一個元素（同型別的其餘元素走同一段判斷）。</summary>
    private static IEnumerable<string[]> Paths(JsonNode node, string[]? at = null)
    {
        at ??= [];
        if (node is JsonObject o)
            foreach (var (key, value) in o)
            {
                yield return [.. at, key];
                if (value is not null) foreach (var p in Paths(value, [.. at, key])) yield return p;
            }
        else if (node is JsonArray a)
            foreach (var i in new[] { 0, a.Count - 1 }.Distinct().Where(i => i >= 0 && i < a.Count))
            {
                yield return [.. at, i.ToString()];
                if (a[i] is { } value) foreach (var p in Paths(value, [.. at, i.ToString()])) yield return p;
            }
    }

    private static bool Mutate(JsonNode root, string[] path, string kind)
    {
        var parent = root;
        foreach (var step in path[..^1]) parent = parent is JsonArray a ? a[int.Parse(step)]! : parent[step]!;
        var last = path[^1];
        var target = parent is JsonArray list ? list[int.Parse(last)] : parent[last];
        JsonNode? next = null;
        switch (kind)
        {
            case "remove":
                if (parent is JsonArray items) items.RemoveAt(int.Parse(last)); else parent.AsObject().Remove(last);
                return true;
            case "empty":
                if (target is JsonArray { Count: > 0 }) next = new JsonArray();
                else if (target is JsonObject { Count: > 0 }) next = new JsonObject();
                else if (target?.GetValueKind() == JsonValueKind.String) next = "";
                else return false;
                break;
            case "type":
                next = target?.GetValueKind() == JsonValueKind.Number ? "x" : 7;
                break;
        }
        if (parent is JsonArray array) array[int.Parse(last)] = next; else parent[last] = next;
        return true;
    }
}
