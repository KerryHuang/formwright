using DynamicModules.ApplicationTests.Common;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 測試程式不准全域清 SQLite 連線池（#3）：xUnit 平行跑不同類別，Microsoft.Data.Sqlite 清池時會把別人正在交接的連線當成
/// 洩漏而釋放，對方就丟 <see cref="ObjectDisposedException"/>。競爭窗口太窄、寫不出穩定的行為測試，所以守原始碼。
/// 要清池改用 <c>SqlitePools.Clear(連線字串)</c>。
/// </summary>
public class SqlitePoolClearingGuardTests
{
    [Fact]
    public void Tests_DoNotClearEveryPool()
    {
        var tests = Path.Combine(BuiltinServerTextTests.RepoRoot(), "backend", "tests");
        var sources = Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(tests, path))
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .ToList();
        sources.Should().NotBeEmpty();

        const string call = nameof(SqliteConnection.ClearAllPools) + "(";
        var offenders = sources.SelectMany(path => File.ReadLines(Path.Combine(tests, path))
            .Select((line, index) => (line, At: $"{path}:{index + 1}"))
            .Where(x => !x.line.TrimStart().StartsWith("//") && x.line.Contains(call))
            .Select(x => x.At));

        offenders.Should().BeEmpty();
    }
}
