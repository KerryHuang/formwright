using System.Net;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// hr0 r2 必修 1：佔用量公式用日曆函式時要帶工作日曆與營運時區，不能用空日曆。
/// 申請單加開始、結束兩個日期時間欄位，送出時 claim 的 amount 是 WORKHOURS(開始, 結束)；出廠日班 09:00–18:00、休息 12–13，一天 8 小時。
/// </summary>
public sealed partial class AllocationCoreTests
{
    private static string CalendarPackage()
    {
        // 申請單的狀態欄位前插入開始、結束；第一個 claim（送出時的 tal-claim）的 amount 改成工作時數
        const string status = "{ \"code\": \"status\", \"type\": \"enum\", \"label\": { \"zh-TW\": \"狀態\" },";
        const string times = "{ \"code\": \"start\", \"type\": \"datetime\", \"label\": { \"zh-TW\": \"開始\" }, \"config\": {} }, "
            + "{ \"code\": \"end\", \"type\": \"datetime\", \"label\": { \"zh-TW\": \"結束\" }, \"config\": {} }, ";
        const string amount = "\"expr\": \"{a-doc.qty}\"";
        Package.Split(status).Length.Should().Be(2, "狀態欄位只有申請單有");
        var package = Package.Replace(status, times + status);
        var at = package.IndexOf(amount, StringComparison.Ordinal);
        at.Should().BeGreaterThan(0);
        return package[..at] + "\"expr\": \"WORKHOURS({a-doc.start}, {a-doc.end})\"" + package[(at + amount.Length)..];
    }

    [Fact]
    public async Task Claim_amount_formula_reads_the_work_calendar()
    {
        var thing = await SetupAsync(CalendarPackage());
        // 2026-12-07 是週一：09:00–18:00 扣午休 = 8 小時；存量 10 → 可用剩 2
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 1), ("開始", "2026-12-07T09:00:00+08:00"), ("結束", "2026-12-07T18:00:00+08:00"));
        var sent = await SendDocAsync(doc);
        sent.StatusCode.Should().Be(HttpStatusCode.OK, await Body(sent));
        (await AvailableAsync(thing)).Should().Be(2m);
    }
}
