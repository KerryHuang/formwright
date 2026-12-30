using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.OrganizationService;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Domain.Text;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>#591：代碼拒絕訊息裡的字數上限取自常數，不寫在文案裡；四語都一樣。</summary>
public class CodeLimitMessagesTests
{
    public static TheoryData<string> Locales => new() { "zh-TW", "en-US", "th", "vi" };

    private static string Render(MessageRef message, string locale) =>
        BuiltinMessageCatalog.Instance.Get(new LocaleContext(locale, []), message.Key!, message.Args);

    private static string Template(MessageRef message, string locale) =>
        BuiltinMessageCatalog.Instance.Get(new LocaleContext(locale, []), message.Key!);

    [Theory]
    [MemberData(nameof(Locales))]
    public void DepartmentCode_NumberComesFromCodeFormats(string locale)
    {
        var message = OrganizationMessages.CodeInvalid;
        message.Args.Should().Equal(CodeFormats.ItemCodeMax);
        Template(message, locale).Should().Contain("{0}").And.NotContainAny("40");
        Render(message, locale).Should().Contain(CodeFormats.ItemCodeMax.ToString());
    }

    [Theory]
    [MemberData(nameof(Locales))]
    public void TaskCode_NumberComesFromCodeFormats(string locale)
    {
        var message = TaskRuleMessages.TaskCodeInvalid;
        message.Args.Should().Equal(CodeFormats.MemberCodeMax);
        Template(message, locale).Should().Contain("{0}").And.NotContainAny("40");
        Render(message, locale).Should().Contain(CodeFormats.MemberCodeMax.ToString());
    }

    [Fact]
    public void ZhTexts_AgreeWithTheLiteralUsedByPackageImport()
    {
        Render(OrganizationMessages.CodeInvalid, "zh-TW").Should().Be("部門代號只能用小寫英文、數字、連字號，英文開頭，最多 40 字");
        Render(TaskRuleMessages.TaskCodeInvalid, "zh-TW").Should().Be(TaskRuleMessages.BadTaskCode);
    }

    /// <summary>期間鎖定的代號上限：畫面提示取自 GET /me，要和實際檢查、拒絕訊息是同一個數字。</summary>
    [Fact]
    public void PeriodLockCode_LimitMatchesValidatorAndMessage()
    {
        var max = PeriodLockDefinitionValidator.CodeMax;
        PeriodLockDefinitionValidator.IsValidCode(new string('a', max)).Should().BeTrue();
        PeriodLockDefinitionValidator.IsValidCode(new string('a', max + 1)).Should().BeFalse();
        NameLimitsResponse.Current.PeriodLockCode.Should().Be(max);
        foreach (var locale in new[] { "zh-TW", "en-US", "th", "vi" })
            Render(MessageRef.Of(MessageText.PeriodLockCodeInvalid), locale).Should().Contain(max.ToString());
    }
}
