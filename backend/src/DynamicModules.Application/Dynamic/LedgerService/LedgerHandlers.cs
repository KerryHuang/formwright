using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.LedgerService;

public class SaveLedgerHandler(
    ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, LedgerValidator validator,
    IUnitOfWork uow, ICurrentUser user, IBusinessTime time) : IRequestHandler<SaveLedgerRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SaveLedgerRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        var input = request.Input;
        if (PlanService.PlanRunGuard.Restricted(module, MessageText.PlanSettingLedger) is { } planRun) return planRun;
        if (await validator.ValidateAsync(module, input, ct) is { } invalid) return invalid;

        var count = await records.CountByModuleAsync(module.Id, ct);
        var existing = await ledgers.GetByModuleAsync(module.Id, ct);
        // 依序建議（s2g5 審查 R15）：設計器不編輯結構——沒帶保留原值，帶了而且和現值不同就拒絕，不能成功回覆卻靜默忽略
        if (!request.FromPackage && input.Balance?.Suggest is { } wanted && !SameSuggest(wanted, existing?.Definition.Balance?.Suggest))
            return ServiceResult.Invalid("balance.suggest", MessageRef.Of(MessageText.LedgerSuggestLocked));
        if (!request.FromPackage && LedgerValidator.CheckRetainedAlt(module, existing?.Definition.Allocation) is { } retainedInvalid) return retainedInvalid;
        // 餘額與佔用（s2g4 C-06）：積木包照宣告覆蓋；設計器不編輯結構，沿用現值（政策走 SaveLedgerPoliciesRequest）
        var definition = new LedgerDefinition(input.ReversalFieldId, input.Negate ?? [], input.Swap ?? [])
        {
            Balance = request.FromPackage ? input.Balance : existing?.Definition.Balance,
            Allocation = request.FromPackage
                ? input.Allocation is { } a && await modules.GetByKeyAsync(a.BalanceModuleKey, includeChildren: false, ct) is { } of
                    ? new LedgerAllocation(of.Id, a.QtyFieldId, a.Dims, a.AltFieldId, a.Guard) : null
                : existing?.Definition.Allocation
        };
        var blocked = Blocker(existing, definition, count, input.ConfirmFreeze);
        if (blocked == Locked) return ServiceResult.Conflict("流水帳已有記錄，沖銷設定不能再修改");
        if (blocked == Freeze) return ServiceResult.Conflict(MessageRef.Of(MessageText.LedgerFreezeConfirm, count), "ledgerFreezeConfirm", new { count });
        if (existing is not null)
        {
            existing.Definition = definition;
            existing.StampModified(user.UserId, time.Now);
        }
        else
        {
            existing = new ModuleLedger { ModuleId = module.Id, Definition = definition };
            existing.StampCreated(user.UserId, time.Now);
            ledgers.Add(existing);
        }
        module.TouchVersion(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await ResponseAsync(module.Key, existing, count, modules, ct));
    }

    public const string Locked = "ledgerLocked", Freeze = "ledgerFreeze";

    /// <summary>
    /// 存分錄設定會被擋下的原因（設計器與升級預覽共用，套件更新設計 T32）：已有記錄時沖銷設定不能再改（<see cref="Locked"/>，
    /// 舊分錄的沖銷要用當時的設定才能精確抵銷）；已有記錄的模組新設成分錄要使用者確認凍結（<see cref="Freeze"/>）。
    /// </summary>
    public static string? Blocker(ModuleLedger? existing, LedgerDefinition next, int count, bool confirmFreeze) =>
        count == 0 ? null
        : existing is not null ? (SameDefinition(existing.Definition, next) ? null : Locked)
        : confirmFreeze ? null : Freeze;

    /// <summary>自動分配（§10.4）同排序鍵由積木包決定：沒帶當成不改，帶了就要和現值相同。</summary>
    private static bool SameSuggest(LedgerSuggest a, LedgerSuggest? b) =>
        b is not null && System.Text.Json.JsonSerializer.Serialize(a.Order ?? []) == System.Text.Json.JsonSerializer.Serialize(b.Order ?? [])
        && (a.Fill is null || System.Text.Json.JsonSerializer.Serialize(a.Fill) == System.Text.Json.JsonSerializer.Serialize(b.Fill ?? []));

    private static bool SameDefinition(LedgerDefinition a, LedgerDefinition b) =>
        a.ReversalFieldId == b.ReversalFieldId && a.Negate.Order().SequenceEqual(b.Negate.Order())
        && a.Swap.Select(p => $"{p[0]}:{p[1]}").Order().SequenceEqual(b.Swap.Select(p => $"{p[0]}:{p[1]}").Order());

    public static async Task<LedgerResponse> ResponseAsync(string moduleKey, ModuleLedger l, int count, IModuleRepository modules, CancellationToken ct) =>
        new(moduleKey, l.Definition.ReversalFieldId, l.Definition.Negate, l.Definition.Swap, count)
        {
            Balance = l.Definition.Balance,
            Allocation = l.Definition.Allocation is { } a
                ? new LedgerAllocationResponse((await modules.GetByIdAsync(a.BalanceModuleId, includeChildren: false, ct))?.Key ?? "", a.QtyFieldId, a.Dims, a.AltFieldId, a.Guard)
                : null
        };
}

