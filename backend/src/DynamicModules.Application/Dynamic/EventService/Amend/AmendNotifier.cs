using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService.Amend;

/// <summary>
/// 變更再確認後不能自動調整的下游，通知事件宣告的群組成員（s2f 設計 §6.3「通知」）：每人一則 <see cref="NotificationKinds.IntegrationAmendNotice"/>，
/// 連到來源記錄的變更紀錄分頁。收件人照群組成員即時展開（停用的帳號不收）；文字用系統預設語系（寫進資料的系統文字）。
/// 內容照每位收件人自己的讀取權、資料範圍與欄位可見性（#618）：看不到的單據、欄位與值換成不含值的字句，照樣通知。
/// 「需重新開立」的依據看不到時，同一位收件人同一次變更只給一句不指名的提示：指名、狀態或筆數都會說出是哪一列、有幾列。
/// </summary>
public sealed class AmendNotifier(
    INotificationRepository notifications, IPermissionRepository permissions, IPolicyReader policies, LocaleRegistry registry,
    Common.Localization.IMessageCatalog messages, IBusinessTime time, RecipientGates gates, IModuleRepository modules)
{
    public const string SourceType = "amendment";

    /// <summary>這次變更已經收過「看不到的重新開立」提示的收件人：幾個事件各自通知時只給一次。用紀錄本身（不用編號）認變更，回滾後編號重用也不會認錯。</summary>
    private readonly HashSet<(RecordAmendment Amendment, string UserId)> _hinted = [];

    /// <summary>通知行數上限（超過的接「…共 N 筆」，同追溯清單）。</summary>
    private static int MaxLines => TraceService.TraceMessages.MaxListed;

    /// <param name="line">來源的明細模組；下游的值由它的列算出。</param>
    /// <param name="notices">每筆下游一項。</param>
    /// <returns>有人收到。</returns>
    public async Task<bool> NotifyAsync(Module source, long sourceRecordId, Module line, Module target, IReadOnlyList<AmendNotice> notices,
        IReadOnlyList<long> groupIds, RecordAmendment amendment, CancellationToken ct)
    {
        var groups = groupIds.ToHashSet();
        var active = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        var to = (await permissions.ListMembershipsAsync(ct)).Where(m => groups.Contains(m.GroupId) && active.Contains(m.UserId))
            .Select(m => m.UserId).Distinct(StringComparer.Ordinal).OrderBy(u => u, StringComparer.Ordinal).ToList();
        if (to.Count == 0) return false;

        var def = await policies.ChoiceAsync(PolicyCatalog.LocaleDefault, null, ct);
        var lc = registry.ContextFor(def, def);
        var gateOf = gates.Open(to);
        var rows = new SharedRows();
        var loaded = new Dictionary<string, Module?>(StringComparer.Ordinal);
        var targetIds = notices.Select(n => n.TargetId).ToHashSet();
        var sourceIds = new HashSet<long> { sourceRecordId };
        foreach (var userId in to)
        {
            var (gate, guard) = gateOf(userId);
            var sourceView = await gate.OpenAsync(source, ct);
            var sourceRow = sourceView is null ? null : (await rows.ByIdsAsync(sourceView, sourceIds, ct)).GetValueOrDefault(sourceRecordId);
            var lineView = sourceView is not null && (await guard.AuthorizeDetailAsync(source, line, PermissionAction.Read, ct)).Permissions is { } linePerms
                ? sourceView.Child(line, linePerms) : null;
            var reader = new AmendNoticeReader(gate, rows, ModuleAsync, sourceView, sourceRow, lineView);
            var targetView = await gate.OpenAsync(target, ct);
            var seen = targetView is null ? null : await rows.ByIdsAsync(targetView, targetIds, ct);

            var lines = new List<MessageRef>();
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            foreach (var notice in notices)
                if (await LineAsync(notice, target, reader, targetView, seen?.GetValueOrDefault(notice.TargetId), ct) is { } text) lines.Add(text);
                else hidden.Add(notice.Reopen is null ? MessageText.AmendNoticeHiddenRecord : MessageText.AmendNoticeHiddenChange);
            if (hidden.Contains(MessageText.AmendNoticeHiddenRecord)) lines.Add(MessageRef.Of(MessageText.AmendNoticeHiddenRecord));   // 看不到的下游只說一次，不說有幾筆
            var hint = hidden.Contains(MessageText.AmendNoticeHiddenChange) && !_hinted.Contains((amendment, userId));
            if (lines.Count == 0 && !hint) continue;
            var texts = lines.Take(MaxLines).Select(l => l.Resolve(messages, lc)).ToList();
            if (lines.Count > MaxLines) texts.Add(messages.Get(lc, MessageText.TraceListMore, lines.Count));
            if (hint)   // 附在截斷之後、不算進筆數；寫進這則通知了才算說過
            {
                texts.Add(messages.Get(lc, MessageText.AmendNoticeHiddenChange));
                _hinted.Add((amendment, userId));
            }

            object targetName = targetView is null ? MessageRef.Of(MessageText.AmendNoticeHiddenModule) : target.NameI18n;
            var title = sourceRow is not null && sourceView!.TitleVisible
                ? MessageRef.Of(MessageText.AmendNoticeTitle, sourceRow.Title ?? IdText(sourceRecordId), amendment.Seq, targetName)
                : MessageRef.Of(MessageText.AmendNoticeTitleHidden, targetName);
            notifications.Add(new Notification
            {
                UserId = userId, Kind = NotificationKinds.IntegrationAmendNotice, TitleSnapshot = title.Resolve(messages, lc),
                Link = sourceRow is null ? "" : $"/dynamic/{source.Key}/{sourceRecordId}#amendments", SourceType = SourceType, SourceId = amendment.Id,
                DataJson = JsonSerializer.Serialize(new Dictionary<string, object?> { ["lines"] = texts }), CreatedTime = time.Now,
            });
        }
        return true;

        async Task<Module?> ModuleAsync(string key) =>
            loaded.TryGetValue(key, out var hit) ? hit : loaded[key] = await modules.GetByKeyAsync(key, includeChildren: true, ct);
    }

    /// <summary>一筆下游對這位收件人的說明；看不到那張單據（或它的標題）、看不到「需重新開立」的依據時回 null。</summary>
    private static async Task<MessageRef?> LineAsync(
        AmendNotice notice, Module target, AmendNoticeReader reader, IModuleView? view, VisibleRecord? row, CancellationToken ct)
    {
        // 不在結果裡：範圍外，或資料已經不在了；分不出來時只有範圍不限的人能說
        if (view is not { TitleVisible: true } || row is null && !view.Unrestricted) return null;
        var title = row?.Title ?? IdText(notice.TargetId);
        var stateHidden = target.Workflow is not null && !view.StatusVisible;
        if (notice.Reopen is { } reopen)
            return !stateHidden && await reader.SeesAsync(reopen.Inputs, ct) ? MessageRef.Of(MessageText.AmendNoticeReopen, reopen.LineSeq, target.NameI18n, title) : null;

        var changes = new List<MessageRef>();
        foreach (var c in notice.Changes)
            if (view.CanSee(c.Field) && await reader.SeesAsync(c.Inputs, ct)) changes.Add(MessageRef.Of(MessageText.AmendNoticeChange, c.Field.LabelI18n, c.Old, c.New));
        if (changes.Count < notice.Changes.Count) changes.Add(MessageRef.Of(MessageText.AmendNoticeHiddenChange));
        return MessageRef.Of(MessageText.AmendNoticeItem, title, stateHidden ? Disclosed.Mask : (object?)notice.State ?? "",
            new MessageJoin(MessageText.ListSeparator, changes));
    }

    private static string IdText(long id) => id.ToString(CultureInfo.InvariantCulture);
}
