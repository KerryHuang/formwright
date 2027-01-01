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
    /// <summary>夥伴的宣告和計畫自己的宣告受同樣的檢查：範圍、型別與目標、必要的帶值、該有的產出；不成立就在回收之前擋下。</summary>
    [Trait("Category", "Postgres")]
    public abstract class PartnerCases : PlanMrpTests
    {
        private protected const string Unavailable = "PlanUnavailable", Outdated = "PlanPartnerOutdated", MrpKey = "production.prod-mrp";

        /// <summary>改掉存下的宣告（計畫或整合），模擬客戶匯入的、或版本不同的積木包。</summary>
        private protected void Plan(Action<JsonObject> change) => Db(db =>
        {
            var app = db.Set<App>().Single(a => a.Key == "production");
            var json = JsonNode.Parse(app.PlansJson!)!;
            change(json[0]!.AsObject());
            app.PlansJson = json.ToJsonString();
            return db.SaveForTests();
        });

        private protected void Integration(string app, string code, Action<JsonObject> change) => Db(db =>
        {
            var row = db.Set<App>().Single(a => a.Key == app);
            var json = JsonNode.Parse(row.IntegrationsJson!)!.AsArray();
            change(json.OfType<JsonObject>().Single(g => (string?)g["code"] == code));
            row.IntegrationsJson = json.ToJsonString();
            return db.SaveForTests();
        });

        private protected static JsonObject Output(JsonObject integration) => integration["planOutputs"]![0]!.AsObject();

        private protected static JsonObject Set(JsonNode output, string list, string from) => output[list]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["from"] == from);

        /// <summary>自製與外購各缺一項，已經執行過一次：一張工令草稿、一張請購草稿。</summary>
        private protected async Task<(long Wo, long Pr)> RanOnceAsync()
        {
            await OpenMrpAsync();
            var (top, board) = (await MakeAsync("桌面板"), await BuyAsync("板材"));
            await BomAsync(top, 1, (board, 2, 0));
            await OrderAsync((top, 3, "2027-01-15"));
            (await MrpAsync()).Int("產生單據張數").Should().Be(2);
            return (R.Id((await ListAsync(Wo)).Single()), R.Id((await ListAsync(Pr)).Single()));
        }

        /// <summary>擋下、指名，而且什麼都沒做：連舊草稿都還在（回收之前就擋）。</summary>
        private protected async Task BlockedAsync(string code, string name, (long Wo, long Pr) kept)
        {
            // 還沒確認時也一樣：不能先請人確認要刪哪些草稿，按了才說不能執行
            (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, code)).Should().Contain($"「{name}」");
            (await RejectedAsync(await PostMrpAsync(acknowledge: "plan:prod-mrp:1-999999"), HttpStatusCode.Conflict, code)).Should().Contain($"「{name}」");
            (await ListAsync(Mrp)).Should().ContainSingle();
            ((await ListAsync(Wo)).Select(R.Id), (await ListAsync(Pr)).Select(R.Id)).Should().BeEquivalentTo((new[] { kept.Wo }, new[] { kept.Pr }));
        }

        /// <summary>關掉欄位的索引（設計器會擋，這裡直接改：夥伴的舊版、或匯入的積木包本來就沒開）；<paramref name="symbol"/> 是積木包/模組.欄位。</summary>
        private protected Task UnindexAsync(string module, string symbol)
        {
            var (app, local) = (symbol.Split('/')[0], symbol.Split('/')[1]);
            return Task.FromResult(Db(db =>
            {
                var appId = db.Set<App>().Single(a => a.Key == app).Id;
                var id = db.Set<AppField>().Single(f => f.AppId == appId && f.Name == local).FieldId;
                var field = db.Set<Field>().Single(f => f.Id == id);
                field.ModuleId.Should().Be(db.Set<Module>().Single(m => m.Key == module).Id);
                field.Config = field.Config with { IsFilterable = false, IsSortable = false };
                return db.SaveForTests();
            }));
        }

        /// <summary>刪掉整個積木包（先關閉）；回結果頁的提醒。</summary>
        private protected async Task<string> RemoveAsync(string app)
        {
            await Rig.CloseAsync(app);
            var check = await JsonOf(await Admin.GetAsync($"{Base}/apps/{app}/delete-check"));
            return await OkAsync(await Admin.DeleteAsync($"{Base}/apps/{app}?purged={check.GetProperty("purgedTotal").GetInt32()}"));
        }

        /// <summary>刪掉之後重新開啟：群組還在，照名稱對應回去。</summary>
        private protected async Task OpenAgainAsync(string app)
        {
            var text = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "apps", $"{app}.app.json"));
            var existing = (await JsonOf(await Admin.GetAsync($"{Base}/admin/groups"))).EnumerateArray().ToLookup(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString()!, g => g.GetProperty("id").GetInt64());
            var map = JsonNode.Parse(text)!["groups"]!.AsArray().ToDictionary(g => (string)g!["code"]!,
                g => existing[(string)g!["name"]!["zh-TW"]!].Select(id => (object)new { mode = "map", groupId = id }).FirstOrDefault() ?? new { mode = "create" });
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/apps/packages/{app}/open", new { groupMap = map }));
        }

        /// <summary>拿掉回收、加上排程：淨需求計畫由排程跑（內建的 MRP 要人確認回收，不能排程）。</summary>
        private protected async Task ScheduledAsync(bool order = true)
        {
            await OpenMrpAsync();
            var leg = await BuyAsync("桌腳");
            if (order) await OrderAsync((leg, 5, "2027-01-15"));
            await GrantAsync(Mrp, await MrpGroupAsync(), ["read", "add"]);
            await MembersAsync("生管組", Planner);
            Plan(p => { p.Remove("recycle"); p["schedule"] = new JsonObject { ["time"] = "06:00" }; });
            At(5, "05:00");
            await ScheduleAsync(Planner, key: MrpKey);
        }

        private protected async Task<(bool Active, bool Changed)> StateAsync() =>
            await SettingAsync(MrpKey) is var s ? (s.GetProperty("active").GetBoolean(), s.GetProperty("closedByChange").GetBoolean()) : default;

        private protected async Task TP37_PartnerDeclaration_IsCheckedLikeOwnAsync(string what, string name)
        {
            var kept = await RanOnceAsync();
            JsonObject Demand(JsonObject p) => p["demand"]![0]!.AsObject();
            JsonObject OpenPo(JsonObject p) => p["supply"]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["code"] == "open-po");
            void Out(Action<JsonObject> change) => Integration("purchase", "fromProduction", g => change(Output(g)));
            switch (what)
            {
                case "demand-subject-other-module": Plan(p => Demand(p)["subject"] = "sales/order-line.unit"); break;
                case "demand-subject-not-reference": Plan(p => Demand(p)["subject"] = "sales/order-line.itemName"); break;
                case "demand-qty-not-number": Plan(p => Demand(p)["qty"] = "sales/order-line.itemName"); break;
                case "demand-date-not-date": Plan(p => Demand(p)["date"] = new JsonArray("sales/order-line.itemName")); break;
                case "demand-date-self": Plan(p => Demand(p)["date"] = new JsonArray("$parent.$id")); break;
                case "own-date-self": Plan(p => p["demand"]![1]!["date"] = new JsonArray("$parent.$id")); break;
                case "demand-qty-unindexed": await UnindexAsync(R.OrderLine, "sales/order-line.openStockQty"); break;
                case "supply-qty-unindexed": await UnindexAsync(PoLine, "purchase/po-line.openStockQty"); break;
                case "own-qty-unindexed": await UnindexAsync(WoMaterial, "production/wo-material.openQty"); break;
                case "own-output-qty-on-active-integration": Plan(p => Set(p["outputs"]![0]!, "set", "$qty")["integration"] = "fromSales"); break;
                case "own-output-subject-on-active-integration": Plan(p => Set(p["outputs"]![0]!, "set", "$subject")["integration"] = "fromSales"); break;
                case "own-output-unit-on-active-integration": Plan(p => Set(p["outputs"]![0]!, "set", "$unit")["integration"] = "fromSales"); break;
                case "own-output-qty-on-disabled-integration":
                    Plan(p => Set(p["outputs"]![0]!, "set", "$qty")["integration"] = "fromSales");
                    await OkAsync(await Admin.PutAsJsonAsync($"{Base}/apps/production/integrations/fromSales", new { enabled = false }));
                    break;
                case "own-output-qty-on-uninstalled-integration":
                    await Rig.CloseAsync("sales");
                    Plan(p => Set(p["outputs"]![0]!, "set", "$qty")["integration"] = "fromSales");
                    Db(db =>
                    {
                        var production = db.Set<App>().Single(a => a.Key == "production").Id;
                        var row = db.Set<AppIntegration>().Single(i => i.AppId == production && i.Code == "fromSales");
                        (row.Installed, row.ItemsJson) = (false, "{}");
                        return db.SaveForTests();
                    });
                    break;
                case "demand-origin-not-reference": Plan(p => Demand(p)["origin"] = JsonNode.Parse("""[ { "field": "sales/order-line.itemName" } ]""")); break;
                case "supply-subject-other-module": Plan(p => OpenPo(p)["subject"] = "purchase/po-line.unit"); break;
                case "supply-qty-not-number": Plan(p => OpenPo(p)["qty"] = "purchase/po-line.itemName"); break;
                case "output-subject-other-module": Out(o => { Set(o, "lineSet", "$unit")["to"] = "pr-line.item"; Set(o, "lineSet", "$subject")["to"] = "pr-line.unit"; }); break;
                case "output-qty-not-number": Out(o => Set(o, "lineSet", "$qty")["to"] = "pr-line.itemName"); break;
                case "output-unit-other-module": Out(o => { o["lineSet"]!.AsArray().Remove(Set(o, "lineSet", "item/item.mainSupplier")); Set(o, "lineSet", "$unit")["to"] = "pr-line.supplier"; }); break;
                case "output-date-not-date": Out(o => Set(o, "lineSet", "$date")["to"] = "pr-line.note"); break;
                case "output-carried-other-module": Out(o => Set(o, "lineSet", "item/item.mainSupplier")["from"] = "item/item.stockUnit"); break;
                case "output-field-elsewhere": Out(o => Set(o, "lineSet", "$date")["to"] = "pr.needDate"); break;
                case "output-lines-elsewhere": Out(o => o["lines"] = "po-line"); break;
                case "output-no-qty": Out(o => o["lineSet"]!.AsArray().Remove(Set(o, "lineSet", "$qty"))); break;
                // 品質沒開：標了整合的項目會被略過，必要的帶值就少了一個
                case "output-qty-on-closed-integration":
                    Integration("purchase", "fromInventory", g => g["with"]!.AsArray().Add(new JsonObject { ["id"] = "quality", ["modules"] = new JsonArray("ncr") }));
                    Out(o => Set(o, "lineSet", "$qty")["integration"] = "fromInventory");
                    break;
                case "own-output-no-subject": Plan(p => { var o = p["outputs"]![0]!; o["set"]!.AsArray().Remove(Set(o, "set", "$subject")); }); break;
                default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
            }
            await BlockedAsync(what.EndsWith("-unindexed", StringComparison.Ordinal) ? "PlanIndexIncomplete" : Unavailable, name, kept);
        }
    }

    /// <summary>需求與供給來源的宣告：對象、數量、日期、來源欄位與索引。</summary>
    [Trait("Category", "Postgres")]
    public sealed class PartnerSources : PartnerCases
    {
        /// <summary>夥伴的來源與產出：對象要指向計畫的對象模組，數量、日期、帶值的型別與目標要對，明細要屬於目標；欄位「存在」不夠。</summary>
        [Theory]
        [InlineData("demand-subject-other-module", "訂單明細")]
        [InlineData("demand-subject-not-reference", "訂單明細")]
        [InlineData("demand-qty-not-number", "訂單明細")]
        [InlineData("demand-date-not-date", "訂單明細")]
        [InlineData("demand-date-self", "訂單明細")]
        [InlineData("demand-qty-unindexed", "訂單明細")]
        [InlineData("demand-origin-not-reference", "訂單明細")]
        [InlineData("supply-subject-other-module", "採購明細")]
        [InlineData("supply-qty-not-number", "採購明細")]
        [InlineData("supply-qty-unindexed", "採購明細")]
        [InlineData("own-date-self", "用料")]
        [InlineData("own-qty-unindexed", "用料")]
        public Task TP37_PartnerDeclaration_IsCheckedLikeOwn(string what, string name) => TP37_PartnerDeclaration_IsCheckedLikeOwnAsync(what, name);   // T-P37、D-116
    }

    /// <summary>夥伴替計畫加的產出：帶值的型別與目標、必要的帶值，以及該有的產出不見了。</summary>
    [Trait("Category", "Postgres")]
    public sealed class PartnerOutputs : PartnerCases
    {
        /// <summary>夥伴的來源與產出：對象要指向計畫的對象模組，數量、日期、帶值的型別與目標要對，明細要屬於目標；欄位「存在」不夠。</summary>
        [Theory]
        [InlineData("output-subject-other-module", "請購明細")]
        [InlineData("output-qty-not-number", "請購明細")]
        [InlineData("output-unit-other-module", "請購明細")]
        [InlineData("output-date-not-date", "請購明細")]
        [InlineData("output-carried-other-module", "請購明細")]
        // 寫法本身就不對的，讀回宣告時已判成損壞（和匯入同一份檢查），指名宣告所屬的積木包
        [InlineData("output-field-elsewhere", "採購")]
        [InlineData("output-lines-elsewhere", "採購")]
        [InlineData("output-no-qty", "採購")]
        [InlineData("output-qty-on-closed-integration", "採購")]
        public Task TP37_PartnerDeclaration_IsCheckedLikeOwn(string what, string name) => TP37_PartnerDeclaration_IsCheckedLikeOwnAsync(what, name);   // T-P37、D-116

        /// <summary>
        /// 生產先升、採購還是沒有請購產出的舊版：執行前就擋並指名要更新採購，不能當成採購沒開；採購升好後照常；
        /// 採購真的關閉才是「採購未開啟」；重新開啟後恢復。
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TP37_PartnerWithoutTheOutput_IsOutdated_NotClosed(bool wholeIntegration)   // T-P37、D-117
        {
            var kept = await RanOnceAsync();
            string? saved = null;
            AppIntegration? row = null;
            Db(db =>
            {
                var app = db.Set<App>().Single(a => a.Key == "purchase");
                saved = app.IntegrationsJson;
                var json = JsonNode.Parse(saved!)!.AsArray();
                var g = json.OfType<JsonObject>().Single(x => (string?)x["code"] == "fromProduction");
                if (!wholeIntegration) g.Remove("planOutputs");
                else
                {
                    json.Remove(g);
                    row = db.Set<AppIntegration>().Single(i => i.AppId == app.Id && i.Code == "fromProduction");
                    db.Remove(row);
                }
                app.IntegrationsJson = json.ToJsonString();
                return db.SaveForTests();
            });
            await BlockedAsync(Outdated, "採購", kept);

            // 採購真正關閉：外購缺口留在結果，不是錯誤
            await Rig.CloseAsync("purchase");
            var closed = await ConfirmedMrpAsync();
            closed.Rows.Values.Should().ContainSingle(r => r.Outcome == "採購未開啟，未產生請購");
            await OkAsync(await Admin.PostAsync($"{Base}/apps/purchase/reopen", null));
            await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, Outdated);

            // 採購也升好了
            Db(db =>
            {
                db.Set<App>().Single(a => a.Key == "purchase").IntegrationsJson = saved;
                if (row is not null) db.Add(row);
                return db.SaveForTests();
            });
            (await ConfirmedMrpAsync()).Int("產生單據張數").Should().Be(2);
        }
    }

    /// <summary>計畫自己的產出與餘額帳：必要的帶值不能標整合，舊的存法照樣讀得懂。</summary>
    [Trait("Category", "Postgres")]
    public sealed class PartnerOwnOutputs : PartnerCases
    {
        /// <summary>夥伴的來源與產出：對象要指向計畫的對象模組，數量、日期、帶值的型別與目標要對，明細要屬於目標；欄位「存在」不夠。</summary>
        [Theory]
        [InlineData("own-output-no-subject", "工令")]
        // 舊版存下的：必要的帶值標了整合。整合在運作、停用、沒裝過都一樣不行，不能等它關閉才發現少帶
        [InlineData("own-output-qty-on-active-integration", "工令")]
        [InlineData("own-output-qty-on-disabled-integration", "工令")]
        [InlineData("own-output-qty-on-uninstalled-integration", "工令")]
        [InlineData("own-output-subject-on-active-integration", "工令")]
        [InlineData("own-output-unit-on-active-integration", "工令")]
        public Task TP37_PartnerDeclaration_IsCheckedLikeOwn(string what, string name) => TP37_PartnerDeclaration_IsCheckedLikeOwnAsync(what, name);   // T-P37、D-116

        /// <summary>餘額帳的數量欄位沒有索引：一樣在確認視窗之前就擋。</summary>
        [Fact]
        public async Task TP37_BalanceWithoutIndex_IsBlockedBeforeConfirm()   // T-P37、D-116
        {
            var kept = await RanOnceAsync();
            var id = FieldId((await KeysAsync("inv-move"))["數量（庫存單位，入正出負）"]);
            Db(db => { var f = db.Set<Field>().Single(x => x.Id == id); f.Config = f.Config with { IsFilterable = false, IsSortable = false }; return db.SaveForTests(); });
            await BlockedAsync("PlanIndexIncomplete", "庫存異動", kept);
        }

        /// <summary>
        /// 舊版把每個對象一張的產出存成 <c>lineSet: []</c>（自己的計畫與夥伴的 planOutputs 都會）：讀回時當成沒寫，照常執行，匯出的檔案可以再匯入。
        /// </summary>
        [Fact]
        public async Task TP37_StoredEmptyLineSet_StillRunsAndExports()   // T-P37、§8.1
        {
            await RanOnceAsync();
            Plan(p => p["outputs"]![0]!["lineSet"] = new JsonArray());
            Integration("sales", "withInventory", g =>
            {
                g["with"]!.AsArray().Add(new JsonObject { ["id"] = "production", ["modules"] = new JsonArray("mrp-run") });
                g["planOutputs"] = new JsonArray(JsonNode.Parse(
                    """{ "plan": "production/prod-other", "code": "quote", "target": "quote", "per": "subject", "lineSet": [], "set": [ { "to": "quote.item", "from": "$subject" }, { "to": "quote.qty", "from": "$qty" } ] }"""));
            });
            (await ConfirmedMrpAsync()).Int("產生單據張數").Should().Be(2);

            foreach (var app in new[] { "production", "sales" })
            {
                var exported = JsonNode.Parse(await (await Admin.GetAsync($"{Base}/apps/{app}/export")).Content.ReadAsStringAsync())!;
                var outputs = (exported["plans"]?.AsArray() ?? []).SelectMany(p => p!["outputs"]!.AsArray())
                    .Concat((exported["integrations"]?.AsArray() ?? []).SelectMany(g => g!["planOutputs"]?.AsArray() ?? [])).OfType<JsonObject>().ToList();
                outputs.Should().Contain(o => (string?)o["per"] == "subject", app).And.OnlyContain(o => (string?)o["per"] != "subject" || !o.ContainsKey("lineSet"), app);
                if (app == "production") DynamicModules.Application.Dynamic.AppService.AppJson.Parse(exported.ToJsonString()).Errors.Should().BeEmpty();
            }
        }
    }

    /// <summary>移除夥伴：不被計畫擋，之後照沒開它執行；範圍變了才關閉排程。</summary>
    [Trait("Category", "Postgres")]
    public sealed class PartnerRemoved : PartnerCases
    {
        /// <summary>
        /// 只經選用整合提供需求、供給或產出的夥伴可以整個移除（銷售、採購、庫存都一樣）：之後照「沒開這個夥伴」執行，重新開啟後恢復。
        /// 平常單獨停用那些欄位照樣擋。
        /// </summary>
        [Theory]
        [InlineData("sales")]
        [InlineData("purchase")]
        [InlineData("inventory")]
        public async Task TP37_PartnerRemoved_RunsAsClosed_ReopenRestores(string partner)   // T-P37、D-121
        {
            await OpenMrpAsync();
            foreach (var w in await ListAsync("inv-warehouse")) await DeleteRecordAsync(R.Id(w));   // 有資料的積木包本來就不能刪
            var (top, leg) = (await MakeAsync("邊桌"), await BuyAsync("桌腳"));
            await BomAsync(top, 1, (leg, 2, 0));
            var link = FieldId((await KeysAsync(Wo))["為訂單（參考）"]);
            (await Admin.PutAsJsonAsync($"{Base}/fields/{link}/status", new { status = "Inactive" })).StatusCode.Should().Be(HttpStatusCode.Conflict, "單獨停用照樣擋");

            await RemoveAsync(partner);
            (await ListAsync(Mrp)).Should().BeEmpty();
            await WorkorderAsync(top, 5);
            if (partner == "inventory") (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("「庫存」");
            else
            {
                // 照樣算得出來；夥伴開過再移除，證明不了紀錄沒計入它，掛著它的那一邊與淨需求對所有人遮住（D-110）
                var row = (await MrpAsync()).Rows[leg];
                if (partner == "sales") row.Should().BeEquivalentTo(new { Demand = (decimal?)null, OpenPr = 0m, Total = 0m, Net = (decimal?)null, Qty = 10m, Outcome = Suggested });
                else row.Should().BeEquivalentTo(new { Demand = 10m, OpenPr = (decimal?)null, Total = (decimal?)null, Net = (decimal?)null, Outcome = "採購未開啟，未產生請購" });
            }

            _keys.Clear();
            await OpenAgainAsync(partner);
            if (partner == "sales")
            {
                (await KeysAsync(Wo)).Should().ContainKey("為訂單（參考）");
                foreach (var e in new[] { "prod-order-to-workorder", "inv-order-reserve" }) await EventActiveAsync(e, false);   // 重開會跟著啟用，這裡只看計畫
                await OrderAsync((top, 7, "2027-01-15"));
            }
            var run = partner == "sales" ? await ConfirmedMrpAsync() : await MrpAsync();
            run.Rows[leg].Should().BeEquivalentTo(new { Demand = partner == "sales" ? 14m : 10m, Outcome = Suggested });
            (await ListAsync(Pr)).Should().ContainSingle();
        }

        /// <summary>移除提供產出的夥伴：還沒到排程時間就關閉排程、通知，並寫在移除結果；重新開啟後要管理員自己再開。</summary>
        [Fact]
        public async Task TP28_PartnerRemoved_ClosesScheduleAtOnce()   // T-P28、D-118
        {
            await ScheduledAsync();
            (await RemoveAsync("purchase")).Should().Contain("MRP 需求計畫");
            (await StateAsync()).Should().Be((false, true));
            Notices("planChanged").Select(n => n.UserId).Should().Equal("admin");
            await OpenAgainAsync("purchase");
            (await StateAsync()).Should().Be((false, true));
            At(5, "06:30");
            await TickAsync();
            (await ListAsync(Mrp)).Should().BeEmpty();
        }

        /// <summary>移除只提供需求的夥伴：計畫範圍沒變（同夥伴沒開），排程照舊。</summary>
        [Fact]
        public async Task TP28_DemandPartnerRemoved_ScheduleStaysOpen()   // T-P28、D-118
        {
            await ScheduledAsync(order: false);
            (await RemoveAsync("sales")).Should().NotContain("MRP 需求計畫");
            (await StateAsync()).Should().Be((true, false));
        }
    }

    /// <summary>排程同意過的範圍包含夥伴的產出：變了就關閉。</summary>
    [Trait("Category", "Postgres")]
    public sealed class PartnerSchedule : PartnerCases
    {
        /// <summary>產出依宣告順序挑第一個成立的：兩個產出只是對調順序，開出來的單據就不同，也要關閉排程（升版當場、舊設定頁、到期前再核對一次）。</summary>
        [Theory]
        [InlineData("upgrade")]
        [InlineData("stale-page")]
        [InlineData("tick")]
        public async Task TP28_Schedule_Closes_WhenOutputOrderChanges(string found)   // T-P28、D-118
        {
            await ScheduledAsync();
            JsonArray Outputs(JsonNode p) => p["integrations"]!.AsArray().OfType<JsonObject>().Single(g => (string?)g["code"] == "fromProduction")["planOutputs"]!.AsArray();
            void Two(JsonNode p, bool swapped)
            {
                var second = Outputs(p)[0]!.DeepClone();
                second["code"] = "urgent";
                second["lineSet"]!.AsArray().Remove(Set(second, "lineSet", "item/item.mainSupplier"));
                Outputs(p).Insert(swapped ? 0 : 1, second);
            }
            Restart("9.9.8", p => Two(p, swapped: false));
            await UpgradeAsync();
            await ScheduleAsync(Planner, key: MrpKey);
            (await StateAsync()).Should().Be((true, false));
            var stale = (await SettingAsync(MrpKey)).GetProperty("rowVersion").GetString();

            if (found == "upgrade")
            {
                Restart("9.9.9", p => Two(p, swapped: true));
                (await UpgradeAsync()).Should().Contain("MRP 需求計畫");
            }
            else Integration("purchase", "fromProduction", g => { var list = g["planOutputs"]!.AsArray(); var first = list[0]!; list.RemoveAt(0); list.Add(first); });
            if (found == "stale-page")
                (await Admin.PutAsJsonAsync($"{Base}/plans/settings/{MrpKey}", new { active = true, runAsUserId = Planner, rowVersion = stale })).StatusCode.Should().Be(HttpStatusCode.Conflict);
            At(5, "06:30");
            await TickAsync();
            (await StateAsync()).Should().Be((false, true));
            (await ListAsync(Mrp)).Should().BeEmpty();
        }

        /// <summary>夥伴沒改：排程照跑。夥伴只改名稱、或暫時關閉：排程照舊開著。</summary>
        [Fact]
        public async Task TP28_Schedule_StaysOpen_WhenPartnerScopeIsTheSame()   // T-P28、U-35
        {
            await ScheduledAsync();
            Integration("purchase", "fromProduction", g => g["name"]!["zh-TW"] = "改了名稱");
            await Rig.CloseAsync("purchase");
            await OkAsync(await Admin.PostAsync($"{Base}/apps/purchase/reopen", null));
            At(5, "06:30");
            await TickAsync();
            (await StateAsync()).Should().Be((true, false));
            (await ListAsync(Mrp)).Should().ContainSingle();
            (await ListAsync(Pr)).Should().ContainSingle();
        }

        /// <summary>U-35：夥伴提供的產出也是同意過的範圍。改目標、條件、帶值，多一個或少一個產出都要關閉排程、通知，開著的設定頁也不能直接存回。</summary>
        [Theory]
        [InlineData("set")]
        [InlineData("when")]
        [InlineData("overflow")]
        [InlineData("added")]
        [InlineData("added-by-another-app")]
        [InlineData("with")]
        public async Task TP28_Schedule_Closes_WhenPartnerScopeChanges(string what)   // T-P28、U-35、D-118
        {
            await ScheduledAsync();
            var stale = (await SettingAsync(MrpKey)).GetProperty("rowVersion").GetString();
            void Out(Action<JsonObject> change) => Integration("purchase", "fromProduction", g => change(Output(g)));
            switch (what)
            {
                case "set": Out(o => o["lineSet"]!.AsArray().Remove(Set(o, "lineSet", "item/item.mainSupplier"))); break;
                case "when": Out(o => o["when"]!["all"]!.AsArray().RemoveAt(1)); break;
                case "overflow": Out(o => o.Remove("overflow")); break;
                case "added": Integration("purchase", "fromProduction", g => { var o = Output(g).DeepClone(); o["code"] = "more"; g["planOutputs"]!.AsArray().Add(o); }); break;
                case "added-by-another-app": Integration("sales", "withInventory", g =>
                {
                    g["with"]!.AsArray().Add(new JsonObject { ["id"] = "production", ["modules"] = new JsonArray("mrp-run") });
                    g["planOutputs"] = new JsonArray(JsonNode.Parse(
                    """{ "plan": "production/prod-mrp", "code": "quote", "target": "quote", "lines": "quote-line", "per": "run", "lineSet": [ { "to": "quote-line.item", "from": "$subject" }, { "to": "quote-line.qty", "from": "$qty" } ] }"""));
                }); break;
                case "with": Integration("purchase", "fromProduction", g => g["with"]!.AsArray().Add(new JsonObject { ["id"] = "inventory", ["modules"] = new JsonArray("move") })); break;
            }
            // 開著設定頁的人不能照舊內容直接存回
            (await Admin.PutAsJsonAsync($"{Base}/plans/settings/{MrpKey}", new { active = true, runAsUserId = Planner, rowVersion = stale })).StatusCode.Should().Be(HttpStatusCode.Conflict);

            At(5, "06:30");
            await TickAsync();
            (await StateAsync()).Should().Be((false, true));
            (await ListAsync(Mrp)).Should().BeEmpty("範圍不是當初同意的那一份，不能跑");
            Notices("planChanged").Select(n => n.UserId).Should().Equal("admin");
        }

        /// <summary>夥伴升版改了產出：升版當場就關閉別人的排程，並寫在升版結果。</summary>
        [Fact]
        public async Task TP28_PartnerUpgrade_ClosesScheduleAtOnce()   // T-P28、U-35、D-118
        {
            await ScheduledAsync();
            Restart("9.9.9", p => Output(p["integrations"]!.AsArray().OfType<JsonObject>().Single(g => (string?)g["code"] == "fromProduction")).Remove("overflow"));
            (await UpgradeAsync()).Should().Contain("MRP 需求計畫");
            (await StateAsync()).Should().Be((false, true));
        }
    }
}
