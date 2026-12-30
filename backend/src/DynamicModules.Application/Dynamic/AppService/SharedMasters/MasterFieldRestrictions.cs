using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.SharedMasters;

/// <summary>
/// 貢獻的 fieldAccess 收緊主檔基本欄位（共用主檔設計 §5.3 權限、§6，pb0 主控技術裁決）：
/// 每個（欄位, 群組）的來源記在 Dynamic_MasterFieldRestriction，欄位權限是所有來源取最嚴（Hidden 優先於 ReadOnly）。
/// 管理員的設定以管理員為準：第一次收緊時把既有值記成手動來源；管理員改了值就清掉該對的所有來源、改寫手動來源；
/// 刪除貢獻者後剩下的來源取最嚴寫回，沒有就刪掉欄位權限。開啟、升版、刪除、管理員存檔、匯出共用這裡。呼叫端負責提交。
/// </summary>
public sealed class MasterFieldRestrictions(
    ISharedMasterRepository shared, IPermissionRepository permissions, IModuleRepository modules, EventService.EventHiddenGuard hiddenGuard)
{
    public static FieldAccess Strictest(IEnumerable<FieldAccess> accesses) =>
        accesses.Any(a => a == FieldAccess.Hidden) ? FieldAccess.Hidden : FieldAccess.ReadOnly;

    /// <summary>
    /// 把套件對自己貢獻欄位的限制寫進欄位權限列：同一（欄位, 群組）已經有的（接回的孤兒欄位留著的）取最嚴，不放寬——放寬會露出管理員隱藏的舊資料。回實際寫下的級別。
    /// </summary>
    public static FieldAccess Tighten(List<FieldPermission> rows, long fieldId, long groupId, IEnumerable<FieldAccess> declared)
    {
        var access = Strictest(rows.Where(p => p.FieldId == fieldId && p.GroupId == groupId).Select(p => p.Access).Concat(declared).ToList());
        rows.RemoveAll(p => p.FieldId == fieldId && p.GroupId == groupId);
        rows.Add(new FieldPermission { FieldId = fieldId, GroupId = groupId, Access = access });
        return access;
    }

    /// <summary>
    /// 寫入一個貢獻者對主檔模組基本欄位的收緊。同一（欄位, 群組）多筆先取最嚴；已有自己的來源只會更嚴、不放寬。
    /// 隱藏的對象是主檔模組**現在**的標題欄位或標題樣板用到的欄位，或被事件複製而沒有允許隱藏來源時，什麼都不寫、回錯誤訊息（呼叫端回 409）。
    /// </summary>
    public async Task<MessageRef?> ApplyAsync(App contributor, Module masterModule,
        IReadOnlyList<(long FieldId, long GroupId, FieldAccess Access)> declared, CancellationToken ct)
    {
        if (declared.Count == 0) return null;
        if (await CheckAsync(masterModule, declared, ct) is { } error) return error;
        var merged = declared.GroupBy(d => (d.FieldId, d.GroupId)).ToDictionary(g => g.Key, g => Strictest(g.Select(x => x.Access)));

        var rows = await permissions.LoadModuleRowsAsync(masterModule, ct);
        var access = rows.FieldPermissions.ToList();
        var sources = await shared.ListFieldRestrictionsAsync(merged.Keys.Select(k => k.FieldId).Distinct().ToList(), ct);
        foreach (var ((fieldId, groupId), want) in merged)
        {
            var mine = sources.Where(s => s.FieldId == fieldId && s.GroupId == groupId).ToList();
            var current = access.FirstOrDefault(p => p.FieldId == fieldId && p.GroupId == groupId);
            // 第一次有來源：管理員原本的設定記成手動來源，刪除貢獻者後才回得去
            if (mine.Count == 0 && current is not null)
                mine.Add(Add(new MasterFieldRestriction { SourceKind = GrantSource.Manual, FieldId = fieldId, GroupId = groupId, Access = current.Access }));
            if (mine.FirstOrDefault(s => s.SourceKind == GrantSource.App && s.AppId == contributor.Id) is { } own)
                own.Access = Strictest([own.Access, want]);
            else
                mine.Add(Add(new MasterFieldRestriction { SourceKind = GrantSource.App, AppId = contributor.Id, FieldId = fieldId, GroupId = groupId, Access = want }));
            access.RemoveAll(p => p.FieldId == fieldId && p.GroupId == groupId);
            access.Add(new FieldPermission { FieldId = fieldId, GroupId = groupId, Access = Strictest(mine.Select(s => s.Access)) });
        }
        await permissions.ReplaceModuleRowsAsync(masterModule, rows with { FieldPermissions = access }, ct);
        return null;
    }

    /// <summary>
    /// 只檢查、不寫：要隱藏的欄位是主檔模組現在的標題欄位、標題樣板用到的欄位，或被事件複製而沒有允許隱藏來源時回錯誤訊息。
    /// 一次寫多個主檔模組的呼叫端（開啟、升版）先對全部呼叫它，驗完才 <see cref="ApplyAsync"/>：寫到一半才擋，前面加的授權列沒存會讓寫入許可丟例外。
    /// </summary>
    public async Task<MessageRef?> CheckAsync(Module masterModule, IEnumerable<(long FieldId, long GroupId, FieldAccess Access)> declared, CancellationToken ct)
    {
        var hiding = declared.Where(d => d.Access == FieldAccess.Hidden).Select(d => d.FieldId).ToHashSet();
        var titled = masterModule.TitleFieldIds().ToHashSet();
        if (hiding.FirstOrDefault(titled.Contains) is var title and > 0)
            return MessageRef.Of(MessageText.AppMasterRestrictionOnTitle, FieldLabel(masterModule, title));
        return await hiddenGuard.FindViolationAsync(masterModule, hiding, ct);
    }

    /// <summary>刪除應用程式之前取它的收緊來源（之後會隨應用程式 cascade 刪掉）。</summary>
    public async Task<IReadOnlyList<MasterFieldRestriction>> SnapshotAsync(long appId, CancellationToken ct) =>
        await shared.ListFieldRestrictionsOfAppAsync(appId, null, ct);

    /// <summary>刪除之後（來源已 cascade）：被收回的每個（欄位, 群組）以剩下的來源取最嚴寫回，沒有來源就刪掉欄位權限。</summary>
    public async Task ReleaseAsync(IReadOnlyList<MasterFieldRestriction> removed, CancellationToken ct)
    {
        if (removed.Count == 0) return;
        var pairs = removed.Select(r => (r.FieldId, r.GroupId)).ToHashSet();
        var remaining = await shared.ListFieldRestrictionsAsync(pairs.Select(p => p.FieldId).Distinct().ToList(), ct);
        var byModule = new Dictionary<long, (Module Module, List<(long FieldId, long GroupId)> Pairs)>();
        foreach (var pair in pairs)
        {
            // 欄位已不在（被刪了）：欄位權限也已 cascade，沒什麼要寫
            if (await modules.GetByFieldIdAsync(pair.FieldId, ct) is not { } module) continue;
            if (!byModule.TryGetValue(module.Id, out var entry)) byModule[module.Id] = entry = (module, []);
            entry.Pairs.Add(pair);
        }
        foreach (var (module, list) in byModule.Values)
        {
            var rows = await permissions.LoadModuleRowsAsync(module, ct);
            var access = rows.FieldPermissions.ToList();
            foreach (var (fieldId, groupId) in list)
            {
                access.RemoveAll(p => p.FieldId == fieldId && p.GroupId == groupId);
                var left = remaining.Where(r => r.FieldId == fieldId && r.GroupId == groupId).Select(r => r.Access).ToList();
                if (left.Count > 0) access.Add(new FieldPermission { FieldId = fieldId, GroupId = groupId, Access = Strictest(left) });
            }
            await permissions.ReplaceModuleRowsAsync(module, rows with { FieldPermissions = access }, ct);
        }
    }

    /// <summary>
    /// 管理員在權限頁存主檔模組：有來源的（欄位, 群組）值變了（含拿掉）→ 清掉該對的所有來源、改寫一筆手動來源等於新值（拿掉就不寫），
    /// 之後刪除哪個貢獻者都不再動它。值沒變不動任何來源。
    /// </summary>
    public async Task RecordAdminChangesAsync(Module masterModule, IReadOnlyList<FieldPermission> before, IReadOnlyList<FieldPermission> after, CancellationToken ct)
    {
        var fieldIds = masterModule.Blocks.SelectMany(b => b.Fields).Select(f => f.Id).ToList();
        var sources = await shared.ListFieldRestrictionsAsync(fieldIds, ct);
        foreach (var pair in sources.GroupBy(s => (s.FieldId, s.GroupId)))
        {
            FieldAccess? Of(IReadOnlyList<FieldPermission> rows) =>
                rows.FirstOrDefault(p => p.FieldId == pair.Key.FieldId && p.GroupId == pair.Key.GroupId)?.Access;
            var (was, now) = (Of(before), Of(after));
            if (was == now) continue;
            foreach (var s in pair) shared.RemoveFieldRestriction(s);
            if (now is { } value)
                Add(new MasterFieldRestriction { SourceKind = GrantSource.Manual, FieldId = pair.Key.FieldId, GroupId = pair.Key.GroupId, Access = value });
        }
    }

    /// <summary>一個應用程式在主檔模組上的收緊來源（匯出、升版比對用；不追蹤）。</summary>
    public async Task<IReadOnlyList<MasterFieldRestriction>> ListAsync(long appId, long moduleId, CancellationToken ct) =>
        await shared.ListFieldRestrictionsOfAppAsync(appId, moduleId, ct);

    private MasterFieldRestriction Add(MasterFieldRestriction row)
    {
        shared.AddFieldRestriction(row);
        return row;
    }

    /// <summary>欄位標籤保留 I18nText，回應時依請求語系挑文字。</summary>
    private static object FieldLabel(Module module, long fieldId) =>
        (object?)module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId)?.LabelI18n ?? fieldId.ToString();
}
