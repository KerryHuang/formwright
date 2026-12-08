using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.Design;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.McpService.WriteLoop;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// mcp3b 逐項設計寫入工具經正式 <c>/mcp</c>（mcp3 設計 §7、§13 AC-07～AC-19）：外殼與子紀錄、merge patch、版本比對、
/// 影響既有資料、AI 看不到的欄位、簽核守衛、冪等、迴圈、設計寫入上限、檢視與報表、沒有權限類工具、積木包「你改過」。
/// 筆數比 AC 原文少（AC 寫 200 筆、30 筆沒填；這裡用 3 筆、2 筆沒填），判斷邏輯相同。人名、模組與值全是虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpDesignWriteToolsApiTests : IAsyncLifetime
{
    private static readonly string AllScopes =
        McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead, McpScopes.DesignWrite]);

    private TestApp _app = null!;
    private readonly ConcurrentLoopWrites _concurrent = new();
    private HttpClient _admin = null!;
    private McpClient _ai = null!;
    private long _tokenId;

    public async Task InitializeAsync()
    {
        _app = NewApp(services: s =>
        {
            s.AddSingleton(_concurrent);
            s.AddTransient<IPipelineBehavior<McpDesignChangeRequest, ServiceResult>, ConcurrentLoopWrites.Behavior>();
        });
        EnableMcp(_app);
        SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, "true");
        _admin = _app.AsUser();
        var (raw, id) = IssueToken(_app, "admin", AllScopes);
        _tokenId = id;
        _ai = await ConnectAsync(_app, raw);
    }

    public async Task DisposeAsync()
    {
        await _ai.DisposeAsync();
        _app.Dispose();
    }

    private static string NewIdem() => "k-" + Guid.NewGuid().ToString("N");

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    /// <summary>寫入工具都要帶 idempotencyKey；沒給就補一個新的。</summary>
    private async Task<JsonElement> Call(string tool, object args, McpClient? client = null)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!;
        dict.TryAdd("idempotencyKey", NewIdem());
        return (await (client ?? _ai).CallToolAsync(tool, dict)).StructuredContent!.Value;
    }

    private static string? Code(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null;

    private static string Message(JsonElement r) => r.GetProperty("error").GetProperty("message").GetString()!;

    private static JsonElement Ok(JsonElement r)
    {
        Code(r).Should().BeNull(r.GetRawText());
        return r.GetProperty("data");
    }

    private async Task<int> VersionOf(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("version").GetInt32();

    private async Task<JsonElement> FieldOf(string key, long fieldId) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("blocks").EnumerateArray()
        .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("id").GetInt64() == fieldId);

    private async Task<int> FieldCount(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("blocks").EnumerateArray()
        .Sum(b => b.GetProperty("fields").GetArrayLength());

    private async Task<long> BlockOf(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();

    private async Task NewRecord(string key, Dictionary<string, object?> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private void Db(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private void GrantDesigner(string userId, bool add = false, bool edit = false) => Db(db => db.Set<UserProgramPrivilege>().Add(
        new UserProgramPrivilege { UserId = userId, ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = add, CanEdit = edit }));

    private void RevokeDesigner(string userId) =>
        Db(db => db.Set<UserProgramPrivilege>().RemoveRange(db.Set<UserProgramPrivilege>().Where(p => p.UserId == userId && p.ProgramCode == SystemProgramCodes.Designer)));

    private static Dictionary<string, object?> CountReport(string key) => new()
    {
        ["version"] = 1, ["mainModuleKey"] = key, ["child"] = null, ["columns"] = Array.Empty<object>(), ["groups"] = Array.Empty<object>(),
        ["measures"] = new object[] { new { id = "n", kind = "countMain", field = (object?)null, condition = (object?)null } },
        ["filters"] = Array.Empty<object>(), ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
    };

    private void ExcludeFromAi(params long[] ids) =>
        Db(db => { foreach (var f in db.Set<Field>().Where(f => ids.Contains(f.Id))) f.ExcludeFromAi = true; });

    private List<AuditLogEntry> Audits(string action) =>
        Query(_app, db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToList());

    /// <summary>啟用中、有 3 筆記錄的模組：標題、文字欄位「交期」（其中 2 筆沒填）。</summary>
    private async Task<(string Key, string Title, long Due)> ActiveModuleWithRecords()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var due = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await NewRecord(key, new() { [title] = "訂單甲", [due.Key] = "2026-12-31" });
        await NewRecord(key, new() { [title] = "訂單乙" });
        await NewRecord(key, new() { [title] = "訂單丙" });
        return (key, title, due.Id);
    }

    // ───────── AC-07 加欄位 ─────────

    /// <summary>AC-07：對啟用中、有記錄的模組 add_field；設計器看得到新欄位；稽核 mcp.addField 與 field.add 各一列、同一個 request id、來源管道 MCP。</summary>
    [Fact]
    public async Task AddField_ActiveModuleWithRecords_VisibleInDesigner_AuditedWithChildRow()
    {
        var (key, _, _) = await ActiveModuleWithRecords();

        var data = Ok(await Call("add_field", new { moduleKey = key, blockId = await BlockOf(key), type = "text", label = "備註（AI）" }));
        var id = data.GetProperty("id").GetInt64();

        (await FieldOf(key, id)).GetProperty("label").GetProperty("zh-TW").GetString().Should().Be("備註（AI）");
        var outer = Audits("mcp.addField").Should().ContainSingle().Subject;
        var child = Audits("field.add").Where(a => a.Channel == AuditChannel.Mcp).Should().ContainSingle().Subject;
        (outer.Result, outer.Channel, outer.TargetKind, outer.TargetId).Should().Be((AuditResult.Success, AuditChannel.Mcp, "field", id.ToString()));
        child.RequestId.Should().Be(outer.RequestId);
    }

    // ───────── AC-08 merge patch ─────────

    /// <summary>AC-08：update_field 只送 changes.label，其餘設定（必填、預設值）不變；頂層多送的 type 是未宣告參數、被忽略。</summary>
    [Fact]
    public async Task UpdateField_LabelOnly_KeepsConfig_TopLevelTypeIgnored()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text", new { required = true, defaultValue = "預設", maxLength = 30 });

        Ok(await Call("update_field", new
        {
            fieldId = f.Id, moduleVersion = await VersionOf(key), type = "integer", changes = new { label = "新標籤" },
        }));

        var field = await FieldOf(key, f.Id);
        field.GetProperty("type").GetString().Should().Be("text");
        field.GetProperty("label").GetProperty("zh-TW").GetString().Should().Be("新標籤");
        var config = field.GetProperty("config");
        (config.GetProperty("required").GetBoolean(), config.GetProperty("defaultValue").GetString(), config.GetProperty("maxLength").GetInt32())
            .Should().Be((true, "預設", 30));
    }

    /// <summary>
    /// merge patch 合併後的設定有未知鍵：invalid、鍵 changes.config、不寫入（不靜默略過；要和現值合併後才知道，所以由外殼判斷）；
    /// changes 裡未列出的鍵是參數錯誤 invalid_arguments。
    /// </summary>
    [Fact]
    public async Task UpdateField_UnknownConfigKeyOrChange_Rejected()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        var version = await VersionOf(key);

        var bad = await Call("update_field", new { fieldId = f.Id, moduleVersion = version, changes = new { config = new { noSuchKey = 1 } } });
        Code(bad).Should().Be(McpErrorCodes.Invalid, bad.GetRawText());
        bad.GetProperty("error").GetProperty("fields").TryGetProperty("changes.config", out _).Should().BeTrue();
        var extra = await Call("update_field", new { fieldId = f.Id, moduleVersion = version, changes = new { excludeFromAi = true } });
        Code(extra).Should().Be(McpErrorCodes.InvalidArguments, extra.GetRawText());

        (await VersionOf(key)).Should().Be(version);
    }

    // ───────── AC-09 版本 ─────────

    /// <summary>AC-09：讀到 version 後畫面改了同模組另一個欄位，AI 用舊 moduleVersion 呼叫 save_rules 回 stale，規則不變。</summary>
    [Fact]
    public async Task SaveRules_StaleVersion_Rejected_RulesUnchanged()
    {
        var key = await CreateModule(_admin);
        var a = await AddField(_admin, key, "text");
        var b = await AddField(_admin, key, "text");
        var described = Ok(await Call("describe_module_design", new { moduleKey = key }));
        var version = described.GetProperty("module").GetProperty("version").GetInt32();

        (await _admin.PutAsJsonAsync($"{Base}/fields/{b.Id}", new { type = "text", label = Zh("畫面改的"), config = new { }, blockId = b.BlockId })).EnsureSuccessStatusCode();
        (await VersionOf(key)).Should().BeGreaterThan(version, "前提：畫面的修改讓版本前進");

        var stale = await Call("save_rules", new
        {
            moduleKey = key, moduleVersion = version,
            rules = new[] { new { kind = "required", condition = new { all = Array.Empty<object>() }, targets = new[] { $"field:{a.Id}" }, active = true } },
        });

        Code(stale).Should().Be(McpErrorCodes.Stale, stale.GetRawText());
        Message(stale).Should().Be("模組設計剛被修改過，請用 describe_module_design 重新讀取後再改");
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}/rules"))).GetArrayLength().Should().Be(0);
    }

    // ───────── AC-10 改必填 ─────────

    /// <summary>AC-10：有記錄沒填時 update_field 設必填回 conflict、affectsExistingData、requiredMissing、count；欄位不變。草稿空模組同一修改成功。</summary>
    [Fact]
    public async Task UpdateField_RequiredWithMissingValues_AffectsExistingData_EmptyDraftSucceeds()
    {
        var (key, _, due) = await ActiveModuleWithRecords();

        var r = await Call("update_field", new { fieldId = due, moduleVersion = await VersionOf(key), changes = new { config = new { required = true } } });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        var fields = r.GetProperty("error").GetProperty("fields");
        (fields.GetProperty("code").GetString(), fields.GetProperty("kind").GetString(), fields.GetProperty("count").GetString())
            .Should().Be(("affectsExistingData", "requiredMissing", "2"));
        Message(r).Should().Contain("2 筆").And.Contain("先建成非必填欄位");
        (await FieldOf(key, due)).GetProperty("config").GetProperty("required").GetBoolean().Should().BeFalse();

        var draft = await CreateModule(_admin);
        var empty = await AddField(_admin, draft, "text");
        Ok(await Call("update_field", new { fieldId = empty.Id, moduleVersion = await VersionOf(draft), changes = new { config = new { required = true } } }));
        (await FieldOf(draft, empty.Id)).GetProperty("config").GetProperty("required").GetBoolean().Should().BeTrue();
    }

    /// <summary>新增必填欄位到有記錄的模組也算 requiredMissing（從嚴：新欄位在既有記錄都是空的）。</summary>
    [Fact]
    public async Task AddField_RequiredOnModuleWithRecords_AffectsExistingData()
    {
        var (key, _, _) = await ActiveModuleWithRecords();
        var before = await FieldCount(key);

        var r = await Call("add_field", new { moduleKey = key, blockId = await BlockOf(key), type = "text", label = "必填（AI）", config = new { required = true } });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        r.GetProperty("error").GetProperty("fields").GetProperty("kind").GetString().Should().Be("requiredMissing");
        (await FieldCount(key)).Should().Be(before);
    }

    // ───────── AC-11 改公式 ─────────

    /// <summary>AC-11：有記錄的模組改既有公式回 recalculatesValues；空模組成功。</summary>
    [Fact]
    public async Task UpdateField_FormulaWithRecords_RecalculatesValues_EmptySucceeds()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var qty = await AddField(_admin, key, "decimal", new { scale = 0 });
        var total = await AddField(_admin, key, "formula", new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0 });

        Ok(await Call("update_field", new
        {
            fieldId = total.Id, moduleVersion = await VersionOf(key), changes = new { config = new { formula = $"{{{qty.Id}}} * 3" } },
        }));

        await Activate(_admin, key);
        await NewRecord(key, new() { [title] = "訂單", [qty.Key] = 5 });
        var r = await Call("update_field", new
        {
            fieldId = total.Id, moduleVersion = await VersionOf(key), changes = new { config = new { formula = $"{{{qty.Id}}} * 4" } },
        });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        r.GetProperty("error").GetProperty("fields").GetProperty("kind").GetString().Should().Be("recalculatesValues");
        (await FieldOf(key, total.Id)).GetProperty("config").GetProperty("formula").GetString().Should().Be($"{{{qty.Id}}} * 3");
    }

    /// <summary>AC-11 明細：明細的公式被表頭彙總加總，表頭有記錄（明細沒有）時改明細公式同樣被擋。</summary>
    [Fact]
    public async Task UpdateField_DetailFormula_HeaderHasRecords_RecalculatesValues()
    {
        var main = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        var parentRef = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = main }, relation = "detail" });
        var qty = await AddField(_admin, line, "decimal", new { scale = 0 });
        var amount = await AddField(_admin, line, "formula", new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0 });
        await AddField(_admin, main, "rollup", new { rollup = new { sourceFieldId = parentRef.Id, function = "sum", aggregateFieldId = amount.Id } });
        await Activate(_admin, main);
        await NewRecord(main, new() { [await TitleKey(_admin, main)] = "表頭" });

        var r = await Call("update_field", new
        {
            fieldId = amount.Id, moduleVersion = await VersionOf(line), changes = new { config = new { formula = $"{{{qty.Id}}} * 3" } },
        });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        var fields = r.GetProperty("error").GetProperty("fields");
        (fields.GetProperty("kind").GetString(), fields.GetProperty("count").GetString()).Should().Be(("recalculatesValues", "1"));
    }

    /// <summary>有記錄時重新啟用公式欄位（會整批重算）回 recalculatesValues；停用照常可以。</summary>
    [Fact]
    public async Task SetFieldStatus_ReactivateFormulaWithRecords_RecalculatesValues()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var qty = await AddField(_admin, key, "decimal", new { scale = 0 });
        var total = await AddField(_admin, key, "formula", new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0 });
        await Activate(_admin, key);
        await NewRecord(key, new() { [title] = "訂單", [qty.Key] = 5 });

        Ok(await Call("set_field_status", new { fieldId = total.Id, moduleVersion = await VersionOf(key), status = "inactive" }));
        var r = await Call("set_field_status", new { fieldId = total.Id, moduleVersion = await VersionOf(key), status = "active" });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        r.GetProperty("error").GetProperty("fields").GetProperty("kind").GetString().Should().Be("recalculatesValues");
        (await FieldOf(key, total.Id)).GetProperty("status").GetString().Should().Be("Inactive");
    }

    /// <summary>標籤與名稱只送一個語系時，其他語系保留（update_module 的名稱、update_field 的標籤）。</summary>
    [Fact]
    public async Task Labels_MergedPerLocale()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        Db(db =>
        {
            db.Set<Module>().Single(m => m.Key == key).NameI18n = new(new Dictionary<string, string> { ["zh-TW"] = "設備", ["en-US"] = "Equipment" });
            db.Set<Field>().Single(x => x.Id == f.Id).LabelI18n = new(new Dictionary<string, string> { ["zh-TW"] = "型號", ["en-US"] = "Model" });
        });

        Ok(await Call("update_module", new
        {
            moduleKey = key, moduleVersion = await VersionOf(key),
            changes = new Dictionary<string, object> { ["name"] = Zh("機台") },
        }));
        Ok(await Call("update_field", new { fieldId = f.Id, moduleVersion = await VersionOf(key), changes = new { label = "機型" } }));

        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"));
        (module.GetProperty("name").GetProperty("zh-TW").GetString(), module.GetProperty("name").GetProperty("en-US").GetString())
            .Should().Be(("機台", "Equipment"));
        var label = (await FieldOf(key, f.Id)).GetProperty("label");
        (label.GetProperty("zh-TW").GetString(), label.GetProperty("en-US").GetString()).Should().Be(("機型", "Model"));
    }

    /// <summary>有記錄時換標題欄位回 titleChanged；不寫入。</summary>
    [Fact]
    public async Task UpdateModule_TitleFieldWithRecords_TitleChanged()
    {
        var (key, _, due) = await ActiveModuleWithRecords();

        var r = await Call("update_module", new { moduleKey = key, moduleVersion = await VersionOf(key), changes = new { titleFieldId = due } });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        var fields = r.GetProperty("error").GetProperty("fields");
        (fields.GetProperty("kind").GetString(), fields.GetProperty("count").GetString()).Should().Be(("titleChanged", "3"));
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("titleFieldId").GetInt64().Should().NotBe(due);
    }

    // ───────── AC-12 引用看不到的欄位 ─────────

    /// <summary>
    /// AC-12：add_field 建引用「不提供給 AI」欄位的公式回 invalid；原本就引用它的公式欄位只改標籤成功；
    /// 把公式改成引用另一個被標的欄位回 invalid。
    /// </summary>
    [Fact]
    public async Task HiddenReferences_NewRejected_UnchangedAllowed()
    {
        var key = await CreateModule(_admin);
        var salary = await AddField(_admin, key, "decimal", new { scale = 0 });
        var bonus = await AddField(_admin, key, "decimal", new { scale = 0 });
        var yearly = await AddField(_admin, key, "formula", new { formula = $"{{{salary.Id}}} * 12", resultType = "number", scale = 0 });
        ExcludeFromAi(salary.Id, bonus.Id);
        var before = await FieldCount(key);

        var add = await Call("add_field", new
        {
            moduleKey = key, blockId = salary.BlockId, type = "formula", label = "年薪（AI）",
            config = new { formula = $"{{{salary.Id}}} * 12", resultType = "number", scale = 0 },
        });
        Code(add).Should().Be(McpErrorCodes.Invalid, add.GetRawText());
        Message(add).Should().Contain("不能引用 AI 看不到的欄位");
        (await FieldCount(key)).Should().Be(before);

        Ok(await Call("update_field", new { fieldId = yearly.Id, moduleVersion = await VersionOf(key), changes = new { label = "年度薪資" } }));

        var swap = await Call("update_field", new
        {
            fieldId = yearly.Id, moduleVersion = await VersionOf(key), changes = new { config = new { formula = $"{{{bonus.Id}}} * 12" } },
        });
        Code(swap).Should().Be(McpErrorCodes.Invalid, swap.GetRawText());
        (await FieldOf(key, yearly.Id)).GetProperty("config").GetProperty("formula").GetString().Should().Be($"{{{salary.Id}}} * 12");
    }

    /// <summary>規則、檢視、報表新引用被標的欄位一樣回 invalid。</summary>
    [Fact]
    public async Task HiddenReferences_InRulesViewsReports_Rejected()
    {
        var key = await CreateModule(_admin);
        var salary = await AddField(_admin, key, "decimal", new { scale = 0 });
        ExcludeFromAi(salary.Id);

        var rules = await Call("save_rules", new
        {
            moduleKey = key, moduleVersion = await VersionOf(key),
            rules = new[] { new { kind = "required", condition = new { all = Array.Empty<object>() }, targets = new[] { $"field:{salary.Id}" }, active = true } },
        });
        Code(rules).Should().Be(McpErrorCodes.Invalid, rules.GetRawText());

        var view = await Call("save_view", new { moduleKey = key, name = "薪資檢視", columns = new[] { salary.Id } });
        Code(view).Should().Be(McpErrorCodes.Invalid, view.GetRawText());
    }

    // ───────── AC-13 簽核守衛 ─────────

    /// <summary>AC-13：模組有簽核中的單，set_field_status 停用流程條件用到的欄位回 conflict，訊息照 handler。</summary>
    [Fact]
    public async Task SetFieldStatus_FieldUsedByApprovalFlow_ConflictFromHandler()
    {
        var rig = await McpApprovalKit.ArrangeAsync(_app, _admin, minAmount: 100);
        var (id, rowVersion) = await McpApprovalKit.NewRecord(_admin, rig, amount: 500);
        (await McpApprovalKit.RestSubmit(_admin, rig, id, rowVersion)).EnsureSuccessStatusCode();
        var amountId = Query(_app, db => db.Set<Field>().Single(f => f.Key == rig.AmountKey).Id);

        var r = await Call("set_field_status", new { fieldId = amountId, moduleVersion = await VersionOf(rig.Module), status = "inactive" });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        Message(r).Should().Contain("簽核流程");
        (await FieldOf(rig.Module, amountId)).GetProperty("status").GetString().Should().Be("Active");
    }

    // ───────── AC-14 冪等 ─────────

    /// <summary>AC-14：同 idempotencyKey 重送 add_field 回放、只多一個欄位；同 key 不同 label 回 idempotency_key_reused。</summary>
    [Fact]
    public async Task AddField_SameKey_Replays_DifferentContent_Reused()
    {
        var key = await CreateModule(_admin);
        var block = await BlockOf(key);
        var before = await FieldCount(key);
        var idem = NewIdem();

        var first = Ok(await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "電話", idempotencyKey = idem }));
        var again = Ok(await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "電話", idempotencyKey = idem }));
        again.GetProperty("id").GetInt64().Should().Be(first.GetProperty("id").GetInt64());
        (await FieldCount(key)).Should().Be(before + 1);

        var reused = await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "手機", idempotencyKey = idem });
        Code(reused).Should().Be(McpErrorCodes.IdempotencyKeyReused, reused.GetRawText());
        (await FieldCount(key)).Should().Be(before + 1);
    }

    // ───────── AC-15 迴圈 ─────────

    /// <summary>
    /// AC-15：迴圈次數設 5；同一權杖對欄位 A 第 6 次 update_field 回 write_loop、開維運事件（設計物件標題）；欄位 B 照常；
    /// 連續 add_field 20 次不觸發。
    /// </summary>
    [Fact]
    public async Task UpdateField_SameFieldRepeatedly_WriteLoop_OtherFieldAndAddsNotBlocked()
    {
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopTriggersPerRecord, "5");
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopWindowMinutes, "10");
        SetPolicy(_app, PolicyCatalog.McpDesignWritesPerMinute, "60");
        var key = await CreateModule(_admin);
        var a = await AddField(_admin, key, "text");
        var b = await AddField(_admin, key, "text");

        for (var i = 1; i <= 5; i++)
            Ok(await Call("update_field", new { fieldId = a.Id, moduleVersion = await VersionOf(key), changes = new { label = $"A 第 {i} 版" } }));
        var looped = await Call("update_field", new { fieldId = a.Id, moduleVersion = await VersionOf(key), changes = new { label = "A 第 6 版" } });

        Code(looped).Should().Be(McpErrorCodes.WriteLoop, looped.GetRawText());
        Message(looped).Should().Contain("設計物件").And.Contain("10").And.Contain("5");
        (await FieldOf(key, a.Id)).GetProperty("label").GetProperty("zh-TW").GetString().Should().Be("A 第 5 版");
        var incident = Query(_app, db => db.Set<OpsIncident>().AsNoTracking().Where(i => i.Code == McpWriteLoopIncident.Code).ToList())
            .Should().ContainSingle().Subject;
        incident.TitleKey.Should().Be(IncidentTitles.McpDesignWriteLoop);
        var p = IncidentTitles.FromJson(incident.TitleParamsJson)!;
        (p["kind"], p["targetId"]).Should().Be(("field", a.Id.ToString()));

        Ok(await Call("update_field", new { fieldId = b.Id, moduleVersion = await VersionOf(key), changes = new { label = "B" } }));

        var block = await BlockOf(key);
        for (var i = 0; i < 20; i++)
            Ok(await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = $"批次 {i}" }));
    }

    // ───────── AC-16 設計寫入上限 ─────────

    /// <summary>AC-16：mcp.designWritesPerMinute 設 3，第 4 次設計寫入回 rate_limited（訊息帶上限）；同一分鐘的業務寫入不受影響。</summary>
    [Fact]
    public async Task DesignWritesPerMinute_FourthRateLimited_BusinessWritesUnaffected()
    {
        SetPolicy(_app, PolicyCatalog.McpDesignWritesPerMinute, "3");
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        await Activate(_admin, key);
        var block = await BlockOf(key);

        for (var i = 0; i < 3; i++) Ok(await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = $"欄位 {i}" }));
        var limited = await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "第四個" });

        Code(limited).Should().Be(McpErrorCodes.RateLimited, limited.GetRawText());
        Message(limited).Should().Be("AI 設計器寫入每分鐘最多 3 次");
        Ok(await Call("create_record", new { moduleKey = key, values = new Dictionary<string, object> { [title] = "業務寫入照常" } }));
        Ok(await Call("describe_module_design", new { moduleKey = key }));
    }

    // ───────── AC-17 報表與檢視 ─────────

    /// <summary>AC-17：save_report 建的報表只有權杖擁有者在 list_reports 看得到。</summary>
    [Fact]
    public async Task SaveReport_OwnedByTokenOwnerOnly()
    {
        var key = await CreateModule(_admin);
        await Activate(_admin, key);
        _app.GrantBusinessGroups(key);
        const string name = "AI 建的筆數報表";

        Ok(await Call("save_report", new
        {
            name,
            definition = new Dictionary<string, object?>
            {
                ["version"] = 1, ["mainModuleKey"] = key, ["child"] = null, ["columns"] = Array.Empty<object>(), ["groups"] = Array.Empty<object>(),
                ["measures"] = new object[] { new { id = "n", kind = "countMain", field = (object?)null, condition = (object?)null } },
                ["filters"] = Array.Empty<object>(), ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
            },
        }));

        static IEnumerable<string?> Names(JsonElement r) => r.GetProperty("data").EnumerateArray().Select(i => i.GetProperty("name").GetString());
        Names(await Call("list_reports", new { })).Should().Contain(name);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        await using var sales = await ConnectAsync(_app, IssueToken(_app, "sales01", McpScopes.BusinessRead).Raw);
        Names(await Call("list_reports", new { }, sales)).Should().NotContain(name);
    }

    /// <summary>AC-17：沒有設計器修改權（只有新增權）的人 save_view 帶 shared: true 回 forbidden；shared: false 成功、檢視屬於自己。</summary>
    [Fact]
    public async Task SaveView_SharedNeedsDesignerEdit_PersonalAllowed()
    {
        var key = await CreateModule(_admin);
        var title = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        _app.GrantBusinessGroups(key);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        GrantDesigner("sales01", add: true);
        await using var sales = await ConnectAsync(_app, IssueToken(_app, "sales01", AllScopes).Raw);

        var shared = await Call("save_view", new { moduleKey = key, name = "共用", shared = true, columns = new[] { title.Id } }, sales);
        Code(shared).Should().Be(McpErrorCodes.Forbidden, shared.GetRawText());

        Ok(await Call("save_view", new { moduleKey = key, name = "我的", shared = false, columns = new[] { title.Id } }, sales));
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == key).Id);
        Query(_app, db => db.Set<ListView>().AsNoTracking().Where(v => v.ModuleId == moduleId).Select(v => v.OwnerUserId).ToList())
            .Should().Equal("sales01");
    }

    // ───────── AC-18 沒有權限工具 ─────────

    /// <summary>AC-18：tools/list 沒有改權限、開關積木包、啟用模組、寫狀態機或流程的工具；update_field、add_field 的 schema 沒有 excludeFromAi。</summary>
    [Fact]
    public async Task ToolsList_NoPermissionOrActivationTools_NoAiFlagInSchemas()
    {
        var tools = await _ai.ListToolsAsync();
        var names = tools.Select(t => t.Name).ToList();

        names.Should().Contain(["update_module", "add_block", "update_block", "add_field", "update_field", "set_field_status", "reorder_fields",
            "add_option", "update_option", "save_rules", "save_view", "save_report"]);
        foreach (var banned in new[] { "permission", "activate", "workflow", "approval_flow", "install", "open_app", "close_app", "package" })
            names.Should().NotContain(n => n.Contains(banned), banned);
        foreach (var tool in tools.Where(t => t.Name is "update_field" or "add_field"))
            tool.ProtocolTool.InputSchema.GetRawText().Should().NotContain("excludeFromAi");
    }

    // ───────── AC-19 pkg1 ─────────

    /// <summary>AC-19：AI 改了已開啟積木包模組某欄位的標籤，升級預覽把該欄位列為「只有客戶改」。</summary>
    [Fact]
    public async Task AiLabelChange_UpgradePreview_CustomerOnly()
    {
        using var rig = new SharedMasterRig(NewApp());
        EnableMcp(rig.App);
        SetPolicy(rig.App, PolicyCatalog.McpDesignToolsEnabled, "true");
        await rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        var (phoneId, partnerKey) = rig.Db(db =>
        {
            var id = db.Set<AppField>().Single(x => x.Name == "partner.phone").FieldId;
            var moduleId = db.Set<Field>().Where(f => f.Id == id).Select(f => f.ModuleId).Single();
            return (id, db.Set<Module>().Single(m => m.Id == moduleId).Key);
        });
        await using var ai = await ConnectAsync(rig.App, IssueToken(rig.App, "admin", AllScopes).Raw);
        var version = rig.Db(db => db.Set<Module>().Single(m => m.Key == partnerKey).Version);

        Ok(await Call("update_field", new { fieldId = phoneId, moduleVersion = version, changes = new { label = "聯絡電話（AI）" } }, ai));

        rig.Db(db =>
        {
            db.Set<App>().Single(a => a.Key == "partner").PackageVersion = "1.0.0";
            if (db.Set<AppPackage>().SingleOrDefault(p => p.Key == "partner") is { } row)
            {
                var json = JsonNode.Parse(row.Json)!;
                json["manifest"]!["version"] = "1.0.0";
                row.Json = json.ToJsonString();
                row.Version = "1.0.0";
            }
        });
        var res = await rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/crm/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var master = (await JsonOf(res)).GetProperty("masters").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "partner");
        master.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "field:partner.phone")
            .GetProperty("category").GetString().Should().Be("customerOnly");
    }

    // ───────── 外殼防線 ─────────

    /// <summary>沒有 design.write 範圍的權杖呼叫寫入工具回 scope_denied；政策關閉時回 forbidden。</summary>
    [Fact]
    public async Task ScopeAndPolicyGates()
    {
        var key = await CreateModule(_admin);
        var block = await BlockOf(key);
        await using var reader = await ConnectAsync(_app, IssueToken(_app, "admin", McpScopes.Join([McpScopes.BusinessRead, McpScopes.DesignRead])).Raw);
        Code(await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "x" }, reader)).Should().Be(McpErrorCodes.ScopeDenied);

        SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, "false");
        var off = await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "x" });
        Code(off).Should().Be(McpErrorCodes.Forbidden, off.GetRawText());
        Message(off).Should().Be("系統管理員已關閉 AI 設計器工具");
    }

    /// <summary>沒有設計器權限的人（權杖在授權拿掉之前建的）：既有設計器 behavior 擋下、回 forbidden，不透露版本。</summary>
    [Fact]
    public async Task NoDesignerRights_Forbidden()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        EnsureUser(_app, UserId);
        await using var plain = await ConnectAsync(_app, IssueToken(_app, UserId, AllScopes).Raw);

        var r = await Call("update_field", new { fieldId = f.Id, moduleVersion = 0, changes = new { label = "x" } }, plain);

        Code(r).Should().Be(McpErrorCodes.Forbidden, r.GetRawText());
    }

    /// <summary>畫面通道沒有外殼請求的入口（403 由 handler 防線保證）；這裡確認 MCP 寫入稽核帶設計物件目標。</summary>
    [Fact]
    public async Task UpdateField_AuditTargetsDesignObject()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");

        Ok(await Call("update_field", new { fieldId = f.Id, moduleVersion = await VersionOf(key), changes = new { label = "目標" } }));

        var row = Audits("mcp.updateField").Should().ContainSingle().Subject;
        (row.TargetKind, row.TargetId, row.Result).Should().Be(("field", f.Id.ToString(), AuditResult.Success));
        Audits("field.update").Where(a => a.Channel == AuditChannel.Mcp).Should().ContainSingle().Which.RequestId.Should().Be(row.RequestId);
    }

    // ───────── 修正輪 r2（codex 審查 R1～R8） ─────────

    /// <summary>R1：權杖建好後設計器權限被拿掉（保留業務讀取權），save_view（個人）、save_report 一樣回 forbidden；只有設計器讀取權也不行。</summary>
    [Fact]
    public async Task R1_DesignerRevoked_PersonalViewAndReportForbidden()
    {
        var key = await CreateModule(_admin);
        var title = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        _app.GrantBusinessGroups(key);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        GrantDesigner("sales01", add: true);
        await using var sales = await ConnectAsync(_app, IssueToken(_app, "sales01", AllScopes).Raw);
        Ok(await Call("save_view", new { moduleKey = key, name = "撤銷前", columns = new[] { title.Id } }, sales));

        RevokeDesigner("sales01");
        var view = await Call("save_view", new { moduleKey = key, name = "撤銷後", shared = false, columns = new[] { title.Id } }, sales);
        var report = await Call("save_report", new { name = "撤銷後報表", definition = CountReport(key) }, sales);
        GrantDesigner("sales01");
        var readOnly = await Call("save_report", new { name = "只有讀取權", definition = CountReport(key) }, sales);

        Code(view).Should().Be(McpErrorCodes.Forbidden, view.GetRawText());
        Code(report).Should().Be(McpErrorCodes.Forbidden, report.GetRawText());
        Code(readOnly).Should().Be(McpErrorCodes.Forbidden, readOnly.GetRawText());
        Query(_app, db => db.Set<Report>().AsNoTracking().Count(r => r.OwnerUserId == "sales01")).Should().Be(0);
    }

    /// <summary>R2：標題樣板用到下拉欄位、模組有記錄時，改選項的預設語系名稱會重寫既有記錄標題 → titleChanged，記錄標題不變。</summary>
    [Fact]
    public async Task R2_OptionRename_RetitlesRecords_TitleChanged()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var kind = await AddField(_admin, key, "enum");
        var option = (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{kind.Id}/options", new { label = Zh("一般"), color = (string?)null })))
            .GetProperty("id").GetInt64();
        Db(db => { var m = db.Set<Module>().Single(x => x.Key == key); m.TitleTemplate = $"{{{kind.Id}}} {{{m.TitleFieldId}}}"; });
        await Activate(_admin, key);
        await NewRecord(key, new() { [title] = "設備甲" });
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == key).Id);
        List<string> Titles() => Query(_app, db => db.Set<Domain.Entities.Dynamic.Record>().AsNoTracking().Where(x => x.ModuleId == moduleId)
            .OrderBy(x => x.Id).Select(x => x.Title).ToList());
        var before = Titles();

        var r = await Call("update_option", new { optionId = option, moduleVersion = await VersionOf(key), changes = new { label = "特急" } });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        var fields = r.GetProperty("error").GetProperty("fields");
        (fields.GetProperty("kind").GetString(), fields.GetProperty("count").GetString()).Should().Be(("titleChanged", "1"));
        Titles().Should().Equal(before);
    }

    /// <summary>R3：模組有記錄時新增公式欄位（會整批重算既有公式）回 recalculatesValues；空模組照常可加。</summary>
    [Fact]
    public async Task R3_AddFormula_WithRecords_RecalculatesValues()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var qty = await AddField(_admin, key, "decimal", new { scale = 0 });
        Ok(await Call("add_field", new
        {
            moduleKey = key, blockId = qty.BlockId, type = "formula", label = "空模組公式",
            config = new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0 },
        }));
        await Activate(_admin, key);
        await NewRecord(key, new() { [title] = "訂單", [qty.Key] = 5 });
        var before = await FieldCount(key);

        var r = await Call("add_field", new
        {
            moduleKey = key, blockId = qty.BlockId, type = "formula", label = "常數",
            config = new { formula = "1", resultType = "number", scale = 0 },
        });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        r.GetProperty("error").GetProperty("fields").GetProperty("kind").GetString().Should().Be("recalculatesValues");
        (await FieldCount(key)).Should().Be(before);
    }

    /// <summary>R3 延伸（I-10）：表頭有記錄時新增彙總欄位（會重算模組的彙總）同樣回 recalculatesValues。</summary>
    [Fact]
    public async Task R3_AddRollup_WithRecords_RecalculatesValues()
    {
        var main = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        var parentRef = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = main }, relation = "detail" });
        var qty = await AddField(_admin, line, "decimal", new { scale = 0 });
        await Activate(_admin, main);
        await NewRecord(main, new() { [await TitleKey(_admin, main)] = "表頭" });

        var r = await Call("add_field", new
        {
            moduleKey = main, blockId = await BlockOf(main), type = "rollup", label = "數量合計",
            config = new { rollup = new { sourceFieldId = parentRef.Id, function = "sum", aggregateFieldId = qty.Id } },
        });

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        r.GetProperty("error").GetProperty("fields").GetProperty("kind").GetString().Should().Be("recalculatesValues");
    }

    /// <summary>
    /// R4：規則以區塊（區塊內有 AI 看不到的欄位）或 * 為目標時，實際作用到被標的欄位 → invalid，訊息是通用句、不點名欄位；
    /// 區塊裡都是看得到的欄位就照常可存。
    /// </summary>
    [Fact]
    public async Task R4_RuleTargetingBlockOrAll_WithHiddenField_Rejected()
    {
        var key = await CreateModule(_admin);
        var visible = await AddField(_admin, key, "text");
        var salary = await AddField(_admin, key, "decimal", new { scale = 0 });
        var other = Ok(await Call("add_block", new { moduleKey = key, label = "其他" })).GetProperty("id").GetInt64();
        ExcludeFromAi(salary.Id);
        object Rule(string target) => new { kind = "readOnly", condition = new { all = Array.Empty<object>() }, targets = new[] { target }, active = true };

        var block = await Call("save_rules", new { moduleKey = key, moduleVersion = await VersionOf(key), rules = new[] { Rule($"block:{salary.BlockId}") } });
        var all = await Call("save_rules", new { moduleKey = key, moduleVersion = await VersionOf(key), rules = new[] { Rule("*") } });

        foreach (var r in new[] { block, all })
        {
            Code(r).Should().Be(McpErrorCodes.Invalid, r.GetRawText());
            Message(r).Should().Contain("不能引用 AI 看不到的欄位");
            // 原始 JSON 的 \uXXXX 跳脫會含數字，比對解碼後的訊息與欄位錯誤
            var texts = r.GetProperty("error").GetProperty("fields").EnumerateObject().Select(p => p.Value.GetString()).Append(Message(r));
            texts.Should().AllSatisfy(t => t.Should().NotContain(salary.Id.ToString()).And.NotContain(salary.Key));
        }
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}/rules"))).GetArrayLength().Should().Be(0);
        _ = visible;
        Ok(await Call("save_rules", new { moduleKey = key, moduleVersion = await VersionOf(key), rules = new[] { Rule($"block:{other}") } }));
    }

    /// <summary>
    /// R5：執行器預檢之後、交易寫入鎖之內才看到別的呼叫已提交（模擬並行）：外殼在鎖內重查門檻，回 write_loop、不寫入；
    /// 同一把冪等鍵重送照常回放。
    /// </summary>
    [Fact]
    public async Task R5_LoopThreshold_RecheckedInsideTransaction()
    {
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopTriggersPerRecord, "5");
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopWindowMinutes, "10");
        var key = await CreateModule(_admin);
        await Activate(_admin, key);
        var reportId = Ok(await Call("save_report", new { name = "原名", definition = CountReport(key) })).GetProperty("id").GetInt64();
        var idem = NewIdem();
        Ok(await Call("save_report", new { reportId, name = "第一次", definition = CountReport(key), idempotencyKey = idem }));

        _concurrent.Arm(_tokenId, "mcp.saveReport", McpLoopTargets.Report, reportId.ToString(), rows: 5);
        var r = await Call("save_report", new { reportId, name = "被擋", definition = CountReport(key) });

        Code(r).Should().Be(McpErrorCodes.WriteLoop, r.GetRawText());
        Query(_app, db => db.Set<Report>().AsNoTracking().Single(x => x.Id == reportId).NameI18n.Resolve("zh-TW")).Should().Be("第一次");
        Ok(await Call("save_report", new { reportId, name = "第一次", definition = CountReport(key), idempotencyKey = idem }));
    }

    /// <summary>R7：新增選項的稽核目標是 option＋新 id、原因 created；連加 5 個選項（門檻 5）不讓同一欄位的修改被當成迴圈。</summary>
    [Fact]
    public async Task R7_AddOption_TargetsOption_NotCountedTowardsFieldLoop()
    {
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopTriggersPerRecord, "5");
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopWindowMinutes, "10");
        var key = await CreateModule(_admin);
        var kind = await AddField(_admin, key, "enum");

        var first = Ok(await Call("add_option", new { fieldId = kind.Id, label = "選項 0" })).GetProperty("id").GetInt64();
        for (var i = 1; i < 5; i++) Ok(await Call("add_option", new { fieldId = kind.Id, label = $"選項 {i}" }));

        var row = Audits("mcp.addOption").First();
        (row.TargetKind, row.TargetId, row.ReasonCode).Should().Be(("option", first.ToString(), "created"));
        Ok(await Call("update_field", new { fieldId = kind.Id, moduleVersion = await VersionOf(key), changes = new { label = "種類" } }));
    }

    /// <summary>R7：新增檢視那一列不算進之後修改它的迴圈次數（門檻 5：新增後可以改 5 次，第 6 次才擋）。</summary>
    [Fact]
    public async Task R7_CreatedViewNotCounted()
    {
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopTriggersPerRecord, "5");
        SetPolicy(_app, PolicyCatalog.OpsRuleLoopWindowMinutes, "10");
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        var viewId = Ok(await Call("save_view", new { moduleKey = key, name = "我的", columns = new[] { f.Id } })).GetProperty("id").GetInt64();

        for (var i = 1; i <= 5; i++) Ok(await Call("save_view", new { moduleKey = key, viewId, name = $"第 {i} 版", columns = new[] { f.Id } }));
        Code(await Call("save_view", new { moduleKey = key, viewId, name = "第 6 版", columns = new[] { f.Id } })).Should().Be(McpErrorCodes.WriteLoop);
    }

    /// <summary>R8：update_module 的 changes.name 照公開 schema 送字串，存成繁中、其他語系保留。</summary>
    [Fact]
    public async Task R8_UpdateModule_StringName_Accepted_Merged()
    {
        var key = await CreateModule(_admin);
        Db(db => db.Set<Module>().Single(m => m.Key == key).NameI18n =
            new(new Dictionary<string, string> { ["zh-TW"] = "設備", ["en-US"] = "Equipment" }));

        Ok(await Call("update_module", new { moduleKey = key, moduleVersion = await VersionOf(key), changes = new { name = "機台" } }));

        var name = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("name");
        (name.GetProperty("zh-TW").GetString(), name.GetProperty("en-US").GetString()).Should().Be(("機台", "Equipment"));
    }
}

