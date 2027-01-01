using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Conversions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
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
    TraceService.FulfillsOffset fulfills, ConversionGrouper grouper, Common.Visibility.IRecordGate gate)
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
        if (conversion is not { Active: true }) return ServiceResult.NotFound(NotFound);
        // 整合轉換另要整合此刻在運作（TD-02），否則和不存在相同；整合讀不出來的說明帶積木包名稱與整合代號，授權都過了才回（#578）
        var rejected = await integrationGate.RejectAsync(conversion, ct);
        if (rejected is { IsConflict: false }) return rejected;
        // 看不到這筆、或它不屬於這個轉換的來源模組，一律和不存在相同（#15），不能拿轉換代碼探測 id 屬於哪個模組
        if (await RecordReadGate.ReadForWriteAsync(request.SourceId, records, modules, guard, ct) is not { } seen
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
        var stateAllows = SourceStateAllows(def, source, sourceValues);

        // 先確認使用者有目標模組的新增權限，免得白白搶鎖；排在來源狀態之前，記錄頁的原因同一個順序（vg1 設計 §7.6）
        var addAccess = await guard.AuthorizeAsync(target, PermissionAction.Add, ct);
        if (addAccess.Permissions is not { } addPerms) return addAccess.Denied!;
        if (rejected is not null) return rejected;

        if (!stateAllows && SourceStateVisible(source, perms))
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, SourceStateMessage);
        if (def.Lines is not null && request.Lines is not { Count: > 0 }) return ServiceResult.Invalid("lines", NeedLines);
        // 看不到來源狀態的人（vg1 設計 §7.6）：和狀態無關的原因都回完，才回不提狀態的通用句
        if (!stateAllows) return ServiceResult.Conflict(MessageRef.Of(MessageText.ConversionUnavailable));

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

        if (def.Lines is null)
        {
            if ((await ledger.ActiveTargetsOfAsync(conversion, target, record.Id, ct)).Count > 0) return ServiceResult.Conflict(AlreadyConverted);
            var single = await CreateTargetAsync(conversion, target, addPerms, record.Id, headerValues, systemKeys, headerCopied, null, ct);
            if (single.Failure is not null) return single.Failure;
            var one = single.Response!;
            return ServiceResult.Created(one with { Created = [new ConvertedTargetResult(one.Id, one.ModuleKey, one.Title, [], 0, one.Notices)] });
        }

        var built = await BuildLinesAsync(conversion, source, target, record, request.Lines!, ct, addPerms);
        if (built.Failure is not null) return built.Failure;
        var lines = built.Lines!;
        // 分組拆單（K-01）：依分組值第一次出現的順序每組建一張；沒有分組就是全部一組（一張）
        IReadOnlyList<ConversionGroup<BuiltLine>> groups = built.Group is null
            ? [new ConversionGroup<BuiltLine>("", lines)]
            : ConversionGrouping.Group(lines, l => l.Group!.Key!);
        if (groups.Count > ConversionGrouping.MaxTargets)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]>
            {
                ["lines"] = [MessageRef.Of(MessageText.ConversionGroupLimit, groups.Count, ConversionGrouping.MaxTargets)]
            });

        var results = new List<ConvertedTargetResult>();
        ConvertedRecordResponse? first = null;
        foreach (var group in groups)
        {
            var values = new Dictionary<string, JsonElement?>(headerValues);
            var keys = new HashSet<string>(systemKeys);
            var fixedValues = new Dictionary<string, JsonElement?>();
            // 分組值寫進目標表頭，算系統填入：放在使用者覆寫之後，轉換視窗不能改它（同追溯欄位）；不經參照守衛留白，守衛不符時由新增驗證擋下
            if (built.Group is { Row: false } access)
                for (var i = 0; i < access.Parts.Count; i++)
                {
                    var key = $"f_{access.Parts[i].Key.To}";
                    values[key] = group.Rows[0].Group!.Values[i];
                    fixedValues[key] = group.Rows[0].Group!.Values[i];
                    keys.Add(key);
                }
            // 表頭彙總（D-04）：同組各列取最小或最大；使用者在轉換視窗填了就照使用者的
            foreach (var a in def.Lines.HeaderFromLines ?? [])
            {
                var key = $"f_{a.To}";
                if (overrides.ContainsKey(key) || !targetFields.TryGetValue(a.To, out var to) || !addPerms.CanWrite(to)) continue;
                var fromKey = built.LineFields[a.From].Key;
                if (ConversionGrouping.Aggregate(a.Fn, group.Rows.Select(r => r.Values.GetValueOrDefault(fromKey))) is not { } picked) continue;
                values[key] = picked;
                keys.Add(key);
            }
            var made = await CreateTargetAsync(conversion, target, addPerms, record.Id, values, keys, headerCopied.Except(fixedValues.Keys).ToHashSet(),
                (def.Lines.TargetModuleKey, group.Rows.Select(r => r.Row).ToList(), fixedValues), ct);
            // 明細錯誤的列次是組內的，換回原本送出的列次
            if (made.Failure is not null) return made.Failure.WithErrorKeys(k => SentLineKey(k, def.Lines.TargetModuleKey, group.Rows));
            first ??= made.Response;
            results.Add(new ConvertedTargetResult(made.Response!.Id, made.Response.ModuleKey, made.Response.Title,
                built.Group is { Row: false } shown ? GroupLabels(shown, made.Response) : [], group.Rows.Count, made.Response.Notices));
        }
        return ServiceResult.Created(first! with { Created = results });
    }

    /// <summary><c>details.{目標明細}[組內列次]…</c> 換成原本送出的列次；其他鍵（表頭、整體錯誤）與後面的子表部分不變。</summary>
    private static string SentLineKey(string key, string module, IReadOnlyList<BuiltLine> rows)
    {
        var prefix = $"details.{module}[";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return key;
        var end = key.IndexOf(']', prefix.Length);
        return $"{prefix}{rows[int.Parse(key[prefix.Length..end], CultureInfo.InvariantCulture)].SentIndex}{key[end..]}";
    }

    /// <summary>來源目前的狀態在可轉換的狀態裡（沒有限制時一律可以）。</summary>
    internal static bool SourceStateAllows(ConversionDefinition def, Module source, IReadOnlyDictionary<string, JsonElement?> values) =>
        def.SourceStates.Count == 0 || source.Workflow?.StateOf(values) is { } state && def.SourceStates.Contains(state);

    /// <summary>讀者看得到來源的狀態欄位；來源沒有流程時沒有狀態可以透露。</summary>
    internal static bool SourceStateVisible(Module source, EffectivePermissions read) =>
        source.Workflow is not { } wf
        || source.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } status && read.CanSee(status);

    /// <summary>每張目標的分組值給讀者看的文字：取建立回應裡目標表頭欄位的值（已依讀者權限遮蔽），參照用回應帶的標題。</summary>
    private static IReadOnlyList<string> GroupLabels(ConversionGrouper.Access access, DynamicRecordResponse created) =>
        access.Parts.Select(p => $"f_{p.Key.To}").Select(key =>
            created.References.TryGetValue(key, out var r) ? r.Title ?? ""
            : created.Values.GetValueOrDefault(key) is { ValueKind: not JsonValueKind.Null } v ? (v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText())
            : "").ToList();

    /// <summary>
    /// 建一張目標：參照守衛與上層過濾（留白並提示）、新增、讀回驗證。失敗時回 Failure，整筆交易由管線回滾（K-01：任一張失敗全部不留）。
    /// </summary>
    private async Task<(ServiceResult? Failure, ConvertedRecordResponse? Response)> CreateTargetAsync(
        Conversion conversion, Module target, EffectivePermissions addPerms, long sourceId,
        Dictionary<string, JsonElement?> headerValues, HashSet<string> systemKeys, HashSet<string> headerCopied,
        (string Module, List<DetailRowInput> Rows, Dictionary<string, JsonElement?> Fixed)? lineInput, CancellationToken ct)
    {
        var def = conversion.Definition;
        var details = lineInput is { } li ? new Dictionary<string, List<DetailRowInput>> { [li.Module] = li.Rows } : null;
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
        // 留白的原因看不到時，欄位錯誤用「不存在或無權選取」，和直接送看不到的目標同一句
        if (!created.IsCreated)
            return (created.WithExplanations(notices.Select(n => n.Message.Key == MessageText.ConvertReferenceDropped
                ? (n.Key, MessageRef.Of(FieldErrors.RefNotFound)) : n)), null);
        var response = (DynamicRecordResponse)created.Data!;
        return await VerifyStoredAsync(conversion, target, sourceId, response, details, lineInput?.Fixed, ct)
            ? (null, new ConvertedRecordResponse(response, parentFilter.Texts(notices)))
            : (ServiceResult.Conflict(StoredMismatch), null);
    }

    /// <summary>
    /// 最後一道防線：目標表頭與每一列實際存下的追溯值、數量必須等於系統給的值（已轉量完全由它們算出來）。
    /// 讀資料庫的值，不讀回應——回應會依使用者的欄位權限遮蔽。回 false 時整筆交易回滾。
    /// </summary>
    private async Task<bool> VerifyStoredAsync(
        Conversion conversion, Module target, long sourceId, DynamicRecordResponse created,
        Dictionary<string, List<DetailRowInput>>? details, IReadOnlyDictionary<string, JsonElement?>? fixedValues, CancellationToken ct)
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
        // 分組值（K-01）：存下的值要等於這組的分組值，被帶值或其他寫入改掉就取消
        foreach (var (key, groupValue) in fixedValues ?? new Dictionary<string, JsonElement?>())
            if (ConversionGrouping.ValueKey(headerValues.GetValueOrDefault(key)) != ConversionGrouping.ValueKey(groupValue)) return false;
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

    /// <summary>一列轉換結果：請求裡的第幾列、目標明細輸入、來源列的值（表頭彙總用）與分組值（沒有分組時 null）。</summary>
    private sealed record BuiltLine(int SentIndex, DetailRowInput Row, long LineId, IReadOnlyDictionary<string, JsonElement?> Values, LineGroupValue? Group);

    private sealed record BuiltLines(
        ServiceResult? Failure, List<BuiltLine>? Lines = null, ConversionGrouper.Access? Group = null, IReadOnlyDictionary<long, Field>? LineFieldsById = null)
    {
        public IReadOnlyDictionary<long, Field> LineFields => LineFieldsById!;
    }

    private async Task<BuiltLines> BuildLinesAsync(
        Conversion conversion, Module source, Module target, Record sourceRecord, List<ConvertLineInput> requested, CancellationToken ct,
        EffectivePermissions targetPerms)
    {
        var lines = conversion.Definition.Lines!;
        var sourceLineModule = await modules.GetByKeyAsync(lines.SourceModuleKey, includeChildren: true, ct);
        var targetLineModule = await modules.GetByKeyAsync(lines.TargetModuleKey, includeChildren: true, ct);
        if (!sourceLineModule.IsWritable() || !targetLineModule.IsWritable())
            return new BuiltLines(ServiceResult.NotFound(RecordMapper.ModuleNotFound));
        var lineAccess = await guard.AuthorizeDetailAsync(source, sourceLineModule, PermissionAction.Read, ct);
        if (lineAccess.Permissions is not { } linePerms) return new BuiltLines(lineAccess.Denied);
        var targetLineAccess = await guard.AuthorizeDetailAsync(target, targetLineModule, PermissionAction.Add, ct);
        if (targetLineAccess.Permissions is not { } targetLinePerms) return new BuiltLines(targetLineAccess.Denied);
        var targetLineFields = targetLineModule.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);

        var parentField = ModuleRelations.DetailFieldOf(sourceLineModule)!;
        var fields = sourceLineModule.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        var qtyField = fields[lines.Quantity.From];
        if (!linePerms.CanSee(qtyField)) return new BuiltLines(ServiceResult.Forbidden());
        // 明細容許比例欄位看不到（vg1 V2）：可以轉，照真實上限檢查；超過時固定用同一句，不看比例是不是 0
        var toleranceVisible = TolerancePercent.VisibleTo(qtyField, sourceLineModule, linePerms);
        // 分組欄位讀者看不到（含經參照讀的欄位、參照目標沒有讀取權）：同數量欄位看不到，403（K-01）
        ConversionGrouper.Access? groupAccess = null;
        if (lines.GroupBy is { Count: > 0 })
        {
            if (await grouper.AccessAsync(lines, sourceLineModule, linePerms, ct) is not { } access)
                return new BuiltLines(ServiceResult.Forbidden(MessageRef.Of(MessageText.ConversionGroupHidden)));
            groupAccess = access;
            // 分組值寫進目標表頭的欄位：使用者自己寫不進去的不能靠轉換寫（權限照舊，同複製）
            var targetHeaderFields = target.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            if (access.Parts.Any(p => !targetHeaderFields.TryGetValue(p.Key.To!.Value, out var to) || !targetPerms.CanWrite(to) && !targetPerms.Frozen.ContainsKey(to.Id)))
                return new BuiltLines(ServiceResult.Forbidden());
        }
        // 表頭取自明細（D-04）的來源欄位讀者看不到：不能用彙總把看不到的值寫進目標，整筆 403（同分組欄位看不到），建任何一張之前就擋
        if ((lines.HeaderFromLines ?? []).Any(a => !fields.TryGetValue(a.From, out var from) || !linePerms.CanSee(from)))
            return new BuiltLines(ServiceResult.Forbidden(MessageRef.Of(MessageText.ConversionAggregateHidden)));
        // 明細條件依賴的欄位看不到（#525）：符不符合會透露隱藏值，同分組欄位看不到，建任何一張之前就 403
        if (await filter.ReaderAccessAsync(lines, sourceLineModule, linePerms, ct) is not { } whereView)
            return new BuiltLines(ServiceResult.Forbidden(MessageRef.Of(MessageText.ConversionWhereHidden)));

        var subCopy = await SubLineCopyAsync(lines.SubLines, sourceLineModule, targetLineModule, ct);
        // fulfills（s2e §4.5）：佔量多算履約欄位的基準量與其他來源
        var (converted, broken) = await ConversionRemaining.ConvertedAsync(
            ledger, fulfills, conversion, target, targetLineModule, sourceRecord.Id, requested.Select(x => x.SourceLineId).ToList(), ct);
        if (broken is not null) return new BuiltLines(await TraceService.TraceTotalMessages.DependencyBrokenAsync(broken, gate, ct));
        var takenInRequest = new Dictionary<long, decimal>();
        var errors = new Dictionary<string, MessageRef[]>();
        var rows = new List<BuiltLine>();
        var blank = new List<(int Index, string LineNo)>();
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
            // 明細條件（D-09、D-10；s3c K-11 anyOf、onEmpty）：不符合（含判斷不到且沒設 onEmpty: match）的列不能轉；
            // via 指向的記錄不在讀者資料範圍時不論符不符合一律 403（#525，同分組值經參照讀到看不到的記錄）
            var matched = await filter.ReaderMatchesAsync(lines, sourceLineModule, whereView, values!, ct);
            if (matched is null) return new BuiltLines(ServiceResult.Forbidden(MessageRef.Of(MessageText.ConversionWhereHidden)));
            if (matched is false)
            {
                errors[$"lines[{i}].sourceLineId"] = [MessageRef.Literal(ConversionMessages.LineNotMatched)];
                continue;
            }
            // 可轉量 ＝ 上限（含允許超轉）− 已轉 − 本次已取（超轉容許設計 D-02）
            var percent = TolerancePercent.Of(qtyField, values!, lines.TolerancePercent);
            var available = ConversionRemaining.Limit(qtyField, values!, lines)
                            - converted.GetValueOrDefault(lineId) - takenInRequest.GetValueOrDefault(lineId);
            if (quantity <= 0 || quantity > available)
            {
                errors[$"lines[{i}].quantity"] = [!toleranceVisible || percent > 0 ? ConversionMessages.OverLimit : MessageRef.Literal(OverRemaining)];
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
            LineGroupValue? group = null;
            if (groupAccess is not null)
            {
                group = await grouper.ValueAsync(groupAccess, lineId, values!, ct);
                // 經參照讀到的記錄讀者看不到：不從看不到的記錄搬值（fail closed，同分組欄位看不到）
                if (group.Hidden) return new BuiltLines(ServiceResult.Forbidden(MessageRef.Of(MessageText.ConversionGroupHidden)));
                if (group.Key is null) blank.Add((i, RecordAutoNumbers.LineNoOf(sourceLineModule, linePerms, lineId, values!)));
            }
            rows.Add(new BuiltLine(i, new DetailRowInput(null, rowValues, null, false, keys, Details: subCopy is null ? null : await subCopy(lineId)), lineId, values!, group));
        }
        // 分組值空白（K-01，fail closed）：整筆擋下，列出每一列
        if (groupAccess is not null)
        {
            var names = grouper.FieldNames(groupAccess);
            foreach (var (index, lineNo) in blank)
                errors.TryAdd($"lines[{index}].sourceLineId", [MessageRef.Of(MessageText.ConversionGroupEmpty, lineNo, names)]);
        }
        return errors.Count > 0 ? new BuiltLines(ServiceResult.Invalid(errors)) : new BuiltLines(null, rows, groupAccess, fields);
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
