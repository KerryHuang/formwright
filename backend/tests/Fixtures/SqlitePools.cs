using DynamicModules.Persistence;
using Microsoft.Data.Sqlite;

namespace DynamicModules.TestSupport;

/// <summary>
/// 刪暫存資料庫檔（或比對檔案內容）前，關掉連線池裡的閒置連線。只清指定連線字串的池（#3）：全域的 ClearAllPools 會和
/// 平行的其他測試類別搶同一批池，把對方正在交接的連線當成洩漏而釋放，對方丟 <see cref="ObjectDisposedException"/>。
/// 池以連線字串逐字比對，同一個檔用不同字串開過（例如加了 Default Timeout）就每個都要傳。產品啟動時重組過的字串
/// （<see cref="SqliteConnectionStrings.ResolveDataSource"/>）這裡會一併清；Data Source 要傳絕對路徑。
/// </summary>
public static class SqlitePools
{
    public static void Clear(params string[] connectionStrings)
    {
        foreach (var raw in connectionStrings)
        {
            Release(raw);
            // 絕對路徑的解析結果和 content root 無關
            Release(SqliteConnectionStrings.ResolveDataSource(raw, AppContext.BaseDirectory));
        }
    }

    private static void Release(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }
}