/// <summary>
/// R5 用：在外殼 handler 執行前（交易與寫入鎖之內、執行器的迴圈預檢之後）塞入成功寫入列，模擬並行呼叫剛好在這段空檔提交。
/// 只在 <see cref="Arm"/> 之後的下一次呼叫生效一次。
/// </summary>
public sealed class ConcurrentLoopWrites
{
    private (long TokenId, string Action, string Kind, string TargetId, int Rows)? _armed;

    public void Arm(long tokenId, string action, string kind, string targetId, int rows) => _armed = (tokenId, action, kind, targetId, rows);

    public sealed class Behavior(ConcurrentLoopWrites state, DynamicDbContext db, TimeProvider time)
        : IPipelineBehavior<McpDesignChangeRequest, ServiceResult>
    {
        public async Task<ServiceResult> Handle(McpDesignChangeRequest request, RequestHandlerDelegate<ServiceResult> next, CancellationToken ct)
        {
            if (state._armed is { } a)
            {
                state._armed = null;
                for (var i = 0; i < a.Rows; i++)
                    db.Set<AuditLogEntry>().Add(new AuditLogEntry
                    {
                        OccurredUtc = time.GetUtcNow().UtcDateTime, ActorUserId = "admin", ActorKind = AuditActorKind.User, Channel = AuditChannel.Mcp,
                        TokenId = a.TokenId, Action = a.Action, RiskLevel = AuditRiskLevel.Write, TargetKind = a.Kind, TargetId = a.TargetId,
                        Result = AuditResult.Success,
                    });
                await db.SaveChangesAsync(ct);
            }
            return await next();
        }
    }
}
