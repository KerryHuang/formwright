using DynamicModules.Domain.ValueObjects;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;

public class SaveRulesHandler(IModuleRepository modules, IUnitOfWork uow, FieldTypeRegistry registry,
    ICurrentUser user, IBusinessTime time, IPolicyReader policies, RequiredTextGuard requiredText, WorkflowService.StateLockGuard stateLocks,
    PlanService.PlanMaskGuard planMasks)
    : IRequestHandler<SaveRulesRequest, ServiceResult>
{
    private const string BadTargets = "規則目標不正確";

    public async Task<ServiceResult> Handle(SaveRulesRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));

        var input = request.Rules;
        // 數量上限（A16）：調低後既有規則照常可改，只有這次比原本多才擋（政策設計 §3.5）
        var max = await policies.IntAsync(PolicyCatalog.DesignMaxRulesPerModule, null, ct);
        if (input.Count > max && input.Count > module.Rules.Count) return FieldRules.Invalid("rules", RuleMessages.TooManyRules(max));

        if (await planMasks.RejectAsync("rules", input.SelectMany(r => RuleReferences.ConditionFieldIdsOf(r.Condition)), ct) is { } planMasked) return planMasked;

        var userIds = await modules.ListUserIdsAsync(ct);
        var errors = new Dictionary<string, MessageRef[]>();
        // 規則整批替換、沒有穩定的識別：每則既有訊息最多配給一條訊息相同的規則當「舊值」，一則舊訊息不能讓多條新規則都算沒改（§3.5）
        var unclaimed = module.Rules.OrderBy(x => x.Sequence).Select(x => x.MessageI18n).Where(m => m is not null).Select(m => m!).ToList();
        for (var i = 0; i < input.Count; i++) Check(module, input[i], i, userIds, errors, unclaimed);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);

        // s2e §4.7 規則 2、3：新規則讓鎖定下游的重開失效時擋下
        if (module.Workflow is { } wf)
        {
            var candidateRules = input.Select(r => new Rule { Kind = r.Kind, Condition = r.Condition, Targets = [.. r.Targets], Active = r.Active }).ToList();
            if (await stateLocks.CheckAsync(module, wf, candidateRules, null, ct) is { } lockFailure) return lockFailure;
        }

        var now = time.Now;
        module.Rules.Clear();
        for (var i = 0; i < input.Count; i++)
        {
            var r = input[i];
            var rule = new Rule
            {
                Kind = r.Kind,
                Condition = r.Condition.Clone(),
                Targets = [.. r.Targets],
                OptionIds = r.Kind == RuleKind.OptionFilter ? (r.OptionIds ?? []).Distinct().ToList() : [],
                MessageI18n = StoredMessage(r.Kind, r.Message),
                Sequence = i + 1,
                Active = r.Active
            };
            rule.StampCreated(user.UserId, now);
            module.Rules.Add(rule);
        }

        module.TouchVersion(user.UserId, now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(module.Rules.ToResponse());
    }

    /// <summary>
    /// 規則訊息實際存進資料庫的值：驗證照原樣；必填選填，留白（含全空白）存 null、有字存去空白、去空語系的副本；其他種類不存。
    /// 套件的同版比對也套用它，原文寫法不整齊才不會比出假差異。
    /// </summary>
    internal static I18nText? StoredMessage(RuleKind kind, I18nText? message) => kind switch
    {
        RuleKind.Validation => message,
        RuleKind.Required when message?.HasAnyText() == true => message.Compacted(),
        _ => null
    };

    private void Check(Module module, RuleInput r, int i, IReadOnlySet<string> userIds, Dictionary<string, MessageRef[]> errors, List<I18nText> unclaimed)
    {
        void Err(string prop, MessageRef message) => errors.TryAdd($"rules[{i}].{prop}", [message]);

        if (!CheckTargets(module, r, out var optionTarget)) Err("targets", BadTargets);

        if (r.Condition.ValueKind != System.Text.Json.JsonValueKind.Object)
            Err("condition", "規則條件不正確：篩選條件格式錯誤");
        else
        {
            var parsed = ConditionParser.Parse(r.Condition, module, registry, ConditionUsage.Rule, userIds);
            if (parsed.Error is not null) Err("condition", $"規則條件不正確：{parsed.Error}");
        }

        if (r.Kind == RuleKind.Validation)
        {
            if (requiredText.CheckRef(r.Message, Claim(r.Message, unclaimed), MessageRef.Of(MessageText.SubjectMessage)) is not null)
                Err("message", MessageRef.Of(MessageText.RuleMessageRequired));
        }
        else if (r.Kind == RuleKind.Required && r.Message?.HasAnyText() == true
            && requiredText.CheckRef(r.Message, Claim(r.Message, unclaimed), MessageRef.Of(MessageText.SubjectMessage)) is { } missing)
            Err("message", missing);

        if (r.Kind == RuleKind.OptionFilter && optionTarget is not null
            && (r.OptionIds ?? []).Any(id => optionTarget.Options.All(o => o.Id != id)))
            Err("optionIds", "選項不屬於目標欄位");
    }

    /// <summary>取走一則內容相同的既有訊息當舊值；沒有回 null。</summary>
    private static I18nText? Claim(I18nText? incoming, List<I18nText> unclaimed)
    {
        var stored = unclaimed.FirstOrDefault(m => incoming?.SameAs(m) == true);
        if (stored is not null) unclaimed.Remove(stored);
        return stored;
    }

    /// <summary>檢查目標；OptionFilter 通過時 optionTarget 是它唯一的目標欄位。</summary>
    private static bool CheckTargets(Module module, RuleInput r, out Field? optionTarget)
    {
        optionTarget = null;
        if (r.Targets is not { Count: > 0 } || r.Targets.Distinct().Count() != r.Targets.Count) return false;

        var parsed = new List<RuleTarget>();
        foreach (var t in r.Targets)
        {
            if (!RuleTarget.TryParse(t, out var target)) return false;
            parsed.Add(target);
        }

        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToList();
        var blockIds = module.Blocks.Select(b => b.Id).ToHashSet();
        var resolved = new List<Field>();
        foreach (var target in parsed)
        {
            switch (target)
            {
                case FieldTarget ft:
                    if (fields.FirstOrDefault(f => f.Id == ft.FieldId) is not { } f) return false;
                    resolved.Add(f);
                    break;
                case BlockTarget bt when !blockIds.Contains(bt.BlockId):
                    return false;
            }
        }

        switch (r.Kind)
        {
            case RuleKind.Visibility:
                return parsed.All(t => t is not RecordTarget);
            case RuleKind.ReadOnly:
                return true;
            case RuleKind.OptionFilter:
                if (resolved.Count != 1 || parsed.Count != 1 || resolved[0].Type is not (FieldType.Enum or FieldType.MultiEnum))
                    return false;
                optionTarget = resolved[0];
                return true;
            default: // Required、Validation 只能指向欄位
                return parsed.All(t => t is FieldTarget);
        }
    }
}
