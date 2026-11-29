using System.Reflection;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.MailService;
using DynamicModules.Application.Dynamic.OpsService.Alerts;
using DynamicModules.Application.Dynamic.ReportService.Data;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>
/// 後端訊息缺鍵掃描（票 #119）：四語表是四欄的 tuple，有列就一定有四語（非空白由 <see cref="BuiltinServerTextTests"/> 擋）；
/// 剩下會缺的是「宣告了鍵、表裡沒列」，執行時丟 KeyNotFoundException 或畫面印出鍵名。這裡逐一核對每個公開的鍵常數。
/// </summary>
public class ServerTextKeyCoverageTests
{
    private static IEnumerable<string> DeclaredKeys() =>
        new[] { typeof(MessageText), typeof(ReportText), typeof(AlertMailText), typeof(AccountMailText) }
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral)
                .Select(f => (string)f.GetRawConstantValue()!));

    [Fact]
    public void EveryDeclaredKey_IsInTheFourLocaleTable()
    {
        var keys = DeclaredKeys().ToList();
        keys.Count.Should().BeGreaterThan(300, "防反射清單失效");

        keys.Where(k => !BuiltinServerText.Table.ContainsKey(k)).Should().BeEmpty();
    }

    [Fact]
    public void EveryMailKind_HasSubjectAndIntro()
    {
        MailKinds.All.Should().NotBeEmpty();

        MailKinds.All.SelectMany(k => new[] { AccountMailText.SubjectOf(k), AccountMailText.IntroOf(k) })
            .Where(k => !BuiltinServerText.Table.ContainsKey(k)).Should().BeEmpty();
    }
}
