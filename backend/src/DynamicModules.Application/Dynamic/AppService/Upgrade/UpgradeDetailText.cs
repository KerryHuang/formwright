using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Upgrade;

/// <summary>
/// 預覽原因的 detail 照請求語系產生（#100）。流程驗證器與整合調和回的是繁中字面值（也會存進資料、給其他畫面用），
/// 這裡用字串表的繁中範本把字面值對回鍵與參數；對不到的（套件格式驗證本來就擋掉的結構錯誤等）給帶位置或代碼的通用句，
/// 不讓非繁中畫面夾繁中原文。請求語系拿到的通用句就是繁中時（繁中，或沒有譯文而退回繁中），原樣回字面值。
/// </summary>
public static partial class UpgradeDetailText
{
    /// <summary>可以從繁中字面值反推的帶參數訊息。</summary>
    private static readonly HashSet<string> Keys =
    [
        MessageText.IntegrationFieldConflict,
        MessageText.IntegrationFieldChanged,
        MessageText.IntegrationDeclarationUnreadable,
        MessageText.IntegrationItemsUnreadable,
        MessageText.IntegrationFieldMissing,
        MessageText.IntegrationFieldMissingRetry,
        MessageText.IntegrationEventConflict,
        MessageText.IntegrationEventChanged,
        MessageText.IntegrationEventMissing,
        MessageText.IntegrationEventMissingRetry,
        MessageText.IntegrationEventCodeTaken,
        MessageText.IntegrationCheckConflict,
        MessageText.IntegrationCheckChanged,
        MessageText.IntegrationCheckMissing,
        MessageText.IntegrationCheckMissingRetry,
        MessageText.IntegrationCheckCodeTaken,
        MessageText.IntegrationConversionConflict,
        MessageText.IntegrationConversionChanged,
        MessageText.IntegrationConversionMissing,
        MessageText.IntegrationConversionMissingRetry,
        MessageText.IntegrationConversionCodeTaken,
        MessageText.IntegrationEventSourceChanged,
        MessageText.IntegrationFieldDisabled,
        MessageText.IntegrationEventDisabled,
        MessageText.IntegrationCheckDisabled,
        MessageText.IntegrationEventNeedsApproval,
        MessageText.IntegrationAutoTransitionConflict,
        MessageText.WorkflowStatesInvalid,
        MessageText.ApprovalEntryMismatch,
        MessageText.ApprovalNoFlow,
        MessageText.ApprovalDirectNeedsActive,
        MessageText.ApprovalLockEntry,
        MessageText.ApprovalLockedMarkedEditable,
        MessageText.ApprovalRejectToInvalid,
        MessageText.ApprovalRejectToLocked,
        MessageText.ApprovalEditableFromLocked,
        MessageText.ApprovalEditableInClosure,
        MessageText.ApprovalEventPushes,
        MessageText.ApprovalStagesCount,
        MessageText.ApprovalDueHoursRange,
        MessageText.ApprovalUsersCount,
        MessageText.ApprovalManagerLevelRange,
        MessageText.ApprovalPickRange,
        MessageText.ApprovalApprovalNodesRange,
        MessageText.ApprovalBranchLimit,
        MessageText.ApprovalNotifyRecipientsRange,
        MessageText.ApprovalTemplateLengthLimit,
    ];

    /// <summary>參數全是政策上限數字的訊息。</summary>
    private static readonly HashSet<string> NumericKeys =
    [
        MessageText.WorkflowStatesInvalid, MessageText.ApprovalStagesCount, MessageText.ApprovalDueHoursRange, MessageText.ApprovalUsersCount,
        MessageText.ApprovalManagerLevelRange, MessageText.ApprovalPickRange, MessageText.ApprovalApprovalNodesRange,
        MessageText.ApprovalBranchLimit, MessageText.ApprovalNotifyRecipientsRange, MessageText.ApprovalTemplateLengthLimit,
    ];

    /// <summary>帶參數的範本；字面長的先比，短範本才不會吃掉長句。</summary>
    private static readonly (string Key, Regex Pattern)[] Templates = MessageText.Entries
        .Where(e => Keys.Contains(e.Key))
        .OrderByDescending(e => Placeholder().Replace(e.Value.Zh, "").Length)
        .Select(e => (e.Key, ToPattern(e.Key, e.Value.Zh))).ToArray();

