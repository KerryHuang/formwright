using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.McpService.Design;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>
/// mcp3c 審查 r2 M1：<see cref="McpDefinitionProbe"/> 用實例化同一份轉換試算，找出會被丟掉的設定值。
/// 內建積木包是真實、寫滿各種設定的定義，拿來確認它不會把有作用的設定誤判成會被丟掉。
/// </summary>
public class McpDefinitionProbeTests
{
    private static string AppsDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    /// <summary>引用其他積木包（refTarget.app，或「主檔/模組.欄位」符號）的設定：試算沒有主檔對照，AI 的定義也一律不收（C-11），不在這裡判斷。</summary>
    private static readonly Regex OtherPackage = new("\"app\"\\s*:|\"[a-z][a-z0-9-]*/[a-zA-Z]", RegexOptions.Compiled);

    /// <summary>
    /// 每個內建積木包轉成範本後試算：只引用同一包的欄位設定，沒有任何一個值被判成會被丟掉（沒有誤判）。
    /// 檢查到的欄位數要夠多，免得排除條件把全部濾掉而假通過。
    /// </summary>
    [Fact]
    public void BuiltinPackages_SelfContainedConfigs_NothingReportedAsIgnored()
    {
        var wrong = new List<string>();
        var checkedFields = 0;
        foreach (var file in Directory.GetFiles(AppsDir(), "*.app.json").Order())
        {
            var parsed = AppJson.Parse(File.ReadAllBytes(file));
            parsed.Ok.Should().BeTrue(file);
            var t = AppPackageAdapter.ToTemplate(parsed.V2!);
            var external = t.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => (m, f)))
                .Where(x => x.f.Config.ValueKind == JsonValueKind.Object && OtherPackage.IsMatch(x.f.Config.GetRawText()))
                .Select(x => $"{x.m.Code}.{x.f.Code}").ToHashSet();
            checkedFields += t.Modules.Sum(m => m.Blocks.Sum(b => b.Fields.Count(f => f.Config.ValueKind == JsonValueKind.Object
                && !external.Contains($"{m.Code}.{f.Code}"))));
            foreach (var (i, j, k, path) in McpDefinitionProbe.IgnoredConfigPaths(t))
            {
                var m = t.Modules[i];
                var f = m.Blocks[j].Fields[k];
                if (!external.Contains($"{m.Code}.{f.Code}"))
                    wrong.Add($"{Path.GetFileName(file)} {m.Code}.{f.Code} [{path}] {f.Config.GetRawText()}");
            }
        }
        wrong.Should().BeEmpty(string.Join("\n", wrong));
        checkedFields.Should().BeGreaterThan(300);
    }

    /// <summary>審查 r3 S2：試算迴圈支援取消，取消後不再往下算。</summary>
    [Fact]
    public void Cancelled_StopsProbing()
    {
        var file = Directory.GetFiles(AppsDir(), "*.app.json").Order().First();
        var t = AppPackageAdapter.ToTemplate(AppJson.Parse(File.ReadAllBytes(file)).V2!);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var probe = () => McpDefinitionProbe.IgnoredConfigPaths(t, cts.Token).ToList();
        probe.Should().Throw<OperationCanceledException>();
    }

    /// <summary>#275 審查 S2：試算途中才取消——已回第一個會被忽略的值之後取消，不再試下一個。</summary>
    [Fact]
    public void Cancelled_MidProbe_StopsBeforeNextChange()
    {
        var file = Directory.GetFiles(AppsDir(), "*.app.json").Order().First();
        var t = AppPackageAdapter.ToTemplate(AppJson.Parse(File.ReadAllBytes(file)).V2!);
        var m = t.Modules[0];
        var ignored = m.Blocks[0].Fields[0] with { Config = JsonSerializer.SerializeToElement(new { probeUnknownA = 1, probeUnknownB = 2 }) };
        t = t with { Modules = [m with { Blocks = [m.Blocks[0] with { Fields = [ignored] }] }] };
        McpDefinitionProbe.IgnoredConfigPaths(t).Select(x => x.Path).Should().Equal("probeUnknownA", "probeUnknownB");

        using var cts = new CancellationTokenSource();
        using var paths = McpDefinitionProbe.IgnoredConfigPaths(t, cts.Token).GetEnumerator();
        paths.MoveNext().Should().BeTrue();
        cts.Cancel();
        var next = () => paths.MoveNext();
        next.Should().Throw<OperationCanceledException>();
    }

    /// <summary>#275 S1：取消在第一次基準轉換之前就生效；設定沒有葉值（不會進改動迴圈）的欄位也一樣。</summary>
    [Fact]
    public void Cancelled_BeforeFirstConversion()
    {
        var file = Directory.GetFiles(AppsDir(), "*.app.json").Order().First();
        var t = AppPackageAdapter.ToTemplate(AppJson.Parse(File.ReadAllBytes(file)).V2!);
        var m = t.Modules[0];
        var empty = m.Blocks[0].Fields[0] with { Config = JsonSerializer.SerializeToElement(new { }) };
        t = t with { Modules = [m with { Blocks = [m.Blocks[0] with { Fields = [empty] }] }] };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var probe = () => McpDefinitionProbe.IgnoredConfigPaths(t, cts.Token).ToList();
        probe.Should().Throw<OperationCanceledException>();
    }
}
