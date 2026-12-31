using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 升級時沒列出、但引用的欄位換了登記的整合：重新接線（#557）。
public partial class IntegrationReconciler
{
    /// <summary>
    /// 一個整合的宣告此刻解析出來的結果：引用別的整合的欄位各是哪一個（<paramref name="Borrowed"/>）、欄位設定、事件。
    /// <paramref name="Readable"/> 為 false 代表整合登記損壞（只有 Borrowed 有值，不能改接）。
    /// </summary>
    public sealed record Wiring(
        bool Readable, Dictionary<string, long?> Borrowed, Dictionary<string, FieldConfig> Fields, Dictionary<string, EventInput> Events, IReadOnlySet<long> LiveGroups);

    /// <summary>引用別的整合欄位的整合，與套用升級之前的接線；只記代號，回滾清掉 change tracker 後要重新讀。</summary>
    public sealed record Borrower(long OwnerId, string Code, IReadOnlyList<string> Symbols, Wiring Before);

    /// <summary><paramref name="symbols"/> 是引用的欄位符號（<see cref="IntegrationOrder.BorrowedFields"/>）。夥伴讀不到時回 null。</summary>
    public async Task<Wiring?> WiringAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, IReadOnlyList<string> symbols, List<App> appList, CancellationToken ct,
        long? assumedFieldId = null)
    {
        var (world, _) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, Permissions, ct);
        if (world is null) return null;
        var items = IntegrationItems.TryParse(row.ItemsJson);
        var own = $"{owner.Key}/";
        if (assumedFieldId is { } assumed)
            foreach (var s in symbols) world.FieldIds[s.StartsWith(own, StringComparison.Ordinal) ? s[own.Length..] : s] = assumed;
        var borrowed = symbols.ToDictionary(s => s,
            s => world.FieldIds.TryGetValue(s.StartsWith(own, StringComparison.Ordinal) ? s[own.Length..] : s, out var id) ? id : (long?)null);
        var wiring = new Wiring(items is not null, borrowed, [], [], world.LiveGroups);
        if (items is null) return wiring;
        foreach (var f in decl.Fields)
            if (items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is { } mine)
            {
                world.FieldIds[$"{f.Module}.{f.Code}"] = mine.FieldId;
                world.FieldTypes[$"{f.Module}.{f.Code}"] = f.Type;
            }
        foreach (var f in decl.Fields)
            if (ConfigOf(f, world) is { } config) wiring.Fields[$"{f.Module}.{f.Code}"] = config;
        foreach (var e in decl.Events)
            if (AppEffectsCodec.ToInput(e, world.Lookups([])).Input is { } declared && (await FitFromStatesAsync(declared, e.Code, ct)).Input is { } input)
                wiring.Events[e.Code] = input;
        return wiring;
    }

    /// <summary>整合的一個欄位（FieldId）或事件（EventKey）；Label 是整合名稱加欄位或事件名稱。</summary>
    public sealed record WiredItem(long? FieldId, string? EventKey, string Label);

    /// <summary>
    /// 引用的欄位換成另一個時，這個整合有哪些欄位與事件會改接（#575 預覽用，唯讀）：把符號換成一個不存在的 Id 再解析一次，
    /// 判斷同 <see cref="ApplyWiringAsync"/>——客戶改過、會保留現值的不列。登記損壞或夥伴讀不到時沒有。
    /// </summary>
    public async Task<List<WiredItem>> ReadersAsync(App owner, AppIntegration row, AppIntegrationDecl decl, string symbol, List<App> appList, CancellationToken ct)
    {
        if (IntegrationItems.TryParse(row.ItemsJson) is not { } items
            || await WiringAsync(owner, row, decl, [symbol], appList, ct) is not { Readable: true } was
            || await WiringAsync(owner, row, decl, [symbol], appList, ct, assumedFieldId: long.MaxValue) is not { } now) return [];
        string Label(I18nText name) => $"{decl.Name.Resolve(requestLocale.Current)} · {name.Resolve(requestLocale.Current)}";
        var found = new List<WiredItem>();
        foreach (var f in items.Fields)
            if (was.Fields.TryGetValue($"{f.Module}.{f.Code}", out var before) && now.Fields.TryGetValue($"{f.Module}.{f.Code}", out var after)
                && await modules.GetByFieldIdAsync(f.FieldId, ct) is { } holder
                && (await modules.GetByIdAsync(holder.Id, includeChildren: true, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Id == f.FieldId) is { } field
                && Moved(field.Config, before, after).Config is not null)
                found.Add(new WiredItem(field.Id, null, Label(field.LabelI18n)));
        foreach (var code in items.Events)
            if (was.Events.TryGetValue(code, out var before) && now.Events.TryGetValue(code, out var after) && Serialize(before.Definition) != Serialize(after.Definition)
                && await events.GetByKeyAsync(code, ct) is { } existing && !EventConflicts(existing, before, existing.SourceModuleId, items))
                found.Add(new WiredItem(null, code, Label(existing.NameI18n)));
        return found;
    }

    /// <summary>
    /// 套用升級後，引用的欄位換了（或沒了）的整合跟著接過去再調和（#557）；都沒換就什麼都不做。回給使用者看的警告。
    /// 欄位設定與事件在這裡改接；履約來源由調和重新解析；轉換不改接，由調和判定。
    /// 改接失敗不讓升級失敗：回滾到改接之前（不留寫一半的設定與重算值），這個整合標 Blocked 並停用。
    /// 沒接完的（失敗、新的來源還沒安裝、擁有者關閉中）記進登記，之後由 <see cref="ResumeRewireAsync"/> 接完（#574）。
    /// </summary>
    public async Task<List<string>> FollowAsync(Borrower borrower, CancellationToken ct)
    {
        var appList = await apps.ListAsync(ct);
        var owner = appList.First(a => a.Id == borrower.OwnerId);
        var row = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == borrower.OwnerId && r.Code == borrower.Code);
        if (IntegrationDeclarations.TryFind(owner, borrower.Code).Decl is not { } decl) return [];
        var (ownerKey, name) = (owner.Key, decl.Name.Resolve(requestLocale.Current));
        var after = await WiringAsync(owner, row, decl, borrower.Symbols, appList, ct);
        var pending = IntegrationItems.TryParse(row.ItemsJson)?.Rewire;
        if (pending is null && after is not null && borrower.Before.Borrowed.All(x => after.Borrowed[x.Key] == x.Value)) return [];
        // 登記損壞：不知道哪些欄位是它的，不改接也不調和（調和同樣讀不出來），只告訴管理員
        if (after is { Readable: false } || !borrower.Before.Readable) return [messages.Get(requestLocale.Current, MessageText.IntegrationRewireUnreadable, name)];

        // 上一次還沒接完的，現在的設定仍是更早的樣子，以那一份為準
        var before = pending is null ? borrower.Before : borrower.Before with { Fields = Over(borrower.Before.Fields, pending.Fields), Events = Over(borrower.Before.Events, pending.Events) };
        // 擁有者關閉中：它的模組不能改，只記下來，重新開啟時接
        if (owner.Status != AppStatus.Open)
        {
            await NoteRewireAsync(borrower.OwnerId, borrower.Code, new PendingRewire(before.Fields, before.Events), ct);
            return [];
        }
        var warnings = new List<string>();
        if (after is null) await NoteRewireAsync(borrower.OwnerId, borrower.Code, new PendingRewire(before.Fields, before.Events), ct);
        else
        {
            await uow.CommitAsync(ct);
            var savepoint = await savepoints.CreateAsync(ct);
            string? failure;
            try
            {
                failure = await ApplyWiringAsync(row, decl, name, before, after, warnings, ct);
            }
            // 自動轉移失敗照調和的做法往外傳，整筆回滾（見 EnsureInSavepointAsync）
            catch (Exception ex) when (ex is not OperationCanceledException and not WorkflowService.Auto.AutoTransitionFailedException)
            {
                failure = $"error: {ex.Message}";
            }
            if (failure is null)
            {
                await savepoint.ReleaseAsync(ct);
                await NoteRewireAsync(borrower.OwnerId, borrower.Code, Unresolved(before, after), ct);
            }
            else
            {
                await savepoint.RollbackAsync(ct);
                await NoteRewireAsync(borrower.OwnerId, borrower.Code, new PendingRewire(before.Fields, before.Events), ct);
                await BlockAsync(borrower.OwnerId, decl, failure, ct);
                warnings = [messages.Get(requestLocale.Current, MessageText.IntegrationRewireFailed, name, failure)];
            }
        }
        warnings.AddRange(await ReconcileAsync(ct, (ownerKey, borrower.Code)));
        return warnings;
    }

    /// <summary>
    /// 調和安裝或恢復之前，先把上次沒接完的接過去（#574）；在調和的 savepoint 內，失敗就整個回滾、登記留著下次再接。回 null 代表接好了，否則是原因。
    /// 還解析不到的不在這裡判斷：接著的安裝檢查本來就會擋下並說明是哪一個。
    /// </summary>
    private async Task<string?> ResumeRewireAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, PendingRewire pending, List<App> appList, List<string> warnings, CancellationToken ct)
    {
        if (await WiringAsync(owner, row, decl, [], appList, ct) is not { Readable: true } after) return null;
        return await ApplyWiringAsync(row, decl, decl.Name.Resolve(requestLocale.Current), after with { Fields = pending.Fields, Events = pending.Events }, after, warnings, ct);
    }

    /// <summary>
    /// 恢復成 Held（夥伴不在、來源寫入被擋）之前先接完（#574）：這條路不經過安裝檢查，還解析不到的也要在這裡擋下。接好就清掉登記；回失敗原因代表維持受阻。
    /// </summary>
    private async Task<string?> RewireWhileHeldAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, PendingRewire pending, List<App> appList, List<string> warnings, CancellationToken ct)
    {
        if (await WiringAsync(owner, row, decl, [], appList, ct) is not { Readable: true } after) return "unbound: 夥伴的欄位對照讀不到";
        var before = after with { Fields = pending.Fields, Events = pending.Events };
        if (Unresolved(before, after) is { } rest) return $"unbound: {string.Join("、", rest.Fields.Keys.Concat(rest.Events.Keys))} 引用的欄位解析不到";
        if (await ApplyWiringAsync(row, decl, decl.Name.Resolve(requestLocale.Current), before, after, warnings, ct) is { } failure) return failure;
        await NoteRewireAsync(owner.Id, decl.Code, null, ct);
        return null;
    }

    /// <summary>
    /// 有待改接紀錄之前（#574）就改接失敗的資料：設定和宣告只差在引用的欄位 id，而宣告那邊是別的整合的欄位，看起來是沒接到。
    /// 分不出是不是客戶自己指過去的，所以不覆寫、不擋，只說是哪個欄位要檢查（#598）。事件不用看：定義不同時調和本來就擋下。
    /// </summary>
    private async Task WarnStaleReadersAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, List<string> warnings, CancellationToken ct)
    {
        var rows = await apps.ListIntegrationsAsync(ct);
        var owners = rows.Select(r => appList.First(a => a.Id == r.AppId)).ToList();
        var mine = rows.ToList().FindIndex(r => r.AppId == row.AppId && r.Code == row.Code);
        var symbols = IntegrationOrder.BorrowedFields(rows.Select((r, i) => new IntegrationOrder.Node(owners[i].Key, IntegrationDeclarations.TryFind(owners[i], r.Code).Decl)).ToList())[mine]
            .Select(b => b.Symbol).ToList();
        if (symbols.Count == 0 || IntegrationItems.TryParse(row.ItemsJson) is not { } items || await WiringAsync(owner, row, decl, symbols, appList, ct) is not { Readable: true } now) return;
        var sources = now.Borrowed.Values.OfType<long>().Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        foreach (var f in items.Fields)
            if (now.Fields.TryGetValue($"{f.Module}.{f.Code}", out var declared) && await modules.GetByFieldIdAsync(f.FieldId, ct) is { } holder
                && (await modules.GetByIdAsync(holder.Id, includeChildren: true, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Id == f.FieldId) is { } field
                && ReadsAnotherSource(field.Config, declared, sources))
                warnings.Add(messages.Get(requestLocale.Current, MessageText.IntegrationReadsOldSource, decl.Name.Resolve(requestLocale.Current), field.LabelI18n.Resolve(requestLocale.Current)));
    }

    /// <summary>某個頂層屬性和宣告除了數字以外都一樣，而不同的數字在宣告那邊全是 <paramref name="sources"/>（引用的欄位 id）。</summary>
    private static bool ReadsAnotherSource(FieldConfig current, FieldConfig declared, IReadOnlySet<string> sources)
    {
        var (have, want) = (JsonSerializer.SerializeToNode(current)!.AsObject(), JsonSerializer.SerializeToNode(declared)!.AsObject());
        return want.Any(p =>
        {
            var (a, b) = (have[p.Key]?.ToJsonString() ?? "", p.Value?.ToJsonString() ?? "");
            if (a == b || Digits().Replace(a, "#") != Digits().Replace(b, "#")) return false;
            return Digits().Matches(a).Zip(Digits().Matches(b)).Where(x => x.First.Value != x.Second.Value).All(x => sources.Contains(x.Second.Value));
        });
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+")]
    private static partial System.Text.RegularExpressions.Regex Digits();

    private static Dictionary<string, T> Over<T>(Dictionary<string, T> now, Dictionary<string, T> older)
    {
        var merged = new Dictionary<string, T>(now);
        foreach (var (key, value) in older) merged[key] = value;
        return merged;
    }

    /// <summary>換過之後還解析不到的（新的來源還沒安裝）；都接好了回 null。</summary>
    private static PendingRewire? Unresolved(Wiring before, Wiring after)
    {
        var rest = new PendingRewire(before.Fields.Where(x => !after.Fields.ContainsKey(x.Key)).ToDictionary(), before.Events.Where(x => !after.Events.ContainsKey(x.Key)).ToDictionary());
        return rest.Fields.Count + rest.Events.Count == 0 ? null : rest;
    }

    private async Task NoteRewireAsync(long ownerId, string code, PendingRewire? pending, CancellationToken ct)
    {
        var row = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == ownerId && r.Code == code);
        if (IntegrationItems.TryParse(row.ItemsJson) is not { } items) return;   // 讀不出來的登記不覆寫（#578）
        if (items.Rewire is null && pending is null) return;
        row.ItemsJson = (items with { Rewire = pending }).ToJson();
        await uow.CommitAsync(ct);
    }

    /// <summary>
    /// 宣告沒變，只改解析結果不同的部分：欄位只換不同、而且客戶沒改過的那幾個設定屬性，標籤與其他設定保留現值；
    /// 事件只有客戶沒改過（和套用前的解析一致）才改，名稱、開關、政策與通知對象保留現值。回 null 代表成功，否則是失敗原因。
    /// </summary>
    private async Task<string?> ApplyWiringAsync(
        AppIntegration row, AppIntegrationDecl decl, string integration, Wiring before, Wiring after, List<string> warnings, CancellationToken ct)
    {
        if (IntegrationItems.TryParse(row.ItemsJson) is not { } items) return MessageText.Get(null, MessageText.IntegrationItemsUnreadable);
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            if (!before.Fields.TryGetValue(name, out var was) || !after.Fields.TryGetValue(name, out var now) || Serialize(was) == Serialize(now)) continue;
            if (items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is not { } item
                || await modules.GetByFieldIdAsync(item.FieldId, ct) is not { } holder
                || (await modules.GetByIdAsync(holder.Id, includeChildren: true, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(x => x.Id == item.FieldId)
                    is not { } field) continue;
            var (config, kept) = Moved(field.Config, was, now);
            if (kept) warnings.Add(messages.Get(requestLocale.Current, MessageText.IntegrationRewireKept, integration, field.LabelI18n.Resolve(requestLocale.Current)));
            if (config is null) continue;
            var updated = await sender.Send(
                new FieldService.Commands.UpdateField.UpdateFieldRequest(field.Id, field.Type, field.LabelI18n, config, field.BlockId), ct);
            if (!updated.IsSuccess) return $"欄位 {name}：{Describe(updated)}";
        }
        foreach (var code in items.Events)
        {
            if (!before.Events.TryGetValue(code, out var was) || !after.Events.TryGetValue(code, out var now)
                || Serialize(was.Definition) == Serialize(now.Definition)) continue;
            if (await events.GetByKeyAsync(code, ct) is not { } existing
                || EventConflicts(existing, was, existing.SourceModuleId, items)) continue;
            var input = KeepNotifyGroups(KeepPolicies(now, existing), existing, after.LiveGroups);
            var updated = await sender.Send(
                new UpdateEventRequest(code, input with { Name = existing.NameI18n, Active = existing.Active }, FromPackage: true), ct);
            if (!updated.IsSuccess) return $"事件 {code}：{Describe(updated)}";
        }
        return null;
    }

    /// <summary>
    /// 只把解析結果有變的頂層屬性（公式、彙總、帶值鏈…）換到現值上。現值和套用前的宣告不同就是客戶改過，保留現值並回 Kept，由管理員自己檢查；
    /// 沒有東西要換時 Config 是 null（不送更新，不觸發重算）。
    /// </summary>
    private static (FieldConfig? Config, bool Kept) Moved(FieldConfig current, FieldConfig before, FieldConfig after)
    {
        static JsonObject Node(FieldConfig c) => JsonSerializer.SerializeToNode(c)!.AsObject();
        var (result, was, now) = (Node(current), Node(before), Node(after));
        var (moved, kept) = (false, false);
        foreach (var key in was.Select(p => p.Key).Union(now.Select(p => p.Key)).ToList())
        {
            if (JsonNode.DeepEquals(was[key], now[key]) || JsonNode.DeepEquals(result[key], now[key])) continue;
            if (!JsonNode.DeepEquals(result[key], was[key])) { kept = true; continue; }
            result[key] = now[key]?.DeepClone();
            moved = true;
        }
        return (moved ? result.Deserialize<FieldConfig>() : null, kept);
    }
}
