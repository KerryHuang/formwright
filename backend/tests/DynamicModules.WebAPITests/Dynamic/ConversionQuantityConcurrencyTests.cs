using System.Net;
using DynamicModules.TestSupport;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 轉換數量重驗的 PostgreSQL 併發（pb1 TD-04）：兩個人同時改兩張不同的目標單、都指向同一來源列，各自單獨都在剩餘量內、合計超量。
/// PostgreSQL 的寫入交易先在程序內閘門排隊、交易第一句再取全庫 advisory lock（<c>PostgresWriteLockInterceptor</c>），
/// 所以後到的請求一定看得到先到者提交的結果，重驗擋下；不另外對來源表頭取鎖。SQLite 由 WriteGate 序列化，不在這裡測。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionQuantityConcurrencyTests : IDisposable
{
    private readonly TestApp _app;

    public ConversionQuantityConcurrencyTests()
    {
        _app = new TestApp();
        // EF 每條 SQL 都寫 console，console 的鎖會把請求排成一列，蓋掉真正的併發
        _app.Settings["Logging:LogLevel:Default"] = "Warning";
    }

    public void Dispose() => _app.Dispose();

    [PostgresFact]
    public async Task ConcurrentTargetEdits_SameSourceLine_NoOverConvert()
    {
        var rig = new ConversionQuantityRig(_app);
        var c = await rig.SetupAsync();
        var key = await rig.DefineAsync(c);
        for (var round = 0; round < 4; round++)
        {
            // 來源 10；A、B 各轉 4（剩 2）。同時各改成 6：單獨都 ≤ 10，合計 12 超量
            var s = await rig.NewSourceAsync(c, $"PO-C{round}", 10);
            var a = await rig.ConvertAsync(s, key, (s.LineId, 4));
            var b = await rig.ConvertAsync(s, key, (s.LineId, 4));
            var clients = new[] { _app.AsUser("sales01"), _app.AsUser("sales02") };
            var gate = new Barrier(2);
            var results = await Task.WhenAll(new[] { a, b }.Select((id, i) => Task.Run(async () =>
            {
                gate.SignalAndWait();
                return (await rig.SetTargetQtyAsync(clients[i], c, id, 0, 6)).StatusCode;
            })));

            results.Count(r => r == HttpStatusCode.OK).Should().Be(1, string.Join(",", results));
            results.Should().Contain(HttpStatusCode.Conflict);
            var total = (await rig.TargetQtysAsync(c, a)).Sum() + (await rig.TargetQtysAsync(c, b)).Sum();
            total.Should().Be(10m);
            (await rig.RemainingAsync(s)).Should().Be(0m);
        }
    }
}