/// <summary>
/// 設計器改分錄的業務政策（s2g4 C-06，鐵則 2）：排除條件的啟用開關、佔用守衛等級。結構不動；已有記錄也能改（不影響既有分錄的沖銷）。
/// </summary>
public class SaveLedgerPoliciesHandler(
    ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<SaveLedgerPoliciesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SaveLedgerPoliciesRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: false, ct);
        var ledger = module is null ? null : await ledgers.GetByModuleAsync(module.Id, ct);
        if (module is null || ledger is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        var d = ledger.Definition;
        var input = request.Input;
        var balance = d.Balance;
        if (input.ExcludeActive is { Count: > 0 } toggles)
        {
            if (toggles.Keys.FirstOrDefault(code => balance?.Exclude.All(x => x.Code != code) != false) is { } unknown)
                return ServiceResult.Invalid("excludeActive", MessageRef.Of(MessageText.LedgerPolicyUnknown, unknown));
            balance = balance! with { Exclude = balance.Exclude.Select(x => toggles.TryGetValue(x.Code, out var on) ? x with { Active = on } : x).ToList() };
        }
        var allocation = d.Allocation;
        if (input.GuardSeverity is { } severity)
        {
            if (allocation is null) return ServiceResult.Invalid("guardSeverity", MessageRef.Of(MessageText.LedgerNoAllocation));
            if (severity is not (LedgerGuard.Warn or LedgerGuard.Block)) return ServiceResult.Invalid("guardSeverity", MessageRef.Of(MessageText.LedgerGuardSeverity));
            allocation = allocation with { Guard = new LedgerGuard(severity) };
        }
        ledger.Definition = d with { Balance = balance, Allocation = allocation };
        ledger.StampModified(user.UserId, time.Now);
        module.TouchVersion(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await SaveLedgerHandler.ResponseAsync(module.Key, ledger, await records.CountByModuleAsync(module.Id, ct), modules, ct));
    }
}

public class DeleteLedgerHandler(ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<DeleteLedgerRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteLedgerRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: false, ct);
        var ledger = module is null ? null : await ledgers.GetByModuleAsync(module.Id, ct);
        if (module is null || ledger is null) return ServiceResult.NotFound("這個模組不是流水帳");
        var count = await records.CountByModuleAsync(module.Id, ct);
        if (count > 0) return ServiceResult.Conflict($"流水帳已有 {count} 筆記錄，不能取消設定");
        // 佔用帳的可用量要讀餘額帳的定義（#563）：拿掉會讓那些佔用帳的寫入全部失敗，先擋下並指出是哪幾本
        var holders = new List<MessageRef>();
        foreach (var other in (await ledgers.ListAsync(ct)).Where(l => l.ModuleId != module.Id && l.Definition.Allocation?.BalanceModuleId == module.Id))
            if (await modules.GetByIdAsync(other.ModuleId, includeChildren: false, ct) is { } holder)
                holders.Add(MessageRef.Of(MessageText.LedgerAllocationName, holder.NameI18n));
        if (holders.Count > 0)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.LedgerUsedByAllocation, new MessageJoin(MessageText.ListSeparator, holders)));
        ledgers.Remove(ledger);
        module.TouchVersion(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}

public class GetLedgerHandler(ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records)
    : IRequestHandler<GetLedgerRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetLedgerRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: false, ct);
        var ledger = module is null ? null : await ledgers.GetByModuleAsync(module.Id, ct);
        if (module is null || ledger is null) return ServiceResult.NotFound("這個模組不是流水帳");
        return ServiceResult.Success(await SaveLedgerHandler.ResponseAsync(module.Key, ledger, await records.CountByModuleAsync(module.Id, ct), modules, ct));
    }
}
