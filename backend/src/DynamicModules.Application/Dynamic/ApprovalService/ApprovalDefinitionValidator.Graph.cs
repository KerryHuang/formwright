using DynamicModules.Application.Common;
using System.Text.Json;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>
/// 流程圖格式的定義驗證（流程圖設計 §9）：結構規則交給 Domain 的 ApprovalGraphValidator（只回鍵、規則、代碼，這裡轉成訊息），
/// 這裡補需要模組資料的規則：簽核節點屬性（G9，與關卡同一組）、條件語法（G6）、通知節點參數與範本（G10）。
/// 錯誤鍵：nodes.{id}.{屬性}、edges.{id}.{屬性}、graph；代號不合法或重複的那一筆用陣列索引（nodes[2].kind），與 Domain 一致。
/// 警告 W1–W3 由 ValidateWithWarningsAsync 一併回傳（fg3a 的乾跑驗證與發布回應帶出）；ValidateAsync 只回錯誤。
/// </summary>
public sealed partial class ApprovalDefinitionValidator
{
    private static void GraphErrors(Run x)
    {
        var (d, limits) = (x.D, x.Limits);
        // 結構錯誤先加：同一個鍵有多則時取第一則，結構問題比屬性細節更根本。
        var check = ApprovalGraphValidator.Check(d, new GraphPolicyLimits(limits.MaxStages, limits.MaxBranches), x.Previous);
        foreach (var issue in check.Errors)
            x.Err(issue.Key, ApprovalMessages.GraphRef(issue.Code, limits.MaxStages, limits.MaxBranches));
        foreach (var w in check.Warnings) x.Warn(w.Key, w.Rule, ApprovalMessages.GraphRef(w.Code));

        var old = x.Previous is null ? null : ApprovalGraphConversion.FromSequence(x.Previous);
        var kindOf = new Dictionary<string, string?>();

        var nodes = d.Nodes ?? [];
        var seen = new HashSet<string>();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is not { } n) continue;
            var first = ApprovalCodes.IsValid(n.Id) && seen.Add(n.Id);
            var p = first ? $"nodes.{n.Id}" : $"nodes[{i}]";
            if (first) kindOf[n.Id] = n.Kind;
            var before = first ? old?.Nodes?.FirstOrDefault(o => o?.Id == n.Id) : null;
            switch (n.Kind)
            {
                case ApprovalNodeKinds.Approval:
                    if (x.Text(n.Name, before?.Name, MessageRef.Of(MessageText.SubjectNodeName)) is { } nameError) x.Err($"{p}.name", nameError);
                    x.StageErrors(n.AsStage(), p, before is { Kind: ApprovalNodeKinds.Approval } ? before.AsStage() : null);
                    break;
                case ApprovalNodeKinds.Notify:
                    NotifyErrors(x, n, p, before is { Kind: ApprovalNodeKinds.Notify } ? before : null);
                    break;
                default:
                    // 條件、分支、匯合、開始、結束：名稱選填，有填才驗（U6）
                    if (n.Name is not null && x.Text(n.Name, before?.Name, MessageRef.Of(MessageText.SubjectNodeName)) is { } optionalError) x.Err($"{p}.name", optionalError);
                    break;
            }
        }

        var edges = d.Edges ?? [];
        var seenEdges = new HashSet<string>();
        for (var i = 0; i < edges.Count; i++)
        {
            if (edges[i] is not { } e) continue;
            var k = ApprovalCodes.IsValid(e.Id) && seenEdges.Add(e.Id) ? $"edges.{e.Id}" : $"edges[{i}]";
            var beforeEdge = k.StartsWith("edges.", StringComparison.Ordinal) ? old?.Edges?.FirstOrDefault(o => o?.Id == e.Id) : null;
            if (e.Label is not null && x.Text(e.Label, beforeEdge?.Label, MessageRef.Of(MessageText.SubjectEdgeLabel)) is { } labelError) x.Err($"{k}.label", labelError);
            // 只有條件節點的出線有條件；其他節點出線帶條件是 Domain 的 conditionAttrNotAllowed
            if (e.When is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } w
                && e.From is not null && kindOf.GetValueOrDefault(e.From) == ApprovalNodeKinds.Condition
                && x.ConditionError(w) is { } we)
                x.Err($"{k}.when", MessageRef.Of(MessageText.ApprovalWhenInvalid, we));
        }
    }

    /// <summary>通知節點（G10）：名稱必填、收件人 1 到 20 項且參數合法、範本標題必填、內文選填、語法正確並只引用本模組啟用中的欄位。</summary>
    private static void NotifyErrors(Run x, ApprovalNodeDef n, string p, ApprovalNodeDef? before)
    {
        if (x.Text(n.Name, before?.Name, MessageRef.Of(MessageText.SubjectNodeName)) is { } nameError) x.Err($"{p}.name", nameError);

        var recipients = n.Recipients;
        if (recipients is null || recipients.Count == 0 || recipients.Count > ApprovalGraphLimits.MaxNotifyRecipients)
            x.Err($"{p}.recipients", MessageRef.Of(MessageText.ApprovalNotifyRecipientsRange, ApprovalGraphLimits.MaxNotifyRecipients));
        // 改嚴只管之後：主管層數超過政策但不比舊版同一節點的大就放行
        var oldLevel = (before?.Recipients ?? []).Where(o => o is { Kind: ApprovalNotifyRecipientKinds.InitiatorManager }).Select(o => o.Level ?? 1).DefaultIfEmpty(0).Max();
        foreach (var r in recipients ?? [])
            if (RecipientError(x, r, oldLevel) is { } re) x.Err($"{p}.recipients", re);

        TemplateText(x, n.Template?.Title, before?.Template?.Title, ApprovalGraphLimits.MaxTemplateTitleLength, $"{p}.template.title");
        TemplateText(x, n.Template?.Body, before?.Template?.Body, ApprovalGraphLimits.MaxTemplateBodyLength, $"{p}.template.body", required: false);
    }

    private static MessageRef? RecipientError(Run x, NotifyRecipientDef? r, int oldLevel)
    {
        if (r is null) return MessageRef.Of(MessageText.ApprovalNotifyRecipientInvalid);
        var (hasUsers, hasGroups, hasLevel) = (r.UserIds is not null, r.GroupIds is not null, r.Level is not null);
        switch (r.Kind)
        {
            case ApprovalNotifyRecipientKinds.Users:
                if (hasGroups || hasLevel) return MessageRef.Of(MessageText.ApprovalNotifyRecipientInvalid);
                return r.UserIds is { Count: > 0 } ids && ids.All(x.ActiveUsers.Contains) ? null : MessageRef.Of(MessageText.ApprovalUsersInactive);
            case ApprovalNotifyRecipientKinds.Group:
                if (hasUsers || hasLevel) return MessageRef.Of(MessageText.ApprovalNotifyRecipientInvalid);
                return r.GroupIds is { Count: > 0 } g && g.All(x.GroupIds.Contains) ? null : MessageRef.Of(MessageText.ApprovalGroupsMissing);
            case ApprovalNotifyRecipientKinds.Initiator:
                return hasUsers || hasGroups || hasLevel ? MessageRef.Of(MessageText.ApprovalNotifyRecipientInvalid) : null;
            case ApprovalNotifyRecipientKinds.InitiatorManager:
                if (hasUsers || hasGroups) return MessageRef.Of(MessageText.ApprovalNotifyRecipientInvalid);
                // 層數沒填照設計 §12.1 預設第 1 層，再驗政策上限
                return (r.Level ?? 1) is var lv && lv >= 1 && (lv <= x.Limits.MaxManagerLevel || lv <= oldLevel)
                    ? null : ApprovalMessages.ManagerLevelRef(x.Limits.MaxManagerLevel, x.Previous is not null);
            default:
                return MessageRef.Of(MessageText.ApprovalNotifyRecipientInvalid);
        }
    }

    /// <summary>範本一段文字（標題或內文）：必填語系（政策 locale.requiredText，沒改不重驗）、每個語系不超過上限、佔位符語法正確（U8）、{f:Id} 是本模組啟用中的欄位。</summary>
    private static void TemplateText(Run x, Domain.ValueObjects.I18nText? text, Domain.ValueObjects.I18nText? stored, int max, string key, bool required = true)
    {
        // 內文選填（U-d）：沒填就不驗；有填的語系照樣驗長度與語法
        if (required && x.Text(text, stored, MessageRef.Of(MessageText.SubjectNotifyTemplate)) is { } missing) { x.Err(key, missing); return; }
        if (text is null) return;
        foreach (var s in text.Values.Values.Select(v => v ?? ""))
        {
            if (s.Length > max) { x.Err(key, MessageRef.Of(MessageText.ApprovalTemplateLengthLimit, max)); return; }
            var (_, error) = ApprovalNotifyTemplate.Parse(s);
            if (error is not null) { x.Err(key, MessageRef.Of(MessageText.ApprovalTemplatePlaceholderUnknown, error)); return; }
            if (ApprovalNotifyTemplate.FieldIds(s).Any(id => !x.Fields.TryGetValue(id, out var f) || f.Status != FieldStatus.Active))
            { x.Err(key, MessageRef.Of(MessageText.ApprovalTemplateFieldMissing)); return; }
        }
    }
}
