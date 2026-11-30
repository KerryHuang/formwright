using DynamicModules.Persistence;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 產品啟動時會用 <see cref="SqliteConnectionStrings.ResolveDataSource"/> 重組檔案型連線字串（路徑含空白時加上引號），
/// 池以完整字串為鍵，所以測試只傳原始字串清池時，產品那個池也要一起清掉（#3），否則 Windows 刪檔會撞到沒放掉的 handle。
/// </summary>
[Trait("Category", "SqliteOnly")]
public class SqlitePoolsTests
{
    [Fact]
    public void Clear_WithTheRawString_AlsoReleasesTheProductPool()
    {
        var directory = Directory.CreateTempSubdirectory("dm pools ").FullName;
        var raw = $"Data Source={Path.Combine(directory, "app.db")}";
        var product = SqliteConnectionStrings.ResolveDataSource(raw, directory);
        product.Should().NotBe(raw, "路徑含空白時產品用的字串和原始字串不同，這個案例才測得到東西");
        try
        {
            var rawHandle = OpenAndReturnToPool(raw);
            var productHandle = OpenAndReturnToPool(product);

            SqlitePools.Clear(raw);

            rawHandle.IsClosed.Should().BeTrue();
            productHandle.IsClosed.Should().BeTrue();
        }
        finally
        {
            SqlitePools.Clear(raw, product);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SQLitePCL.sqlite3 OpenAndReturnToPool(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection.Handle!;
    }
}
