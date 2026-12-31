using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using DynamicModules.TestSupport;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整合卸除（s2e 設計 §4.15；驗收 T-B8）。刪除夥伴 Y 時，X 的整合 fromY（欄位 job.req、job.reqLine（derive → job.req）、夥伴觸發事件 pe-make、
/// 整合自己宣告的檢查、履約來源列）沒有歷史資料就同一交易卸除；有就 409 IntegrationHistory；集合外的使用者引用照常阻擋。
/// </summary>
[Trait("Category", "Postgres")]
public class PartnerUninstallTests : PartnerEventTestKit
{
    internal const string CheckCode = "pe-job-trace";

    /// <summary>fromY 多宣告一個引用整合欄位的檢查（跟著卸除，不算阻擋）；不宣告 toZ。</summary>
    internal static string XWithCheck() => P.Swap(P.XPackage(toZ: false), "\"traceTotals\": [ { \"target\"", $$"""
        "checks": [ { "code": "{{CheckCode}}", "name": { "zh-TW": "追溯列數" }, "active": true, "module": "job", "groupBy": ["job.no"],
                      "function": "count", "field": null, "where": { "all": [ { "field": "job.reqLine", "op": "isNotEmpty" } ] },
                      "assert": { "op": "lte", "limit": { "const": 1000 } }, "message": { "zh-TW": "追溯列數過多" } } ],
        "traceTotals": [ { "target"
        """);

    private async Task<HttpResponseMessage> DeleteYAsync()
    {
        await CloseAsync(P.Y);
        return await DeleteAppAsync(P.Y);
    }

    private async Task<long> FieldIdAsync(string module, string label) => long.Parse((await KeyAsync(module, label))[2..]);

    private bool EventExists(string key) => Db(db => db.Set<ModuleEvent>().Any(e => e.Key == key));

    [Fact]
    public async Task DeletePartner_NoHistory_Uninstalls_ReopenReinstalls()   // T-B8(1)、T-B8(6) 改成卸除
    {
        await SetupAsync(x: XWithCheck(), withZ: false);
        (await FieldsByLabel(Admin, P.Job)).Keys.Should().Contain(["來源申請單", "來源申請明細"]);

        await CloseAsync(P.Y);
        var check = await DeleteCheckAsync(P.Y);
        check.GetProperty("canDelete").GetBoolean().Should().BeTrue(check.ToString());
        var res = await DeleteAppAsync(P.Y);   // 只關閉、沒有刪除前另做任何停用
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        (await FieldsByLabel(Admin, P.Job)).Keys.Should().NotContain("來源申請單").And.NotContain("來源申請明細");
        EventExists(P.Make).Should().BeFalse();
        Db(db => db.Set<ModuleCheck>().Any(c => c.Key == CheckCode)).Should().BeFalse();
        Db(db => db.Set<TraceTotalSource>().Count()).Should().Be(0);
        var row = Integration(P.FromY);
        (row.Installed, row.Status).Should().Be((false, IntegrationStatus.Waiting));
        IntegrationItems.TryParse(row.ItemsJson)!.Fields.Should().BeEmpty();

        // 再從套件開 Y：調和重新安裝
        await ImportAsync(P.YPackage());
        await OpenAsync(P.Y);
        Integration(P.FromY).Status.Should().Be(IntegrationStatus.Active);
        (await FieldsByLabel(Admin, P.Job)).Keys.Should().Contain(["來源申請單", "來源申請明細"]);
        EventExists(P.Make).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletePartner_WithHistory_IntegrationHistory409(bool softDeletedValue)   // T-B8(2)
    {
        await SetupAsync(withZ: false);
        var job = await CreateAsync(P.Job, new() { ["qty"] = 1 });
        string expected;
        if (softDeletedValue)
        {
            var reqLine = await KeyAsync(P.Job, "來源申請明細");
            Db(db =>
            {
                var r = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == job);
                r.ValuesJson = r.ValuesJson.TrimEnd('}') + $",\"{reqLine}\":\"999\"}}";
                r.DeleteFlag = true;
                return 0;
            });
            expected = "欄位「來源申請明細」有 1 筆值";
        }
        else
        {
            Db(db =>
            {
                db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == job).DeleteFlag = true;
                db.Set<EventFact>().Add(new EventFact { EventKey = P.Make, EffectCode = "create", SourceRecordId = 1, ItemKey = 1, TargetRecordId = job, OperationId = "x", CreatedTime = new DateTime(2030, 1, 1) });
                return 0;
            });
            expected = "自動動作「核准建作業」有 1 筆連動紀錄";
        }

