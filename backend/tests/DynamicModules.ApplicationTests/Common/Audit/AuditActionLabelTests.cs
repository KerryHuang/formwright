using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Localization;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common.Audit;

/// <summary>
/// 稽核動作的四語標籤（票 #281）：目錄裡每個動作的 <see cref="AuditActions.Entry.LabelKey"/> 在每個內建語系都要有文字，
/// 否則稽核頁的動作下拉直接顯示代碼。代碼是別的代碼的前綴時（app.upgrade 與 app.upgrade.items），
/// 巢狀的 ui.json 放不下同一個鍵既是文字又是物件，標籤改放 <c>&lt;代碼&gt;.self</c>。
/// </summary>
public class AuditActionLabelTests
{
    [Fact]
    public void EveryAuditAction_HasALabelInEveryBuiltinLocale()
    {
        BuiltinLocaleResources.Ui.Keys.Should().Contain(["zh-TW", "en-US", "th", "vi"]);
        var missing = BuiltinLocaleResources.Ui.OrderBy(l => l.Key, StringComparer.Ordinal)
            .SelectMany(l => AuditActions.All
                .Where(a => !l.Value.TryGetValue(a.LabelKey, out var text) || string.IsNullOrWhiteSpace(text))
                .Select(a => $"{l.Key} {a.LabelKey}"))
            .ToList();
        missing.Should().BeEmpty("缺標籤時稽核頁直接顯示動作代碼");
    }

    [Fact]
    public void ACodeThatPrefixesAnother_UsesTheSelfKey()
    {
        AuditActions.All.Single(a => a.Code == "app.upgrade").LabelKey.Should().Be("audit.actions.app.upgrade.self");
        AuditActions.All.Single(a => a.Code == "app.upgrade.items").LabelKey.Should().Be("audit.actions.app.upgrade.items");
        AuditActions.All.Single(a => a.Code == "ledger.policies").LabelKey.Should().Be("audit.actions.ledger.policies");
    }
}
