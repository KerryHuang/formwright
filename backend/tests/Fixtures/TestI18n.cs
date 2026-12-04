using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.TestSupport;

/// <summary>測試用的多語文字。</summary>
public static class TestI18n
{
    /// <summary>只有繁中的多語文字。</summary>
    public static I18nText ZhOnly(string text) => new([KeyValuePair.Create(I18nText.FallbackLocale, text)]);
}
