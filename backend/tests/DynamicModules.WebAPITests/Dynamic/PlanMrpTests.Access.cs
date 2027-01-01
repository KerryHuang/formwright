using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanMrpTests
{
    /// <summary>誰能執行、少了哪個應用程式或整合時怎麼辦，以及執行紀錄依讀者遮住哪些數字。</summary>
    [Trait("Category", "Postgres")]
    public abstract class AccessCases : PlanMrpTests
    {
        private protected const string Forbidden = "PlanForbidden", Unavailable = "PlanUnavailable", NoAccess = "（無權限）";

        /// <summary>連「請購人員」群組一起建；其他測試用不到。</summary>
        private protected static object WithRequester => new { groupMap = new[] { "requester", "buyer", "manager", "viewer" }.ToDictionary(g => g, _ => new { mode = "create" }) };

        private protected async Task NoTraceAsync(int workorders = 0, int requisitions = 0, int runs = 0)
        {
            (await ListAsync(Mrp)).Should().HaveCount(runs, "沒有留下執行紀錄");
            (await ListAsync(Wo)).Should().HaveCount(workorders);
            (await ListAsync(Pr)).Should().HaveCount(requisitions);
        }

        /// <summary>自製桌面板（用板材）與外購桌腳各缺，需求來自一張訂單。</summary>
        private protected async Task<(long Top, long Board, long Leg)> ShortageAsync()
        {
            var (top, board, leg) = (await MakeAsync("桌面板"), await BuyAsync("板材"), await BuyAsync("桌腳"));
            await BomAsync(top, 1, (board, 2, 0));
            await OrderAsync((top, 3, "2027-01-15"), (leg, 5, "2027-01-15"));
            return (top, board, leg);
        }

        /// <summary>這個人用結果明細當子模組跑一份報表；篩選是「大於等於」。</summary>
        private protected async Task<(HttpStatusCode Status, string Text)> LineReportAsync(string user, string[] columns, (string Label, decimal Value)? filter = null)
        {
            var labels = await KeysAsync(MrpLine);
            object Ref(string label) => new { source = "child", fieldId = FieldId(labels[label]), viaFieldId = (long?)null };
            var res = await App.AsUser(user).PostAsJsonAsync($"{Base}/reports/preview", new Dictionary<string, object?>
            {
                ["version"] = 1, ["mainModuleKey"] = Mrp, ["child"] = new { moduleKey = MrpLine, linkFieldId = FieldId(labels["MRP 執行"]) }, ["columns"] = columns.Select(Ref).ToArray(),
                ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = filter is { } f ? [new { field = Ref(f.Label), op = "gte", value = f.Value }] : Array.Empty<object>(),
                ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
            });
            return (res.StatusCode, R.Text(await res.Content.ReadAsStringAsync()));
        }

        // ---- 工具 ----

        private protected async Task IntegrationAsync(string app, string code, bool enabled) =>
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/apps/{app}/integrations/{code}", new { enabled }));

        private protected async Task ReopenAsync(string app) => await OkAsync(await Admin.PostAsync($"{Base}/apps/{app}/reopen", null));

        private protected Task<string> IntegrationNameAsync(string app, string code) => Task.FromResult(Db(db =>
            JsonDocument.Parse(db.Set<App>().Single(a => a.Key == app).IntegrationsJson!).RootElement.EnumerateArray()
                .Single(i => i.GetProperty("code").GetString() == code).GetProperty("name").GetProperty("zh-TW").GetString()!));

        private protected async Task<long> GroupIdAsync(string name) => (await JsonOf(await Admin.GetAsync($"{Base}/admin/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == name).GetProperty("id").GetInt64();

        /// <summary>只換掉這個群組在明細模組上的欄位隱藏，不動動作權限。</summary>
        /// <summary>帶出用料的自動動作會複製物料表明細；系統要求先明確允許，才能把那些欄位對任何人隱藏。</summary>
        private protected async Task AllowHiddenMaterialsAsync()
        {
            foreach (var key in new[] { "prod-wo-materials-from-bom", "prod-wo-materials-resync", "prod-wo-materials-recalc" })
            {
                var body = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/events/{key}"))).GetRawText())!.AsObject();
                foreach (var effect in body["definition"]!["effects"]!.AsArray())
                    foreach (var set in effect!["set"]?.AsArray() ?? []) set!["allowHiddenSource"] = true;
                await OkAsync(await Admin.PutAsJsonAsync($"{Base}/events/{key}", body));
            }
        }

        private protected async Task HideAsync(string module, long group, params string[] labels)
        {
            var url = $"{Base}/modules/{module}/permissions";
            var body = System.Text.Json.Nodes.JsonNode.Parse((await JsonOf(await Admin.GetAsync(url))).GetRawText())!.AsObject();
            var next = new System.Text.Json.Nodes.JsonObject { ["groups"] = new System.Text.Json.Nodes.JsonArray(), ["users"] = new System.Text.Json.Nodes.JsonArray(), ["fields"] = body["fields"]!.DeepClone(), ["options"] = body["options"]!.DeepClone() };
            var fields = next["fields"]!.AsArray();
            foreach (var row in fields.Where(x => x!["groupId"]?.GetValue<long>() == group).ToList()) fields.Remove(row);
            var keys = await KeysAsync(module);
            foreach (var label in labels) fields.Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = FieldId(keys[label]), ["groupId"] = group, ["access"] = "hidden" });
            await OkAsync(await Admin.PutAsJsonAsync(url, next));
        }

        private protected async Task ShipAllAsync(long order, decimal opening = 0, long item = 0)
        {
            if (opening > 0) await Inv.OpeningAsync(Warehouse, item, opening);
            var line = (await LinesOfAsync(order, R.OrderLine)).Single();
            var h = await Inv.F("shipment");
            var shipment = await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(order, "inv-order-to-shipment"), new
            {
                values = new Dictionary<string, object> { [h["出庫倉"]] = Warehouse }, lines = new[] { new { sourceLineId = line["id"].GetInt64(), quantity = line["數量"].GetDecimal() } }
            }));
            await Inv.TransitionOk(Admin, await Inv.GetAsync(R.Id(shipment)), "shipment", "已出貨");
        }

        private protected async Task IssueAllAsync(long wo)
        {
            var h = await Inv.F("issue");
            var lines = await LinesOfAsync(wo, WoMaterial);
            var issue = await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(wo, "inv-wo-to-issue"), new
            {
                values = new Dictionary<string, object> { [h["倉庫"]] = Warehouse }, lines = lines.Select(l => new { sourceLineId = l["id"].GetInt64(), quantity = l["應領量"].GetDecimal() }).ToArray()
            }));
            await Inv.TransitionOk(Admin, await Inv.GetAsync(R.Id(issue)), "issue", "已過帳");
        }
    }

    /// <summary>誰能執行、夥伴沒開或整合停用時怎麼算、哪些需求計入。</summary>
    [Trait("Category", "Postgres")]
    public sealed class AccessPermission : AccessCases
    {
        /// <summary>執行頁拿得到兩條給權限的路與手冊連結（D-119）；沒宣告連結的計畫不給。</summary>
        [Fact]
        public async Task TP36_Schema_CarriesTheGuide()   // T-P36、設計 §10.4
        {
            await OpenMrpAsync();
            await GrantAsync(Mrp, await MrpGroupAsync(), ["read", "add"]);
            await MembersAsync("生管組", Planner);
            var plan = (await JsonOf(await App.AsUser(Planner).GetAsync($"{Base}/modules/{Mrp}/schema"))).GetProperty("plan");
            plan.GetProperty("guide").GetString().Should().StartWith("https://").And.Contain("docs/manual.md#");
            // 四語都要寫兩條路，和加進既有群組會多拿到什麼：看到金額、可以改倉庫
            var hint = plan.GetProperty("hint");
            foreach (var (code, parts) in new Dictionary<string, string[]>
                     {
                         ["zh-TW"] = ["銷售查詢", "採購主管", "庫存採購", "金額", "倉庫", "自建"],
                         ["en-US"] = ["Sales viewer", "Purchasing manager", "Inventory buyer", "amounts", "warehouses", "custom group"],
                         ["th"] = ["ผู้ดูข้อมูลการขาย", "ผู้จัดการการจัดซื้อ", "ฝ่ายจัดซื้อคลังสินค้า", "จำนวนเงิน", "คลัง", "สร้างกลุ่ม"],
                         ["vi"] = ["Tra cứu Bán hàng", "Quản lý Mua hàng", "Mua hàng Kho hàng", "số tiền", "kho", "tự tạo nhóm"],
                     })
                hint.GetProperty(code).GetString().Should().ContainAll(parts).And.Subject!.Length.Should().BeLessThanOrEqualTo(200, code);
            (await JsonOf(await Admin.GetAsync($"{Base}/modules/{Run}/schema"))).GetProperty("plan").TryGetProperty("guide", out _).Should().BeFalse();
        }

        /// <summary>T-P36 第 1～4 步：少哪些權限一次列完、什麼都不建；看不完整的物料表也擋；自建群組剛好補齊就能執行。</summary>
        [Fact]
        public async Task TP36_MissingPermissions_ListedAtOnce()   // T-P36 第 1～4 步
        {
            await OpenMrpAsync(purchaseGroupMap: WithRequester);
            await ShortageAsync();
            var planner = App.AsUser(Planner);

            var message = await RejectedAsync(await PostMrpAsync(planner), HttpStatusCode.Forbidden, Forbidden);
            foreach (var need in new[] { "「請購單」的新增", "「請購單」的讀取", "「採購單」的讀取", "「訂單」的讀取", "「庫存異動」的讀取" }) message.Should().Contain(need);
            await NoTraceAsync();

            // 請購人員只看得到自己的請購，讀取仍不完整；新增已經有了
            await MembersAsync("請購人員", Planner);
            message = await RejectedAsync(await PostMrpAsync(planner), HttpStatusCode.Forbidden, Forbidden);
            foreach (var need in new[] { "「請購單」的讀取", "「採購單」的讀取", "「庫存異動」的讀取" }) message.Should().Contain(need);
            message.Should().NotContain("「請購單」的新增");
            await NoTraceAsync();

            await MrpGroupAsync();
            var planners = await GroupIdAsync("生管組");
            await AllowHiddenMaterialsAsync();
            await HideAsync(BomLine, planners, "損耗率 %");
            (await RejectedAsync(await PostMrpAsync(planner), HttpStatusCode.Forbidden, Forbidden)).Should().Contain("「物料表明細」的讀取");
            await NoTraceAsync();

            await HideAsync(BomLine, planners);
            (await MrpAsync(planner)).Int("產生單據張數").Should().Be(2);
        }

        /// <summary>T-P36 第 5 步：採購與銷售關著時不要求它們的權限，生管加上庫存異動讀取就能執行。</summary>
        [Fact]
        public async Task TP36_ClosedApps_NeedNoPermission()   // T-P36 第 5 步
        {
            await OpenMrpAsync();
            var (top, board, _) = await ShortageAsync();
            await WorkorderAsync(top, 4, due: "2027-01-20");
            await Rig.CloseAsync("purchase");
            await Rig.CloseAsync("sales");
            await GrantAsync("inv-move", await GroupAsync("看庫存", Planner), ["read"]);

            var run = await MrpAsync(App.AsUser(Planner));
            run.Rows.Keys.Should().Equal(board);
            run.Rows[board].Should().BeEquivalentTo(new { Demand = 8m, Net = 8m, Outcome = "採購未開啟，未產生請購" });
        }

        /// <summary>
        /// 工令的未完工量由報工彙總而來：讀不到報工的人，系統會隱藏工令的已完工量。訊息要指名報工，
        /// 不然管理員只看到「工令」的讀取，補了也還是被擋（T-P36「一次列出所有缺的」）。
        /// </summary>
        [Fact]
        public async Task TP36_RollupSourceUnreadable_IsNamedToo()   // T-P36
        {
            await OpenMrpAsync();
            var group = await GroupAsync("自組計畫", "maint01");
            await GrantAsync(Wo, group, ["read", "add"]);
            await GrantAsync(Bom, group, ["read"]);
            await GrantAsync(Mrp, group, ["read", "add"]);
            var runner = App.AsUser("maint01");

            (await RejectedAsync(await PostMrpAsync(runner), HttpStatusCode.Forbidden, Forbidden)).Should().Contain("「報工」的讀取");
            await NoTraceAsync();

            await GrantAsync("prod-report", group, ["read"]);
            (await RejectedAsync(await PostMrpAsync(runner), HttpStatusCode.Forbidden, Forbidden)).Should().NotContain("「報工」的讀取").And.NotContain("「工令」的讀取").And.Contain("「庫存異動」的讀取");
        }

        /// <summary>T-P37：應用程式沒開就略過或指名；開著但整合、模組停用時整次擋下並指名，恢復後照常。</summary>
        [Fact]
        public async Task TP37_AppsClosed_AndIntegrationsOff()   // T-P37
        {
            await OpenMrpAsync();
            var (top, _, leg) = await ShortageAsync();
            await MrpAsync();
            var requisition = R.Id((await ListAsync(Pr)).Single());

            // 1：關閉採購，外購建議只留在結果；之前建的請購草稿不動
            await Rig.CloseAsync("purchase");
            var run = await ConfirmedMrpAsync();
            run.Rows[leg].Should().BeEquivalentTo(new { Net = 5m, Outcome = "採購未開啟，未產生請購" });
            (run.Int("回收張數"), run.Int("產生單據張數")).Should().Be((1, 1));
            (await AliveAsync(requisition)).Should().BeTrue();
            await ReopenAsync("purchase");
            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(2);

            async Task BlockedAsync(string name)
            {
                (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain($"「{name}」");
                await NoTraceAsync(workorders: 1, requisitions: 1, runs: 3);
            }
            // 2、3、5 前半：任一邊的整合停用
            foreach (var (app, code, name) in new[]
                     {
                         ("production", "withPurchase", "需求計畫讀取請購與採購"), ("purchase", "fromProduction", await IntegrationNameAsync("purchase", "fromProduction")),
                         ("production", "fromSales", "工令參照銷售訂單"), ("production", "toInventory", "完工入庫"),
                     })
            {
                await IntegrationAsync(app, code, false);
                await BlockedAsync(name);
                await IntegrationAsync(app, code, true);
            }
            // 4：請購單模組停用；連整合一起停用時指名的還是模組
            await OkAsync(await Admin.PostAsync($"{Base}/modules/{Pr}/deactivate", null));
            (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("「請購單」");
            await IntegrationAsync("production", "withPurchase", false);
            (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("「請購單」");
            await OkAsync(await Admin.PostAsync($"{Base}/modules/{Pr}/activate", null));
            await IntegrationAsync("production", "withPurchase", true);
            await NoTraceAsync(workorders: 1, requisitions: 1, runs: 3);

            // 5 後半：庫存關著就不能算
            await Rig.CloseAsync("inventory");
            (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("「庫存」");
            await ReopenAsync("inventory");

            // 3 後半：關閉銷售，只算工令用料；沒有工令就什麼都不缺
            await Rig.CloseAsync("sales");
            run = await ConfirmedMrpAsync();
            run.Rows.Should().NotContainKeys(top, leg);
            await ReopenAsync("sales");
            (await MrpAsync()).Rows[leg].Net.Should().Be(5m, "全部恢復後照常");
        }

        /// <summary>T-P38 第 6、7 步：已出完的訂單、已領完的工令不算來源；工令的「來源訂單」優先於「為訂單」。</summary>
        [Fact]
        public async Task TP38_OnlyOpenDemandCounts_AndSourceOrderWins()   // T-P38 第 6、7 步
        {
            await OpenMrpAsync();
            var (table, top, board) = (await MakeAsync("餐桌", 5), await MakeAsync("桌面板", 4), await BuyAsync("板材", 100));
            await BomAsync(table, 1, (top, 1, 0));
            await BomAsync(top, 1, (board, 2, 0));
            // 交期更早但已出完
            var shipped = await OrderAsync((top, 2, "2027-01-08"));
            await ShipAllAsync(shipped);
            // 沒掛訂單、用料已領完的工令
            var issued = await WorkorderAsync(table, 2, due: "2027-01-09");
            await MoveWoAsync(issued, "已發放");
            await IssueAllAsync(issued);

            var a = await OrderAsync((top, 3, "2027-01-20"));
            await MrpAsync();
            var wo = (await WoOfAsync(top))!;
            wo["為訂單（參考）"].GetInt64().Should().Be(a);
            wo["交期"].GetString().Should().StartWith("2027-01-20");

            // 7：需求來自一張工令，來源訂單是 a、為訂單是 b → 填 a
            await DeleteRecordAsync(wo["id"].GetInt64());
            await ShipAllAsync(a, opening: 3, item: top);
            var b = await OrderAsync((board, 1, "2027-01-20"));
            await EventActiveAsync("prod-order-to-workorder", true);
            var c = await OrderAsync((table, 9, "2027-01-25"));
            var from = (await AllAsync(Wo)).Single(w => w.TryGetValue("來源訂單", out var o) && o.GetInt64() == c)["id"].GetInt64();
            await SetAsync(Wo, from, ("為訂單（參考）", b));
            await MrpAsync();
            (await WoOfAsync(top))!["為訂單（參考）"].GetInt64().Should().Be(c);
        }

        /// <summary>T-P38 第 5 步：刪掉只被「為訂單」指到的訂單，草稿與已發放的工令都只清空那個欄位，預留照舊。</summary>
        [Fact]
        public async Task TP38_DeletedOrder_ClearsForOrderOnly()   // T-P38 第 5 步
        {
            await OpenMrpAsync();
            var (top, board) = (await MakeAsync("桌面板"), await BuyAsync("板材", 100));
            await BomAsync(top, 1, (board, 2, 0));
            var order = await OrderAsync((top, 3, "2027-01-15"));
            var draft = await WorkorderAsync(top, 1, forOrder: order);
            var released = await WorkorderAsync(top, 2, forOrder: order);
            await MoveWoAsync(released, "已發放");
            var before = await AllAsync(Wo);
            (await LinesOfAsync(released, WoMaterial)).Single()["已預留"].GetDecimal().Should().Be(4m);

            await DeleteRecordAsync(order);

            var after = await AllAsync(Wo);
            foreach (var id in new[] { draft, released })
            {
                var (was, now) = (before.Single(w => w["id"].GetInt64() == id), after.Single(w => w["id"].GetInt64() == id));
                was.Remove("為訂單（參考）").Should().BeTrue();
                now.ToDictionary(k => k.Key, k => k.Value.GetRawText()).Should().BeEquivalentTo(was.ToDictionary(k => k.Key, k => k.Value.GetRawText()));
            }
            (await LinesOfAsync(released, WoMaterial)).Single()["已預留"].GetDecimal().Should().Be(4m);
        }

        /// <summary>T-P63 後半：讓目前生效的用料含停用元件的品項，既有現有量照算；換算率留白的請購列不猜數量，標成算不出。</summary>
        [Fact]
        public async Task TP63_StockOfInactiveComponent_StillCounts()   // T-P63
        {
            await OpenMrpAsync();
            var (product, dead) = (await MakeAsync("書架"), await BuyAsync("舊式角鐵", 20));
            await BomAsync(product, 1, (dead, 1, 0));
            await OrderAsync((product, 10, "2027-01-15"));
            await SetAsync(ApiTestKit.ItemModule, dead, ("啟用", false));

            var run = await MrpAsync();
            run.Rows[dead].Should().BeEquivalentTo(new { Demand = 10m, OnHand = 20m, Net = 0m, Outcome = NotNeeded });
            (await WoOfAsync(product)).Should().NotBeNull();
            (await ListAsync(Pr)).Should().BeEmpty();
        }
    }

    /// <summary>讀者看不完整的來源，在每個出口都遮住；舊紀錄不能因為換來源而露出。</summary>
    [Trait("Category", "Postgres")]
    public sealed class AccessMasking : AccessCases
    {
        /// <summary>
        /// U-34、T-P60（MRP 的部分）：讀得到執行紀錄、看不完整來源的人，看不到對應的供給、供給合計、淨需求與總需求，單號顯示（無權限）；
        /// 建議數量與處理結果照看。生管自己補齊權限時全部看得到。
        /// </summary>
        [Fact]
        public async Task TP60_RunLog_HidesNumbersTheReaderCannotDerive()   // T-P60、U-34
        {
            await OpenMrpAsync(purchaseGroupMap: WithRequester);
            var (top, _, leg) = await ShortageAsync();
            var run = await MrpAsync();
            run.Rows[leg].Should().BeEquivalentTo(new { Demand = 5m, OnHand = 0m, OpenPo = 0m, OpenPr = 0m, Total = 0m, Net = 5m });

            var c = App.AsUser(Planner);
            var seen = await ReadMrpAsync(run.Id, c);
            seen.Rows[leg].Should().BeEquivalentTo(new
            {
                Demand = (decimal?)null, OnHand = (decimal?)null, OpenPo = (decimal?)null, OpenPr = (decimal?)null, Total = (decimal?)null, Net = (decimal?)null,
                Qty = 5m, UnitQty = 5m, Outcome = Suggested, Doc = NoAccess,
            });
            seen.Rows[top].Doc.Should().StartWith("WO", "工令讀得到");

            var labels = await KeysAsync(MrpLine);
            foreach (var url in new[] { $"{Base}/modules/{Mrp}/export?format=csv", $"{Base}/modules/{Mrp}/records/paged?currentPage=1&pagesSize=50", $"{Base}/records/{run.Id}/history" })
                R.Text(await OkAsync(await c.GetAsync(url))).Should().NotContain(run.Rows[leg].Doc);
            (await LineReportAsync(Planner, ["處理結果"], ("在途採購", 0))).Status.Should().BeOneOf([HttpStatusCode.BadRequest, HttpStatusCode.Forbidden], "看不到的數字不能拿來篩選");

            await MembersAsync("請購人員", Planner);
            await MrpGroupAsync();
            (await ReadMrpAsync(run.Id, c)).Rows[leg].Should().BeEquivalentTo(run.Rows[leg]);
            (await LineReportAsync(Planner, ["處理結果"], ("在途採購", 0))).Status.Should().Be(HttpStatusCode.OK, "看得到之後就能篩選");
        }

        /// <summary>
        /// U-34：淨需求＝總需求－供給合計，讀不完整任一邊的人都不能看，不然另一邊加減就得出來。沒有建議的列（例：供應方式未設定）沒有建議數量可看，
        /// 淨需求是唯一露出缺量的地方。列表、單筆、匯出、列印、歷程、MCP、報表都一樣，原本看得到、來源權限被撤掉的人重看舊紀錄也一樣。
        /// </summary>
        [Theory]
        [InlineData("需求")]
        [InlineData("供給")]
        public async Task TP60_Net_HiddenWithDemandOrSupply_Everywhere(string side)   // T-P60、U-34、D-110
        {
            const string reader = "sales03";
            await OpenMrpAsync();
            var unset = await ItemAsync("供應方式未填", null, supply: null, opening: 1234);
            await OrderAsync((unset, 4321, "2027-01-15"));
            var run = await MrpAsync();
            run.Rows[unset].Should().BeEquivalentTo(new { Demand = 4321m, Total = 1234m, Net = 3087m, Qty = (decimal?)null });

            var labels = await KeysAsync(MrpLine);
            string P(string label) => "{{" + labels[label] + "}}";
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Mrp}/print-templates", new
            {
                key = "t-run", name = new Dictionary<string, string> { ["zh-TW"] = "測試" }, active = true,
                body = "<table><tbody>{{#each " + MrpLine + "}}" + $"<tr><td>[{P("總需求")}]</td><td>[{P("供給合計")}]</td><td>[{P("淨需求")}]</td></tr>" + "{{/each}}</tbody></table>",
            }));
            var group = await GroupAsync("只看 MRP 結果", reader);
            await GrantAsync(Mrp, group, ["read", "printExport"]);
            foreach (var source in new[] { R.Order, Pr, Po, "inv-move", Wo, "prod-report" }) await GrantAsync(source, group, ["read"]);
            // 明細模組沒有自己的列表、匯出與 MCP 查詢，誰查都一樣；數字只從下面這幾個出口出去
            foreach (var path in new[] { "records/paged?currentPage=1&pagesSize=50", "export?format=csv" })
                (await Admin.GetAsync($"{Base}/modules/{MrpLine}/{path}")).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
            string[] carrying = ["record", "print", "mcp get_record"], numbers = ["總需求", "供給合計", "淨需求"];

            var c = App.AsUser(reader);
            (await ReadMrpAsync(run.Id, c)).Rows[unset].Net.Should().Be(3087m, "兩邊都讀得到就看得到");
            var report = await LineReportAsync(reader, numbers);
            report.Status.Should().Be(HttpStatusCode.OK, report.Text);
            report.Text.Should().Contain("3087", "測試前提：報表列得出這一欄");
            report = await LineReportAsync(reader, ["處理結果"], ("淨需求", 3000));
            report.Status.Should().Be(HttpStatusCode.OK, $"測試前提：撤權前可以拿來篩選 {report.Text}");
            var before = await EverywhereAsync(reader, run.Id, Mrp);
            foreach (var name in carrying)
                before[name].Replace(",", "").Should().Contain("3087", $"測試前提：撤權前 {name} 看得到")
                    .And.Contain(side == "需求" ? "4321" : "1234", $"測試前提：撤權前 {name} 看得到");

            await GrantAsync(side == "需求" ? R.Order : "inv-move", group, []);
            string[] secret = side == "需求" ? ["3087", "3,087", "4321", "4,321"] : ["3087", "3,087", "1234", "1,234"];
            (await ReadMrpAsync(run.Id, c)).Rows[unset].Should().BeEquivalentTo(new
            {
                Demand = side == "需求" ? (decimal?)null : 4321m, Total = side == "需求" ? 1234m : (decimal?)null, Net = (decimal?)null, Outcome = "供應方式未設定",
            });
            foreach (var (name, text) in await EverywhereAsync(reader, run.Id, Mrp))   // 每個出口都要是成功的回應，不是剛好不含數字的錯誤
                foreach (var number in secret) text.Should().NotContain(number, name);
            // 報表整份不給：欄位對這個人不存在，指名是看不到的欄位，不帶任何數字
            foreach (var (columns, filter) in new (string[], (string, decimal)?)[] { (numbers, null), (["處理結果"], ("淨需求", 3000)) })
            {
                report = await LineReportAsync(reader, columns, filter);
                report.Status.Should().BeOneOf([HttpStatusCode.BadRequest, HttpStatusCode.Forbidden], report.Text);
                foreach (var number in secret) report.Text.Should().NotContain(number, "report");
            }
            (await OkAsync(await c.GetAsync($"{Base}/modules/{Mrp}/schema"))).Should().NotContain("淨需求");
        }

        /// <summary>
        /// 證明不了舊紀錄沒算過這個來源就遮住（D-110）：來源改掛一個還沒裝過的整合、又用夥伴沒有的日期欄位時，宣告看起來像「從沒開過」，
        /// 但同一個夥伴經另一個整合計入過。銷售真的從沒開過的公司不受影響，合計照看。
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TP60_RehungSource_StaysHidden(bool counted)   // T-P60、D-110
        {
            const string reader = "sales03";
            await OpenMrpAsync(sales: counted);
            var (top, leg) = (await MakeAsync("邊桌"), await BuyAsync("桌腳"));
            await BomAsync(top, 1, (leg, 2, 0));
            if (counted) await OrderAsync((leg, 4321, "2027-01-15"));
            else await WorkorderAsync(top, 3);
            var run = await MrpAsync();
            if (counted) await Rig.CloseAsync("sales");
            Db(db =>
            {
                var app = db.Set<App>().Single(a => a.Key == "production");
                var integrations = JsonNode.Parse(app.IntegrationsJson!)!.AsArray();
                var other = integrations.Single(g => (string?)g!["code"] == "fromSales")!.DeepClone();
                other["code"] = "orders";
                other["fields"] = new JsonArray();
                integrations.Add(other);
                app.IntegrationsJson = integrations.ToJsonString();
                db.Add(new AppIntegration { AppId = app.Id, Code = "orders", Enabled = true, Status = DynamicModules.Application.Dynamic.AppService.Integrations.IntegrationStatus.Waiting });
                var plans = JsonNode.Parse(app.PlansJson!)!;
                var orders = plans[0]!["demand"]![0]!;
                (orders["integration"], orders["date"]) = ("orders", new JsonArray("sales/order-line.promisedDate"));
                app.PlansJson = plans.ToJsonString();
                return db.SaveForTests();
            });
            var group = await GroupAsync("只看 MRP 結果", reader);
            foreach (var source in new[] { Mrp, Pr, Po, "inv-move", Wo, "prod-report" }) await GrantAsync(source, group, ["read"]);

            var seen = (await ReadMrpAsync(run.Id, App.AsUser(reader))).Rows[leg];
            if (counted) seen.Should().BeEquivalentTo(new { Demand = (decimal?)null, Net = (decimal?)null, Total = 0m });
            else seen.Should().BeEquivalentTo(new { Demand = 6m, Net = 6m, Total = 0m });
        }

        /// <summary>有執行紀錄後，需求來源不能改掛別的整合、也不能改日期欄位，預覽與直接套用都擋。</summary>
        [Fact]
        public async Task TP51_DemandSource_CannotBeRehung_OnceRunsExist()   // T-P51、D-98
        {
            await OpenMrpAsync();
            await OrderAsync((await BuyAsync("桌腳"), 3, "2027-01-15"));
            await MrpAsync();
            var n = 0;
            foreach (var (what, change) in new (string, Action<JsonNode>)[]
                     {
                         ("改掛另一個整合", p =>
                         {
                             var other = p["integrations"]!.AsArray().Single(g => (string?)g!["code"] == "fromSales")!.DeepClone();
                             (other["code"], other["fields"]) = ("orders", new JsonArray());
                             foreach (var k in new[] { "events", "checks", "traceTotals", "conversions", "grants", "printTemplates" }) other.AsObject().Remove(k);
                             p["integrations"]!.AsArray().Add(other);
                             p["plans"]![0]!["demand"]![0]!["integration"] = "orders";
                         }),
                         ("改日期欄位", p => p["plans"]![0]!["demand"]![1]!["date"]!.AsArray().RemoveAt(0)),
                     })
            {
                Restart($"9.9.{++n}", change, "production");
                var preview = await PreviewAsync("production");
                preview.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("code").GetString()).Should().Contain("planRunLog", what);
                var forced = await Admin.PostAsJsonAsync($"{Base}/apps/production/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() });
                forced.IsSuccessStatusCode.Should().BeFalse(what + "：不看預覽直接套用也要擋");
            }
        }
    }
}
