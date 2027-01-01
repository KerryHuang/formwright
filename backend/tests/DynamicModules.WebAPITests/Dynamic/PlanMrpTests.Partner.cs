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
    public sealed class Partner : PlanMrpTests
    {
        private const string Unavailable = "PlanUnavailable", Outdated = "PlanPartnerOutdated", MrpKey = "production.prod-mrp";

        /// <summary>改掉存下的宣告（計畫或整合），模擬客戶匯入的、或版本不同的積木包。</summary>
        private void Plan(Action<JsonObject> change) => Db(db =>
        {
            var app = db.Set<App>().Single(a => a.Key == "production");
            var json = JsonNode.Parse(app.PlansJson!)!;
            change(json[0]!.AsObject());
            app.PlansJson = json.ToJsonString();
            return db.SaveForTests();
        });

        private void Integration(string app, string code, Action<JsonObject> change) => Db(db =>
        {
            var row = db.Set<App>().Single(a => a.Key == app);
            var json = JsonNode.Parse(row.IntegrationsJson!)!.AsArray();
            change(json.OfType<JsonObject>().Single(g => (string?)g["code"] == code));
            row.IntegrationsJson = json.ToJsonString();
            return db.SaveForTests();
        });

        private static JsonObject Output(JsonObject integration) => integration["planOutputs"]![0]!.AsObject();

        private static JsonObject Set(JsonNode output, string list, string from) => output[list]!.AsArray().OfType<JsonObject>().Single(s => (string?)s["from"] == from);

        /// <summary>自製與外購各缺一項，已經執行過一次：一張工令草稿、一張請購草稿。</summary>
        private async Task<(long Wo, long Pr)> RanOnceAsync()
        {
            await OpenMrpAsync();
            var (top, board) = (await MakeAsync("桌面板"), await BuyAsync("板材"));
            await BomAsync(top, 1, (board, 2, 0));
            await OrderAsync((top, 3, "2027-01-15"));
            (await MrpAsync()).Int("產生單據張數").Should().Be(2);
            return (R.Id((await ListAsync(Wo)).Single()), R.Id((await ListAsync(Pr)).Single()));
        }

        /// <summary>擋下、指名，而且什麼都沒做：連舊草稿都還在（回收之前就擋）。</summary>
        private async Task BlockedAsync(string code, string name, (long Wo, long Pr) kept)
        {
            (await RejectedAsync(await PostMrpAsync(acknowledge: "plan:prod-mrp:1-999999"), HttpStatusCode.Conflict, code)).Should().Contain($"「{name}」");
            (await ListAsync(Mrp)).Should().ContainSingle();
            ((await ListAsync(Wo)).Select(R.Id), (await ListAsync(Pr)).Select(R.Id)).Should().BeEquivalentTo((new[] { kept.Wo }, new[] { kept.Pr }));
        }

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

        /// <summary>夥伴的來源與產出：對象要指向計畫的對象模組，數量、日期、帶值的型別與目標要對，明細要屬於目標；欄位「存在」不夠。</summary>
        [Theory]
        [InlineData("demand-subject-other-module", "訂單明細")]
        [InlineData("demand-subject-not-reference", "訂單明細")]
        [InlineData("demand-qty-not-number", "訂單明細")]
        [InlineData("demand-date-not-date", "訂單明細")]
        [InlineData("demand-origin-not-reference", "訂單明細")]
        [InlineData("supply-subject-other-module", "採購明細")]
        [InlineData("supply-qty-not-number", "採購明細")]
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
        [InlineData("own-output-no-subject", "工令")]
        public async Task TP37_PartnerDeclaration_IsCheckedLikeOwn(string what, string name)   // T-P37、D-116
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
            await BlockedAsync(Unavailable, name, kept);
        }

        /// <summary>拿掉回收、加上排程：淨需求計畫由排程跑（內建的 MRP 要人確認回收，不能排程）。</summary>
        private async Task ScheduledAsync()
        {
            await OpenMrpAsync();
            var leg = await BuyAsync("桌腳");
            await OrderAsync((leg, 5, "2027-01-15"));
            await GrantAsync(Mrp, await MrpGroupAsync(), ["read", "add"]);
            await MembersAsync("生管組", Planner);
            Plan(p => { p.Remove("recycle"); p["schedule"] = new JsonObject { ["time"] = "06:00" }; });
            At(5, "05:00");
            await ScheduleAsync(Planner, key: MrpKey);
        }

        private async Task<(bool Active, bool Changed)> StateAsync() =>
            await SettingAsync(MrpKey) is var s ? (s.GetProperty("active").GetBoolean(), s.GetProperty("closedByChange").GetBoolean()) : default;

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
