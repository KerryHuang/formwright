using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Mcp;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    /// <summary>執行紀錄只由計畫寫入（T-P30）。</summary>
    [Trait("Category", "Postgres")]
    public sealed class RunLog : PlanReorderTests
    {
        private const string Immutable = "PlanRunImmutable", Restricted = "PlanRunLogRestricted";

        private async Task<string> StoredAsync(long run) => await Task.FromResult(Db(db =>
        {
            var parent = run.ToString();
            var ids = db.Set<DynamicModules.Domain.Entities.Dynamic.RecordIndex>().Where(i => i.RefKey == parent).Select(i => i.RecordId).ToList();
            return string.Join("\n", db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.Id == run || ids.Contains(r.Id)).OrderBy(r => r.Id)
                .Select(r => new { r.Id, r.ValuesJson, r.DeleteFlag }).ToList().Select(r => $"{r.Id} {R.Text(r.ValuesJson)} {r.DeleteFlag}"));
        }));

        /// <summary>T-P30：主管與系統管理員直接寫入都被擋；只有備註改得動；自帶結果的新增不執行計畫。</summary>
        [Fact]
        public async Task TP30_DirectWrites_Rejected_NoteEditable()
        {
            await OpenAsync();
            var item = await ItemAsync("螺絲包", 200, 500);
            var (h, l) = (await KeysAsync(Run), await KeysAsync(RunLine));
            foreach (var c in new[] { App.AsUser(Manager), Admin })
            {
                await RejectedAsync(await PostRunAsync(c, new() { [h["檢查項數"]] = 5 }), HttpStatusCode.Conflict, Immutable);
                await RejectedAsync(await c.PostAsJsonAsync($"{Base}/modules/{Run}/records", new { values = new { }, details = new Dictionary<string, object[]> { [RunLine] = [new { values = new Dictionary<string, object> { [l["品項"]] = item } }] } }),
                    HttpStatusCode.Conflict, Immutable);
            }
            await NothingHappenedAsync();

            var run = R.Id(await R.OkAsync(await PostRunAsync(Admin, new() { [h["備註"]] = "月初盤點前" })));
            var before = await StoredAsync(run);
            before.Should().Contain("月初盤點前");
            foreach (var c in new[] { App.AsUser(Manager), Admin })
            {
                var record = await JsonOf(await c.GetAsync($"{Base}/records/{run}"));
                var version = record.GetProperty("rowVersion").GetString();
                var line = record.GetProperty("details").GetProperty(RunLine)[0];
                Task<HttpResponseMessage> Put(object values, object? rows = null) => c.PutAsJsonAsync($"{Base}/records/{run}",
                    new { values, rowVersion = version, details = rows is null ? null : new Dictionary<string, object> { [RunLine] = new[] { rows } } });
                await RejectedAsync(await Put(new Dictionary<string, object> { [h["產生請購張數"]] = 9 }), HttpStatusCode.Conflict, Immutable);
                await RejectedAsync(await Put(new Dictionary<string, object> { [h["請購單號"]] = "PR-X" }), HttpStatusCode.Conflict, Immutable);
                await RejectedAsync(await Put(new { }, new { id = R.Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [l["建議數量"]] = 1 } }), HttpStatusCode.Conflict, Immutable);
                await RejectedAsync(await Put(new { }, new { values = new Dictionary<string, object> { [l["品項"]] = item } }), HttpStatusCode.Conflict, Immutable);
                await RejectedAsync(await Put(new { }, new { id = R.Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new { }, deleted = true }), HttpStatusCode.Conflict, Immutable);
                var deleted = await c.DeleteAsync($"{Base}/records/{run}?rowVersion={version}");
                if (c == Admin) await RejectedAsync(deleted, HttpStatusCode.Conflict, Immutable);
                else deleted.IsSuccessStatusCode.Should().BeFalse();
                (await c.PostAsJsonAsync($"{Base}/records/{run}/copy", new { })).IsSuccessStatusCode.Should().BeFalse();
                using var csv = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes("備註\r\n匯入\r\n")), "file", "a.csv" } };
                (await c.PostAsync($"{Base}/modules/{Run}/import?commit=true", csv)).IsSuccessStatusCode.Should().BeFalse();
            }
            (await StoredAsync(run)).Should().Be(before);
            (await ListAsync(Run)).Should().ContainSingle();

            await OkAsync(await Rig.PutAsync(App.AsUser(Manager), run, new() { [h["備註"]] = "改過的備註" }));
            (await StoredAsync(run)).Replace("改過的備註", "月初盤點前", StringComparison.Ordinal).Should().Be(before, "只有備註變了");
            // 被結果引用的品項不能刪
            (await TryDeleteAsync(item)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        /// <summary>
        /// 執行的人對備註沒有寫入權時，新增帶的備註不能存進去：紀錄由系統身分寫入，所以要先用本人的權限檢查（和一般新增相同，忽略沒有寫入權的欄位）。
        /// 修改走一般路徑，也改不動；有寫入權的人照常。
        /// </summary>
        [Theory]
        [InlineData("hidden")]
        [InlineData("readOnly")]
        [InlineData("designer-readOnly")]
        [InlineData("designer-readOnly-admin")]
        [InlineData(null)]
        public async Task Note_FollowsTheRunnersFieldPermission(string? access)
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var c = access == "designer-readOnly-admin" ? Admin : App.AsUser(Manager);
            var h = await KeysAsync(Run);
            // 設計者把備註欄本身設成唯讀：對誰都不能填，和一般模組的唯讀欄位一樣
            if (access?.StartsWith("designer", StringComparison.Ordinal) == true)
                Db(db =>
                {
                    var id = FieldId(h["備註"]);
                    var f = db.Set<DynamicModules.Domain.Entities.Dynamic.Field>().Single(x => x.Id == id);
                    f.Config = f.Config with { ReadOnly = true };
                    return db.SaveForTests();
                });
            var groups = Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.UserGroupMapping>().Where(m => m.UserId == Manager).Select(m => m.GroupId).ToList());
            if (access is "hidden" or "readOnly")
                Db(db =>
                {
                    foreach (var g in groups)
                        db.Add(new DynamicModules.Domain.Entities.Dynamic.FieldPermission
                        {
                            FieldId = FieldId(h["備註"]), GroupId = g,
                            Access = access == "hidden" ? DynamicModules.Domain.Entities.Dynamic.FieldAccess.Hidden : DynamicModules.Domain.Entities.Dynamic.FieldAccess.ReadOnly,
                        });
                    return db.SaveForTests();
                });

            var run = R.Id(await R.OkAsync(await PostRunAsync(c, new() { [h["備註"]] = "不該存進去" })));
            var stored = await StoredAsync(run);
            if (access is null) stored.Should().Contain("不該存進去");
            else stored.Should().NotContain("不該存進去");
            await Rig.PutAsync(c, run, new() { [h["備註"]] = "事後再改" });
            if (access is null) (await StoredAsync(run)).Should().Contain("事後再改");
            else (await StoredAsync(run)).Should().NotContain("事後再改");
        }

        /// <summary>T-P30：系統身分（事件效果、外部資料餵入共用的寫入器）與 MCP 也擋。</summary>
        [Fact]
        public async Task TP30_SystemIdentityAndMcp_Rejected()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var h = await KeysAsync(Run);
            var run = (await RunAsync()).Id;
            var before = await StoredAsync(run);
            JsonElement? Json(object v) => JsonSerializer.SerializeToElement(v);
            async Task<ServiceResult> SystemAsync(Func<EffectWriter, Task<ServiceResult>> write)
            {
                using var scope = App.Services.CreateScope();
                return await write(scope.ServiceProvider.GetRequiredService<EffectWriter>());
            }
            foreach (var (name, result) in new[]
            {
                ("自帶值新增", await SystemAsync(w => w.CreateAsync("admin", Run, new() { [h["檢查項數"]] = Json(1) }, null, CancellationToken.None))),
                ("空白新增", await SystemAsync(w => w.CreateAsync("admin", Run, [], null, CancellationToken.None))),
                ("修改", await SystemAsync(w => w.UpdateAsync(run, new() { [h["檢查項數"]] = Json(7) }, CancellationToken.None))),
                ("刪除", await SystemAsync(w => w.DeleteAsync("admin", run, Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == run).RowVersion), CancellationToken.None))),
            })
                (result.IsConflict, result.Code).Should().Be((true, Immutable), $"{name}：{result.Code}");

            Mcp.McpTestKit.EnableMcp(App);
            Mcp.McpTestKit.EnsureUser(App, Manager, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
            await using var mcp = await Mcp.McpTestKit.ConnectAsync(App, Mcp.McpTestKit.IssueToken(App, Manager, McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);
            var version = (await Rig.GetAsync(run)).GetProperty("rowVersion").GetString();
            var updated = (await mcp.CallToolAsync("update_record", new Dictionary<string, object?>
            {
                ["recordId"] = run, ["rowVersion"] = version, ["idempotencyKey"] = "k-" + Guid.NewGuid().ToString("N"),
                ["values"] = new Dictionary<string, object?> { [h["備註"]] = "經 AI 改的", [h["檢查項數"]] = 99 },
            })).StructuredContent!.Value;
            updated.TryGetProperty("error", out _).Should().BeTrue(updated.GetRawText());
            updated.GetRawText().Should().Contain(Immutable);
            (await StoredAsync(run)).Should().Be(before, "整份表頭與明細都不變，備註也沒存進去");
            (await Rig.GetAsync(run)).GetProperty("rowVersion").GetString().Should().Be(version);
        }

        /// <summary>
        /// T-P30：一次送很多列（系統沒有跨單據的批次修改 API，改多列就是同一個請求）、MCP 自帶結果的新增與刪除，都擋下、什麼都不留。
        /// 不針對單一筆的寫入路由固定成清單：之後加了批次入口，這裡會先失敗，提醒把它納入。
        /// </summary>
        [Fact]
        public async Task TP30_ManyRowsAndMcpCreateDelete_Rejected()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await ItemAsync("墊片", 100, 300);
            var (h, l) = (await KeysAsync(Run), await KeysAsync(RunLine));
            var run = (await RunAsync()).Id;
            var before = await StoredAsync(run);
            var record = await Rig.GetAsync(run);
            var rows = record.GetProperty("details").GetProperty(RunLine).EnumerateArray()
                .Select(r => new { id = R.Id(r), rowVersion = r.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [l["建議數量"]] = 1 } }).ToArray();
            rows.Should().HaveCount(2);
            await RejectedAsync(await Admin.PutAsJsonAsync($"{Base}/records/{run}", new { values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(), details = new Dictionary<string, object> { [RunLine] = rows } }),
                HttpStatusCode.Conflict, Immutable);

            Mcp.McpTestKit.EnableMcp(App);
            await using var mcp = await Mcp.McpTestKit.ConnectAsync(App, Mcp.McpTestKit.IssueToken(App, "admin", McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);
            async Task DeniedAsync(string tool, Dictionary<string, object?> args)
            {
                args["idempotencyKey"] = "k-" + Guid.NewGuid().ToString("N");
                var answer = (await mcp.CallToolAsync(tool, args)).StructuredContent!.Value;
                answer.TryGetProperty("error", out _).Should().BeTrue(tool + "：" + answer.GetRawText());
                R.Text(answer.GetRawText()).Should().Contain(Immutable, tool);
            }
            await DeniedAsync("create_record", new() { ["moduleKey"] = Run, ["values"] = new Dictionary<string, object?> { [h["檢查項數"]] = 5 } });
            await DeniedAsync("delete_record", new() { ["recordId"] = run, ["rowVersion"] = record.GetProperty("rowVersion").GetString() });
            (await StoredAsync(run)).Should().Be(before);
            (await ListAsync(Run)).Should().ContainSingle();

            App.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
                .SelectMany(e => (e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? []).Where(m => m != "GET").Select(m => $"{m} {e.RoutePattern.RawText!.Split("dynamic/")[^1]}"))
                .Where(r => (r.Contains("records", StringComparison.Ordinal) || r.StartsWith("POST modules/", StringComparison.Ordinal) && r.EndsWith("/import", StringComparison.Ordinal)) && !r.Contains("records/{", StringComparison.Ordinal))
                .Distinct().Order().Should().Equal(["POST modules/{key}/import", "POST modules/{key}/records"], "不是針對單一筆的寫入入口只有新增與匯入");
        }

        /// <summary>
        /// U-35：補貨檢查頁看得到排程開著、關著，還是因為內容變更被關掉；只給狀態，不露出執行身分。沒有宣告排程的不給。狀態變了，畫面快取的結構也要跟著失效（ETag）。
        /// </summary>
        [Fact]
        public async Task ScheduleState_ShownToReaders_WithoutRunAs()
        {
            await OpenAsync();
            var tags = new List<string>();
            async Task<string?> StateAsync(string? expected)
            {
                var res = await App.AsUser(OnlyPurchase).GetAsync($"{Base}/modules/{Run}/schema");
                var body = await OkAsync(res);
                body.Should().NotContain(Buyer).And.NotContain("runAs");
                tags.Add(res.Headers.ETag!.Tag);
                var state = (await JsonOf(await App.AsUser(OnlyPurchase).GetAsync($"{Base}/modules/{Run}/schema"))).GetProperty("plan").TryGetProperty("schedule", out var v) ? v.GetString() : null;
                state.Should().Be(expected);
                return state;
            }
            await StateAsync("off");
            await ScheduleAsync(Buyer);
            await StateAsync("on");
            Db(db =>
            {
                var s = db.Set<DynamicModules.Domain.Entities.Dynamic.PlanSetting>().Single();
                (s.Active, s.ClosedByChange) = (false, true);
                return db.SaveForTests();
            });
            await StateAsync("changed");
            tags.Should().OnlyHaveUniqueItems();

            await RefillPackage.OpenAsync(Admin, p => p["plans"]![0]!.AsObject().Remove("schedule"));
            (await JsonOf(await Admin.GetAsync($"{Base}/modules/{RefillPackage.Run}/schema"))).GetProperty("plan").TryGetProperty("schedule", out _).Should().BeFalse("沒有宣告排程");
        }

        /// <summary>T-P30：設計器不能把執行紀錄設成別的機制寫入的目標、不能加算出來的欄位；有紀錄後不能刪有值的欄位、改位數、刪模組。</summary>
        [Fact]
        public async Task TP30_DesignerSettings_Restricted_HistoryUnchanged()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = (await RunAsync()).Id;
            var before = await StoredAsync(run);

            // 轉換與事件：拿現成的定義改目標
            var conversion = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/conversions/pur-pr-to-po"))).GetRawText())!.AsObject();
            conversion["key"] = "t-copy";
            conversion["targetModuleKey"] = Run;
            await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/conversions", conversion), HttpStatusCode.BadRequest, Restricted);
            var events = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/events"))).GetRawText())!.AsArray();
            var source = events.Select(e => e!.AsObject()).First(e => e.ToJsonString().Contains("targetModuleKey", StringComparison.Ordinal));
            var body = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/events/{source["key"]}"))).GetRawText())!.AsObject();
            body["key"] = "t-event";
            void Retarget(JsonNode? n)
            {
                if (n is JsonObject o)
                    foreach (var (k, v) in o.ToList())
                        if (k == "targetModuleKey" && v is not null) o[k] = Run;
                        else Retarget(v);
                else if (n is JsonArray a) foreach (var x in a) Retarget(x);
            }
            Retarget(body);
            await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/events", body), HttpStatusCode.BadRequest, Restricted);

            // 公式欄位
            var fields = (await Rig.FieldsAsync(Run)).ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!);
            var block = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{Run}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();
            await RejectedAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Run}/fields", new
            {
                type = "formula", label = new Dictionary<string, string> { ["zh-TW"] = "兩倍" }, blockId = block,
                config = new { formula = $"{{{fields["檢查項數"].GetProperty("id").GetInt64()}}} * 2", resultType = "number", scale = 0 }
            }), HttpStatusCode.BadRequest, Restricted);

            // 刪有值的欄位、刪模組、停用
            foreach (var label in new[] { "檢查項數", "請購單號", "備註" })
            {
                var id = fields[label].GetProperty("id").GetInt64();
                (await Admin.DeleteAsync($"{Base}/fields/{id}?purged=1")).StatusCode.Should().Be(HttpStatusCode.Conflict, label);
                (await Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "Inactive" })).IsSuccessStatusCode.Should().BeFalse(label);
            }
            (await Admin.DeleteAsync($"{Base}/modules/{RunLine}?purged=1")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await StoredAsync(run)).Should().Be(before);
        }

        /// <summary>T-P30、D-58：明細上限管的是人填的單據；計畫寫得進超過上限的結果，備註照樣改得動；一般請購單照舊受限。</summary>
        [Fact]
        public async Task TP30_D58_ResultRows_NotLimited()
        {
            await OpenAsync();
            await PolicyAsync("record.maxDetailRows", "3");
            var items = new List<long>();
            for (var i = 0; i < 5; i++) items.Add(await ItemAsync($"品項{i}", 10, supply: "自製"));
            var run = await RunAsync();
            run.Rows.Should().HaveCount(5);
            await OkAsync(await Rig.PutAsync(Admin, run.Id, new() { [(await KeysAsync(Run))["備註"]] = "改備註" }));
            (await ReadRunAsync(run.Id)).Rows.Should().BeEquivalentTo(run.Rows);
            var l = await KeysAsync(PrLine);
            var res = await Admin.PostAsJsonAsync($"{Base}/modules/{Pr}/records", new
            {
                values = new { },
                details = new Dictionary<string, object[]> { [PrLine] = [.. items.Take(4).Select(i => (object)new { values = new Dictionary<string, object> { [l["品項"]] = i, [l["數量"]] = 1 } })] }
            });
            (await R.OkAsync(res, HttpStatusCode.BadRequest)).GetRawText().Should().NotBeEmpty();
        }
    }
}