    /// <summary>流程驗證錯誤（錯誤鍵 → 繁中訊息；<paramref name="localized"/> 是同一份依請求語系解析的結果，有鍵的訊息在這裡已經翻好）。</summary>
    public static string Flow(
        IMessageCatalog messages, LocaleContext lc, IReadOnlyDictionary<string, string[]> zh, IReadOnlyDictionary<string, string[]> localized)
    {
        var chinese = IsChinese(messages, lc, MessageText.UpgradeDetailFlowOther);
        var texts = zh.SelectMany(e => e.Value.Select((text, i) =>
        {
            if (chinese) return text;
            if (localized[e.Key][i] is var done && done != text) return done;
            return Translate(messages, lc, text) ?? messages.Get(lc, MessageText.UpgradeDetailFlowOther, e.Key);
        }));
        return string.Join(chinese ? "；" : messages.Get(lc, MessageText.UpgradeDetailSeparator), texts.Distinct());
    }

    /// <summary>整合的原因字串（「代碼: 說明」格式）。</summary>
    public static string Integration(IMessageCatalog messages, LocaleContext lc, string reason)
    {
        if (IsChinese(messages, lc, MessageText.UpgradeDetailIntegrationOther)) return reason;
        var colon = reason.IndexOf(':');
        return Translate(messages, lc, reason)
            ?? messages.Get(lc, MessageText.UpgradeDetailIntegrationOther, colon > 0 && reason[..colon].All(char.IsAscii) ? reason[..colon] : "error");
    }

    private static bool IsChinese(IMessageCatalog messages, LocaleContext lc, string key) =>
        messages.Get(lc, key, "") == MessageText.Get(null, key, "");

    private static string? Translate(IMessageCatalog messages, LocaleContext lc, string zh)
    {
        var suffix = MessageText.Get(null, MessageText.ApprovalKeepOld);
        if (zh.Length > suffix.Length && zh.EndsWith(suffix, StringComparison.Ordinal))
            return Translate(messages, lc, zh[..^suffix.Length]) is { } head ? head + messages.Get(lc, MessageText.ApprovalKeepOld) : null;
        if (MessageText.KeyOfZh(zh) is { } literal) return messages.Get(lc, literal);
        foreach (var (key, pattern) in Templates)
        {
            if (pattern.Match(zh) is not { Success: true } match) continue;
            var args = new List<object>();
            for (var i = 0; match.Groups[$"a{i}"].Success; i++)
            {
                var value = match.Groups[$"a{i}"].Value;
                // 參數本身是訊息（例如「條件直接引用」）就一起翻；欄位路徑的「」換成一般引號
                args.Add(MessageText.KeyOfZh(value) is { } nested ? messages.Get(lc, nested) : value.Replace('「', '"').Replace('」', '"'));
            }
            return messages.Get(lc, key, [.. args]);
        }
        return null;
    }

    /// <summary>範本轉正規式：{n} 變成具名群組，同一個編號第二次出現用反向參照。</summary>
    private static Regex ToPattern(string key, string template)
    {
        var parts = Placeholder().Split(template);
        var seen = new HashSet<string>();
        var body = string.Concat(parts.Select((part, i) =>
            i % 2 == 0 ? Regex.Escape(part)
            : seen.Add(part) ? $"(?<a{part}>{ArgumentPattern(key, parts[i - 1], parts[i + 1])}+?)" : $"\\k<a{part}>"));
        return new Regex($"^{body}$", RegexOptions.Singleline);
    }

    /// <summary>
    /// 參數能含哪些字：對不上時要退回通用句，不能把一段中文當參數吞進譯文（短範本「欄位 {0}」吃掉改過字的長句）。
    /// 整合原因的參數只有代號（多個用「、」串接）；政策上限是數字；夾在「」裡的名稱不含「」。
    /// 其餘（可編輯欄位的路徑參數本身帶「」）不限。
    /// </summary>
    private static string ArgumentPattern(string key, string before, string after) =>
        key.StartsWith("Integration", StringComparison.Ordinal) ? "[A-Za-z0-9_./、-]"
        : NumericKeys.Contains(key) ? "[0-9]"
        : before.EndsWith('「') || after.StartsWith('」') ? "[^「」]"
        : ".";

    [GeneratedRegex(@"\{(\d+)\}")]
    private static partial Regex Placeholder();
}
