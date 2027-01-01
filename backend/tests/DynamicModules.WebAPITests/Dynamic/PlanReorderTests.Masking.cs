using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    /// <summary>執行紀錄依讀者遮住：可用量與供給合計（U-34）、產出單號（U-47，T-P60）。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Masking : PlanReorderTests
    {
        private const string Reader = "sales03", NoAccess = "（無權限）";

        private async Task PrintTemplateAsync()
        {
            var (h, l) = (await KeysAsync(Run), await KeysAsync(RunLine));
            string P(string key) => "{{" + key + "}}";
            var body = $"<p>{P(h["請購單號"])}</p><table><tbody>" + "{{#each " + RunLine + "}}" + $"<tr><td>{P(l["品項"])}</td><td>[{P(l["可用量"])}]</td><td>[{P(l["供給合計"])}]</td><td>{P(l["請購單號"])}</td></tr>" + "{{/each}}</tbody></table>";
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Run}/print-templates", new { key = "t-run", name = new Dictionary<string, string> { ["zh-TW"] = "測試" }, body, active = true }));
        }

        private async Task<string> FilterOfAsync(string module, string label, string op, object value) => Uri.EscapeDataString(JsonSerializer.Serialize(
            new { field = (await Rig.FieldsAsync(module)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("id").GetInt64(), op, value }));

        /// <summary>T-P60：執行的人自己新增時，回應就要看得到自己產生的單號與連結；和之後讀單筆的內容一致。</summary>
        [Fact]
        public async Task TP60_CreateResponse_ShowsOwnOutputs()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var c = App.AsUser(Buyer);
            var created = await R.OkAsync(await PostRunAsync(c));
            var read = await JsonOf(await c.GetAsync($"{Base}/records/{R.Id(created)}"));
            var number = created.GetProperty("planOutputs").EnumerateArray().Single().GetProperty("title").GetString()!;
            number.Should().StartWith("PR-");
            var (h, l) = (await KeysAsync(Run), await KeysAsync(RunLine));
            foreach (var record in new[] { created, read })
            {
                record.GetProperty("values").GetProperty(h["請購單號"]).GetString().Should().Be(number);
                record.GetProperty("details").GetProperty(RunLine)[0].GetProperty("values").GetProperty(l["請購單號"]).GetString().Should().Be(number);
            }
            created.GetProperty("rowVersion").GetString().Should().Be(read.GetProperty("rowVersion").GetString());
        }

        /// <summary>
        /// T-P60 第 1、3 步：讀得到執行紀錄、讀不到請購的人，所有出口都只看到「（無權限）」；原本看得到、權限被撤掉的人重看也一樣。
        /// 連結清單不列、篩選與排序不能用；看得到的人照顯示單號。
        /// </summary>
        [Fact]
        public async Task TP60_OutputNumbers_HiddenEverywhere_WithoutReadOnTarget()
        {
            await OpenAsync();
            await PrintTemplateAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = await RunAsync();
            var number = run.Rows.Values.Single().Pr!;
            number.Should().StartWith("PR-");
            var group = await GroupAsync("只看補貨檢查", Reader);
            await GrantAsync(Run, group, ["read", "printExport"]);
            await GrantAsync(Pr, group, ["read"]);

            var before = await EverywhereAsync(Reader, run.Id);
            foreach (var name in before.Keys.Except(["history"])) before[name].Should().Contain(number, name);
            before["history"].Should().NotContain(number, "歷程不依讀者組字，一律不顯示產出單號");
            JsonDocument.Parse(before["record"]).RootElement.GetProperty("planOutputs").EnumerateArray().Single().GetProperty("title").GetString().Should().Be(number);

            await GrantAsync(Pr, group, []);
            var after = await EverywhereAsync(Reader, run.Id);
            foreach (var (name, text) in after) text.Should().NotContain(number, name);
            foreach (var name in after.Keys.Except(["history"])) after[name].Should().Contain(NoAccess, name);
            JsonDocument.Parse(after["record"]).RootElement.GetProperty("planOutputs").GetArrayLength().Should().Be(0);

            // 第 5 步：任何人都不能用單號篩選、排序、搜尋、放進報表
            foreach (var c in new[] { Admin, App.AsUser(Reader) })
            {
                var url = $"{Base}/modules/{Run}/records/paged?currentPage=1&pagesSize=10";
                (await c.GetAsync($"{url}&filter={await FilterOfAsync(Run, "請購單號", "eq", number)}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await c.GetAsync($"{url}&sortBy={(await KeysAsync(Run))["請購單號"]}&sortOrder=asc")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await JsonOf(await c.GetAsync($"{url}&q={number}"))).GetProperty("totalCount").GetInt32().Should().Be(0);
                var schema = await JsonOf(await c.GetAsync($"{Base}/modules/{Run}/schema"));
                var field = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                    .Single(f => f.GetProperty("key").GetString() == _keys[Run]["請購單號"]).GetProperty("config");
                (field.GetProperty("isFilterable").GetBoolean(), field.GetProperty("isSortable").GetBoolean(), field.GetProperty("readOnly").GetBoolean()).Should().Be((false, false, true));
            }
            var catalog = await OkAsync(await Admin.GetAsync($"{Base}/reports/catalog/{Run}"));
            catalog.Should().Contain("建議項數").And.NotContain("請購單號");
        }

        /// <summary>直接寫動作範圍：讀取與列印匯出各自的資料範圍（共用主檔才能從權限頁分開設，這裡用同一份資料做出來）。</summary>
        private void ActionScopes(string module, long group, string read, string export) => Db(db =>
        {
            var id = db.Set<Module>().Single(m => m.Key == module).Id;
            db.Set<ModuleActionScope>().RemoveRange(db.Set<ModuleActionScope>().Where(s => s.ModuleId == id && s.GroupId == group));
            foreach (var action in Enum.GetValues<PermissionAction>())
                db.Set<ModuleActionScope>().Add(new ModuleActionScope
                {
                    ModuleId = id, GroupId = group, Action = action,
                    Scope = (action switch { PermissionAction.Read => read, PermissionAction.PrintExport => export, _ => "all" }) == "all" ? DataScope.All : DataScope.Own
                });
            return db.SaveForTests();
        });

        /// <summary>
        /// vg1 U4 必修 4：匯出與列印組單號時，那張單據要同時在讀取與列印匯出的範圍內；畫面與 MCP 只看讀取。
        /// 對單據完全沒有列印匯出權時照單據匯出的規則只看讀取（T-26）。表頭與結果明細都算。
        /// </summary>
        [Theory]
        [InlineData("all", "own")]
        [InlineData("own", "all")]
        [InlineData("all", "all")]
        [InlineData("all", "none")]
        public async Task U4R2_OutputNumbers_InExportAndPrint_FollowBothScopes(string read, string export)
        {
            await OpenAsync();
            await PrintTemplateAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = await RunAsync();
            var number = run.Rows.Values.Single().Pr!;
            var group = await GroupAsync("只看補貨檢查", Reader);
            await GrantAsync(Run, group, ["read", "printExport"]);
            await GrantAsync(Pr, group, export == "none" ? ["read"] : ["read", "printExport"]);
            ActionScopes(Pr, group, read, export);

            foreach (var (name, text) in await EverywhereAsync(Reader, run.Id))
            {
                if (name == "history") continue;
                var shown = read == "all" && (name is not ("export" or "print") || export != "own");
                text.Contains(number).Should().Be(shown, name);
                if (name != "print" || !shown) text.Contains(NoAccess).Should().Be(!shown, name);   // 列印另有讀不到的品項，也是「（無權限）」
            }
        }

        /// <summary>
        /// vg1 U4 必修 7：同一個 scope 裡換操作者、換用途（讀取／匯出）、進出系統身分，單號都要重新判斷，兩個方向都不沿用前一次的結果。
        /// </summary>
        [Theory]
        [InlineData("admin,reader,admin")]
        [InlineData("reader,admin,reader")]
        [InlineData("reader,system,reader")]
        [InlineData("reader,reader-export,reader,reader-export")]
        [InlineData("reader-export,reader,reader-export")]
        [InlineData("admin-export,reader-export,admin-export")]
        public async Task U4R2_OutputNumbers_AreNotSharedAcrossReadersOrPurposes(string order)
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = await RunAsync();
            var number = run.Rows.Values.Single().Pr!;
            var group = await GroupAsync("只看補貨檢查", Reader);
            await GrantAsync(Run, group, ["read", "printExport"]);
            await GrantAsync(Pr, group, ["read", "printExport"], scope: "own");
            var exporting = order.Contains("reader-export") && order.Contains("reader,");
            if (exporting) ActionScopes(Pr, group, "all", "own");   // 讀得到、匯不出

            using var scope = App.Services.CreateScope();
            var (sender, system) = (scope.ServiceProvider.GetRequiredService<ISender>(), scope.ServiceProvider.GetRequiredService<ISystemIdentity>());
            foreach (var step in order.Split(','))
            {
                using var acting = ActingScope.Begin(step.StartsWith("admin") ? "admin" : Reader);
                using var identity = step == "system" ? system.Enter(null) : null;
                var export = step.EndsWith("-export");
                var result = await sender.Send(export ? (IRequest<ServiceResult>)new ExportRecordsRequest(Run, "csv", null, [], [], null, null) : new GetRecordRequest(run.Id));
                result.IsSuccess.Should().BeTrue(result.Message);
                var text = result.Data is DynamicRecordResponse record
                    ? string.Join('|', record.Values.Values.Concat(record.Details![RunLine].SelectMany(d => d.Values.Values)).Select(v => v?.ToString())) + string.Join('|', (record.PlanOutputs ?? []).Select(o => "連結" + o.Title))
                    : System.Text.Encoding.UTF8.GetString(((ExportFile)result.Data!).Content);
                var shown = step is "admin" or "admin-export" || exporting && step == "reader";
                // 系統身分讀的是保存值、不組字，只驗組給人看的連結照原操作者，以及前後的讀者都不沿用它的結果
                if (step != "system") text.Contains(number).Should().Be(shown, $"{order} 的 {step}：{text}");
                if (!export) text.Contains("連結" + number).Should().Be(shown);
            }
        }

        /// <summary>
        /// vg1 U4：同一個 scope 先後送好幾個請求（MCP 改記錄先讀再寫就是這樣），中間同一個人的權限被收回或給回來：
        /// 產出單號、連結與供給欄位每次都重新判斷，不沿用前一個請求的結果。
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task U4R3_Outputs_and_supply_are_judged_again_for_every_request_in_a_scope(bool grantedFirst)
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = await RunAsync();
            var number = run.Rows.Values.Single().Pr!;
            var openPr = (await KeysAsync(RunLine))["未轉請購量"];
            var group = await GroupAsync("只看補貨檢查", Reader);
            await GrantAsync(Run, group, ["read"]);
            await GrantAsync(Po, group, ["read"]);

            using var scope = App.Services.CreateScope();
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            using var acting = ActingScope.Begin(Reader);
            foreach (var granted in new[] { grantedFirst, !grantedFirst, grantedFirst })
            {
                await GrantAsync(Pr, group, granted ? ["read"] : []);
                var result = await sender.Send(new GetRecordRequest(run.Id));
                result.IsSuccess.Should().BeTrue(result.Message);
                var record = (DynamicRecordResponse)result.Data!;
                var line = record.Details![RunLine].Single().Values;
                line.Values.Any(v => v?.ToString().Contains(number) == true).Should().Be(granted, "明細的單號");
                record.Values.Values.Any(v => v?.ToString().Contains(number) == true).Should().Be(granted, "表頭的單號");
                (record.PlanOutputs ?? []).Any(o => o.Title == number).Should().Be(granted, "產生的單據清單");
                line.ContainsKey(openPr).Should().Be(granted, "供給欄位");
            }
        }

        /// <summary>T-P60 第 2、4 步：範圍是本人的人看不到別人建的；標題隱藏也看不到；刪掉的單據只有全部範圍的人看得到當時的單號；關閉後照同樣規則。</summary>
        [Fact]
        public async Task TP60_ScopeTitleAndDeleted()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = await RunAsync();
            var number = run.Rows.Values.Single().Pr!;
            var group = await GroupAsync("只看補貨檢查", Reader);
            await GrantAsync(Run, group, ["read"]);
            async Task<string?> SeenAsync(string user) => (await ReadRunAsync(run.Id, App.AsUser(user))).Rows.Values.Single().Pr;

            await GrantAsync(Pr, group, ["read"], scope: "own");
            (await SeenAsync(Reader)).Should().Be(NoAccess, "不是他建的");
            await GrantAsync(Pr, group, ["read"]);
            // 標題欄位本身不能設成隱藏（權限頁會擋），這裡直接做出這種存量資料
            var title = (await Rig.FieldsAsync(Pr)).Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "請購單號").GetProperty("id").GetInt64();
            var hide = new FieldPermission { FieldId = title, GroupId = group, Access = FieldAccess.Hidden };
            Db(db => { db.Set<FieldPermission>().Add(hide); return db.SaveForTests(); });
            (await SeenAsync(Reader)).Should().Be(NoAccess, "標題欄位隱藏");
            await GrantAsync(Pr, group, ["read"]);
            (await SeenAsync(Reader)).Should().Be(number);

            await DeleteRecordAsync(R.Id((await ListAsync(Pr)).Single()));
            (await SeenAsync(Reader)).Should().Be(number, "全部範圍的人看得到當時的單號");
            (await JsonOf(await App.AsUser(Reader).GetAsync($"{Base}/records/{run.Id}"))).GetProperty("planOutputs").GetArrayLength().Should().Be(0, "單據不在就沒有連結");
            await GrantAsync(Pr, group, ["read"], scope: "own");
            (await SeenAsync(Reader)).Should().Be(NoAccess, "刪掉的單據無法判斷是不是他的");

            await Rig.CloseAsync("purchase");
            (await SeenAsync(Reader)).Should().Be(NoAccess);
            (await SeenAsync(Manager)).Should().Be(number);
        }

        /// <summary>T-P60 末段、U-33：超過單張列數上限分成多張，先依供應商排；看得到一部分時顯示那一張與「另有 n 張無權限」。</summary>
        [Fact]
        public async Task TP60_U33_SplitOutputs_PartiallyVisible()
        {
            await OpenAsync();
            await PolicyAsync("record.maxDetailRows", "2");
            var (a, b) = (await Inv.SupplierAsync("甲供應商"), await Inv.SupplierAsync("乙供應商"));
            var items = new List<long>();
            for (var i = 0; i < 5; i++) items.Add(await ItemAsync($"品項{i}", 10, supplier: i == 4 ? null : i % 2 == 0 ? a : b));
            var run = await RunAsync();
            run.Header["產生請購張數"].GetInt32().Should().Be(3);
            var prs = (await ListAsync(Pr)).Select(R.Id).Order().ToList();
            var suppliers = new List<long?>();
            foreach (var pr in prs) suppliers.AddRange((await LinesOfAsync(pr, PrLine)).Select(l => l.TryGetValue("供應商", out var s) ? s.GetInt64() : (long?)null));
            suppliers.Should().Equal(a, a, b, b, null);
            run.Header["請購單號"].GetString()!.Split('、').Should().HaveCount(3).And.OnlyHaveUniqueItems();
            run.Rows.Values.Select(r => r.Pr).Distinct().Should().HaveCount(3, "每列是自己那一張的單號");

            var group = await GroupAsync("只看一張", Reader);
            await GrantAsync(Run, group, ["read"]);
            await GrantAsync(Pr, group, ["read"], scope: "own");
            Db(db =>
            {
                db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == prs[1]).OwnerUserId = Reader;
                return db.SaveChanges();
            });
            var seen = await ReadRunAsync(run.Id, App.AsUser(Reader));
            var mine = Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == prs[1]).Title);
            seen.Header["請購單號"].GetString().Should().Be($"{mine}，另有 2 張無權限");
            seen.Rows.Values.Select(r => r.Pr).Distinct().Should().BeEquivalentTo([mine, NoAccess]);
        }

        /// <summary>
        /// U-34：出廠「採購查詢」看得到紀錄，可用量與供給合計在列表、匯出、列印、MCP、歷程、報表都不出現；
        /// 原本有庫存讀取權、後來被撤掉的人重看舊紀錄也一樣。隱藏某一個來源時只遮那一欄與合計。
        /// </summary>
        [Fact]
        public async Task U34_Supply_HiddenWithoutFullReadOnSource()
        {
            await OpenAsync();
            await PrintTemplateAsync();
            await MembersAsync("採購查詢", Reader);
            var item = await ItemAsync("螺絲包", 5000, 500, opening: 4321);
            var run = await RunAsync();
            run.Rows[item].Should().BeEquivalentTo(new { Available = 4321m, Total = 4321m });

            await MembersAsync("庫存採購", Buyer, Reader);
            var before = await ReadRunAsync(run.Id, App.AsUser(Reader));
            before.Rows[item].Should().BeEquivalentTo(new { Available = 4321m, OpenPo = 0m, Total = 4321m });
            await MembersAsync("庫存採購", Buyer);
            var after = await ReadRunAsync(run.Id, App.AsUser(Reader));
            after.Rows[item].Should().BeEquivalentTo(new { Min = 5000m, Available = (decimal?)null, OpenPo = 0m, OpenPr = 0m, Total = (decimal?)null, Outcome = "已建議" });
            foreach (var (name, text) in await EverywhereAsync(Reader, run.Id)) text.Should().NotContain("4321").And.NotContain("4,321", name);
            var labels = await OkAsync(await App.AsUser(Reader).GetAsync($"{Base}/modules/{Run}/schema"));
            labels.Should().Contain("未進貨採購量").And.NotContain("可用量").And.NotContain("供給合計");

            // 只有請購範圍不是全部：遮未轉請購與合計，未進貨照顯示
            var group = await GroupAsync("自己的請購", "floor01");
            await MembersAsync("採購查詢");
            await GrantAsync(Run, group, ["read"]);
            await GrantAsync(Po, group, ["read"]);
            await GrantAsync(Pr, group, ["read"], scope: "own");
            var own = (await JsonOf(await App.AsUser("floor01").GetAsync($"{Base}/records/{run.Id}"))).GetProperty("details").GetProperty(RunLine)[0].GetProperty("values");
            var l = await KeysAsync(RunLine);
            own.TryGetProperty(l["未進貨採購量"], out _).Should().BeTrue();
            own.TryGetProperty(l["未轉請購量"], out _).Should().BeFalse();
            own.TryGetProperty(l["供給合計"], out _).Should().BeFalse();
        }

        /// <summary>T-P25、D-14：請購單的來源是那次補貨檢查；讀不到執行紀錄的人只知道有來源。依來源列得出這次產生的單據。</summary>
        [Fact]
        public async Task Origin_PointsToRun_AndListsOutputs()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var run = await RunAsync();
            var pr = R.Id((await ListAsync(Pr)).Single());
            var origin = (await Rig.GetAsync(pr)).GetProperty("origin");
            origin.GetProperty("recordId").GetInt64().Should().Be(run.Id);
            origin.GetProperty("moduleName").GetString().Should().Be("補貨檢查");

            var group = await GroupAsync("只看請購", Reader);
            await GrantAsync(Pr, group, ["read"]);
            var hidden = (await JsonOf(await App.AsUser(Reader).GetAsync($"{Base}/records/{pr}"))).GetProperty("origin");
            hidden.GetProperty("readable").GetBoolean().Should().BeFalse();
            (hidden.TryGetProperty("recordId", out var at) && at.ValueKind != JsonValueKind.Null).Should().BeFalse();

            var url = $"{Base}/modules/{Pr}/records/paged?currentPage=1&pagesSize=10&origin={run.Id}";
            await PrAsync(await ItemAsync("另一個", null), 1);
            (await JsonOf(await Admin.GetAsync(url))).GetProperty("items").EnumerateArray().Select(R.Id).Should().Equal(pr);
            (await JsonOf(await App.AsUser(Reader).GetAsync(url))).GetProperty("items").GetArrayLength().Should().Be(0);
        }
    }

    /// <summary>這個讀者在所有出口看到的整份文字：列表、單筆（含明細）、匯出、列印、歷程、MCP。</summary>
    private protected async Task<Dictionary<string, string>> EverywhereAsync(string user, long run, string module = Run)
    {
        var c = App.AsUser(user);
        var result = new Dictionary<string, string>();
        async Task Add(string name, HttpResponseMessage res) => result[name] = await OkAsync(res);
        // 明細模組沒有自己的列表、匯出與 MCP 查詢（平台規則，任何人都是 404）：結果明細的數字只經單筆、列印、MCP 取單筆與報表出去
        await Add("list", await c.GetAsync($"{Base}/modules/{module}/records/paged?currentPage=1&pagesSize=50"));
        await Add("record", await c.GetAsync($"{Base}/records/{run}"));
        await Add("export", await c.GetAsync($"{Base}/modules/{module}/export?format=csv"));
        await Add("print", await c.GetAsync($"{Base}/records/{run}/print/t-run"));
        await Add("history", await c.GetAsync($"{Base}/records/{run}/history"));
        Mcp.McpTestKit.EnableMcp(App);
        Mcp.McpTestKit.EnsureUser(App, user, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        await using var mcp = await Mcp.McpTestKit.ConnectAsync(App, Mcp.McpTestKit.IssueToken(App, user).Raw);
        foreach (var (tool, args) in new (string, Dictionary<string, object?>)[] { ("query_records", new() { ["moduleKey"] = module }), ("get_record", new() { ["recordId"] = run }) })
        {
            var answer = (await mcp.CallToolAsync(tool, args)).StructuredContent!.Value;
            answer.TryGetProperty("error", out _).Should().BeFalse(answer.GetRawText());
            result["mcp " + tool] = R.Text(answer.GetRawText());
        }
        return result;
    }

    /// <summary>直接寫系統政策值（測試不經政策 API）。</summary>
    private protected Task PolicyAsync(string key, string value) => Ops.SchedulerTestKit.SetPolicy(App,
        DynamicModules.Domain.Policies.PolicyCatalog.All.Single(p => p.SettingKey == key || p.SettingKey.EndsWith(key, StringComparison.Ordinal)), value);
}
