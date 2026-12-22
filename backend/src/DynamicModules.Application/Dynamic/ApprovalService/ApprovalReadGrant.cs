using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>
/// 簽核人的臨時讀取權（設計 §10.1）：使用者是這筆記錄某個 open 任務的可動作者時，對這一筆記錄唯讀，另給 Pricing。
/// 欄位可見性照使用者自己群組的欄位例外（限制優先）；只給單筆讀取與附件下載用，清單、匯出、反向關聯不經過這裡。
/// 這一筆上引用他模組的彙總與引用彙總的公式照常顯示（#171），來源模組本身的清單與記錄不開放。
/// 查詢失敗或資料缺漏一律不放行。
/// </summary>
public sealed class ApprovalReadGrant(
    IApprovalInstanceRepository repo, IPermissionRepository permissions, ICurrentUser user, FieldLocks locks, ApprovalHiddenFields hiddenFields,
    IProgramRepository programs, RollupSourceMasks sources)
{
    private static readonly IReadOnlySet<PermissionAction> GrantedActions = new HashSet<PermissionAction> { PermissionAction.Read, PermissionAction.Pricing };

    /// <summary>是可動作者時回傳表頭的權限：自己的欄位例外＋Actions = {Read, Pricing}、Scope = All、Records = RecordScope.All；否則 null。</summary>
    public async Task<EffectivePermissions?> ForRecordAsync(Module module, Record record, CancellationToken ct)
    {
        try
        {
            if (await programs.GetAsync(module.ProgramCode, ct) is not { Active: true }) return null;   // 比照 guard：program 停用一律不放行
            if (!await repo.IsOpenActorAsync(record.Id, user.UserId, ct)) return null;
            var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
            if (inputs is null) return null;
            var elevated = Elevate(inputs, module);
            var (ok, hiddenSource) = await hiddenFields.SourceAsync(module, elevated, user.UserId, ct, approvalGrant: true);
            if (!ok) return null;
            return await locks.ApplyAsync(module, Grant(PermissionResolver.Resolve(module, elevated, null, hiddenSource, PermissionAction.Read)), ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;   // 查詢失敗不放行（設計 §10.1）
        }
    }

    /// <summary>
    /// 可動作者本來就有一般權限讀這張單時（#171）：這一筆的彙總與引用彙總的公式，來源讀取檢查改成和臨時讀取一樣。
    /// 只拿掉因此多藏的欄位，動作、資料範圍、本模組的金額權限與欄位例外都照 <paramref name="own"/>；
    /// 沒有放寬（沒有被藏的彙總、不是可動作者、讀不到權限輸入、查詢失敗）回傳同一個物件。
    /// </summary>
    /// <param name="action">算出 <paramref name="own"/> 時用的動作。</param>
    public async Task<EffectivePermissions> WithRollupsAsync(
        Module module, Record record, EffectivePermissions own, PermissionAction action, CancellationToken ct)
    {
        if (!HidesRollups(module, own)) return own;
        try
        {
            if (!await repo.IsOpenActorAsync(record.Id, user.UserId, ct)) return own;
            var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
            if (inputs is null) return own;
            var (ok, source) = await hiddenFields.SourceAsync(module, inputs, user.UserId, ct, approvalGrant: true);
            return ok ? RelaxRollups(own, PermissionResolver.Resolve(module, inputs, null, source, action)) : own;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return own;   // 查詢失敗不放寬
        }
    }

    /// <summary>
    /// 彙總放寬的依據仍成立：使用者還是這筆 open 任務的可動作者（#539 修正第二輪）。單筆讀取、列印組好回應之後再確認一次，
    /// 放寬之後簽核結束就不回放寬後的內容。查詢失敗當不成立（fail closed）。
    /// </summary>
    public async Task<bool> StillOpenActorAsync(Record record, CancellationToken ct)
    {
        try
        {
            return await repo.IsOpenActorAsync(record.Id, user.UserId, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool HidesRollups(Module module, EffectivePermissions p) =>
        module.Blocks.SelectMany(b => b.Fields).Any(f => f.Type == FieldType.Rollup && p.HiddenFieldIds.Contains(f.Id));

    /// <summary>
    /// <paramref name="relaxed"/> 與 <paramref name="own"/> 的權限輸入相同、只有彙總來源遮罩換成臨時讀取版；
    /// 取兩邊都藏的欄位，所以只會放寬、不會多藏，也不會動到彙總與公式以外的欄位。
    /// </summary>
    internal static EffectivePermissions RelaxRollups(EffectivePermissions own, EffectivePermissions relaxed)
    {
        var hidden = own.HiddenFieldIds.Where(relaxed.HiddenFieldIds.Contains).ToHashSet();
        if (hidden.Count == own.HiddenFieldIds.Count) return own;
        var readOnly = own.ReadOnlyFieldIds
            .Union(relaxed.ReadOnlyFieldIds.Where(id => own.HiddenFieldIds.Contains(id) && !hidden.Contains(id))).ToHashSet();
        return own with { HiddenFieldIds = hidden, ReadOnlyFieldIds = readOnly, Hash = $"{own.Hash}-ar{relaxed.Hash}" };
    }

    /// <summary>
    /// 臨時讀取打開的那一筆（與明細）在單筆讀取解析參照標題時，被參照模組的權限：資料範圍不限，欄位可見性照使用者自己的（不另給 Pricing），
    /// 標題含看不到的欄位時照舊遮蔽（<c>TitleVisibleTo</c>）。只給參照標題用，開不了那筆記錄；列印不用它。查詢失敗或資料缺漏一律不放行。
    /// </summary>
    public async Task<EffectivePermissions?> ForReferenceTitleAsync(Module target, CancellationToken ct)
    {
        try
        {
            if (await programs.GetAsync(target.ProgramCode, ct) is not { Active: true }) return null;
            var inputs = await permissions.LoadInputsAsync(user.UserId, target, ct);
            if (inputs is null) return null;
            var readable = inputs with
            {
                UserPrivilege = new UserProgramPrivilege
                {
                    UserId = inputs.User.UserId, ProgramCode = target.ProgramCode, CanRead = true,
                    CanAmt = inputs.UserPrivilege is { CanAmt: true }
                }
            };
            var (ok, hiddenSource) = await hiddenFields.SourceAsync(target, readable, user.UserId, ct);
            return ok ? PermissionResolver.Resolve(target, readable, null, hiddenSource, PermissionAction.Read) with { Records = RecordScope.All } : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// 讀者在這一筆記錄上看不到的欄位：有 Read 用 Read 的、沒有就用臨時讀取權（granted）的、再沒有用自己的群組欄位例外；
    /// 讀不到權限輸入是 null（全部遮蔽）。簽核檢視（歷程遮蔽、可編輯欄位清單）與同意端共用這一個來源。
    /// </summary>
    public async Task<IReadOnlySet<long>?> HiddenFieldIdsAsync(Module module, EffectivePermissions? read, EffectivePermissions? granted, CancellationToken ct) =>
        read?.HiddenFieldIds ?? granted?.HiddenFieldIds ?? await hiddenFields.ForUserAsync(module, user.UserId, ct);

    /// <summary>
    /// 讀者在同意時不能寫的欄位＝看不到的＋唯讀的（欄位例外唯讀、應用程式關閉而凍結）；來源順序同 HiddenFieldIdsAsync。
    /// 同意端與簽核檢視的可編輯欄位清單共用，畫面上列為可編輯的欄位同意時一定能改；null＝讀不到權限輸入，全部不能寫。
    /// </summary>
    public async Task<IReadOnlySet<long>?> UnwritableFieldIdsAsync(Module module, EffectivePermissions? read, EffectivePermissions? granted, CancellationToken ct) =>
        (read ?? granted) is { } p ? p.HiddenFieldIds.Union(p.ReadOnlyFieldIds).ToHashSet() : await hiddenFields.UnwritableForUserAsync(module, user.UserId, ct);

    /// <summary>
    /// 同一筆記錄的明細：動作軸取表頭（已確認是可動作者），欄位例外取明細模組。呼叫端只在 ForRecordAsync 放行之後才用。
    /// 明細上的彙總（來源是子表）照根表頭算來源遮罩，和一般讀取同一條規則（s2g5 D-113、S5）；來源讀取權比照臨時讀取提升，
    /// 加總對象或條件欄位看不到時照樣隱藏；彙總來源讀不到權限輸入就不放行。
    /// </summary>
    public async Task<EffectivePermissions?> ForDetailAsync(Module parent, Module child, CancellationToken ct)
    {
        var parentInputs = await permissions.LoadInputsAsync(user.UserId, parent, ct);
        var childInputs = await permissions.LoadInputsAsync(user.UserId, child, ct);
        if (parentInputs is null || childInputs is null) return null;
        var elevated = Elevate(parentInputs, parent);
        var (ok, mask) = await sources.LoadAsync(child, PermissionResolver.DetailInputs(elevated, childInputs), user.UserId, ct, approvalGrant: true, root: parent);
        if (!ok) return null;
        var effective = PermissionResolver.ResolveDetail(parent, child, elevated, childInputs, PermissionAction.Read, mask);
        return await locks.ApplyAsync(child, Grant(effective), ct);
    }

    /// <summary>個人權限換成「讀取＋Pricing」：Pricing 判斷照常走 PermissionResolver，欄位例外不受影響。</summary>
    internal static PermissionInputs Elevate(PermissionInputs inputs, Module access) => inputs with
    {
        UserPrivilege = new UserProgramPrivilege { UserId = inputs.User.UserId, ProgramCode = access.ProgramCode, CanRead = true, CanAmt = true }
    };

    internal static EffectivePermissions Grant(EffectivePermissions p) =>
        p with { Actions = GrantedActions, Scope = DataScope.All, Records = RecordScope.All, Hash = p.Hash + "-ag" };
}