        var res = await DeleteYAsync();
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("integrationHistory").And.Contain($"「擁有者（測試）」的整合「參照申請單」已有資料（{expected}），不能刪除；只能關閉");
        (await DeleteCheckAsync(P.Y)).ToString().Should().Contain(expected);
        // 什麼都沒刪
        Integration(P.FromY).Installed.Should().BeTrue();
        EventExists(P.Make).Should().BeTrue();
        (await Admin.GetAsync($"{Apps}/{P.Y}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeleteOwner_RemovesItsPartnerSourcedEvent()   // T-B8(3)
    {
        await SetupAsync(withZ: false);
        EventExists(P.Make).Should().BeTrue();
        await CloseAsync(P.X);
        var res = await DeleteAppAsync(P.X);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        EventExists(P.Make).Should().BeFalse();
        // Y 不受影響：照常建單、核准
        var kind = await KindAsync("甲", "建");
        var req = await ReqAsync("U-1", (kind, 1));
        (await SetStatusAsync(P.Req, req.Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UserReferences_OutsideSet_Block_PreviewMatchesDelete()   // T-B8(5)
    {
        await SetupAsync(x: XWithCheck(), withZ: false);
        var reqLine = await FieldIdAsync(P.Job, "來源申請明細");
        async Task<JsonElement> Created(Task<HttpResponseMessage> call)
        {
            var r = await call;
            r.StatusCode.Should().Be(HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
            return await JsonOf(r);
        }
        var view = await Created(Admin.PostAsJsonAsync($"{Base}/modules/{P.Job}/views", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "欄" }, shared = true, columns = new[] { reqLine }, filter = (object?)null,
            sort = Array.Empty<object>(), isDefault = false
        }));
        var filtered = await Created(Admin.PostAsJsonAsync($"{Base}/modules/{P.Job}/views", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "篩" }, shared = true, columns = new[] { await FieldIdAsync(P.Job, "no") },
            filter = new { all = new[] { new { field = reqLine, op = "isNotEmpty" } } }, sort = Array.Empty<object>(), isDefault = false
        }));
        var report = await Admin.PostAsJsonAsync($"{Base}/reports", new
        {
            name = "追溯",
            definition = new Dictionary<string, object?>
            {
                ["version"] = 1, ["mainModuleKey"] = P.Job, ["child"] = null,
                ["columns"] = new object[] { new { source = "main", fieldId = reqLine, viaFieldId = (long?)null } },
                ["groups"] = Array.Empty<object>(),
                ["measures"] = new object[] { new { id = "n", kind = "countMain", field = (object?)null, condition = (object?)null } },
                ["filters"] = Array.Empty<object>(), ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table"
            }
        });
        report.StatusCode.Should().Be(HttpStatusCode.Created, await report.Content.ReadAsStringAsync());
        var reportId = (await JsonOf(report)).GetProperty("id").GetInt64();

        static List<string> Kinds(JsonElement body) =>
            body.GetProperty("blockers").EnumerateArray().Select(b => $"{b.GetProperty("kind").GetString()}#{(b.TryGetProperty("id", out var id) ? id.ToString() : "")}").Order().ToList();

        await CloseAsync(P.Y);
        var preview = Kinds(await DeleteCheckAsync(P.Y));
        preview.Should().BeEquivalentTo([$"view#{view.GetProperty("id")}", $"view#{filtered.GetProperty("id")}", $"report#{reportId}"],
            "整合自己的檢查、derive、欄位啟用狀態都不算阻擋");
        var res = await DeleteAppAsync(P.Y);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Kinds(await JsonOf(res)).Should().Equal(preview);
        Integration(P.FromY).Installed.Should().BeTrue();

        // 移除那三項：只剩一個使用者規則引用整合欄位 → 409，預檢與執行相同
        (await Admin.DeleteAsync($"{Base}/views/{view.GetProperty("id")}")).IsSuccessStatusCode.Should().BeTrue();
        (await Admin.DeleteAsync($"{Base}/views/{filtered.GetProperty("id")}")).IsSuccessStatusCode.Should().BeTrue();
        (await Admin.DeleteAsync($"{Base}/reports/{reportId}")).IsSuccessStatusCode.Should().BeTrue();
        var note = await FieldIdAsync(P.Job, "note");
        (await Admin.PutAsJsonAsync($"{Base}/modules/{P.Job}/rules", new
        {
            rules = new[]
            {
                new { kind = "required", condition = new { all = new[] { new { field = reqLine, op = "isNotEmpty" } } }, targets = new[] { $"field:{note}" },
                      message = (object?)null, active = true }
            }
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var rulePreview = Kinds(await DeleteCheckAsync(P.Y));
        rulePreview.Should().ContainSingle().Which.Should().StartWith("rule#");
        var ruleRes = await DeleteAppAsync(P.Y);
        ruleRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Kinds(await JsonOf(ruleRes)).Should().Equal(rulePreview);

        // 規則拿掉後刪除成功
        (await Admin.PutAsJsonAsync($"{Base}/modules/{P.Job}/rules", new { rules = Array.Empty<object>() })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DeleteAppAsync(P.Y)).StatusCode.Should().Be(HttpStatusCode.OK);
        Integration(P.FromY).Status.Should().Be(IntegrationStatus.Waiting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorruptDeclaration_ReportsCorrupt_NotHistory(bool declarations)   // 代做 #6：宣告讀不到時明確說「宣告損壞」，不冒充已有資料
    {
        await SetupAsync(withZ: false);
        await CloseAsync(P.Y);
        Db(db =>
        {
            if (declarations) db.Set<App>().Single(a => a.Key == P.X).IntegrationsJson = "{ broken";
            else db.Set<AppIntegration>().Single(x => x.Code == P.FromY).ItemsJson = "{ broken";
            return 0;
        });
        var preview = (await DeleteCheckAsync(P.Y)).ToString();
        preview.Should().Contain("宣告損壞").And.NotContain("已有資料");
        var res = await DeleteAppAsync(P.Y);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("integrationHistory").And.Contain("「擁有者（測試）」的整合「fromY」宣告損壞");
        Integration(P.FromY).Installed.Should().BeTrue();
    }

    [Fact]
    public async Task ApprovalFlowReferencingIntegrationField_BlocksUninstall()   // 修正輪 1 必修 3：卸除沿用完整欄位規劃
    {
        await SetupAsync(withZ: false);
        var reqLine = await FieldIdAsync(P.Job, "來源申請明細");
        var open = long.Parse((await OptionAsync(P.Job, "status", "進行"))[4..]);
        var when = JsonSerializer.SerializeToElement(new { all = new[] { new { field = reqLine, op = "isNotEmpty" } } });
        Db(db =>
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == P.Job).Id;
            var flow = new ApprovalFlow { Key = "pe-job-flow", NameI18n = new(), ModuleId = moduleId, ToOptionId = open, Priority = 1, Active = true,
                                          CreatedUserId = "admin", CreatedTime = new DateTime(2030, 1, 1) };
            db.Add(flow);
            db.SaveForTests();
            var version = new ApprovalFlowVersion
            {
                FlowId = flow.Id, Version = 1, CreatedBy = "admin", CreatedTime = new DateTime(2030, 1, 1),
                Definition = new DynamicModules.Domain.Approvals.ApprovalDefinition(DynamicModules.Domain.Approvals.ApprovalShapes.Sequence, when, null, null,
                    [new("mgr", new(), null, new(DynamicModules.Domain.Approvals.ApprovalSources.Manager, Level: 1),
                         DynamicModules.Domain.Approvals.ApprovalModes.Any, [], null, DynamicModules.Domain.Approvals.ApprovalOnEmpty.Fallback)])
            };
            db.Add(version);
            db.SaveForTests();
            flow.CurrentVersionId = version.Id;
            return 0;
        });

        await CloseAsync(P.Y);
        var preview = await DeleteCheckAsync(P.Y);
        preview.GetProperty("canDelete").GetBoolean().Should().BeFalse(preview.ToString());
        preview.ToString().Should().Contain("approvalFlow");
        var res = await DeleteAppAsync(P.Y);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        Integration(P.FromY).Installed.Should().BeTrue();
    }

    /// <summary>
    /// fromY 另貢獻兩個指向內建品項主檔的參照欄位（作業上、作業明細上），X 多一個作業明細模組。品項主檔不隨 Y 刪除，
    /// 經這兩個整合欄位讀主檔的引用只有整合層的卸除規劃看得到（模組層看不到被刪的欄位）。
    /// </summary>
    private static string XWithMasterRefs() =>
        P.Swap(P.Swap(P.Swap(P.XPackage(toZ: false),
            "\"name\": { \"zh-TW\": \"擁有者（測試）\" } }",
            "\"name\": { \"zh-TW\": \"擁有者（測試）\" }, \"requires\": { \"masters\": [ { \"id\": \"item\", \"modules\": [\"item\"] } ] } }"),
            "{ \"module\": \"job\", \"block\": \"main\", \"code\": \"req\",",
            """
            { "module": "job", "block": "main", "code": "mat", "type": "reference", "label": { "zh-TW": "材料" },
              "config": { "refTarget": { "kind": "module", "app": "item", "key": "item" } } },
            { "module": "job-line", "block": "main", "code": "mat", "type": "reference", "label": { "zh-TW": "明細材料" },
              "config": { "refTarget": { "kind": "module", "app": "item", "key": "item" } } },
            { "module": "job", "block": "main", "code": "req",
            """),
            $"{{ \"code\": \"job\", \"key\": \"{P.Job}\"",
            $$"""
            { "code": "job-line", "key": "{{JobLine}}", "name": { "zh-TW": "作業明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "job", "type": "reference", "label": { "zh-TW": "job" }, "config": { "refTarget": { "kind": "module", "key": "job" }, "relation": "detail" } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} } ] } ] },
            { "code": "job", "key": "{{P.Job}}"
            """);

    private const string JobLine = "pe-job-line";

    /// <summary>
    /// 修正輪 2 必修 4：留存模組（作業）上的使用者事件經整合欄位讀主檔——from.via（via＝作業.材料）、eachWhere（via＝作業明細.明細材料）。
    /// 卸除整合會刪掉這兩個欄位，事件就壞了：預檢 canDelete=false，DELETE 409，整合保持已安裝。
    /// </summary>
    [Theory]
    [InlineData("via")]
    [InlineData("eachWhere")]
    public async Task UserEventReadingThroughIntegrationField_BlocksUninstall(string kind)
    {
        await SetupAsync(x: XWithMasterRefs(), withZ: false);
        var target = await CreateModule(Admin);
        var text = await AddField(Admin, target, "text");
        await Activate(Admin, target);
        var title = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{target}"))).GetProperty("titleFieldId").GetInt64();
        var itemName = await FieldIdAsync("master-item", "名稱");
        object effect = kind == "via"
            ? new
            {
                code = "mk", kind = "create", targetModuleKey = target,
                set = new object[]
                {
                    new { to = title, @const = "T" },
                    new { to = text.Id, from = new { side = "header", fieldId = itemName, viaFieldId = await FieldIdAsync(P.Job, "材料") } }
                }
            }
            : new
            {
                code = "mk", kind = "create", targetModuleKey = target, each = JobLine,
                eachWhere = new[]
                {
                    new
                    {
                        viaFieldId = await FieldIdAsync(JobLine, "明細材料"), fieldId = await FieldIdAsync("master-item", "品項類型"),
                        optionIds = new[] { long.Parse((await OptionAsync("master-item", "品項類型", "實物"))[4..]) }
                    }
                },
                set = new object[] { new { to = title, @const = "T" } }
            };
        var save = await Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "經整合欄位讀主檔" },
            sourceModuleKey = P.Job, active = true,
            definition = new { trigger = new { on = "create" }, effects = new[] { effect } }
        });
        save.StatusCode.Should().Be(HttpStatusCode.Created, await save.Content.ReadAsStringAsync());

        await CloseAsync(P.Y);
        var preview = await DeleteCheckAsync(P.Y);
        preview.GetProperty("canDelete").GetBoolean().Should().BeFalse(preview.ToString());
        var res = await DeleteAppAsync(P.Y);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        Integration(P.FromY).Installed.Should().BeTrue();
        (await FieldsByLabel(Admin, P.Job)).Keys.Should().Contain("材料");
    }
}
