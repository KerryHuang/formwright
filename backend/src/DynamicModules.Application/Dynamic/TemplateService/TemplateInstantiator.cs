using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Commands.ReorderFields;
using DynamicModules.Application.Dynamic.FieldService.Commands.SetFieldStatus;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;
using DynamicModules.Application.Dynamic.ModuleService.Commands.CreateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.SetModuleSubject;
using DynamicModules.Application.Dynamic.ModuleService.Commands.UpdateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Commands.InstantiateTemplate;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;
using DynamicModules.Application.Dynamic.ViewService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.TemplateService;

/// <summary>
/// 從範本建立：依序重播設計器指令（決策 3 的十個步驟），每一步把範本代號換成剛配發的 id。
/// 呼叫端要在交易內（InstantiateTemplateRequest 是 ITransactionalRequest）；任何一步失敗就停下並回傳，由外層回滾。
/// </summary>
public sealed class TemplateInstantiator(
    ISender sender, IModuleRepository modules, IPermissionRepository permissions, IListViewRepository views,
    IUnitOfWork uow, FieldTypeRegistry registry, ICurrentUser user, IBusinessTime time,
    Common.Security.PermissionAdminGate permissionAdmin, Common.Audit.AuditContext audit, FieldService.BlockColumns blockColumns, DynamicModules.Application.Common.RequestLocale requestLocale,
    Common.Localization.IMessageCatalog messages, AppService.RetiredFieldGuard retired)
{
    private const string ExcludeKey = "excludeFields";

    /// <summary>給使用者看的警告：依請求語系。</summary>
    private string Warning(string key, params object[] args) => messages.Get(requestLocale.Current, key, args);

    /// <param name="app">應用程式開啟時的額外輸入：群組對應、跨應用程式的模組對應、欄位例外與選項範圍；單模組範本傳 null。</param>
    public async Task<ServiceResult> InstantiateAsync(
        TemplatePackage p, IReadOnlyDictionary<string, InstantiateModuleInput> overrides, IReadOnlySet<string> exclude,
        CancellationToken ct, AppInstantiation? app = null)
    {
        // 樣板內容只要求繁中，不跟政策 locale.requiredText（判斷 12）
        using var packageText = Common.PackageTextScope.Begin();
        var unknownModule = overrides.Keys.FirstOrDefault(c => p.Modules.All(m => m.Code != c));
        if (unknownModule is not null) return ServiceResult.Invalid("modules", $"範本沒有模組「{unknownModule}」");
        // 範本格式 1 不認得 excludeFromAi（匯入時已驗證擋下）；直接給的套件再防一次，不靜默丟掉旗標（名稱多語設計 §8.1）
        if (p.FormatVersion < TemplatePackage.CurrentFormatVersion
            && p.Modules.SelectMany(m => m.Blocks).SelectMany(b => b.Fields).FirstOrDefault(f => f.ExcludeFromAi is not null) is { } legacy)
            return ServiceResult.Invalid("template", $"{legacy.Code}.excludeFromAi: 範本格式 {TemplatePackage.CurrentFormatVersion} 才支援");
        var graph = TemplateGraph.Build(p);
        var excludeErrors = CheckExclude(p, graph, exclude);
        if (excludeErrors.Count > 0) return ServiceResult.Invalid(new Dictionary<string, string[]> { [ExcludeKey] = [.. excludeErrors] });

        var map = new IdMap(p, app?.ExternalModuleKeys) { DetailParents = app?.DetailParents };
        if (app?.Seeds is { } seeds) map.Seed(seeds);
        var contributions = app?.Contributions ?? [];
        var kept = p.Modules.ToDictionary(m => m.Code, m => m.Blocks.ToDictionary(b => b.Code,
            b => b.Fields.Where(f => !exclude.Contains(TemplateGraph.Qualify(m.Code, f.Code))).ToList()));
        IEnumerable<(TemplateModule M, TemplateBlock B, TemplateField F)> KeptFields() =>
            from m in p.Modules from b in m.Blocks from f in kept[m.Code][b.Code] select (m, b, f);
        ServiceResult? failed;
        var warnings = new List<string>();

        // 「不提供給 AI」（名稱多語設計 §8.1）：開啟套件照常寫入 true，沒有權限設定時 AddField／UpdateField 回 403、整批回滾（fail closed）；
        // 從範本建立（不是開啟套件）而沒有權限設定：旗標一律寫 false，加一則提示（權限軸設計 §7.3 的契約，同 M3）
        var aiFlagged = KeptFields().Count(x => x.F.ExcludeFromAi == true);
        var writeAiFlags = true;
        if (app is null && aiFlagged > 0 && await permissionAdmin.CheckAsync(ct) != Common.Security.PermissionAdminCheck.Allowed)
        {
            writeAiFlags = false;
            warnings.Add(Warning(MessageText.TemplateAiExclusionSkipped, aiFlagged));
            audit.Detail("aiExclusionSkipped", aiFlagged);
        }

        // 1. 建模組（不建預設標題欄位）
        var firstBlockColumns = new Dictionary<string, int>();
        foreach (var m in p.Modules)
        {
            var o = overrides.GetValueOrDefault(m.Code);
            var key = o?.Key ?? m.Key;
            var r = await sender.Send(new CreateModuleRequest(key, o?.Name ?? m.Name, m.Icon, m.Section, m.Kind, m.HostEntityKey,
                CreateTitleField: false), ct);
            if ((failed = Fail(r, m.Code, $"{m.Code}.")) is not null) return failed;
            var created = (ModuleResponse)r.Data!;
            map.Modules[m.Code] = (created.Id, created.Key);
            var block = (await modules.GetByKeyAsync(created.Key, includeChildren: true, ct))!.Blocks.Single();
            map.Blocks[$"{m.Code}.{m.Blocks[0].Code}"] = block.Id;
            firstBlockColumns[m.Code] = block.Columns;
        }

        // 2. 區塊：預設區塊改成第一個，其餘新增。欄數：套件沒寫用新區塊的欄數，超過上限（form.maxColumns）夾到上限、不報錯
        var maxColumns = await blockColumns.MaxAsync(ct);
        foreach (var m in p.Modules)
            for (var i = 0; i < m.Blocks.Count; i++)
            {
                var b = m.Blocks[i];
                var createdColumns = firstBlockColumns[m.Code];
                if (i > 0)
                {
                    var added = await sender.Send(new AddBlockRequest(map.Key(m.Code), b.Label), ct);
                    if ((failed = Fail(added, m.Code, $"{m.Code}.")) is not null) return failed;
                    var addedBlock = (BlockResponse)added.Data!;
                    map.Blocks[$"{m.Code}.{b.Code}"] = addedBlock.Id;
                    createdColumns = addedBlock.Columns;
                }
                var columns = Math.Min(b.Columns ?? createdColumns, maxColumns);
                if (i > 0 && !b.Collapsed && columns == createdColumns) continue;
                var r = await sender.Send(new UpdateBlockRequest(map.Blocks[$"{m.Code}.{b.Code}"], b.Label, b.Collapsed, columns), ct);
                if ((failed = Fail(r, m.Code, $"{m.Code}.")) is not null) return failed;
            }

        // 2b. 貢獻區塊：加在主檔模組上；接回的孤兒區塊直接沿用。只授予權限、沒有欄位的貢獻不建區塊（空區塊只會在表單上多一個空分區）
        foreach (var c in contributions)
        {
            if (c.ReattachBlockId is { } reattached) { map.Blocks[$"{c.Prefix}.{c.BlockCode}"] = reattached; continue; }
            if (c.Fields.Count == 0) continue;
            var added = await sender.Send(new AddBlockRequest(c.ModuleKey, c.BlockName), ct);
            if ((failed = Fail(added, c.Prefix, $"contributions.{c.Prefix}.")) is not null) return failed;
            map.Blocks[$"{c.Prefix}.{c.BlockCode}"] = ((BlockResponse)added.Data!).Id;
        }

        // 3. 非計算欄位與選項（先不帶預設值、表頭欄位）；明細追溯排在其他非計算欄位之後，目標模組的表頭欄位建好才算明細模組（D-17）；
        // 4. 計算欄位依跨模組依賴排序。欄位順序最後由 ReorderFields 照套件排回
        var fieldsByName = KeptFields().ToDictionary(x => TemplateGraph.Qualify(x.M.Code, x.F.Code));
        var computed = graph.ComputedOrder().Where(fieldsByName.ContainsKey).Select(n => fieldsByName[n]);
        var plain = KeptFields().Where(x => !IsComputed(x.F)).ToList();
        foreach (var (m, b, f) in plain.Where(x => !TemplateGraph.IsLineTraceReference(x.F))
                     .Concat(plain.Where(x => TemplateGraph.IsLineTraceReference(x.F))).Concat(computed))
        {
            var r = await sender.Send(new AddFieldRequest(map.Key(m.Code), map.Blocks[$"{m.Code}.{b.Code}"], f.Type, f.Label,
                map.Config(m.Code, f, withDefaults: false), ExcludeFromAi: writeAiFlags && f.ExcludeFromAi == true), ct);
            if ((failed = Fail(r, m.Code, $"{m.Code}.{f.Code}.")) is not null) return failed;
            var field = (FieldResponse)r.Data!;
            var fieldId = field.Id;
            map.Fields[TemplateGraph.Qualify(m.Code, f.Code)] = fieldId;
            map.FieldKeys[TemplateGraph.Qualify(m.Code, f.Code)] = field.Key;
            foreach (var option in f.Options)
            {
                var added = await sender.Send(new AddOptionRequest(fieldId, option.Label, option.Color), ct);
                if ((failed = Fail(added, m.Code, $"{m.Code}.{f.Code}.")) is not null) return failed;
                map.Options[$"{m.Code}.{option.Code}"] = ((OptionResponse)added.Data!).Id;
            }
        }

        // 3b. 貢獻欄位：所有貢獻的非計算欄位先建，公式依彼此的引用排序（跨貢獻：升級時同一模組的新欄位分在不同區塊、公式互相引用）；
        //     接回的孤兒欄位改回啟用、不另建
        var reattachedBlocks = new Dictionary<string, long>();
        foreach (var (c, f) in ContributionOrder(contributions))
        {
            var name = TemplateGraph.Qualify(c.Prefix, f.Code);
            long fieldId;
            if (c.ReattachFields.TryGetValue(f.Code, out var existingId))
            {
                var host = (await modules.GetByKeyAsync(c.ModuleKey, includeChildren: true, ct))!;
                var existing = host.Blocks.SelectMany(b => b.Fields).Single(x => x.Id == existingId);
                existing.Status = FieldStatus.Active;
                existing.StampModified(user.UserId, time.Now);
                host.TouchVersion(user.UserId, time.Now);
                await uow.CommitAsync(ct);
                fieldId = existing.Id;
                map.FieldKeys[name] = existing.Key;
                reattachedBlocks[name] = existing.BlockId;
            }
            else
            {
                var r = await sender.Send(new AddFieldRequest(c.ModuleKey, map.Blocks[$"{c.Prefix}.{c.BlockCode}"], f.Type, f.Label,
                    map.Config(c.Prefix, f, withDefaults: false), MasterBase: c.MasterBase, ExcludeFromAi: f.ExcludeFromAi == true), ct);
                if ((failed = Fail(r, c.Prefix, $"contributions.{name}.")) is not null) return failed;
                var field = (FieldResponse)r.Data!;
                fieldId = field.Id;
                map.FieldKeys[name] = field.Key;
            }
            map.Fields[name] = fieldId;
            if (TemplateGraph.IsOptionField(f)) map.OptionFields.Add(name);
            foreach (var option in f.Options)
            {
                if (c.ReattachOptions.TryGetValue(option.Code, out var optionId)) { map.Options[$"{c.Prefix}.{option.Code}"] = optionId; continue; }
                var added = await sender.Send(new AddOptionRequest(fieldId, option.Label, option.Color), ct);
                if ((failed = Fail(added, c.Prefix, $"contributions.{name}.")) is not null) return failed;
                map.Options[$"{c.Prefix}.{option.Code}"] = ((OptionResponse)added.Data!).Id;
            }
        }

        // 5. 預設值與帶表頭的值
        foreach (var (m, b, f) in KeptFields().Where(x => HasDefaults(x.F)))
        {
            var r = await sender.Send(new UpdateFieldRequest(map.Fields[TemplateGraph.Qualify(m.Code, f.Code)], f.Type, f.Label,
                map.Config(m.Code, f, withDefaults: true), map.Blocks[$"{m.Code}.{b.Code}"]), ct);
            if ((failed = Fail(r, m.Code, $"{m.Code}.{f.Code}.")) is not null) return failed;
        }

        foreach (var c in contributions)
            foreach (var f in c.Fields.Where(f => HasDefaults(f) && !c.ReattachFields.ContainsKey(f.Code)))
            {
                var name = TemplateGraph.Qualify(c.Prefix, f.Code);
                var r = await sender.Send(new UpdateFieldRequest(map.Fields[name], f.Type, f.Label,
                    map.Config(c.Prefix, f, withDefaults: true), map.Blocks[$"{c.Prefix}.{c.BlockCode}"]), ct);
                if ((failed = Fail(r, c.Prefix, $"contributions.{name}.")) is not null) return failed;
            }

        // 5b. 接回的孤兒欄位：設定照套件重新解析一次，引用（公式、帶值、守衛）重綁到這次開啟的欄位 Id，並走一般的欄位驗證；
        //     舊設定可能還指向型別不同而另建、或隨應用程式刪掉的欄位（審查必修 6）。驗證不過整個開啟失敗、交易回滾。欄位留在原本的區塊。
        foreach (var c in contributions)
            foreach (var f in c.Fields.Where(f => c.ReattachFields.ContainsKey(f.Code)))
            {
                var name = TemplateGraph.Qualify(c.Prefix, f.Code);
                // 旗標只加不減：套件標 true 才送（現值已是 true 時 handler 視為沒改），false 或省略送 null，不清掉權限設定者標的 true
                var r = await sender.Send(new UpdateFieldRequest(map.Fields[name], f.Type, f.Label,
                    map.Config(c.Prefix, f, withDefaults: true), reattachedBlocks[name], ExcludeFromAi: f.ExcludeFromAi == true ? true : null), ct);
                if ((failed = Fail(r, c.Prefix, $"contributions.{name}.")) is not null) return failed;
            }

        // 6. 恢復範本的欄位順序
        foreach (var m in p.Modules)
            foreach (var b in m.Blocks)
            {
                var ids = kept[m.Code][b.Code].Select(f => map.Fields[TemplateGraph.Qualify(m.Code, f.Code)]).ToList();
                var r = await sender.Send(new ReorderFieldsRequest(map.Blocks[$"{m.Code}.{b.Code}"], ids), ct);
                if ((failed = Fail(r, m.Code, $"{m.Code}.")) is not null) return failed;
            }

        foreach (var c in contributions.Where(c => c.ReattachBlockId is null && c.Fields.Count > 0))
        {
            var ids = c.Fields.Select(f => map.Fields[TemplateGraph.Qualify(c.Prefix, f.Code)]).ToList();
            var r = await sender.Send(new ReorderFieldsRequest(map.Blocks[$"{c.Prefix}.{c.BlockCode}"], ids), ct);
            if ((failed = Fail(r, c.Prefix, $"contributions.{c.Prefix}.")) is not null) return failed;
        }

        // 7. 標題欄位、標題樣板（代號換成欄位 Id）、圖示、分區、名稱、任務開關
        foreach (var m in p.Modules)
        {
            var titleTemplate = m.TitleTemplate is null ? null : Domain.Modules.TitleTemplate.Map(m.TitleTemplate,
                code => map.Fields.TryGetValue(TemplateGraph.Qualify(m.Code, code), out var id) ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            var r = await sender.Send(new UpdateModuleRequest(map.Key(m.Code), overrides.GetValueOrDefault(m.Code)?.Name ?? m.Name,
                m.Icon, m.Section, m.TitleField is null ? null : map.Fields[TemplateGraph.Qualify(m.Code, m.TitleField)], titleTemplate,
                m.TasksEnabled), ct);
            if ((failed = Fail(r, m.Code, $"{m.Code}.")) is not null) return failed;
            // 複製記錄（s4p2 K-04）：只能由套件宣告，不走設計器指令；重設欄位代號換成 Id（套件驗證已確認都是本模組表頭欄位）
            if (m.Copy is { } copy && await modules.GetByKeyAsync(map.Key(m.Code), includeChildren: false, ct) is { } copyTarget)
            {
                copyTarget.Copy = new ModuleCopy(copy.Enabled,
                    (copy.Reset ?? []).Select(code => map.Fields.TryGetValue(TemplateGraph.Qualify(m.Code, code), out var id) ? id : 0).Where(id => id > 0).ToList());
                await uow.CommitAsync(ct);
            }
        }

        // 8. 規則（引用被排除欄位的整條不建）
        foreach (var m in p.Modules)
        {
            var rules = m.Rules.Where(r => !RuleTouches(m, r, exclude, map)).Select(r => map.Rule(m.Code, r)).ToList();
            if (rules.Count == 0) continue;
            var res = await sender.Send(new SaveRulesRequest(map.Key(m.Code), rules), ct);
            if ((failed = Fail(res, m.Code, $"{m.Code}.rules.")) is not null) return failed;
        }

        // 9. 共用檢視
        foreach (var m in p.Modules)
            foreach (var v in m.Views)
                if ((failed = await CreateViewAsync(m, v, exclude, map, ct)) is not null) return failed;

        // 10. 權限建議（目標庫沒有的群組略過並警告）。應用程式開啟時群組由 app.GroupIds 解析（代號 → 群組 id），
        //     並一起帶入欄位例外與選項範圍；SaveModulePermissions 是整份取代，所以每個模組只呼叫一次
        // 從範本建立（不是開啟套件）而沒有權限設定：整步略過、加一則提示，新模組回到預設沒人有權限（權限軸設計 M3）。
        // 開啟套件不略過：照常送出，沒有權限設定就 403、整批回滾（fail closed）
        if (app is null && p.Modules.Any(m => m.Permissions.Count > 0 || m.Subject is not null)
            && await permissionAdmin.CheckAsync(ct) != Common.Security.PermissionAdminCheck.Allowed)
        {
            warnings.Add(Warning(MessageText.TemplatePermissionsSkipped));
            audit.Detail("permissionsSkipped", true);
        }
        else
        {
            if ((failed = await ApplyPermissionsAsync(p, app, map, warnings, ct)) is not null) return failed;
            if (app?.DeferSubjects != true && (failed = await ApplySubjectsAsync(p.Modules, map, ct)) is not null) return failed;
        }

        // 11. 套件標「"active": false」的欄位（共用主檔 §4.1）：建好之後停用，跟客戶在設計器停用一樣
        var inactive = p.Modules.SelectMany(m => m.Blocks.SelectMany(b => kept[m.Code][b.Code])
                .Where(f => f.Active == false).Select(f => TemplateGraph.Qualify(m.Code, f.Code)))
            .Concat(contributions.SelectMany(c => c.Fields.Where(f => f.Active == false && !c.ReattachFields.ContainsKey(f.Code))
                .Select(f => TemplateGraph.Qualify(c.Prefix, f.Code))));
        foreach (var name in inactive)
        {
            var r = await sender.Send(new SetFieldStatusRequest(map.Fields[name], FieldStatus.Inactive), ct);
            if ((failed = Fail(r, name, $"{name}.")) is not null) return failed;
            retired.Retired(map.Fields[name]);
        }

        return ServiceResult.Created(new InstantiateTemplateResponse(
            p.Modules.Select(m => new InstantiatedModule(m.Code, map.Key(m.Code), map.Modules[m.Code].Id)).ToList(), warnings,
            new TemplateIdMap(map.Fields, map.FieldKeys, map.Options, map.Blocks, map.Modules.ToDictionary(x => x.Key, x => x.Value.Key))));
    }

    /// <summary>
    /// 10b. 資料範圍依據（套件格式 31，HRM 設計 §8.2）：走設計器同一個指令（權限設定才能改、記稽核、ModuleSubjectRules 驗證）。
    /// 主體人員是使用者欄位的先設，經參照的後設（參照目標要先有主體人員；目標在別的套件時要已開啟）。
    /// </summary>
    internal async Task<ServiceResult?> ApplySubjectsAsync(IEnumerable<TemplateModule> modules, IdMap map, CancellationToken ct)
    {
        long? Id(TemplateModule m, string? code) => code is null ? null : map.Fields[TemplateGraph.Qualify(m.Code, code)];
        bool ViaReference(TemplateModule m) => m.Subject?.Person is { } person
            && m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Code == person)?.Type == FieldType.Reference;
        foreach (var m in modules.Where(m => m.Subject is not null).OrderBy(ViaReference))
        {
            var r = await sender.Send(new SetModuleSubjectRequest(map.Key(m.Code), Id(m, m.Subject!.Person), Id(m, m.Subject.Department)), ct);
            if (Fail(r, m.Code, $"{m.Code}.subject.") is { } failed) return failed;
        }
        return null;
    }

    private async Task<ServiceResult?> ApplyPermissionsAsync(
        TemplatePackage p, AppInstantiation? app, IdMap map, List<string> warnings, CancellationToken ct)
    {
        var groupIds = app is null
            ? (await permissions.ListGroupsAsync(ct)).ToDictionary(g => g.Key, g => g.Id)
            : app.GroupIds;
        foreach (var m in p.Modules)
        {
            var groups = new List<GroupPermissionDto>();
            foreach (var perm in m.Permissions)
                if (groupIds.TryGetValue(perm.Group, out var id)) groups.Add(new GroupPermissionDto(id, perm.Privileges, perm.Scope));
                else warnings.Add(Warning(MessageText.TemplateGroupPermissionSkipped, perm.Group));
            var fieldAccess = new List<FieldPermissionDto>();
            var optionScopes = new List<OptionScopeDto>();
            if (app is not null)
            {
                foreach (var a in app.FieldAccess.Where(a => TemplateGraph.SplitQualified(a.Field)?.Module == m.Code))
                {
                    if (!map.Fields.TryGetValue(a.Field, out var fieldId)) continue; // 欄位被排除
                    if (groupIds.TryGetValue(a.Group, out var gid)) fieldAccess.Add(new FieldPermissionDto(fieldId, gid, a.Access));
                    else warnings.Add(Warning(MessageText.TemplateFieldAccessSkipped, a.Group, a.Field));
                }
                foreach (var scope in app.OptionScopes.Where(o => TemplateGraph.SplitQualified(o.Option)?.Module == m.Code))
                {
                    if (!map.Options.TryGetValue(scope.Option, out var optionId)) continue;
                    var ids = scope.Groups.Where(groupIds.ContainsKey).Select(g => groupIds[g]).Distinct().ToList();
                    // 全部群組都沒對應就不建：建了一個空範圍等於沒人能選，改成不限制會比較寬鬆，所以兩邊都不做並警告
                    if (ids.Count == 0) warnings.Add(Warning(MessageText.TemplateOptionScopeSkipped, scope.Option));
                    else optionScopes.Add(new OptionScopeDto(optionId, ids));
                }
            }
            if (groups.Count == 0 && fieldAccess.Count == 0 && optionScopes.Count == 0) continue;
            var r = await sender.Send(new SaveModulePermissionsRequest(map.Key(m.Code),
                new ModulePermissionsDto(groups, [], fieldAccess, optionScopes)), ct);
            if (Fail(r, m.Code, $"{m.Code}.") is { } failed) return failed;
        }
        return null;
    }

    /// <summary>
    /// CreateView 只接受已啟用的模組（它是記錄端的指令，要模組授權），草稿用不了；
    /// 這裡用同一個驗證器與 ViewRules.Check 檢查後直接寫入共用檢視。
    /// </summary>
    private async Task<ServiceResult?> CreateViewAsync(
        TemplateModule m, TemplateView v, IReadOnlySet<string> exclude, IdMap map, CancellationToken ct)
    {
        bool Kept(string code) => !exclude.Contains(TemplateGraph.Qualify(m.Code, code));
        var filterTouches = v.Filter is { } raw && TemplateGraph.ConditionLeaves(raw)
            .Any(l => TemplateGraph.LeafField(l) is { } f && !Kept(f) || TemplateGraph.LeafFieldRef(l) is { } r && !Kept(r));
        JsonElement? filter = v.Filter is { ValueKind: JsonValueKind.Object } && !filterTouches
            ? JsonSerializer.SerializeToElement(map.Condition(m.Code, JsonNode.Parse(v.Filter.Value.GetRawText())))
            : null;
        // 看板：分欄欄位被排除時整份檢視不建（沒有分欄就不成看板）；卡片、顏色欄位被排除就拿掉
        if (v.Board is { } b && !Kept(b.GroupBy)) return null;
        var board = v.Board is { } kb ? BoardConfig(m, kb, Kept, map) : (JsonElement?)null;
        var request = new CreateViewRequest(map.Key(m.Code), v.Name, Shared: true,
            v.Columns.Where(Kept).Select(c => map.Fields[TemplateGraph.Qualify(m.Code, c)]).ToList(), filter,
            v.Sort.Where(s => Kept(s.Field)).Select(s => new ViewSort(map.Fields[TemplateGraph.Qualify(m.Code, s.Field)], s.Order)).ToList(),
            v.IsDefault, v.Display, board, v.MineOnly ?? false);

        var shape = await new CreateViewValidator().ValidateAsync(request, ct);
        var errors = shape.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray());
        var module = (await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct))!;
        string? configJson = null;
        if (errors.Count == 0)
        {
            errors = ViewRules.Check(module, registry, await modules.ListUserIdsAsync(ct), request.Columns, request.Filter, request.Sort);
            var (boardErrors, json) = BoardRules.Check(module, request.Display, request.Config, null, messages, requestLocale.Current);
            foreach (var (k, e) in boardErrors) errors[k] = e;
            configJson = json;
        }
        if (errors.Count > 0) return Fail(ServiceResult.Invalid(errors), m.Code, $"{m.Code}.views.");

        var now = time.Now;
        if (request.IsDefault) await views.ClearDefaultsAsync(module.Id, null, except: null, user.UserId, now, ct);
        var view = new ListView
        {
            ModuleId = module.Id, OwnerUserId = null, NameI18n = request.Name, Columns = request.Columns,
            Filter = ViewRules.NormalizeFilter(request.Filter), Sort = request.Sort, IsDefault = request.IsDefault,
            Display = BoardRules.Normalize(request.Display), ConfigJson = configJson, MineOnly = request.MineOnly
        };
        view.StampCreated(user.UserId, now);
        views.Add(view);
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>套件的看板設定（代號）換成檢視存的設定（欄位 id）；被排除的卡片、顏色欄位拿掉。</summary>
    internal static JsonElement BoardConfig(TemplateModule m, TemplateBoard b, Func<string, bool> kept, IdMap map)
    {
        long Id(string code) => map.Fields[TemplateGraph.Qualify(m.Code, code)];
        var config = new Domain.Views.RecordBoardConfig(Domain.Views.RecordBoardConfig.CurrentVersion, Id(b.GroupBy),
            b.CardFields?.Where(kept).Select(Id).ToList(), b.ColorBy is { } c && kept(c) ? Id(c) : null, b.HideEmptyColumns, b.ColumnOrder);
        return JsonDocument.Parse(config.Serialize()).RootElement.Clone();
    }

    /// <summary>鎖定的欄位不能排除；保留的欄位依賴被排除的欄位時要一起排除。</summary>
    private List<string> CheckExclude(TemplatePackage p, TemplateGraph graph, IReadOnlySet<string> exclude)
    {
        var fields = TemplateGraph.AllFields(p);
        string Label(string name) => fields[name].Label.Resolve(requestLocale.Current);
        var errors = new List<string>();
        foreach (var name in exclude)
        {
            if (!fields.ContainsKey(name)) errors.Add($"範本沒有欄位「{name}」");
            else if (graph.IsLocked(name)) errors.Add($"「{Label(name)}」是必要欄位，不能排除");
        }
        foreach (var name in fields.Keys.Where(n => !exclude.Contains(n)))
            foreach (var dep in graph.DependsOn(name).Where(exclude.Contains))
                errors.Add($"「{Label(name)}」引用了「{Label(dep)}」，要一起排除");
        return errors;
    }

    /// <summary>規則的條件、目標或選項任何一處引用被排除的欄位（或它的選項）。區塊目標不受影響。</summary>
    private static bool RuleTouches(TemplateModule m, TemplateRule r, IReadOnlySet<string> exclude, IdMap map)
    {
        bool Excluded(string? code) => code is not null && exclude.Contains(TemplateGraph.Qualify(m.Code, code));
        return r.Targets.Any(t => t.StartsWith("field:") && Excluded(t["field:".Length..]))
            || r.Options.Any(o => map.OptionOwner.TryGetValue($"{m.Code}.{o}", out var owner) && exclude.Contains(owner))
            || TemplateGraph.ConditionLeaves(r.Condition).Any(l => Excluded(TemplateGraph.LeafField(l)) || Excluded(TemplateGraph.LeafFieldRef(l)));
    }

    private static bool IsComputed(TemplateField f) => f.Type is FieldType.Formula or FieldType.Rollup;

    /// <summary>
    /// 貢獻欄位的建立順序：所有貢獻的非計算欄位照宣告，公式排在它引用的貢獻公式之後；引用以「貢獻前綴.代號」比，
    /// 跨貢獻也成立（貢獻不收彙總，循環時照宣告順序）。
    /// </summary>
    private static IEnumerable<(ContributionInput C, TemplateField F)> ContributionOrder(IReadOnlyList<ContributionInput> contributions)
    {
        var all = contributions.SelectMany(c => c.Fields.Select(f => (C: c, F: f))).ToList();
        var formulas = all.Where(x => IsComputed(x.F)).ToList();
        string Name((ContributionInput C, TemplateField F) x) => TemplateGraph.Qualify(x.C.Prefix, x.F.Code);
        var names = formulas.Select(Name).ToHashSet();
        var done = new HashSet<string>();
        var ordered = new List<(ContributionInput C, TemplateField F)>();
        while (formulas.Count > 0)
        {
            var next = formulas.FirstOrDefault(x => TemplateGraph.FormulaOf(x.F) is not { } formula
                || TemplateGraph.FormulaCodes(formula).Select(code => TemplateGraph.Qualify(x.C.Prefix, code))
                    .All(q => !names.Contains(q) || done.Contains(q) || q == Name(x)));
            if (next.F is null) next = formulas[0];
            ordered.Add(next);
            done.Add(Name(next));
            formulas.Remove(next);
        }
        return all.Where(x => !IsComputed(x.F)).Concat(ordered);
    }

    /// <summary>要第二輪（第 5 步）用 withDefaults 重送設定的欄位；其餘欄位最後的設定就是第一輪的 <c>Config(withDefaults: false)</c>。</summary>
    internal static bool HasDefaults(TemplateField f) =>
        f.Config.ValueKind == JsonValueKind.Object
        && (f.Config.TryGetProperty("defaultValue", out var d) && d.ValueKind != JsonValueKind.Null
            || TemplateGraph.ConfigString(f.Config, "parentDefaultField") is not null
            || TemplateGraph.ConfigObject(f.Config, "fill") is not null
            || f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("refGuard", out var refGuard) && refGuard.ValueKind is JsonValueKind.Object or JsonValueKind.Array
            || TemplateGraph.ConfigObject(f.Config, "parentFilter") is not null
            || TemplateGraph.ConfigObject(f.Config, "traceTotal") is not null
            || TemplateGraph.ConfigString(f.Config, "toleranceField") is not null
            || TemplateGraph.ConfigString(f.Config, "perUnitOf") is not null
            || TemplateGraph.ConfigObject(f.Config, "fromUser") is not null
            || TemplateGraph.ConfigArray(f.Config, "derive") is not null
            || TemplateGraph.ConfigObject(f.Config, "linePick") is not null
            || TemplateGraph.ConfigObject(f.Config, "lookup") is not null
            || TemplateGraph.ConfigObject(f.Config, "scaleFrom") is not null
            || TemplateGraph.ConfigArray(f.Config, "defaultChain") is not null
            || TemplateGraph.ConfigObject(f.Config, "lockWhenReferenced") is not null);

    /// <summary>內層指令失敗：400 的鍵加前綴，404／409 的訊息前面加模組代號，其他原樣。</summary>
    private static ServiceResult? Fail(ServiceResult r, string moduleCode, string keyPrefix)
    {
        if (r.IsSuccess) return null;
        if (r.IsForbidden) return r;
        var message = $"模組「{moduleCode}」：{r.Message}";
        if (r.IsNotFound) return ServiceResult.NotFound(message);
        if (r.IsConflict) return r.Data is null ? ServiceResult.Conflict(message) : ServiceResult.ConflictWith(message, r.Data);
        return ServiceResult.Invalid(r.Errors.ToDictionary(e => keyPrefix + e.Key, e => e.Value));
    }

    /// <summary>明細模組代號 → 表頭模組代號（明細關聯欄位的 refTarget）。</summary>
    internal static Dictionary<string, string> DetailParentsOf(TemplatePackage p)
    {
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in p.Modules)
            if (m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => TemplateGraph.ConfigString(f.Config, "relation") == "detail") is { } link
                && TemplateGraph.ConfigObject(link.Config, "refTarget") is { } rt && TemplateGraph.ConfigString(rt, "key") is { } key)
                parents[m.Code] = key;
        return parents;
    }

    /// <summary>
    /// 升級套用（套件更新設計 §9.1）：既有物件的設定（欄位 config、規則、檢視條件）換成 id 時用同一份對照，不另寫一套代號解析。
    /// seeds 是既有的欄位、選項、模組；blocks 是既有的區塊（「模組代號.區塊代號」→ id）。
    /// </summary>
    internal static IdMap MapFor(TemplatePackage p, IReadOnlyDictionary<string, string>? externalModules, InstantiationSeeds seeds,
        IReadOnlyDictionary<string, long> blocks)
    {
        var map = new IdMap(p, externalModules);
        map.Seed(seeds);
        foreach (var (k, v) in blocks) map.Blocks[k] = v;
        return map;
    }

    /// <summary>範本代號對剛配發的 id；欄位一律用限定名，選項、區塊用「模組代號.代號」（選項代號在模組內唯一）。</summary>
    internal sealed class IdMap(TemplatePackage p, IReadOnlyDictionary<string, string>? externalModules)
    {
        /// <summary>
        /// 不在 p 裡的明細模組 → 表頭模組代號（升級只把新模組放進 p，既有明細模組新加的欄位靠這份解析 $parent）。
        /// </summary>
        public IReadOnlyDictionary<string, string>? DetailParents { get; init; }

        /// <summary>已知的下拉欄位（限定名）：套件片段的、種子帶來的既有欄位、這次建立的貢獻欄位。不在裡面的欄位不換選項代號。</summary>
        public HashSet<string> OptionFields { get; } =
            [.. TemplateGraph.AllFields(p).Where(x => TemplateGraph.IsOptionField(x.Value)).Select(x => x.Key)];

        public Dictionary<string, (long Id, string Key)> Modules { get; } = new();
        public Dictionary<string, long> Fields { get; } = new();
        /// <summary>欄位限定名對 Field.Key（記錄值的鍵）。</summary>
        public Dictionary<string, string> FieldKeys { get; } = new();
        public Dictionary<string, long> Options { get; } = new();
        public Dictionary<string, long> Blocks { get; } = new();

        /// <summary>「模組代號.選項代號」對擁有它的欄位限定名。</summary>
        public Dictionary<string, string> OptionOwner { get; } = (
            from m in p.Modules from f in m.Blocks.SelectMany(b => b.Fields) from o in f.Options
            select (Key: $"{m.Code}.{o.Code}", Owner: TemplateGraph.Qualify(m.Code, f.Code)))
            .DistinctBy(x => x.Key).ToDictionary(x => x.Key, x => x.Owner);

        public string Key(string moduleCode) => Modules[moduleCode].Key;

        public void Seed(InstantiationSeeds seeds)
        {
            foreach (var (k, v) in seeds.Fields) Fields[k] = v;
            foreach (var (k, v) in seeds.FieldKeys) FieldKeys[k] = v;
            foreach (var (k, v) in seeds.Options) Options[k] = v;
            foreach (var (k, v) in seeds.Modules) Modules[k] = v;
            OptionFields.UnionWith(seeds.OptionFields);
        }

        /// <summary>
        /// 範本的 config 換成 FieldConfig；withDefaults 為 false 時拿掉 defaultValue、parentDefaultField。
        /// 值的型別不對（例如布林寫成字串）轉換會拋例外，包成 <see cref="TemplateFieldConfigException"/> 帶出是哪個欄位（仍是 JsonException，既有呼叫端照舊）。
        /// </summary>
        public FieldConfig Config(string m, TemplateField f, bool withDefaults)
        {
            try
            {
                return ConvertConfig(m, f, withDefaults);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                throw new TemplateFieldConfigException(TemplateGraph.Qualify(m, f.Code), ex);
            }
        }

        private FieldConfig ConvertConfig(string m, TemplateField f, bool withDefaults)
        {
            var node = JsonNode.Parse(f.Config.GetRawText()) as JsonObject ?? new JsonObject();
            if (!withDefaults)
            {
                node.Remove("defaultValue");
                node.Remove("parentDefaultField");
                node.Remove("fill"); // 帶值引用其他欄位，等所有欄位都建好才寫入
                node.Remove("refGuard"); // 守衛引用目標模組的欄位與選項，同樣等全部建好
                node.Remove("parentFilter"); // 上層過濾引用本模組與目標模組的欄位，同樣等全部建好
                node.Remove("traceTotal"); // 履約欄位的上下限引用同模組欄位，同樣等全部建好（s2e §4.4）
                node.Remove("toleranceField"); // 容許比例欄位與帶值鏈引用其他欄位，同樣等全部建好（s2f §8）
                node.Remove("defaultChain");
                node.Remove("perUnitOf"); // 每單位價格引用同模組的比例欄位（s2g1 C-03）
                node.Remove("fromUser"); // 帶入部門引用同模組的使用者欄位（HRM 設計 §7.2）
                node.Remove("derive"); // 唯讀追溯的 derive 引用追溯列與本模組欄位（s2g1 C-19）
                // 可手選追溯引用追溯列表頭與追溯列的欄位、選項（s2g2 C-14）；先照沒有 linePick 的明細追溯建成唯讀，第二輪再改回可手選
                if (node.Remove("linePick")) node["readOnly"] = true;
                node.Remove("lookup"); // 查表引用本模組、表頭與查表模組的欄位（s2g1 C-01）
                node.Remove("scaleFrom"); // 位數來源引用本模組、表頭或參照目標的欄位（s2g1 C-02）
                // 只鎖值轉移（s4p2 K-03）引用本欄位的選項，選項建好後第二輪才寫；第一輪不鎖（建立期間沒有引用者）
                if (node["lockWhenReferenced"] is JsonObject) node.Remove("lockWhenReferenced");
            }
            else
            {
                if (node["fill"] is JsonObject fill) node["fill"] = Fill(m, fill);
                if (node["refGuard"] is JsonObject guard) node["refGuard"] = RefGuard(guard);
                else if (node["refGuard"] is JsonArray guards)
                    node["refGuard"] = new JsonArray(guards.Select(x => x is JsonObject g ? RefGuard(g) : new JsonObject { ["fieldId"] = 0, ["optionIds"] = new JsonArray() }).ToArray());
                if (node["parentFilter"] is JsonObject filter) node["parentFilter"] = ParentFilter(filter);
                if (node["traceTotal"] is JsonObject total) node["traceTotal"] = TraceTotal(m, total);
                if (Str(node["toleranceField"]) is { } tolerance)
                {
                    node.Remove("toleranceField");
                    node["toleranceFieldId"] = Fields.TryGetValue(TemplateGraph.Qualify(m, tolerance), out var toleranceId) ? toleranceId : 0;
                }
                if (node["derive"] is JsonArray derive)
                {
                    long At(JsonNode? symbol) => Str(symbol) is { } s && Fields.TryGetValue(s, out var id) ? id : 0;
                    node["derive"] = new JsonArray(derive.Select(x => (JsonNode?)new JsonObject { ["from"] = At(x?["from"]), ["to"] = At(x?["to"]) }).ToArray());
                }
                if (node["linePick"] is JsonObject pick) node["linePick"] = LinePick(pick, Str(node["refTarget"]?["key"]) ?? "");
                if (Str(node["perUnitOf"]) is { } unit)
                {
                    node.Remove("perUnitOf");
                    node["perUnitOfFieldId"] = Fields.TryGetValue(TemplateGraph.Qualify(m, unit), out var unitId) ? unitId : 0;
                }
                if (node["fromUser"] is JsonObject from)
                    node["fromUser"] = new JsonObject
                    {
                        ["fieldId"] = Str(from["field"]) is { } basis && Fields.TryGetValue(TemplateGraph.Qualify(m, basis), out var basisId) ? basisId : 0,
                        ["mode"] = Str(from["mode"]),
                    };
                if (node["defaultChain"] is JsonArray chain) node["defaultChain"] = DefaultChain(m, chain);
                if (node["lookup"] is JsonObject lookup) node["lookup"] = Lookup(m, lookup);
                if (node["scaleFrom"] is JsonObject scale) node["scaleFrom"] = ScaleFrom(m, scale);
                if (node["lockWhenReferenced"] is JsonObject lockConfig && lockConfig["transitions"] is JsonArray transitions)
                {
                    // 選項代號換成 Id；換不到給 0，轉移永遠不成立前先由套件驗證擋下（V37），這裡不默默拿掉
                    long Option(JsonNode? code) => Str(code) is { } c && Options.TryGetValue($"{m}.{c}", out var id) ? id : 0;
                    lockConfig["transitions"] = new JsonArray(transitions.Select(t =>
                        (JsonNode?)new JsonObject { ["from"] = Option(t?["from"]), ["to"] = Option(t?["to"]) }).ToArray());
                }
            }
            // formula、rollup 只在公式、彙總欄位才是引用（TemplateGraph 的定義）
            if (TemplateGraph.FormulaOf(f) is not null && Str(node["formula"]) is { } formula)
                node["formula"] = Domain.Formulas.FormulaReferences.Replace(formula,
                    code => Domain.Formulas.FormulaReferences.IsParent(code)
                        // 明細公式引用表頭（s3c K-03）：表頭欄位代號換成 Id
                        ? Domain.Formulas.FormulaReferences.ParentPrefix + Fields[TemplateGraph.Qualify(
                            DetailParentsOf(p).GetValueOrDefault(m) ?? DetailParents?.GetValueOrDefault(m),
                            code[Domain.Formulas.FormulaReferences.ParentPrefix.Length..])].ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : Fields[TemplateGraph.Qualify(m, code)].ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (node["defaultValue"] is { } dv && TemplateGraph.IsOptionField(f)) node["defaultValue"] = OptionValue(m, dv);
            if (node["refTarget"] is JsonObject target && Str(target["kind"]) == ReferenceTarget.ModuleKind
                && Str(target["key"]) is { } targetKey)
            {
                // 有 app：另一個應用程式的模組，key 換成它實際的 Module.Key；沒有 app：本套件的模組代號
                if (Str(target["app"]) is { } targetApp)
                {
                    target.Remove("app");
                    if (externalModules is not null && externalModules.TryGetValue($"{targetApp}/{targetKey}", out var externalKey))
                        target["key"] = externalKey;
                }
                else if (Modules.TryGetValue(targetKey, out var targetModule)) target["key"] = targetModule.Key;
            }
            if (TemplateGraph.RollupOf(f) is not null && node["rollup"] is JsonObject rollup && Str(rollup["sourceField"]) is { } source)
            {
                var converted = new JsonObject { ["sourceFieldId"] = Fields[source], ["function"] = rollup["function"]?.DeepClone() };
                if (Str(rollup["aggregateField"]) is { } aggregate) converted["aggregateFieldId"] = Fields[aggregate];
                if (rollup["condition"] is JsonObject condition && TemplateGraph.SplitQualified(source) is { } src)
                    converted["condition"] = Condition(src.Module, condition);
                node["rollup"] = converted;
            }
            if (Str(node["parentDefaultField"]) is { } parent)
            {
                node.Remove("parentDefaultField");
                node["parentDefaultFieldId"] = Fields[parent];
            }
            return node.Deserialize<FieldConfig>(TemplateJson.Options)!;
        }

        /// <summary>目標狀態守衛：field 是限定欄位名、in 是該模組的選項代號，換成 id。解析不了就整個失敗（守衛不能默默放寬），由欄位建立時的驗證回錯。</summary>
        private JsonNode? RefGuard(JsonObject guard)
        {
            var field = Str(guard["field"]);
            // 布林條件（格式 23）：field 是布林欄位，eq 是 true／false；eq 不是布林時給 0，由欄位建立時的驗證回錯
            if (guard.ContainsKey("eq"))
                return field is not null && Fields.TryGetValue(field, out var boolFieldId) && guard["eq"] is JsonValue eq && eq.TryGetValue<bool>(out var eqValue)
                    ? new JsonObject { ["fieldId"] = boolFieldId, ["optionIds"] = new JsonArray(), ["eq"] = eqValue }
                    : new JsonObject { ["fieldId"] = 0, ["optionIds"] = new JsonArray() };
            var split = TemplateGraph.SplitQualified(field);
            var options = new JsonArray();
            foreach (var code in guard["in"] as JsonArray ?? [])
                if (split is not null && Str(code) is { } o && Options.TryGetValue($"{split.Value.Module}.{o}", out var optionId)) options.Add(optionId);
            return field is not null && Fields.TryGetValue(field, out var fieldId)
                ? new JsonObject { ["fieldId"] = fieldId, ["optionIds"] = options }
                : new JsonObject { ["fieldId"] = 0, ["optionIds"] = new JsonArray() };
        }

        /// <summary>
        /// 可手選追溯（s2g2 C-14，套件欄位）：headerGuard 同 refGuard；where 的 via、field 是限定欄位名（field 可以是主檔符號）、in 是選項代號；
        /// pickerFields 是追溯列模組（<paramref name="lineModule"/>，本套件模組代號）的欄位代號。解析不了給 0，由欄位建立時的驗證回錯（不默默放寬）。
        /// </summary>
        private JsonNode LinePick(JsonObject pick, string lineModule)
        {
            long At(JsonNode? symbol) => Str(symbol) is { } s && Fields.TryGetValue(s, out var id) ? id : 0;
            var converted = new JsonObject();
            // 鍵存在但形狀不對（不是物件、選項不是字串或解析不了）給 0，由建欄驗證回錯，不默默拿掉守衛或條件（s2g2 審查 M4）
            if (pick.ContainsKey("headerGuard"))
            {
                if (pick["headerGuard"] is JsonObject guard)
                {
                    var g = RefGuard(guard);
                    var codes = guard["in"] as JsonArray ?? [];
                    if (g is JsonObject go && go["optionIds"] is JsonArray ids && ids.Count != codes.Count) ids.Add(0);
                    converted["headerGuard"] = g;
                }
                else converted["headerGuard"] = new JsonObject { ["fieldId"] = 0, ["optionIds"] = new JsonArray(0) };
            }
            if (pick.ContainsKey("where") && pick["where"] is not JsonObject)
                converted["where"] = new JsonObject { ["viaFieldId"] = null, ["fieldId"] = 0, ["optionIds"] = new JsonArray(0) };
            if (pick["where"] is JsonObject where)
            {
                var field = Str(where["field"]);
                var split = TemplateGraph.SplitQualified(field);
                var options = new JsonArray();
                foreach (var code in where["in"] as JsonArray ?? [])
                    options.Add(split is not null && Str(code) is { } o && Options.TryGetValue($"{split.Value.Module}.{o}", out var optionId) ? optionId : 0);
                var condition = new JsonObject
                {
                    ["viaFieldId"] = where["via"] is null ? null : At(where["via"]), ["fieldId"] = At(where["field"]), ["optionIds"] = options
                };
                // 數字條件（ac2r R-01）：比較對象解析不了給 0、運算子不認得照原樣帶，都由建欄驗證回錯
                if (where.ContainsKey("op") || where.ContainsKey("value") || where.ContainsKey("compareTo"))
                {
                    condition["op"] = Str(where["op"]) ?? "";
                    if (where["value"] is JsonValue number) condition["value"] = number.DeepClone();
                    if (where.ContainsKey("compareTo")) condition["compareFieldId"] = At((where["compareTo"] as JsonObject)?["field"]);
                }
                converted["where"] = condition;
            }
            if (pick["pickerFields"] is JsonArray pickers) converted["pickerFieldIds"] = new JsonArray(pickers.Select(x => (JsonNode?)(Str(x) is { } c && Fields.TryGetValue(TemplateGraph.Qualify(lineModule, c), out var pid) ? pid : 0)).ToArray());
            // s3c K-07：multiple、match（field／eq 是限定欄位名）、defaults（from／to 是限定欄位名）
            if (pick["multiple"] is JsonValue multiple && multiple.TryGetValue<bool>(out var many) && many) converted["multiple"] = true;
            if (pick["remainingOnly"] is JsonValue remaining && remaining.TryGetValue<bool>(out var only) && only) converted["remainingOnly"] = true;
            if (pick["match"] is JsonArray match)
                converted["match"] = new JsonArray(match.Select(m => (JsonNode?)new JsonObject { ["fieldId"] = At(m?["field"]), ["eqFieldId"] = At(m?["eq"]) }).ToArray());
            if (pick["defaults"] is JsonArray defaults)
                converted["defaults"] = new JsonArray(defaults.Select(m => (JsonNode?)new JsonObject { ["from"] = At(m?["from"]), ["to"] = At(m?["to"]) }).ToArray());
            return converted;
        }

        /// <summary>履約欄位（s2e §4.4）：max、min 是同模組欄位代號，換成 id；解析不了給 0，由欄位建立時的驗證回錯（不默默拿掉上下限）。</summary>
        private JsonNode TraceTotal(string m, JsonObject total)
        {
            long? Id(string bound) => total[bound] is JsonObject b && Str(b["field"]) is { } code
                ? Fields.TryGetValue(TemplateGraph.Qualify(m, code), out var id) ? id : 0
                : null;
            return new JsonObject
            {
                ["manual"] = Str(total["manual"]) ?? Domain.ValueObjects.TraceTotalConfig.None,
                ["maxFieldId"] = Id("max"), ["minFieldId"] = Id("min"),
                ["accepts"] = total["accepts"]?.DeepClone() ?? new JsonArray()
            };
        }

        /// <summary>
        /// 帶值鏈（s2f §8.1）：ref 是本模組參照欄位代號或「$parent.表頭參照欄位代號」，field 是限定欄位名（含主檔符號），換成 id；
        /// 解析不了給 0，由欄位建立時的驗證回錯（不默默拿掉一層）。
        /// </summary>
        private JsonNode DefaultChain(string m, JsonArray chain)
        {
            var parent = DetailParentsOf(p).GetValueOrDefault(m) ?? DetailParents?.GetValueOrDefault(m);
            var converted = new JsonArray();
            // s3c K-08：when.field 是本模組欄位代號或 $parent.表頭欄位代號；in 是該欄位的選項代號。解析不了給 0，由欄位建立時的驗證回錯
            JsonNode? When(JsonNode? entry)
            {
                if (entry?["when"] is not JsonObject w) return null;
                var name = Str(w["field"]) ?? "";
                var onParent = name.StartsWith("$parent.", StringComparison.Ordinal);
                var qualified = onParent ? parent is null ? null : TemplateGraph.Qualify(parent, name["$parent.".Length..]) : TemplateGraph.Qualify(m, name);
                var node = new JsonObject { ["fieldId"] = qualified is not null && Fields.TryGetValue(qualified, out var wid) ? wid : 0, ["parent"] = onParent };
                if (w["eq"] is JsonValue eq && eq.TryGetValue<bool>(out var eqValue)) node["eq"] = eqValue;
                if (w["in"] is JsonArray codes)
                {
                    var split = qualified is null ? null : TemplateGraph.SplitQualified(qualified);
                    node["optionIds"] = new JsonArray(codes.Select(c => (JsonNode?)(split is not null && Str(c) is { } o
                        && Options.TryGetValue($"{split.Value.Module}.{o}", out var oid) ? oid : 0)).ToArray());
                }
                return node;
            }
            foreach (var entry in chain)
            {
                var createOnly = entry?["onCreateOnly"]?.GetValue<bool>() ?? false;
                if (entry?["lookup"] is JsonObject table)
                {
                    converted.Add(new JsonObject { ["refFieldId"] = 0, ["parent"] = false, ["fieldId"] = 0, ["lookup"] = Lookup(m, table), ["onCreateOnly"] = createOnly, ["when"] = When(entry) });
                    continue;
                }
                if (entry is JsonObject flaggedLink && flaggedLink.ContainsKey("flagged"))
                {
                    // 目標模組的布林欄位（限定欄位名，含主檔符號）；解析不了給 0，由欄位建立時的驗證回錯
                    converted.Add(new JsonObject
                    {
                        ["refFieldId"] = 0, ["parent"] = false, ["fieldId"] = 0, ["onCreateOnly"] = createOnly,
                        ["flaggedFieldId"] = Str(flaggedLink["flagged"]) is { } name && Fields.TryGetValue(name, out var flaggedId) ? flaggedId : 0,
                        ["when"] = When(entry),
                    });
                    continue;
                }
                var refName = Str(entry?["ref"]) ?? "";
                var isParent = refName.StartsWith("$parent.", StringComparison.Ordinal);
                var refQualified = isParent ? parent is null ? null : TemplateGraph.Qualify(parent, refName["$parent.".Length..]) : TemplateGraph.Qualify(m, refName);
                converted.Add(new JsonObject
                {
                    ["refFieldId"] = refQualified is not null && Fields.TryGetValue(refQualified, out var refId) ? refId : 0,
                    ["parent"] = isParent,
                    ["fieldId"] = Str(entry?["field"]) is { } field && Fields.TryGetValue(field, out var fieldId) ? fieldId : 0,
                    ["asSystem"] = entry?["asSystem"]?.GetValue<bool>() ?? false,
                    ["onCreateOnly"] = createOnly,
                    ["when"] = When(entry),
                });
            }
            return converted;
        }

        /// <summary>
        /// 查表（s2g1 C-01）：查表模組與它的欄位用限定名（本套件模組或「主檔 id/模組」）；eq、onOrBefore、baseline.on、baseline.ref 是本模組欄位代號
        /// 或「$parent.表頭欄位代號」。解析不了給 0，由欄位建立時的驗證回錯（不默默拿掉一個條件）。
        /// </summary>
        private JsonNode Lookup(string m, JsonObject lookup)
        {
            const string parentPrefix = "$parent.";
            var parent = DetailParentsOf(p).GetValueOrDefault(m) ?? DetailParents?.GetValueOrDefault(m);
            long At(string? qualified) => qualified is not null && Fields.TryGetValue(qualified, out var id) ? id : 0;
            bool OnParent(string? name) => name?.StartsWith(parentPrefix, StringComparison.Ordinal) == true;
            long Own(string? name) => name is null ? 0
                : OnParent(name) ? parent is null ? 0 : At(TemplateGraph.Qualify(parent, name[parentPrefix.Length..]))
                : At(TemplateGraph.Qualify(m, name));
            long? Optional(JsonNode? node) => Str(node) is { } name ? At(name) : null;

            var match = new JsonArray();
            foreach (var item in lookup["match"] as JsonArray ?? [])
            {
                var converted = new JsonObject { ["fieldId"] = At(Str(item?["field"])) };
                if (Str(item?["eq"]) is { } eq)
                {
                    if (eq == LookupMatchItem.Self) converted["eqSpecial"] = eq;
                    else { converted["eqFieldId"] = Own(eq); converted["eqParent"] = OnParent(eq); }
                }
                else converted["const"] = LookupConst(Str(item?["field"]), item?["const"]);
                match.Add(converted);
            }
            var result = new JsonObject
            {
                ["moduleId"] = Str(lookup["module"]) is { } module && Modules.TryGetValue(module, out var found) ? found.Id : 0,
                ["match"] = match,
                // value "$id"（格式 37）：取查到那一列本身，存成 0（LookupConfig.SelfValueFieldId）。其他代號解析不了給 -1，不能也落成 0 而被當成 "$id"，
                // 由欄位建立時的驗證回錯（s4p2 修正第三輪）
                ["valueFieldId"] = Str(lookup["value"]) is not { } valueName ? null
                    : valueName == LookupConfig.SelfValue ? LookupConfig.SelfValueFieldId : At(valueName) is var valueId && valueId != 0 ? valueId : -1,
                ["candidateFieldId"] = Optional(lookup["candidates"]),
                ["activeFieldId"] = Optional(lookup["activeField"]),
                ["except"] = lookup["except"]?.GetValue<bool>() ?? false,
                ["asSystem"] = lookup["asSystem"]?.GetValue<bool>() ?? false
            };
            if (lookup["date"] is JsonObject date)
                result["date"] = new JsonObject
                {
                    ["fieldId"] = At(Str(date["field"])), ["onOrBeforeFieldId"] = Own(Str(date["onOrBefore"])), ["parent"] = OnParent(Str(date["onOrBefore"])),
                    ["orToday"] = date["orToday"] is JsonValue today && today.TryGetValue<bool>(out var t) && t
                };
            if (lookup["baseline"] is JsonObject baseline)
            {
                var refName = Str(baseline["ref"]);
                result["baseline"] = new JsonObject
                {
                    ["refFieldId"] = refName is null ? null : (JsonNode)Own(refName),
                    ["fieldId"] = refName is null ? Own(Str(baseline["field"])) : At(Str(baseline["field"])),
                    ["value"] = baseline["value"]?.DeepClone(),
                    ["onFieldId"] = Str(baseline["on"]) is { } on ? (JsonNode)Own(on) : null
                };
            }
            return result;
        }

        /// <summary>
        /// 位數來源（s2g1 C-02）：{ field }（本模組代號或 $parent.表頭代號），或 { via: [本模組參照代號或 $parent.表頭參照代號, 限定欄位名?], field: 限定欄位名 }。
        /// 解析不了給 0，由欄位建立時的驗證回錯。
        /// </summary>
        private JsonNode ScaleFrom(string m, JsonObject scale)
        {
            const string parentPrefix = "$parent.";
            var parent = DetailParentsOf(p).GetValueOrDefault(m) ?? DetailParents?.GetValueOrDefault(m);
            long At(string? qualified) => qualified is not null && Fields.TryGetValue(qualified, out var id) ? id : 0;
            var field = Str(scale["field"]) ?? "";
            var result = new JsonObject { ["reject"] = scale["reject"]?.GetValue<bool>() ?? false, ["parent"] = false };
            if (scale["via"] is JsonArray via)
            {
                var ids = new JsonArray();
                // 第一層 $parent.<表頭參照>（格式 22）：從表頭的參照出發
                var onParent = Str(via.FirstOrDefault())?.StartsWith(parentPrefix, StringComparison.Ordinal) == true;
                result["parent"] = onParent;
                for (var i = 0; i < via.Count; i++)
                    ids.Add(At(i > 0 ? Str(via[i]) : onParent ? parent is null ? null : TemplateGraph.Qualify(parent, Str(via[0])![parentPrefix.Length..])
                        : TemplateGraph.Qualify(m, Str(via[i]))));
                result["via"] = ids;
                result["fieldId"] = At(field);
            }
            else if (field.StartsWith(parentPrefix, StringComparison.Ordinal))
            {
                result["parent"] = true;
                result["fieldId"] = parent is null ? 0 : At(TemplateGraph.Qualify(parent, field[parentPrefix.Length..]));
            }
            else result["fieldId"] = At(TemplateGraph.Qualify(m, field));
            return result;
        }

        /// <summary>上層過濾：兩個限定欄位名換成 id。解析不了就給 0（過濾不能默默拿掉），由欄位建立時的驗證回錯。</summary>
        private JsonNode ParentFilter(JsonObject filter)
        {
            long Id(string key) => Str(filter[key]) is { } name && Fields.TryGetValue(name, out var id) ? id : 0;
            var converted = new JsonObject { ["sourceFieldId"] = Id("sourceField"), ["targetFieldId"] = Id("targetField") };
            if (Str(filter["scope"]) is { } scope) converted["scope"] = scope;
            return converted;
        }

        /// <summary>帶值換算（tx1a §8.5）：multiply、divide 是本模組欄位代號或「$parent.表頭欄位代號」，換成 id；解析不了給 0，由欄位建立時的驗證回錯。</summary>
        private JsonNode ConvertFactors(string m, JsonObject convert)
        {
            const string parentPrefix = "$parent.";
            var parent = DetailParentsOf(p).GetValueOrDefault(m) ?? DetailParents?.GetValueOrDefault(m);
            JsonNode? Factor(string key)
            {
                if (!convert.ContainsKey(key)) return null;
                var name = Str(convert[key]) ?? "";
                var onParent = name.StartsWith(parentPrefix, StringComparison.Ordinal);
                var qualified = onParent ? parent is null ? null : TemplateGraph.Qualify(parent, name[parentPrefix.Length..]) : TemplateGraph.Qualify(m, name);
                return new JsonObject { ["fieldId"] = qualified is not null && Fields.TryGetValue(qualified, out var id) ? id : 0, ["parent"] = onParent };
            }
            return new JsonObject { ["multiply"] = Factor("multiply"), ["divide"] = Factor("divide") };
        }

        /// <summary>帶值：from 是限定欄位名、to 是本模組的欄位代號，換成 id；任一端被排除（沒有 id）的對應整組丟掉，全丟光就不帶值。</summary>
        private JsonNode? Fill(string m, JsonObject fill)
        {
            var map = new JsonArray();
            foreach (var entry in fill["map"] as JsonArray ?? [])
                if (Str(entry?["from"]) is { } from && Str(entry?["to"]) is { } to
                    && Fields.TryGetValue(from, out var fromId) && Fields.TryGetValue(TemplateGraph.Qualify(m, to), out var toId))
                {
                    var converted = new JsonObject { ["from"] = fromId, ["to"] = toId };
                    if (entry?["convert"] is JsonObject convert) converted["convert"] = ConvertFactors(m, convert);
                    map.Add(converted);
                }
            return map.Count == 0 ? null : new JsonObject { ["mode"] = fill["mode"]?.DeepClone(), ["map"] = map };
        }

        public RuleInput Rule(string m, TemplateRule r)
        {
            var targets = r.Targets.Select(t =>
                t.StartsWith("field:") ? $"field:{Fields[TemplateGraph.Qualify(m, t["field:".Length..])]}"
                : t.StartsWith("block:") ? $"block:{Blocks[$"{m}.{t["block:".Length..]}"]}"
                : t).ToList();
            // 沒有條件＝永遠成立，SaveRules 要一個物件：空的 all 群組
            var condition = r.Condition.ValueKind == JsonValueKind.Object
                ? Condition(m, JsonNode.Parse(r.Condition.GetRawText()))
                : new JsonObject { ["all"] = new JsonArray() };
            return new RuleInput(r.Kind, JsonSerializer.SerializeToElement(condition), targets,
                r.Options.Select(o => Options[$"{m}.{o}"]).ToList(), r.Message, r.Active);
        }

        /// <summary>條件裡的欄位、fieldRef 換成 id；下拉欄位的 opt_&lt;代號&gt; 換成 opt_&lt;id&gt;。m 是條件欄位所在的模組。</summary>
        public JsonNode? Condition(string m, JsonNode? node)
        {
            if (node is not JsonObject obj) return node?.DeepClone();
            if (obj.Count == 1 && obj.First() is { Key: "all" or "any", Value: JsonArray children } group)
                return new JsonObject { [group.Key] = new JsonArray(children.Select(c => Condition(m, c)).ToArray()) };

            var leaf = (JsonObject)obj.DeepClone();
            var field = Str(obj["field"]) is { } code ? TemplateGraph.Qualify(m, code) : null;
            if (field is not null) leaf["field"] = Fields[field];
            if (obj["value"] is JsonObject value && Str(value["fieldRef"]) is { } refCode)
                leaf["value"] = new JsonObject { ["fieldRef"] = Fields[TemplateGraph.Qualify(m, refCode)] };
            // 升級時套件片段只帶新模組，彙總條件引用的既有下拉欄位由種子帶來（OptionFields）；文字欄位的 opt_ 開頭字串不是選項，原樣留著
            else if (obj["value"] is { } v && field is not null && OptionFields.Contains(field))
                leaf["value"] = OptionValue(m, v);
            return leaf;
        }

        /// <summary>
        /// 查表比對的常數（s4p2 C-01）：比對欄位是下拉時，選項代號換成 opt_&lt;Id&gt;（同條件的寫法）；換不到原樣留著，由建欄驗證回錯（不默默變成比不到）。
        /// </summary>
        private JsonNode? LookupConst(string? field, JsonNode? value)
        {
            if (value is null || Str(value) is not { } code || TemplateGraph.SplitQualified(field) is not { } split) return value?.DeepClone();
            if (!OptionFields.Contains(field!)) return value.DeepClone();
            return Options.TryGetValue($"{split.Module}.{code}", out var id) ? JsonValue.Create($"opt_{id}") : value.DeepClone();
        }

        private JsonNode? OptionValue(string m, JsonNode node) => node switch
        {
            JsonArray array => new JsonArray(array.Select(e => e is null ? null : OptionValue(m, e)).ToArray()),
            JsonValue when Str(node) is { } s && TemplateGraph.OptionReference().Match(s) is { Success: true } match
                && Options.TryGetValue($"{m}.{match.Groups[1].Value}", out var id) => JsonValue.Create($"opt_{id}"),
            _ => node.DeepClone()
        };

        private static string? Str(JsonNode? node) =>
            node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }
}

/// <summary>範本欄位設定轉成 <see cref="FieldConfig"/> 失敗（值的型別不對）；<see cref="Field"/> 是限定欄位名「模組代號.欄位代號」。</summary>
public sealed class TemplateFieldConfigException(string field, Exception inner)
    : JsonException($"{field}.config: {inner.Message}", inner)
{
    public string Field { get; } = field;
}
