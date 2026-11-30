using DynamicModules.Application.Common;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>簽核定義驗證器回四語訊息；斷言比對時解析成繁中。</summary>
internal static class ApprovalErrorText
{
    public static async Task<Dictionary<string, string[]>> InZh(this Task<Dictionary<string, MessageRef[]>> errors) =>
        (await errors).ToDictionary(e => e.Key, e => e.Value.Select(m => m.Resolve(I18nText.FallbackLocale)).ToArray());
}
