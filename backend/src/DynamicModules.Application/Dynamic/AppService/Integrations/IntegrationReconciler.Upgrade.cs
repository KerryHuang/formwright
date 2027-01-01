using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 升級已安裝過的整合（含取消登記的項目）。
public partial class IntegrationReconciler
{
    /// <summary>
    /// 升級已安裝過的整合（T40）：把安裝出來的項目改成新宣告，新建的每一項登記進整合的登記，宣告拿掉的項目只取消登記、不刪。
    /// 不改整合的開關：整合目前沒在跑（停用）時，新事件與新檢查建成停用並記進 suspendedActive，恢復時照常打開；
    /// 夥伴不在（暫停）時新事件、新檢查先不建，恢復時由調和照新宣告補建並登記。
    /// 回 null 代表成功，否則是失敗原因（呼叫端回 400、整批回滾）。不調和（T52）。
    /// 宣告拿掉、原本登記的事件與檢查取消登記時一併停用（不刪），新舊事件才不會一起觸發（審查 S7，主控裁決待使用者確認）。
    /// dryRun：升級預覽用同一份判斷先走一遍，不建、不改、不寫（審查 S5）。
    /// </summary>
    /// <param name="groups">這次升級的群組對應（含新建的）：基準在整合之後才寫回，新版才有的代號要從這裡解析。</param>
    public async Task<string?> UpgradeInstalledAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct,
        bool dryRun = false, IReadOnlyDictionary<string, long>? groups = null)
    {
        var previous = IntegrationRegistry.Declaration(owner, decl.Code);   // null：原本的宣告讀不出來，這次用新版重建（IntegrationRegistry.Rebuildable）
        if (IntegrationRegistry.Items(row) is not { } old) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        var (world, problem) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, Permissions, ct);
        if (world is null) return $"unbound: {problem}";
        if (await IntegrationIdentity.FieldsMisplacedAsync(owner, old, modules, ct, world.Fields)) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        var mapped = new Dictionary<string, long>(world.GroupIds, StringComparer.Ordinal);
        foreach (var (code, id) in groups ?? new Dictionary<string, long>()) world.GroupIds.TryAdd(code, id);
        var running = row.Status is IntegrationStatus.Active or IntegrationStatus.Held;
        // 夥伴不在（暫停中）：新事件、新檢查的目標可能是停用的夥伴模組，建不起來；不建、不登記，恢復時調和照新宣告補建
        var (present, _) = await PartnersAsync(decl, appList, ct);
        if (!present && !dryRun) _awaitingPartner.Add((owner.Id, decl.Code));
        var next = IntegrationItems.Empty;
        var suspended = new IntegrationSuspendedItems(new List<string>(old.SuspendedActive?.Events ?? []), new List<string>(old.SuspendedActive?.Checks ?? []),
            new List<string>(old.SuspendedActive?.Conversions ?? []));

        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            var problems = new List<string>();
            var config = ConfigOf(f, world, problems);
            // 試走只判斷套用必定會擋的（已安裝項目的衝突、夥伴不存在）；解析不到的交給 UnboundPartnerAsync，這次才建的模組與區塊不算
            if (config is null) { if (dryRun) continue; return UnboundField(f, problems); }
            if (old.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is { } item && world.Fields.TryGetValue(item.FieldId, out var field))
            {
                if (FieldConflicts(field, f, config)) return Why(MessageText.IntegrationFieldConflict, name);
                // EnsureAsync 只比型別與參照對象：標籤等其他屬性換成新宣告
                if (!dryRun && (JsonSerializer.Serialize(field.LabelI18n) != JsonSerializer.Serialize(f.Label) || Serialize(field.Config) != Serialize(config)))
                {
                    var updated = await sender.Send(new FieldService.Commands.UpdateField.UpdateFieldRequest(field.Id, f.Type, f.Label, config, field.BlockId), ct);
                    if (!updated.IsSuccess) return $"欄位 {name}：{Describe(updated)}";
                }
                next.Fields.Add(item);
                world.FieldIds[name] = item.FieldId;
                world.FieldTypes[name] = f.Type;
                continue;
            }
            long id = -1;   // 試走時還沒有 id，解析時當成有
            if (!dryRun)
            {
                if (!world.OwnerBlocks.TryGetValue($"{f.Module}.{f.Block}", out var blockId)) return $"unbound: 區塊 {f.Module}.{f.Block} 解析不到";
                var added = await sender.Send(new AddFieldRequest(world.ModuleKeys[f.Module], blockId, f.Type, f.Label, config), ct);
                if (!added.IsSuccess) return $"欄位 {name}：{Describe(added)}";
                id = ((FieldResponse)added.Data!).Id;
            }
            next.Fields.Add(new IntegrationFieldItem(f.Module, f.Code, id));
            world.FieldIds[name] = id;
            world.FieldTypes[name] = f.Type;
        }

        foreach (var e in AppFlowInstaller.InDependencyOrder(decl.Events))
        {
            // 這幾項不必解析新宣告就知道套不了，先判斷：試走時引用這次才新增的欄位會解析不到，不能因此漏掉（#586）
            var existing = await events.GetByKeyAsync(e.Code, ct);
            var registered = old.Events.Contains(e.Code);
            if (existing is not null && !registered) return Why(MessageText.IntegrationEventCodeTaken, e.Code);
            var located = world.ModuleIds.TryGetValue(e.Source, out var sourceId);
            // 來源有沒有換看新舊宣告的符號；舊宣告讀不出來時，擁有者自己的模組還沒有 ID 就是這次才新增的，也一定不是現在的來源
            var before = previous?.Events.FirstOrDefault(x => x.Code == e.Code);
            var moved = registered && before is not null && before.Source != e.Source;
            if (existing is not null && (moved || (located ? existing.SourceModuleId != sourceId : !e.Source.Contains('/'))))
                return Why(MessageText.IntegrationEventSourceChanged, e.Code);
            // 事件已經刪掉又換了來源：當成新事件照新版安裝，客戶為舊來源指定的收件人不能收到新來源的內容
            if (moved) registered = false;
            var choice = registered ? ChooseNotify(e, before, existing, old, mapped, world.LiveGroups) : NotifyChoice.Declared;
            if (choice == NotifyChoice.Conflict) return Why(MessageText.IntegrationEventConflict, e.Code);
            var (input, errors) = AppEffectsCodec.ToInput(e, world.Lookups([]));
            if (input is null) { if (dryRun) continue; return $"unbound: 事件 {e.Code}：{string.Join("；", errors)}"; }
            var (fitted, unfit) = await FitFromStatesAsync(input, e.Code, ct);
            if (fitted is null) { if (dryRun) continue; return unfit; }
            NoteSkipped(next, e.Code, input, fitted);
            input = WithNotify(fitted, Living(NotifyOf(fitted), world.LiveGroups));
            ServiceResult r;
            if (existing is not null)
            {
                if (!located) return Why(MessageText.IntegrationEventSourceChanged, e.Code);
                var decided = choice switch
                {
                    NotifyChoice.Customers => WithNotify(input, CustomersNotify(old, e.Code, existing, world.LiveGroups)),
                    NotifyChoice.Current => KeepNotify(input, existing, world.LiveGroups),
                    _ => input
                };
                NoteNotify(next, e.Code, WrittenNotify(old, existing, decided, input, world.LiveGroups));
                KeepMark(old, next, e.Code, existing, world.LiveGroups);
                input = decided;
                // 沒衝突但來源狀態比宣告少（夥伴補回當初略過的狀態）也要更新帶回，否則略過登記會在這輪消失（複審 N2）
                if (dryRun || (!EventConflicts(existing, input, existing.SourceModuleId, old) && Serialize(existing.NameI18n) == Serialize(input.Name)
                               && Serialize(existing.Definition.Trigger.FromStates) == Serialize(input.Definition.Trigger.FromStates)
                               && SameNotify(existing.Definition.Amend?.NotifyGroupIds, NotifyOf(input)))) { next.Events.Add(e.Code); continue; }
                r = await sender.Send(new UpdateEventRequest(e.Code, KeepPolicies(input, existing) with { Active = existing.Active }, FromPackage: true), ct);
            }
            else if (!present || dryRun)
            {
                // 被刪掉、現在又補不回來的：客戶指定過通知群組就留著登記，之後重試補建時才還原得了
                if (registered && old.NotifyEdited.ContainsKey(e.Code))
                {
                    Restored(input, old, next, world.LiveGroups);
                    next.Events.Add(e.Code);
                }
                continue;
            }
            else
            {
                if (registered) input = Restored(input, old, next, world.LiveGroups);
                else NoteNotify(next, e.Code, NotifyOf(input));
                r = await sender.Send(new CreateEventRequest(input with { Active = running && input.Active }), ct);
                if (!running && input.Active) suspended.Events.Add(e.Code);
            }
            if (!r.IsSuccess) return $"事件 {e.Code}：{Describe(r)}";
            next.Events.Add(e.Code);
        }

        foreach (var c in decl.Checks)
        {
            var existing = await checks.GetByKeyAsync(c.Code, ct);
            if (existing is not null && !old.Checks.Contains(c.Code)) return Why(MessageText.IntegrationCheckCodeTaken, c.Code);
            var (input, errors) = AppEffectsCodec.ToInput(c, world.Lookups([]));
            if (input is null) { if (dryRun) continue; return $"unbound: 檢查 {c.Code}：{string.Join("；", errors)}"; }
            ServiceResult r;
            if (existing is not null)
            {
                if (dryRun || (!CheckConflicts(existing, input) && Serialize(existing.NameI18n) == Serialize(input.Name))) { next.Checks.Add(c.Code); continue; }
                r = await sender.Send(new UpdateCheckRequest(c.Code, KeepPolicies(input, existing) with { Active = existing.Active }), ct);
            }
            else if (!present || dryRun) continue;
            else
            {
                r = await sender.Send(new CreateCheckRequest(input with { Active = running && input.Active }), ct);
                if (!running && input.Active) suspended.Checks.Add(c.Code);
            }
            if (!r.IsSuccess) return $"檢查 {c.Code}：{Describe(r)}";
            next.Checks.Add(c.Code);
        }

        // 轉換（pb1 TD-06）：同事件與檢查——已登記的改成新宣告（開關保留現值），新的在夥伴在時才建
        foreach (var c in decl.Conversions ?? [])
        {
            var input = AppFlowInstaller.ConversionInputOf(c, world.IdMap(), out var missing);
            var existing = await conversions.GetByKeyAsync(c.Code, ct);
            if (existing is not null && (!old.Conversions.Contains(c.Code) || NotOwned(old, c.Code, existing)))
                return Why(MessageText.IntegrationConversionCodeTaken, c.Code);
            // T48：已轉出過單據就不改追溯或數量欄位（已轉量照目前定義算，改了剩餘量會重算），和套件層轉換同一套判斷；試走與套用都擋
            if (existing is not null && TraceChanged(existing, c, world.IdMap())
                && await ledger.ConvertedHeadersAsync(existing.TargetModuleId, existing.Definition.Header.SourceFieldId, ct) is > 0 and var inUse)
                return $"{ConversionInUsePrefix}{inUse}: 轉換 {c.Code}";
            if (input is null) { if (dryRun) continue; return $"unbound: 轉換 {c.Code}：{string.Join("、", missing)}"; }
            ServiceResult r;
            if (existing is not null)
            {
                next.ConversionIds[c.Code] = existing.Id;
                if (dryRun || (!await ConversionConflictsAsync(existing, input, ct) && Serialize(existing.NameI18n) == Serialize(input.Name))) { next.Conversions.Add(c.Code); continue; }
                r = await sender.Send(
                    new UpdateConversionRequest(c.Code, KeepsTolerance(ClearsSet(input), existing) with { Active = existing.Active }), ct);
            }
            else if (!present || dryRun) continue;
            else
            {
                // Held 期間轉換也停用（D-14）：新的建成停用、記進暫停紀錄，回 Active 時打開
                var usable = row.Status == IntegrationStatus.Active;
                r = await sender.Send(new CreateConversionRequest(input with { Active = usable && input.Active }), ct);
                if (!usable && input.Active) suspended.Conversions.Add(c.Code);
                if (r.IsSuccess) next.ConversionIds[c.Code] = ((ConversionResponse)r.Data!).Id;
            }
            if (!r.IsSuccess) return $"轉換 {c.Code}：{Describe(r)}";
            next.Conversions.Add(c.Code);
        }

        if (dryRun) return null;
        // 宣告拿掉的項目只取消登記、不刪（Q4）；事件與檢查一併停用，新舊不會一起觸發（審查 S7）。暫停紀錄只留仍登記的
        var retired = RetiredItems(old, decl);
        if (retired.Events.Count + retired.Checks.Count + retired.Conversions.Count > 0) await SetActiveAsync(retired, decl, false, ct);
        suspended = new IntegrationSuspendedItems(suspended.Events.Where(next.Events.Contains).Distinct().ToList(),
            suspended.Checks.Where(next.Checks.Contains).Distinct().ToList(), suspended.Conversions.Where(next.Conversions.Contains).Distinct().ToList());
        IntegrationRegistry.Save(row, next with
        {
            SuspendedActive = old.SuspendedActive is null && suspended.Events.Count + suspended.Checks.Count + suspended.Conversions.Count == 0 ? null : suspended
        });
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>
    /// 整合轉換的追溯或數量欄位改了（T48，同 <see cref="Upgrade.UpgradeCodedGuards"/> 的 TraceChanged，改以 id 比）：表頭追溯欄位、
    /// 明細的來源與目標模組、追溯明細欄位、數量對應，含整個 lines 新增或拿掉。新宣告解析不到的（試走時這次才加的欄位）一律算改了。
    /// </summary>
    private static bool TraceChanged(Conversion existing, AppConversion next, TemplateService.Data.TemplateIdMap ids)
    {
        long? Id(string name) => ids.FieldIds.TryGetValue(name, out var id) ? id : null;
        string? Key(string code) => ids.ModuleKeys.GetValueOrDefault(code);
        var d = existing.Definition;
        if (Id(next.Header.SourceField) != d.Header.SourceFieldId) return true;
        if (d.Lines is null || next.Lines is null) return (d.Lines is null) != (next.Lines is null);
        var (a, b) = (d.Lines, next.Lines);
        return a.SourceModuleKey != Key(b.SourceModule) || a.TargetModuleKey != Key(b.TargetModule) || a.SourceLineFieldId != Id(b.SourceLineField)
            || a.Quantity.From != Id(b.Quantity.From) || a.Quantity.To != Id(b.Quantity.To);
    }

    /// <summary>原本登記、新宣告拿掉的事件、檢查與轉換（升級時停用，預覽列在影響說明，審查 S7）。</summary>
    public static IntegrationItems RetiredItems(IntegrationItems old, AppIntegrationDecl decl) => new([],
        old.Events.Where(code => decl.Events.All(e => e.Code != code)).ToList(),
        old.Checks.Where(code => decl.Checks.All(c => c.Code != code)).ToList(),
        old.Conversions.Where(code => (decl.Conversions ?? []).All(c => c.Code != code)).ToList())
    {
        ConversionIds = old.ConversionIds   // 停用取消登記的轉換時照樣認 id（#194）
    };
}
