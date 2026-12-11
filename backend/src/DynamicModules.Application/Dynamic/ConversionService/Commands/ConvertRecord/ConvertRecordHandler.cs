using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;

/// <summary>
/// 單據轉換。併發安全（設計文件 §4.4）：先把來源表頭記錄的 RowVersion 換新值並立刻寫入（帶舊值的條件更新），
/// 取得這張來源的互斥權之後才算剩餘量、建立目標單據。兩個人同時轉同一張，後到的更新會失敗（409），不會超轉。
/// 目標單據本身走既有的新增流程（CreateRecordHandler），權限、驗證、自動編號、彙總、帶值、狀態機一律照舊。
/// </summary>
public class ConvertRecordHandler(
    IConversionRepository conversions, IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard,
    IUnitOfWork uow, ConversionLedger ledger, ConversionValidator validator, ConversionGuardFilter guardFilter, ConversionParentFilter parentFilter,
    IRequestHandler<CreateRecordRequest, ServiceResult> create, ConversionLineFilter filter, IntegrationConversionGate integrationGate,
    TraceService.FulfillsOffset fulfills)
    : IRequestHandler<ConvertRecordRequest, ServiceResult>
{
    public const string NotFound = "轉換定義不存在或已停用";
    public const string SourceStateMessage = "來源單據目前的狀態不能轉換";
    public const string AlreadyConverted = "這張單據已經轉換過了";
    public const string NeedLines = "至少要選一列明細來轉換";
    public const string LineNotOfSource = "這一列不屬於這張來源單據";
    public const string OverRemaining = "轉換數量超過剩餘量";
    public const string DefinitionInvalid = "轉換定義已失效，請聯絡管理者檢查設定";
    public const string StoredMismatch = "目標單據存下的追溯值、固定值或數量與轉換不一致，已取消轉換";

    public async Task<ServiceResult> Handle(ConvertRecordRequest request, CancellationToken ct)
    {
        var conversion = await conversions.GetByKeyAsync(request.ConversionKey, ct);
        // 整合轉換另要整合此刻在運作（TD-02），否則和不存在相同
        if (conversion is not { Active: true } || !await integrationGate.IsUsableAsync(conversion, ct)) return ServiceResult.NotFound(NotFound);
        // 看不到這筆、或它不屬於這個轉換的來源模組，一律和不存在相同（#15），不能拿轉換代碼探測 id 屬於哪個模組
        if (await RecordReadGate.ReadAsync(request.SourceId, records, modules, guard, ct) is not { } seen
            || seen.Record.ModuleId != conversion.SourceModuleId) return RecordReadGate.NotFound();
        var (record, source, perms) = seen;
        var target = await modules.GetByIdAsync(conversion.TargetModuleId, includeChildren: true, ct);
        if (!target.IsReadable()) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        // Closed（應用程式關閉）的來源或目標都不能轉：轉換會寫目標，也會動來源記錄的版本號，兩邊都違反「資料唯讀」
        if (await ModuleGate.RejectUnwritableAsync(source, guard, ct) is { } sourceRejected) return sourceRejected;
        if (await ModuleGate.RejectUnwritableAsync(target, guard, ct) is { } targetRejected) return targetRejected;

        if (request.RowVersion is not null && request.RowVersion != record.RowVersion) return ServiceResult.Stale();

        var def = conversion.Definition;
        var sourceValues = RecordValueProcessor.Parse(record.ValuesJson);
        if (def.SourceStates.Count > 0 && (source.Workflow?.StateOf(sourceValues) is not { } state || !def.SourceStates.Contains(state)))
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, SourceStateMessage);
        if (def.Lines is not null && request.Lines is not { Count: > 0 }) return ServiceResult.Invalid("lines", NeedLines);

        // 先確認使用者有目標模組的新增權限，免得白白搶鎖
        var addAccess = await guard.AuthorizeAsync(target, PermissionAction.Add, ct);
        if (addAccess.Permissions is not { } addPerms) return addAccess.Denied!;

        // 取互斥權之前重驗定義：設計器存檔後追溯欄位可能被停用、或被帶值設定佔用，那樣轉出去的單據會丟掉追溯值、已轉量算不到而反覆超轉
        if (!await validator.IsDefinitionValidAsync(source, target, def, ct)) return ServiceResult.Conflict(DefinitionInvalid);

        // 取得互斥權：條件更新來源記錄的 RowVersion；之後的剩餘量檢查與建立都在這把鎖之下
        record.RowVersion = Guid.NewGuid().ToString();
        try
        {
            await uow.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ServiceResult.Stale();
        }

        var sourceFields = source.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var overrides = request.Values ?? [];
        var targetFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var (headerValues, systemKeys) = CopyValues(def.Header.Copy, sourceFields, perms, targetFields, addPerms, sourceValues, overrides);
        var headerCopied = systemKeys.ToHashSet();   // 來自 copy、轉換視窗沒有送的欄位
        var traceKey = $"f_{def.Header.SourceFieldId}";
        headerCopied.Remove(traceKey);
        headerValues[traceKey] = JsonSerializer.SerializeToElement(record.Id);
        systemKeys.Add(traceKey);
        // 固定值放在使用者覆寫之後：設計者指定的值，轉換對話框不能蓋掉（同追溯欄位）
        foreach (var v in def.Header.Set ?? [])
        {
            var key = $"f_{v.FieldId}";
            headerValues[key] = JsonSerializer.SerializeToElement(OptionValue(v.OptionId));
            systemKeys.Add(key);
            headerCopied.Remove(key);
        }

        Dictionary<string, List<DetailRowInput>>? details = null;
        if (def.Lines is null)
        {
            if ((await ledger.ActiveTargetsOfAsync(conversion, target, record.Id, ct)).Count > 0) return ServiceResult.Conflict(AlreadyConverted);
        }
        else
        {
            var built = await BuildLinesAsync(conversion, source, target, record, request.Lines!, ct);
            if (built.Failure is not null) return built.Failure;
            details = new Dictionary<string, List<DetailRowInput>> { [def.Lines.TargetModuleKey] = built.Rows! };
        }

        // 複製來的參照值守衛不符（#178）、或下層不屬於本單上層（pb2 D-15）：留白建立並提示。
        // 守衛的要先做完（表頭與明細）：它清掉的上層讓下層由上層過濾跟著處理
        var rowCopied = def.Lines?.Copy.Where(m => m.To != def.Lines.Quantity.To && m.To != def.Lines.SourceLineFieldId)
            .Select(m => $"f_{m.To}").ToHashSet();
        var notices = await guardFilter.BlankHeaderAsync(target, addPerms, headerValues, headerCopied, ct);
        if (def.Lines is { } guarded)
            notices.AddRange(await guardFilter.BlankRowsAsync(target, guarded.TargetModuleKey, details![guarded.TargetModuleKey], rowCopied!, ct));
        notices.AddRange(await parentFilter.BlankHeaderAsync(target, addPerms, headerValues, headerCopied, systemKeys, ct));
        if (def.Lines is { } lineDef)
            notices.AddRange(await parentFilter.BlankRowsAsync(target, addPerms, headerValues, systemKeys, lineDef.TargetModuleKey,
                details![lineDef.TargetModuleKey], rowCopied!, ct));

        var created = await create.Handle(new CreateRecordRequest(target.Key, headerValues, null, details, systemKeys), ct);
        if (!created.IsCreated) return created.WithExplanations(notices);
        var response = (DynamicRecordResponse)created.Data!;
        return await VerifyStoredAsync(conversion, target, record.Id, response, details, ct)
            ? ServiceResult.Created(new ConvertedRecordResponse(response, parentFilter.Texts(notices)))
            : ServiceResult.Conflict(StoredMismatch);
    }

    /// <summary>
    /// 最後一道防線：目標表頭與每一列實際存下的追溯值、數量必須等於系統給的值（已轉量完全由它們算出來）。
    /// 讀資料庫的值，不讀回應——回應會依使用者的欄位權限遮蔽。回 false 時整筆交易回滾。
    /// </summary>
    private async Task<bool> VerifyStoredAsync(
        Conversion conversion, Module target, long sourceId, DynamicRecordResponse created,
        Dictionary<string, List<DetailRowInput>>? details, CancellationToken ct)
    {
        await uow.CommitAsync(ct);
        var def = conversion.Definition;
        var header = await records.GetAsync(created.Id, ct);
        if (header is null) return false;
        var headerValues = RecordValueProcessor.Parse(header.ValuesJson);
        if (ConversionLedger.NumberOf(headerValues, $"f_{def.Header.SourceFieldId}") != sourceId) return false;
        foreach (var v in def.Header.Set ?? [])
            if (!headerValues.TryGetValue($"f_{v.FieldId}", out var fixedValue) || fixedValue is not { ValueKind: JsonValueKind.String } option
                || option.GetString() != OptionValue(v.OptionId)) return false;
        if (def.Lines is not { } lines) return true;

        var targetLine = await modules.GetByKeyAsync(lines.TargetModuleKey, includeChildren: true, ct);
        var stored = (await records.ListByRefAsync(ModuleRelations.DetailFieldOf(targetLine!)!.Id, header.Id.ToString(), ct))
            .Select(r => RecordValueProcessor.Parse(r.ValuesJson)).ToList();
        var (fromKey, qtyKey) = ($"f_{lines.SourceLineFieldId}", $"f_{lines.Quantity.To}");
        var expected = details![lines.TargetModuleKey]
            .Select(r => (ConversionLedger.NumberOf(r.Values!, fromKey), ConversionLedger.NumberOf(r.Values!, qtyKey))).OrderBy(x => x.Item1).ThenBy(x => x.Item2).ToList();
        var actual = stored.Select(v => (ConversionLedger.NumberOf(v, fromKey), ConversionLedger.NumberOf(v, qtyKey))).OrderBy(x => x.Item1).ThenBy(x => x.Item2).ToList();
        return expected.SequenceEqual(actual);
    }

    private async Task<(ServiceResult? Failure, List<DetailRowInput>? Rows)> BuildLinesAsync(
        Conversion conversion, Module source, Module target, Record sourceRecord, List<ConvertLineInput> requested, CancellationToken ct)
    {
        var lines = conversion.Definition.Lines!;
        var sourceLineModule = await modules.GetByKeyAsync(lines.SourceModuleKey, includeChildren: true, ct);
        var targetLineModule = await modules.GetByKeyAsync(lines.TargetModuleKey, includeChildren: true, ct);
        if (!sourceLineModule.IsWritable() || !targetLineModule.IsWritable())
            return (ServiceResult.NotFound(RecordMapper.ModuleNotFound), null);
        var lineAccess = await guard.AuthorizeDetailAsync(source, sourceLineModule, PermissionAction.Read, ct);
        if (lineAccess.Permissions is not { } linePerms) return (lineAccess.Denied, null);
        var targetLineAccess = await guard.AuthorizeDetailAsync(target, targetLineModule, PermissionAction.Add, ct);
        if (targetLineAccess.Permissions is not { } targetLinePerms) return (targetLineAccess.Denied, null);
        var targetLineFields = targetLineModule.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);

        var parentField = ModuleRelations.DetailFieldOf(sourceLineModule)!;
        var fields = sourceLineModule.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var qtyField = fields[lines.Quantity.From];
        if (!linePerms.CanSee(qtyField)) return (ServiceResult.Forbidden(), null);

        var subCopy = await SubLineCopyAsync(lines.SubLines, sourceLineModule, targetLineModule, ct);
        var converted = await ledger.ConvertedAsync(conversion, target, targetLineModule, sourceRecord.Id, ct);
        // fulfills（s2e §4.5）：佔量多算履約欄位的基準量與其他來源
        var (offsets, broken) = await fulfills.CurrentAsync(conversion, requested.Select(x => x.SourceLineId).ToList(), ct);
        if (broken is not null) return (TraceService.TraceTotalMessages.DependencyBroken(broken), null);
        foreach (var (id, qty) in offsets ?? []) converted[id] = converted.GetValueOrDefault(id) + qty;
        var takenInRequest = new Dictionary<long, decimal>();
        var errors = new Dictionary<string, MessageRef[]>();
        var rows = new List<DetailRowInput>();
        for (var i = 0; i < requested.Count; i++)
        {
            var (lineId, quantity) = (requested[i].SourceLineId, requested[i].Quantity);
            var line = await records.GetAsync(lineId, ct);
            var values = line is null ? null : RecordValueProcessor.Parse(line.ValuesJson);
            if (line is null || line.ModuleId != sourceLineModule.Id
                || ConversionLedger.NumberOf(values!, parentField.Key) != sourceRecord.Id)
            {
                errors[$"lines[{i}].sourceLineId"] = [MessageRef.Literal(LineNotOfSource)];
                continue;
            }
            // 明細條件（D-09、D-10；s3c K-11 anyOf、onEmpty）：不符合（含判斷不到且沒設 onEmpty: match）的列不能轉
            if (!await filter.LineMatchesAsync(lines, sourceLineModule, values!, ct))
            {
                errors[$"lines[{i}].sourceLineId"] = [MessageRef.Literal(ConversionMessages.LineNotMatched)];
                continue;
            }
            // 可轉量 ＝ 上限（含允許超轉）− 已轉 − 本次已取（超轉容許設計 D-02）
            var percent = TolerancePercent.Of(qtyField, values!, lines.TolerancePercent);
            var available = ConversionTolerance.Limit(ConversionLedger.NumberOf(values!, qtyField.Key) ?? 0, percent)
                            - converted.GetValueOrDefault(lineId) - takenInRequest.GetValueOrDefault(lineId);
            if (quantity <= 0 || quantity > available)
            {
                errors[$"lines[{i}].quantity"] = [percent > 0 ? ConversionMessages.OverLimit : MessageRef.Literal(OverRemaining)];
                continue;
            }
            takenInRequest[lineId] = takenInRequest.GetValueOrDefault(lineId) + quantity;

            var (rowValues, keys) = CopyValues(lines.Copy, fields, linePerms, targetLineFields, targetLinePerms, values!, new Dictionary<string, JsonElement?>());
            var qtyKey = $"f_{lines.Quantity.To}";
            var traceKey = $"f_{lines.SourceLineFieldId}";
            rowValues[qtyKey] = JsonSerializer.SerializeToElement(quantity);
            rowValues[traceKey] = JsonSerializer.SerializeToElement(lineId);
            keys.Add(qtyKey);
            keys.Add(traceKey);
            rows.Add(new DetailRowInput(null, rowValues, null, false, keys, Details: subCopy is null ? null : await subCopy(lineId)));
        }
        return errors.Count > 0 ? (ServiceResult.Invalid(errors), null) : (null, rows);
    }

    /// <summary>
    /// 子表複製（s2g5 C-05，D-109）：來源子表依表頭讀權限（AuthorizeDetailAsync 往上找根表頭）、目標子表依新增權限；
    /// 讀不到來源子表（模組未啟用、沒有讀取權、對應的來源欄位有任一看不到）、寫不進目標子表或其追溯欄位時整個不複製（回 null），轉換照常建明細列；
    /// 目標寫不進的欄位照 <see cref="CopyValues"/> 略過。
    /// </summary>
    private async Task<Func<long, Task<Dictionary<string, List<DetailRowInput>>?>>?> SubLineCopyAsync(
        ConversionSubLines? sub, Module sourceLine, Module targetLine, CancellationToken ct)
    {
        if (sub is null) return null;
        var sourceSub = await modules.GetByKeyAsync(sub.SourceModuleKey, includeChildren: true, ct);
        var targetSub = await modules.GetByKeyAsync(sub.TargetModuleKey, includeChildren: true, ct);
        if (sourceSub is null || targetSub is null || !sourceSub.IsWritable() || !targetSub.IsWritable()) return null;
        if ((await guard.AuthorizeDetailAsync(sourceLine, sourceSub, PermissionAction.Read, ct)).Permissions is not { } readPerms) return null;
        if ((await guard.AuthorizeDetailAsync(targetLine, targetSub, PermissionAction.Add, ct)).Permissions is not { } addPerms) return null;
        var sourceFields = sourceSub.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        // 對應的來源欄位有任一看不到：整個不複製（不建只有追溯、缺數量的子表列）
        if (sub.Copy.Select(m => m.From).Concat(sub.Quantity is { } sq ? [sq.From] : []).Any(id => !sourceFields.TryGetValue(id, out var f) || !readPerms.CanSee(f))) return null;
        var targetFields = targetSub.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        // 追溯欄位也照操作者的寫入權限（fix2 N3，D-129）：寫不進去就整個不複製，不建缺追溯的子表列、也不繞過欄位權限
        if (sub.SourceFieldId is { } traceId && (!targetFields.TryGetValue(traceId, out var traceField) || !addPerms.CanWrite(traceField))) return null;
        // 數量對應（fix2 N9，D-134）：目的數量欄位寫不進去同樣整個不複製
        if (sub.Quantity is { } qm && (!targetFields.TryGetValue(qm.To, out var qtyField) || !addPerms.CanWrite(qtyField))) return null;
        var cancelled = sub.Quantity is null ? null : await CancelledHeaderAsync(targetLine, ct);
        var targetSubParent = ModuleRelations.DetailFieldOf(targetSub)!;
        var parentField = ModuleRelations.DetailFieldOf(sourceSub)!;
        return async lineId =>
        {
            var rows = new List<DetailRowInput>();
            foreach (var row in (await records.ListByRefAsync(parentField.Id, lineId.ToString(CultureInfo.InvariantCulture), ct)).OrderBy(r => r.Id))
            {
                var (values, keys) = CopyValues(sub.Copy, sourceFields, readPerms, targetFields, addPerms, RecordValueProcessor.Parse(row.ValuesJson),
                    new Dictionary<string, JsonElement?>());
                if (sub.SourceFieldId is { } trace)
                {
                    values[$"f_{trace}"] = JsonSerializer.SerializeToElement(row.Id);
                    keys.Add($"f_{trace}");
                    if (sub.Quantity is { } q)
                    {
                        // 預填「來源量 − 已轉量」；扣完的列不帶
                        var remaining = (ConversionLedger.NumberOf(RecordValueProcessor.Parse(row.ValuesJson), $"f_{q.From}") ?? 0)
                                        - await ConvertedSubAsync(trace, q.To, row.Id, targetSubParent, cancelled!, ct);
                        if (remaining <= 0) continue;
                        values[$"f_{q.To}"] = JsonSerializer.SerializeToElement(remaining);
                        keys.Add($"f_{q.To}");
                    }
                }
                rows.Add(new DetailRowInput(null, values, null, false, keys));
            }
            return rows.Count == 0 ? null : new Dictionary<string, List<DetailRowInput>> { [sub.TargetModuleKey] = rows };
        };
    }

    /// <summary>
    /// 已轉量（fix2 N9）：目標子表經追溯欄位指向這一列的列，數量合計；列、所屬明細或表頭已刪、或表頭在取消類狀態的不算
    /// （同子表檢查排除已取消的表頭，D-110）。以系統身分讀，只用來決定預填量。
    /// </summary>
    private async Task<decimal> ConvertedSubAsync(long traceId, long qtyId, long sourceRowId, Field lineField, CancelledHeader cancelled, CancellationToken ct)
    {
        var total = 0m;
        foreach (var t in await records.ListByRefAsync(traceId, sourceRowId.ToString(CultureInfo.InvariantCulture), ct))
        {
            var values = RecordValueProcessor.Parse(t.ValuesJson);
            if (ParentIdOf(values, lineField) is not { } lineId || await records.GetAsync(lineId, ct) is not { DeleteFlag: false } line) continue;
            if (cancelled.HeaderField is { } hf)
            {
                if (ParentIdOf(RecordValueProcessor.Parse(line.ValuesJson), hf) is not { } headerId || await records.GetAsync(headerId, ct) is not { DeleteFlag: false } header) continue;
                if (cancelled.StatusKey is { } sk && RecordValueProcessor.Parse(header.ValuesJson).GetValueOrDefault(sk) is { ValueKind: JsonValueKind.String } st
                    && cancelled.Values.Contains(st.GetString()!)) continue;
            }
            total += ConversionLedger.NumberOf(values, $"f_{qtyId}") ?? 0;
        }
        return total;
    }

    private static long? ParentIdOf(IReadOnlyDictionary<string, JsonElement?> values, Field parentField) =>
        values.GetValueOrDefault(parentField.Key) is { ValueKind: JsonValueKind.Number or JsonValueKind.String } v
        && long.TryParse(Domain.FieldTypes.Handlers.ReferenceHandler.KeyOf(v), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>目標明細 → 表頭的路徑，與表頭取消類狀態的選項值。表頭沒有流程或沒有取消類狀態時 StatusKey 為 null（只排除已刪）。</summary>
    private sealed record CancelledHeader(Field? HeaderField, string? StatusKey, IReadOnlySet<string> Values);

    private async Task<CancelledHeader> CancelledHeaderAsync(Module targetLine, CancellationToken ct)
    {
        var headerField = ModuleRelations.DetailFieldOf(targetLine);
        var header = ModuleRelations.ParentKeyOf(targetLine) is { } hk ? await modules.GetByKeyAsync(hk, includeChildren: true, ct) : null;
        string? statusKey = null;
        var values = new HashSet<string>();
        if (header?.Workflow is { } wf && header.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } status)
        {
            values.UnionWith(wf.States.Where(s => s.Cancelled).Select(s => $"opt_{s.OptionId}"));
            if (values.Count > 0) statusKey = status.Key;
        }
        return new CancelledHeader(headerField, statusKey, values);
    }

    /// <summary>
    /// 依對應複製來源值（看不到的來源欄位不複製、使用者對目標寫不進去的目的欄位也不複製、沒有值的略過），再套上使用者給的覆寫值。
    /// 系統填入只略過「欄位設定為唯讀」這一層，權限層照舊：使用者不能寫（看不到或唯讀權限）的目的欄位不複製，
    /// 否則可先改來源、再轉換，把值寫進自己無權寫入的欄位。只有「沒被覆寫」的複製欄位才算系統填入；被覆寫的欄位照使用者自己的寫入權限處理。
    /// </summary>
    internal static (Dictionary<string, JsonElement?> Values, HashSet<string> SystemKeys) CopyValues(
        List<DynamicModules.Domain.ValueObjects.FillMapping> copy, IReadOnlyDictionary<long, Field> sourceFields, EffectivePermissions perms,
        IReadOnlyDictionary<long, Field> targetFields, EffectivePermissions targetPerms,
        IReadOnlyDictionary<string, JsonElement?> sourceValues, IReadOnlyDictionary<string, JsonElement?> overrides)
    {
        var values = new Dictionary<string, JsonElement?>();
        var system = new HashSet<string>();
        foreach (var m in copy)
        {
            if (!sourceFields.TryGetValue(m.From, out var from) || !perms.CanSee(from)) continue;
            // 凍結的貢獻欄位（共用主檔設計 §7）不當成一般唯讀而略過：照樣帶進去，由寫入管線讓整個轉換失敗
            if (!targetFields.TryGetValue(m.To, out var to) || (!targetPerms.CanWrite(to) && !targetPerms.Frozen.ContainsKey(to.Id))) continue;
            if (!sourceValues.TryGetValue(from.Key, out var v) || v is not { ValueKind: not JsonValueKind.Null }) continue;
            values[$"f_{m.To}"] = v;
            system.Add($"f_{m.To}");
        }
        foreach (var (key, value) in overrides)
        {
            values[key] = value;
            system.Remove(key);
        }
        return (values, system);
    }

    private static string OptionValue(long optionId) => $"opt_{optionId}";
}
