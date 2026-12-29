using System.Text.Json;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// mcp3c 整份定義經正式 <c>/mcp</c>（mcp3 設計 §7.2、§13 AC-20～AC-25）：預覽只驗證不寫入、建成草稿、拒收權限與「不提供給 AI」、
/// 實例化失敗不留半成品、大小上限沿用設計上限政策、從零起草兩個模組（AC-25 實機部分由這裡的整合測試模擬）。
/// 模組、欄位與選項全是虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpDefinitionToolsApiTests : IAsyncLifetime
{
    private static readonly string AllScopes =
        McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead, McpScopes.DesignWrite]);

    private TestApp _app = null!;
    private HttpClient _admin = null!;
    private McpClient _ai = null!;

    public async Task InitializeAsync()
    {
        _app = NewApp();
        EnableMcp(_app);
        SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, "true");
        _admin = _app.AsUser();
        _ai = await ConnectAsync(_app, IssueToken(_app, "admin", AllScopes).Raw);
    }

    public async Task DisposeAsync()
    {
        await _ai.DisposeAsync();
        _app.Dispose();
    }

    private async Task<JsonElement> Call(string tool, object args, McpClient? client = null) =>
        (await (client ?? _ai).CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!))
        .StructuredContent!.Value;

    private Task<JsonElement> Create(object definition, string? idempotencyKey = null, McpClient? client = null) =>
        Call("create_modules_from_definition", new { definition, idempotencyKey = idempotencyKey ?? "k-" + Guid.NewGuid().ToString("N") }, client);

    private Task<JsonElement> Preview(object definition) => Call("preview_module_definition", new { definition });

    private static string? Code(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null;

    private static JsonElement Fields(JsonElement r) => r.GetProperty("error").GetProperty("fields");

    private static JsonElement Ok(JsonElement r)
    {
        Code(r).Should().BeNull(r.GetRawText());
        return r.GetProperty("data");
    }

    private bool ModuleExists(string key) => Query(_app, db => db.Set<Module>().Any(m => m.Key == key));

    private List<AuditLogEntry> Audits(string action) =>
        Query(_app, db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToList());

    private List<AuditLogEntry> McpChildAudits() => Query(_app, db => db.Set<AuditLogEntry>().AsNoTracking()
        .Where(a => a.Channel == AuditChannel.Mcp && !a.Action.StartsWith("mcp.")).ToList());

    // ───────── 定義（虛構的設備與保養紀錄）─────────

    private static object Equipment(string key, object? extraField = null, object? rules = null) => new
    {
        code = "equip", key, name = "設備", icon = "precision_manufacturing", section = "設備", kind = "standalone", titleField = "name",
        rules = rules ?? Array.Empty<object>(),
        blocks = new[]
        {
            new
            {
                code = "main", label = "基本資料", collapsed = false,
                fields = new object?[]
                {
                    new { code = "name", type = "text", label = "設備名稱", config = new { required = true, showInList = true } },
                    new { code = "location", type = "text", label = "放置地點" },
                    extraField,
                }.Where(f => f is not null).ToArray(),
            },
        },
    };

    /// <summary>保養紀錄：參照設備（必填）、下拉（保養類別）、公式（下次保養日）、一條規則（維修時備註必填）、一個共用檢視。</summary>
    private static object Care(string key, string formula = "DATEADD({careDate}, {cycleDays})", object? permissions = null, object? equipmentConfig = null) => new
    {
        code = "care", key, name = new Dictionary<string, string> { ["zh-TW"] = "保養紀錄", ["en-US"] = "Care records" },
        icon = "handyman", section = "設備", kind = "standalone", titleField = "no",
        blocks = new[]
        {
            new
            {
                code = "main", label = "保養", collapsed = false,
                fields = new object[]
                {
                    new { code = "no", type = "autonumber", label = "保養單號", config = new { format = "MR-{0000}", showInList = true } },
                    new { code = "equipment", type = "reference", label = "設備", config = equipmentConfig ?? new { refTarget = new { kind = "module", key = "equip" }, required = true } },
                    new
                    {
                        code = "kind", type = "enum", label = "保養類別",
                        options = new object[] { new { code = "routine", label = "定期保養", color = "#2e7d32" }, new { code = "repair", label = "維修" } },
                    },
                    new { code = "careDate", type = "date", label = "保養日期", config = new { required = true, defaultToday = true, isSortable = true } },
                    new { code = "cycleDays", type = "integer", label = "保養週期（天）" },
                    new { code = "nextDate", type = "formula", label = "下次保養日", config = new { formula, resultType = "date" } },
                    new { code = "note", type = "textarea", label = "備註" },
                },
            },
        },
        rules = new[]
        {
            new { kind = "required", targets = new[] { "field:note" }, condition = new { field = "kind", op = "eq", value = "opt_repair" }, active = true },
        },
        views = new[]
        {
            new
            {
                name = "全部保養紀錄", columns = new[] { "no", "equipment", "careDate", "kind" },
                sort = new[] { new { field = "careDate", order = "desc" } }, isDefault = true,
            },
        },
        permissions = permissions ?? Array.Empty<object>(),
    };

    private static object Definition(params object[] modules) => new { modules };

    // ───────── AC-20 預覽 ─────────

    /// <summary>AC-20：第二個模組的公式引用不存在的欄位：valid false、錯誤鍵含模組與欄位代號；沒有任何新模組；稽核一列、級別唯讀，參數只記代號與數量。</summary>
    [Fact]
    public async Task Preview_FormulaUnknownField_ValidFalse_NothingWritten_AuditedAsRead()
    {
        var data = Ok(await Preview(Definition(Equipment("ai-equip"), Care("ai-care", formula: "DATEADD({careDate}, {nosuch})"))));

        data.GetProperty("valid").GetBoolean().Should().BeFalse();
        var errors = data.GetProperty("errors");
        errors.TryGetProperty("care.nextDate", out var messages).Should().BeTrue(errors.GetRawText());
        messages[0].GetString().Should().Contain("nosuch");
        data.GetProperty("summary").GetArrayLength().Should().Be(2);
        ModuleExists("ai-equip").Should().BeFalse();
        ModuleExists("ai-care").Should().BeFalse();
        var row = Audits("mcp.previewModuleDefinition").Should().ContainSingle().Subject;
        (row.Result, row.RiskLevel, row.Channel).Should().Be((AuditResult.Success, AuditRiskLevel.Read, AuditChannel.Mcp));
        row.SummaryJson.Should().Contain("\"code\":\"care\"").And.NotContain("保養").And.NotContain("ai-care");
        McpChildAudits().Should().BeEmpty();
    }

    /// <summary>預覽合法的定義：valid、summary 帶區塊數、欄位（代號、標籤、型別、必填）、規則數、檢視數；已存在的代碼列在 conflicts、valid false。</summary>
    [Fact]
    public async Task Preview_ValidDefinition_SummaryAndConflicts()
    {
        var data = Ok(await Preview(Definition(Equipment("ai-equip"), Care("ai-care"))));

        data.GetProperty("valid").GetBoolean().Should().BeTrue(data.GetRawText());
        data.GetProperty("conflicts").GetArrayLength().Should().Be(0);
        var care = data.GetProperty("summary")[1];
        (care.GetProperty("code").GetString(), care.GetProperty("blocks").GetInt32(), care.GetProperty("rules").GetInt32(), care.GetProperty("views").GetInt32())
            .Should().Be(("care", 1, 1, 1));
        var equipment = care.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("code").GetString() == "equipment");
        (equipment.GetProperty("type").GetString(), equipment.GetProperty("required").GetBoolean()).Should().Be(("reference", true));

        var existing = await CreateModule(_admin);
        var conflict = Ok(await Preview(Definition(Equipment(existing))));
        conflict.GetProperty("valid").GetBoolean().Should().BeFalse();
        conflict.GetProperty("conflicts")[0].GetProperty("key").GetString().Should().Be(existing);
    }

    // ───────── AC-21 建草稿 ─────────

    /// <summary>
    /// AC-21：設備與保養紀錄（參照、下拉、必填、規則、共用檢視）建成草稿；list_modules 看不到；回應有下一步說明；
    /// 外殼一列記 created、每個巢狀設計器指令一列子紀錄、同 request id；同 idempotencyKey 重送回放、不多建。
    /// </summary>
    [Fact]
    public async Task Create_TwoModules_Drafts_NotListed_NextStep_ChildAudits()
    {
        const string idem = "k-ac21-equipment-care";
        var result = await Create(Definition(Equipment("ai-equip"), Care("ai-care")), idem);
        var data = Ok(result);

        data.GetProperty("modules").EnumerateArray().Select(m => (m.GetProperty("key").GetString(), m.GetProperty("status").GetString()))
            .Should().Equal(("ai-equip", "draft"), ("ai-care", "draft"));
        data.GetProperty("nextStep").GetString().Should().Contain("草稿").And.Contain("啟用");
        Query(_app, db => db.Set<Module>().Where(m => m.Key == "ai-equip" || m.Key == "ai-care").Select(m => m.Status).ToList())
            .Should().HaveCount(2).And.OnlyContain(s => s == ModuleStatus.Draft);

        var listed = Ok(await Call("list_modules", new { }));
        listed.GetRawText().Should().NotContain("ai-equip").And.NotContain("ai-care");

        var outer = Audits("mcp.createModulesFromDefinition").Should().ContainSingle().Subject;
        (outer.Result, outer.ReasonCode, outer.TargetKind, outer.TargetId).Should().Be((AuditResult.Success, "created", "module", null));
        outer.SummaryJson.Should().NotContain("保養").And.NotContain("設備名稱");
        var children = McpChildAudits();
        children.Where(a => a.Action == "module.create").Should().HaveCount(2);
        children.Select(a => a.Action).Should().Contain(["field.add", "option.add", "rule.save"]);
        children.Should().OnlyContain(a => a.RequestId == outer.RequestId);

        var replay = await Create(Definition(Equipment("ai-equip"), Care("ai-care")), idem);
        Ok(replay).GetProperty("modules")[0].GetProperty("id").GetInt64().Should().Be(data.GetProperty("modules")[0].GetProperty("id").GetInt64());
        Query(_app, db => db.Set<Module>().Count(m => m.Key == "ai-equip")).Should().Be(1);
    }

    /// <summary>模組代碼已存在：conflict（機器碼 moduleKeyExists、帶模組代號與代碼），什麼都不建。</summary>
    [Fact]
    public async Task Create_ExistingKey_Conflict_NothingCreated()
    {
        var existing = await CreateModule(_admin);
        var r = await Create(Definition(Equipment("ai-equip"), Care(existing)));

        Code(r).Should().Be(McpErrorCodes.Conflict, r.GetRawText());
        (Fields(r).GetProperty("code").GetString(), Fields(r).GetProperty("params.module").GetString()).Should().Be(("moduleKeyExists", "care"));
        ModuleExists("ai-equip").Should().BeFalse();
    }

    // ───────── AC-22 拒收權限與旗標 ─────────

    /// <summary>AC-22：帶 permissions 或 excludeFromAi: true 回 invalid_arguments，鍵指到該位置、訊息請 AI 改成建議；預覽與建立都一樣，什麼都不建。</summary>
    [Fact]
    public async Task PermissionsOrAiExclusion_InvalidArguments_NothingCreated()
    {
        var perms = new[] { new { group = "maint", scope = "all", privileges = new { read = true } } };
        var withPermissions = Definition(Equipment("ai-equip"), Care("ai-care", permissions: perms));
        var withFlag = Definition(Equipment("ai-equip", new { code = "serial", type = "text", label = "序號", excludeFromAi = true }), Care("ai-care"));

        foreach (var r in new[] { await Create(withPermissions), await Preview(withPermissions) })
        {
            Code(r).Should().Be(McpErrorCodes.InvalidArguments, r.GetRawText());
            Fields(r).GetProperty("modules[1].permissions").GetString().Should().StartWith("AI 不能設定權限");
        }
        foreach (var r in new[] { await Create(withFlag), await Preview(withFlag) })
        {
            Code(r).Should().Be(McpErrorCodes.InvalidArguments, r.GetRawText());
            Fields(r).GetProperty("modules[0].blocks[0].fields[2].excludeFromAi").GetString().Should().Contain("不提供給 AI 工具");
        }
        ModuleExists("ai-equip").Should().BeFalse();
        McpChildAudits().Should().BeEmpty();
    }

    /// <summary>形狀不對不靜默略過：未知屬性、欄位設定的未知鍵、直接寫欄位 id（範本格式用代號）、extensible，都是 invalid_arguments。</summary>
    [Fact]
    public async Task UnknownKeysOrRawIds_InvalidArguments()
    {
        var unknownTop = await Create(new { modules = new[] { Equipment("ai-equip") }, extra = 1 });
        Fields(unknownTop).TryGetProperty("definition.extra", out _).Should().BeTrue(unknownTop.GetRawText());

        var unknownModuleKey = await Create(Definition(new { code = "equip", key = "ai-equip", name = "設備", titleField = "name", blocks = Array.Empty<object>(), color = "red" }));
        Code(unknownModuleKey).Should().Be(McpErrorCodes.InvalidArguments, unknownModuleKey.GetRawText());

        var rawId = await Create(Definition(Equipment("ai-equip", new { code = "x", type = "text", label = "帶表頭", config = new { parentDefaultFieldId = 1 } })));
        Fields(rawId).TryGetProperty("modules[0].blocks[0].fields[2].config.parentDefaultFieldId", out _).Should().BeTrue(rawId.GetRawText());

        var unknownConfig = await Create(Definition(Equipment("ai-equip", new { code = "x", type = "text", label = "多送", config = new { noSuchKey = true } })));
        Fields(unknownConfig).TryGetProperty("modules[0].blocks[0].fields[2].config.noSuchKey", out _).Should().BeTrue(unknownConfig.GetRawText());

        var extensible = await Create(Definition(new { code = "equip", key = "ai-equip", name = "設備", titleField = "name", extensible = true,
            blocks = new[] { new { code = "main", label = "基本", collapsed = false, fields = new[] { new { code = "name", type = "text", label = "名稱" } } } } }));
        Fields(extensible).TryGetProperty("modules[0].extensible", out _).Should().BeTrue(extensible.GetRawText());

        ModuleExists("ai-equip").Should().BeFalse();
    }

    /// <summary>
    /// 錯誤鍵（invalid_arguments／invalid 的 fields，或預覽 data.errors）裡有一個包含 <paramref name="fragment"/>；預覽不是錯誤時 valid 必須是 false。
    /// </summary>
    private static void ShouldReject(JsonElement r, string fragment)
    {
        var keys = Code(r) is { } code
            ? (code is McpErrorCodes.InvalidArguments or McpErrorCodes.Invalid ? Fields(r).EnumerateObject().Select(p => p.Name).ToList() : null)
            : r.GetProperty("data") is var d && !d.GetProperty("valid").GetBoolean() ? d.GetProperty("errors").EnumerateObject().Select(p => p.Name).ToList() : null;
        keys.Should().NotBeNull(r.GetRawText());
        keys.Should().Contain(k => k.Contains(fragment), r.GetRawText());
    }

    /// <summary>
    /// 審查 r1 M1：欄位設定巢狀的部分也不靜默丟棄：帶值對應寫數字 id、帶值來源不存在、refTarget 多送未知鍵、帶表頭寫成數字，
    /// 預覽與建立都拒收並指到模組與欄位；什麼都不建（實例化寬鬆，會把帶值整組略過、未知鍵吃掉）。
    /// </summary>
    [Theory]
    [InlineData("fillNumericIds")]
    [InlineData("fillUnknownSource")]
    [InlineData("refTargetUnknownKey")]
    [InlineData("parentDefaultNumber")]
    public async Task NestedConfigShape_Rejected_NothingCreated(string kind)
    {
        object refTarget = new { kind = "module", key = "equip" };
        var definition = kind switch
        {
            "fillNumericIds" => Definition(Equipment("ai-equip"), Care("ai-care", equipmentConfig: new
            {
                refTarget, required = true, fill = new { mode = "default", map = new[] { new { from = 123, to = 456 } } },
            })),
            "fillUnknownSource" => Definition(Equipment("ai-equip"), Care("ai-care", equipmentConfig: new
            {
                refTarget, required = true, fill = new { mode = "default", map = new[] { new { from = "equip.nosuch", to = "note" } } },
            })),
            "refTargetUnknownKey" => Definition(Equipment("ai-equip"), Care("ai-care", equipmentConfig: new
            {
                refTarget = new { kind = "module", key = "equip", filter = "active" }, required = true,
            })),
            _ => Definition(Equipment("ai-equip", new { code = "x", type = "text", label = "帶表頭", config = new { parentDefaultField = 5 } })),
        };
        // 審查 r2 M1 起，會被實例化丟掉的帶值與 refTarget 鍵在參數層就擋下，鍵是完整路徑（McpDefinitionProbe）
        var at = kind switch
        {
            "parentDefaultNumber" => "modules[0].blocks[0].fields[2].config.parentDefaultField",
            "refTargetUnknownKey" => "modules[1].blocks[0].fields[1].config.refTarget.filter",
            _ => "modules[1].blocks[0].fields[1].config.fill.map[0].from",
        };

        ShouldReject(await Preview(definition), at);
        ShouldReject(await Create(definition), at);
        ModuleExists("ai-equip").Should().BeFalse();
        ModuleExists("ai-care").Should().BeFalse();
        McpChildAudits().Should().BeEmpty();
    }

    /// <summary>費率（被查表）與紀錄（查表帶係數）；<paramref name="logFactorConfig"/> 是紀錄係數欄位的設定，紀錄的欄位依序是 code、on、factor。</summary>
    private static object RateAndLog(object logFactorConfig, object? rateExtraField = null) => Definition(
        new
        {
            code = "rate", key = "ai-rate", name = "費率", titleField = "code",
            blocks = new[] { new { code = "main", label = "費率", collapsed = false, fields = new object?[]
            {
                new { code = "code", type = "text", label = "代碼" },
                new { code = "effective", type = "date", label = "生效日" },
                new { code = "factor", type = "decimal", label = "係數", config = new { scale = 6 } },
                rateExtraField,
            }.Where(f => f is not null).ToArray() } },
        },
        new
        {
            code = "log", key = "ai-log", name = "紀錄", titleField = "code",
            blocks = new[] { new { code = "main", label = "紀錄", collapsed = false, fields = new object[]
            {
                new { code = "code", type = "text", label = "代碼" },
                new { code = "on", type = "date", label = "日期" },
                new { code = "factor", type = "decimal", label = "係數", config = logFactorConfig },
            } } },
        });

    /// <summary>
    /// 審查 r2 M1：實例化轉換或重組設定時會丟掉的鍵（任何深度）一律在參數層拒收、鍵是完整路徑；預覽與建立都一樣，什麼都不建。
    /// 涵蓋查表的 date、baseline，帶值對應，refTarget，彙總各一例。
    /// </summary>
    [Theory]
    [InlineData("lookupDate", "modules[1].blocks[0].fields[2].config.lookup.date.timezone")]
    [InlineData("lookupBaseline", "modules[1].blocks[0].fields[2].config.lookup.baseline.memo")]
    [InlineData("fill", "modules[1].blocks[0].fields[1].config.fill.map[0].memo")]
    [InlineData("refTarget", "modules[1].blocks[0].fields[1].config.refTarget.filter")]
    [InlineData("rollup", "modules[0].blocks[0].fields[2].config.rollup.memo")]
    // 審查 r3 M1：被丟的鍵是超出 decimal 範圍的數字，試算不能溢位變成 internal_error
    [InlineData("lookupDateDecimalMax", "modules[1].blocks[0].fields[2].config.lookup.date.timezone")]
    [InlineData("lookupDateHuge", "modules[1].blocks[0].fields[2].config.lookup.date.timezone")]
    // 審查 r3 M2：規則條件裡 value.fieldRef 物件的其他鍵會被實例化重建時丟掉（含群組裡的條件）
    [InlineData("ruleFieldRef", "modules[0].rules[0].condition.value.memo")]
    [InlineData("ruleFieldRefInGroup", "modules[0].rules[0].condition.all[0].value.memo")]
    [InlineData("rollupCondition", "modules[0].blocks[0].fields[2].config.rollup.condition.note")]
    public async Task IgnoredNestedKeys_InvalidArguments_FullPath(string kind, string path)
    {
        object match = new[] { new { field = "rate.code", eq = "code" } };
        object Date(object timezone) => RateAndLog(new
        {
            scale = 6, lookup = new { module = "rate", match, value = "rate.factor", date = new { field = "rate.effective", onOrBefore = "on", timezone } },
        });
        object leaf = new { field = "name", op = "eq", value = new { fieldRef = "location", memo = "x" } };
        object Rule(object condition) => Definition(Equipment("ai-equip", rules: new[]
        {
            new { kind = "required", targets = new[] { "field:location" }, condition, active = true },
        }));
        var definition = kind switch
        {
            "lookupDate" => Date("UTC"),
            "lookupDateDecimalMax" => Date(decimal.MaxValue),
            "lookupDateHuge" => Date(1e100),
            "ruleFieldRef" => Rule(leaf),
            "ruleFieldRefInGroup" => Rule(new { all = new[] { leaf } }),
            "rollupCondition" => Definition(
                Equipment("ai-equip", new
                {
                    code = "repairs", type = "rollup", label = "維修次數",
                    config = new { rollup = new { sourceField = "care.equipment", function = "count", condition = new { field = "kind", op = "eq", value = "opt_repair", note = "x" } } },
                }),
                Care("ai-care")),
            "lookupBaseline" => RateAndLog(new
            {
                scale = 6, lookup = new { module = "rate", match, value = "rate.factor", baseline = new { field = "rate.factor", value = 1, on = "on", memo = "x" } },
            }),
            "fill" => Definition(Equipment("ai-equip"), Care("ai-care", equipmentConfig: new
            {
                refTarget = new { kind = "module", key = "equip" }, fill = new { mode = "default", map = new[] { new { from = "equip.location", to = "note", memo = "x" } } },
            })),
            "refTarget" => Definition(Equipment("ai-equip"), Care("ai-care", equipmentConfig: new
            {
                refTarget = new { kind = "module", key = "equip", filter = "active" }, required = true,
            })),
            _ => Definition(
                Equipment("ai-equip", new { code = "cares", type = "rollup", label = "保養次數", config = new { rollup = new { sourceField = "care.equipment", function = "count", memo = "x" } } }),
                Care("ai-care")),
        };

        foreach (var r in new[] { await Preview(definition), await Create(definition) })
        {
            Code(r).Should().Be(McpErrorCodes.InvalidArguments, r.GetRawText());
            Fields(r).TryGetProperty(path, out _).Should().BeTrue(r.GetRawText());
        }
        ModuleExists("ai-equip").Should().BeFalse();
        ModuleExists("ai-log").Should().BeFalse();
        McpChildAudits().Should().BeEmpty();
    }

    /// <summary>審查 r3 M2 的反面：規則條件照條件語意寫（value 只有 fieldRef、群組裡的條件）照常通過、建成，不被形狀驗證誤擋。</summary>
    [Fact]
    public async Task RuleConditionFieldRef_WellFormed_Created()
    {
        var definition = Definition(Equipment("ai-equip", rules: new[]
        {
            new
            {
                kind = "required", targets = new[] { "field:location" }, active = true,
                condition = new { any = new object[] { new { field = "name", op = "eq", value = new { fieldRef = "location" } }, new { field = "name", op = "isEmpty" } } },
            },
        }));

        Ok(await Preview(definition)).GetProperty("valid").GetBoolean().Should().BeTrue();
        Ok(await Create(definition));
        ModuleExists("ai-equip").Should().BeTrue();
    }

    /// <summary>
    /// C-17 的正面契約（#275 S2）：<c>ConditionParser</c> 收的寫法，形狀驗證都要放行，免得兩邊日後漂移。
    /// 規則是巢狀 all／any、陣列值、數字、明確 null；檢視篩選與彙總條件各走自己的入口。
    /// </summary>
    [Theory]
    [InlineData("nestedGroups")]
    [InlineData("arrayValue")]
    [InlineData("numberValue")]
    [InlineData("explicitNull")]
    [InlineData("viewFilter")]
    [InlineData("rollupCondition")]
    public async Task WellFormedConditions_PreviewValid_Created(string kind)
    {
        object condition = kind switch
        {
            "nestedGroups" => new
            {
                all = new object[]
                {
                    new { field = "name", op = "isNotEmpty" },
                    new { any = new object[] { new { field = "qty", op = "gt", value = 1 }, new { all = new object[] { new { field = "location", op = "eq", value = "A" } } } } },
                },
            },
            "arrayValue" or "viewFilter" => new { field = "grade", op = "in", value = new[] { "opt_a", "opt_b" } },
            "numberValue" => new { field = "qty", op = "gte", value = 2.5 },
            "explicitNull" => new Dictionary<string, object?> { ["field"] = "name", ["op"] = "isEmpty", ["value"] = null },
            _ => new { any = new object[] { new { field = "kind", op = "in", value = new[] { "opt_repair" } }, new { field = "cycleDays", op = "gt", value = 30 } } },
        };
        var definition = kind == "rollupCondition"
            ? Definition(Equipment("ai-cond", new
            {
                code = "repairs", type = "rollup", label = "維修次數",
                config = new { rollup = new { sourceField = "care.equipment", function = "count", condition } },
            }), Care("ai-care"))
            : Definition(Conditional("ai-cond", condition, asViewFilter: kind == "viewFilter"));

        var preview = Ok(await Preview(definition));
        preview.GetProperty("valid").GetBoolean().Should().BeTrue(preview.GetRawText());
        Ok(await Create(definition));
        ModuleExists("ai-cond").Should().BeTrue();
    }

    /// <summary>#566：檢視篩選引用沒開可篩選的欄位，預覽就回 valid false（訊息帶模組、檢視名稱與欄位代號），不是等建立才擋。</summary>
    [Fact]
    public async Task Preview_ViewFilterOnUnfilterableField_Invalid_566()
    {
        var definition = Definition(Conditional("ai-cond", new { field = "name", op = "isNotEmpty" }, asViewFilter: true));

        var preview = Ok(await Preview(definition));
        preview.GetProperty("valid").GetBoolean().Should().BeFalse(preview.GetRawText());
        preview.GetProperty("errors").GetProperty("cond")[0].GetString().Should().Contain("甲乙").And.Contain("name").And.Contain("可篩選");
        (await Create(definition)).GetProperty("error").GetProperty("code").GetString().Should().Be(McpErrorCodes.Invalid);
        ModuleExists("ai-cond").Should().BeFalse();
    }

    private static object Conditional(string key, object condition, bool asViewFilter) => new
    {
        code = "cond", key, name = "條件", titleField = "name",
        rules = asViewFilter ? [] : new object[] { new { kind = "required", targets = new[] { "field:location" }, active = true, condition } },
        views = asViewFilter ? new object[] { new { name = "甲乙", columns = new[] { "name", "grade" }, filter = condition, isDefault = false } } : [],
        blocks = new[] { new { code = "main", label = "條件", collapsed = false, fields = new object[]
        {
            new { code = "name", type = "text", label = "名稱" },
            new { code = "location", type = "text", label = "地點" },
            new { code = "qty", type = "decimal", label = "數量", config = new { scale = 2 } },
            new { code = "grade", type = "enum", label = "等級", config = new { isFilterable = true }, options = new object[] { new { code = "a", label = "甲" }, new { code = "b", label = "乙" } } },
        } } },
    };

    /// <summary>審查 r2 M2：模組代號重複、模組是 null，範本驗證的錯誤照常回報（invalid 或 invalid_arguments），不是 internal_error。</summary>
    [Theory]
    [InlineData("duplicateCode")]
    [InlineData("nullModule")]
    public async Task BrokenStructure_ValidationError_NotInternalError(string kind)
    {
        object definition = kind == "duplicateCode"
            ? Definition(Equipment("ai-equip-a"), Equipment("ai-equip-b"))
            : new { modules = new object?[] { null } };

        foreach (var r in new[] { await Preview(definition), await Create(definition) })
        {
            if (Code(r) is null)
                r.GetProperty("data").GetProperty("valid").GetBoolean().Should().BeFalse(r.GetRawText());
            else
                Code(r).Should().BeOneOf([McpErrorCodes.Invalid, McpErrorCodes.InvalidArguments], r.GetRawText());
        }
        if (kind == "duplicateCode")
            Ok(await Preview(definition)).GetProperty("errors").TryGetProperty("equip", out _).Should().BeTrue();
        ModuleExists("ai-equip-a").Should().BeFalse();
    }

    /// <summary>審查 r2 M3：擴充模組（hostEntityKey 指已註冊的既有實體，沒有參照欄位）可預覽、可建成草稿。</summary>
    [Fact]
    public async Task ExtensionModule_PreviewValid_CreatedAsDraft()
    {
        var definition = Definition(new
        {
            code = "ext", key = "ai-ext", name = "設備擴充", kind = "extension", hostEntityKey = "test.entity", titleField = (string?)null,
            blocks = new[] { new { code = "main", label = "擴充", collapsed = false, fields = new[] { new { code = "memo", type = "text", label = "備註" } } } },
        });

        Ok(await Preview(definition)).GetProperty("valid").GetBoolean().Should().BeTrue();
        Ok(await Create(definition)).GetProperty("modules")[0].GetProperty("status").GetString().Should().Be("draft");
        Query(_app, db => db.Set<Module>().Single(m => m.Key == "ai-ext").HostEntityKey).Should().Be("test.entity");
    }

    /// <summary>審查 r1 M2：設定值型別不對（required 寫成字串）在實例化前就回 invalid_arguments、鍵指到該設定，不是 internal_error；什麼都不建。</summary>
    [Fact]
    public async Task ConfigScalarWrongType_InvalidArguments_NotInternalError()
    {
        var definition = Definition(Equipment("ai-equip", new { code = "x", type = "text", label = "型別錯", config = new { required = "yes" } }));

        foreach (var r in new[] { await Preview(definition), await Create(definition) })
        {
            Code(r).Should().Be(McpErrorCodes.InvalidArguments, r.GetRawText());
            Fields(r).TryGetProperty("modules[0].blocks[0].fields[2].config.required", out _).Should().BeTrue(r.GetRawText());
        }
        ModuleExists("ai-equip").Should().BeFalse();
        McpChildAudits().Should().BeEmpty();
    }

    /// <summary>
    /// 轉換時才會發現的值型別錯（查表的 asSystem 寫成字串，套件驗證只看是不是 true）：審查 r2 M1 起由參數層的試算轉換擋下，
    /// 預覽與建立都回 invalid_arguments、鍵到該欄位的 config，不是 internal_error；什麼都不建。
    /// （r1 M2 加在建立命令的保險仍在，現在被試算擋在前面，外部輸入到不了。）
    /// </summary>
    [Fact]
    public async Task ConversionTypeError_InvalidArguments_AtFieldConfig()
    {
        var rate = new
        {
            code = "rate", key = "ai-rate", name = "費率", titleField = "code",
            blocks = new[] { new { code = "main", label = "費率", collapsed = false, fields = new object[]
            {
                new { code = "code", type = "text", label = "代碼" },
                new { code = "factor", type = "decimal", label = "係數", config = new { scale = 6 } },
            } } },
        };
        var log = new
        {
            code = "log", key = "ai-log", name = "紀錄", titleField = "code",
            blocks = new[] { new { code = "main", label = "紀錄", collapsed = false, fields = new object[]
            {
                new { code = "code", type = "text", label = "代碼" },
                new { code = "factor", type = "decimal", label = "係數", config = new
                {
                    scale = 6, lookup = new { module = "rate", match = new[] { new { field = "rate.code", eq = "code" } }, value = "rate.factor", asSystem = "yes" },
                } },
            } } },
        };
        var definition = Definition(rate, log);
        foreach (var r in new[] { await Preview(definition), await Create(definition) })
        {
            Code(r).Should().Be(McpErrorCodes.InvalidArguments, r.GetRawText());
            Fields(r).TryGetProperty("modules[1].blocks[0].fields[1].config", out _).Should().BeTrue(r.GetRawText());
        }
        ModuleExists("ai-rate").Should().BeFalse();
        ModuleExists("ai-log").Should().BeFalse();
        McpChildAudits().Should().BeEmpty();
    }

    // ───────── 冪等與並行（審查 r1 S1）─────────

    /// <summary>不同 idempotencyKey 同時建同一個代碼：一個成功、一個 conflict；只有一個模組、子稽核只屬於成功那次。</summary>
    [Fact]
    public async Task ConcurrentSameKey_OneCreated_OneConflict()
    {
        await using var second = await ConnectAsync(_app, IssueToken(_app, "admin", AllScopes).Raw);
        // 審查 r2 S1、r3 S1：兩條連線先建好、兩個請求在同一個閘門前等著再同時送出，縮小送出的時間差；
        // 不保證兩者在服務端的競爭點（查代碼、寫入）真的重疊——可能其中一個先整筆完成，另一個走「代碼已存在」的預先檢查。
        // 這個測試保證的是：不論交錯順序，結果都是一個成功、一個 conflict，只有一個模組、子稽核只屬於成功那次
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new CountdownEvent(2);
        async Task<JsonElement> Racer(string idem, McpClient? client)
        {
            await Task.Yield();
            ready.Signal();
            await gate.Task;
            return await Create(Definition(Equipment("ai-equip")), idem, client);
        }
        var racers = new[] { Racer("k-race-1", null), Racer("k-race-2", second) };
        ready.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        gate.SetResult();
        var results = await Task.WhenAll(racers);

        results.Count(r => Code(r) is null).Should().Be(1, string.Join("\n", results.Select(r => r.GetRawText())));
        results.Count(r => Code(r) == McpErrorCodes.Conflict).Should().Be(1, string.Join("\n", results.Select(r => r.GetRawText())));
        Query(_app, db => db.Set<Module>().Count(m => m.Key == "ai-equip")).Should().Be(1);
        var success = Audits("mcp.createModulesFromDefinition").Should().ContainSingle(a => a.Result == AuditResult.Success).Subject;
        McpChildAudits().Should().OnlyContain(a => a.RequestId == success.RequestId);
        McpChildAudits().Count(a => a.Action == "module.create").Should().Be(1);
    }

    /// <summary>同一個 idempotencyKey 改送不同內容：idempotency_key_reused，不多出模組也不多子稽核。</summary>
    [Fact]
    public async Task SameIdempotencyKey_DifferentDefinition_Reused_NothingMore()
    {
        const string idem = "k-reuse-definition";
        Ok(await Create(Definition(Equipment("ai-equip")), idem));
        var childrenBefore = McpChildAudits().Count;

        var r = await Create(Definition(Equipment("ai-equip2")), idem);

        Code(r).Should().Be(McpErrorCodes.IdempotencyKeyReused, r.GetRawText());
        ModuleExists("ai-equip2").Should().BeFalse();
        Query(_app, db => db.Set<Module>().Count(m => m.Key == "ai-equip")).Should().Be(1);
        McpChildAudits().Count.Should().Be(childrenBefore);
    }

    // ───────── AC-23 不留半成品 ─────────

    /// <summary>AC-23：第二個模組的公式在實例化時才失敗（驗證器只查引用，語法由設計器指令判斷）：回錯誤、第一個模組也不存在、沒有子稽核列。</summary>
    [Fact]
    public async Task Create_SecondModuleFailsDuringInstantiation_NothingLeft_NoChildAudits()
    {
        var definition = Definition(Equipment("ai-equip"), Care("ai-care", formula: "DATEADD({careDate}, {cycleDays}"));
        Ok(await Preview(definition)).GetProperty("valid").GetBoolean().Should().BeTrue("前提：驗證器擋不到，要到實例化才失敗");

        var r = await Create(definition);

        Code(r).Should().Be(McpErrorCodes.Invalid, r.GetRawText());
        Fields(r).EnumerateObject().Select(p => p.Name).Should().Contain(n => n.StartsWith("care.nextDate."));
        ModuleExists("ai-equip").Should().BeFalse();
        ModuleExists("ai-care").Should().BeFalse();
        McpChildAudits().Should().BeEmpty();
        Audits("mcp.createModulesFromDefinition").Should().ContainSingle().Which.Result.Should().NotBe(AuditResult.Success);
    }

    // ───────── AC-24 大小上限 ─────────

    /// <summary>AC-24：design.maxModulesPerPackage 設 1，兩個模組的定義回 invalid（鍵 modules、訊息帶上限）；預覽 valid false。</summary>
    [Fact]
    public async Task ModuleLimitPolicy_TwoModules_Invalid()
    {
        SetPolicy(_app, PolicyCatalog.DesignMaxModulesPerPackage, "1");
        var definition = Definition(Equipment("ai-equip"), Care("ai-care"));

        var r = await Create(definition);
        Code(r).Should().Be(McpErrorCodes.Invalid, r.GetRawText());
        Fields(r).GetProperty("modules").GetString().Should().Contain("1");
        var preview = Ok(await Preview(definition));
        preview.GetProperty("valid").GetBoolean().Should().BeFalse();
        preview.GetProperty("errors").TryGetProperty("modules", out _).Should().BeTrue();
        ModuleExists("ai-equip").Should().BeFalse();

        Ok(await Create(Definition(Equipment("ai-equip"))));
    }

    /// <summary>
    /// 審查 r3 S2：超過設計上限（每個模組的欄位數）時不進試算，只回上限錯誤（建立 invalid、預覽 valid false）；
    /// 定義裡會被丟掉的查表鍵不會出現在錯誤裡（沒試算）。上限放寬後同一份定義才由試算回 invalid_arguments。
    /// </summary>
    [Fact]
    public async Task OverFieldLimit_NoProbe_LimitErrorOnly()
    {
        SetPolicy(_app, PolicyCatalog.DesignMaxFieldsPerModule, "2");
        var definition = RateAndLog(new
        {
            scale = 6,
            lookup = new { module = "rate", match = new[] { new { field = "rate.code", eq = "code" } }, value = "rate.factor", date = new { field = "rate.effective", onOrBefore = "on", timezone = "UTC" } },
        });

        var created = await Create(definition);
        Code(created).Should().Be(McpErrorCodes.Invalid, created.GetRawText());
        created.GetRawText().Should().NotContain("timezone");
        var preview = Ok(await Preview(definition));
        preview.GetProperty("valid").GetBoolean().Should().BeFalse();
        preview.GetProperty("errors").EnumerateObject().Should().NotBeEmpty().And.OnlyContain(e => !e.Name.Contains("timezone"));
        ModuleExists("ai-log").Should().BeFalse();

        SetPolicy(_app, PolicyCatalog.DesignMaxFieldsPerModule, "50");
        var probed = await Preview(definition);
        Code(probed).Should().Be(McpErrorCodes.InvalidArguments, probed.GetRawText());
    }

    /// <summary>權限：只有設計器讀取的人（沒有新增權）預覽與建立都回 forbidden，探不到代碼存不存在。</summary>
    [Fact]
    public async Task DesignerReadOnly_Forbidden()
    {
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege { UserId = UserId, ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanEdit = true });
            db.SaveForTests();
        }
        await using var client = await ConnectAsync(_app, IssueToken(_app, UserId, McpScopes.Join([McpScopes.DesignRead, McpScopes.DesignWrite])).Raw);

        Code(await Call("preview_module_definition", new { definition = Definition(Equipment("ai-equip")) }, client)).Should().Be(McpErrorCodes.Forbidden);
        Code(await Create(Definition(Equipment("ai-equip")), client: client)).Should().Be(McpErrorCodes.Forbidden);
        ModuleExists("ai-equip").Should().BeFalse();

        // #275 S1：沒有新增權就不試算——會被試算找到的鍵（有權限時是 invalid_arguments）也只回 forbidden
        var ignored = Definition(Equipment("ai-equip"), Care("ai-care",
            equipmentConfig: new { refTarget = new { kind = "module", key = "equip", filter = "x" }, required = true }));
        Code(await Preview(ignored)).Should().Be(McpErrorCodes.InvalidArguments, "有新增權時這份定義由試算擋下");
        Code(await Call("preview_module_definition", new { definition = ignored }, client)).Should().Be(McpErrorCodes.Forbidden);
        Code(await Create(ignored, client: client)).Should().Be(McpErrorCodes.Forbidden);
    }

    /// <summary>
    /// #275 審查 M2：新增權被收回後，試算被拒，但外殼的順序不變——同 key 同內容照樣回放（§7.6）、同 key 不同內容回 idempotency_key_reused，
    /// 換新的 key 才是 forbidden；都不多出模組。
    /// </summary>
    [Fact]
    public async Task AddPermissionRevoked_ReplayAndKeyReuse_BeforeForbidden()
    {
        void Grant(bool canAdd)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var row = db.Set<UserProgramPrivilege>().SingleOrDefault(p => p.UserId == UserId && p.ProgramCode == SystemProgramCodes.Designer);
            if (row is null) db.Set<UserProgramPrivilege>().Add(row = new UserProgramPrivilege { UserId = UserId, ProgramCode = SystemProgramCodes.Designer });
            (row.CanRead, row.CanEdit, row.CanAdd) = (true, true, canAdd);
            db.SaveForTests();
        }

        const string idem = "k-revoked-definition";
        var definition = Definition(Equipment("ai-equip"));
        Grant(canAdd: true);
        await using var client = await ConnectAsync(_app, IssueToken(_app, UserId, McpScopes.Join([McpScopes.DesignRead, McpScopes.DesignWrite])).Raw);
        var first = Ok(await Create(definition, idem, client));
        Grant(canAdd: false);

        Ok(await Create(definition, idem, client)).GetProperty("modules").GetRawText().Should().Be(first.GetProperty("modules").GetRawText());
        Code(await Create(Definition(Equipment("ai-equip2")), idem, client)).Should().Be(McpErrorCodes.IdempotencyKeyReused);
        Code(await Create(Definition(Equipment("ai-equip2")), client: client)).Should().Be(McpErrorCodes.Forbidden);
        ModuleExists("ai-equip2").Should().BeFalse();
        Query(_app, db => db.Set<Module>().Count(m => m.Key == "ai-equip")).Should().Be(1);
    }

    // ───────── AC-25 從零起草兩個模組（實機的模擬） ─────────

    /// <summary>
    /// AC-25（[manual] 的整合測試模擬）：兩把權杖（代表 Claude Code 與 Codex 兩個 client）各從零起草設備與保養紀錄；
    /// 設計器看到的區塊、欄位、選項、規則、檢視與定義一致；人按「啟用」後 list_modules 出現。實機 client 部分未在這裡驗證。
    /// </summary>
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public async Task FromScratch_TwoModules_DesignerMatchesDefinition_ActivateShowsInMenu(string client)
    {
        await using var ai = await ConnectAsync(_app, IssueToken(_app, "admin", AllScopes).Raw);
        var (equipKey, careKey) = ($"{client}-equip", $"{client}-care");

        Ok(await Create(Definition(Equipment(equipKey), Care(careKey)), client: ai));

        var care = await JsonOf(await _admin.GetAsync($"{Base}/modules/{careKey}"));
        care.GetProperty("status").GetString().Should().Be("Draft");
        var block = care.GetProperty("blocks").EnumerateArray().Should().ContainSingle().Subject;
        block.GetProperty("label").GetProperty("zh-TW").GetString().Should().Be("保養");
        var fields = block.GetProperty("fields").EnumerateArray().ToList();
        fields.Select(f => (f.GetProperty("label").GetProperty("zh-TW").GetString(), f.GetProperty("type").GetString())).Should().Equal(
            ("保養單號", "autonumber"), ("設備", "reference"), ("保養類別", "enum"), ("保養日期", "date"), ("保養週期（天）", "integer"),
            ("下次保養日", "formula"), ("備註", "textarea"));
        fields[2].GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetProperty("zh-TW").GetString())
            .Should().Equal("定期保養", "維修");
        fields[1].GetProperty("config").GetProperty("required").GetBoolean().Should().BeTrue();
        care.GetProperty("titleFieldId").GetInt64().Should().Be(fields[0].GetProperty("id").GetInt64());
        var equipModuleKey = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{equipKey}"))).GetProperty("key").GetString();
        fields[1].GetProperty("config").GetProperty("refTarget").GetProperty("key").GetString().Should().Be(equipModuleKey);

        var rules = await JsonOf(await _admin.GetAsync($"{Base}/modules/{careKey}/rules"));
        rules.EnumerateArray().Should().ContainSingle().Which.GetProperty("kind").GetString().Should().Be("required");
        var careId = care.GetProperty("id").GetInt64();
        Query(_app, db => db.Set<ListView>().Where(v => v.ModuleId == careId && v.OwnerUserId == null).Select(v => v.IsDefault).ToList())
            .Should().Equal(true);

        await Activate(_admin, equipKey);
        await Activate(_admin, careKey);
        var listed = Ok(await Call("list_modules", new { }, ai)).GetRawText();
        listed.Should().Contain(equipKey).And.Contain(careKey);
    }
}
