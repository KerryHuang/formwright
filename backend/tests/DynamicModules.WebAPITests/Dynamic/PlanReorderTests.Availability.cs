using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    /// <summary>來源不完整就不執行：應用程式、整合、模組、履約來源、索引、權限（T-P29、T-P37、T-P49 第 8 步、T-P50、T-P59）。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Availability : PlanReorderTests
    {
        private const string Unavailable = "PlanUnavailable", IndexIncomplete = "PlanIndexIncomplete", Outdated = "PlanSourceOutdated", Forbidden = "PlanForbidden";

        private Task<HttpResponseMessage> IntegrationAsync(string app, string code, bool enabled) =>
            Admin.PutAsJsonAsync($"{Base}/apps/{app}/integrations/{code}", new { enabled });

        /// <summary>T-P29：沒開庫存時指名「庫存」擋下。</summary>
        [Fact]
        public async Task TP29_InventoryNotOpen_NamedAndBlocked()
        {
            await OpenAsync(inventory: false);
            (await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("需要先開啟「庫存」才能執行");
            await NothingHappenedAsync();
        }

        /// <summary>T-P29 後段、T-P37：停用任一邊的整合都指名那個整合；恢復後數量重算，照常執行。</summary>
        [Fact]
        public async Task TP29_TP37_IntegrationOff_NamedAndBlocked()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var item = await ItemAsync("螺絲包", 100);
            await ReceiveAsync(await ConfirmedPoAsync(supplier, item, 100), 40);

            foreach (var (app, code, name) in new[] { ("inventory", "fromPurchase", "採購單轉進貨"), ("purchase", "fromInventory", "補貨讀取庫存可用量") })
            {
                await OkAsync(await IntegrationAsync(app, code, false));
                (await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain(name);
                await NothingHappenedAsync();
                await OkAsync(await IntegrationAsync(app, code, true));
            }
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { Available = 40m, OpenPo = 60m, Outcome = "不需補" }, "已進貨量重算過");
        }

        /// <summary>#578：任一邊整合的登記或宣告讀不出來，計畫回不可用、什麼都不建；不會少算那個來源照樣執行。</summary>
        [Fact]
        public async Task IntegrationUnreadable_Blocked_NotUndercounted_578()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 100);
            foreach (var (app, code) in new[] { ("inventory", "fromPurchase"), ("purchase", "fromInventory") })
                foreach (var declaration in new[] { false, true })
                {
                    var (items, decl) = Db(db => { var a = db.Set<App>().Single(x => x.Key == app); return (db.Set<AppIntegration>().Single(r => r.AppId == a.Id && r.Code == code).ItemsJson, a.IntegrationsJson); });
                    void Set(string itemsJson, string? declJson) => Db(db =>
                    {
                        var a = db.Set<App>().Single(x => x.Key == app);
                        a.IntegrationsJson = declJson;
                        db.Set<AppIntegration>().Single(r => r.AppId == a.Id && r.Code == code).ItemsJson = itemsJson;
                        return db.SaveForTests();
                    });
                    Set(declaration ? items : "{ broken", declaration ? "[ broken" : decl);
                    await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable);
                    await NothingHappenedAsync();
                    Set(items, decl);
                }
            await RunAsync();
        }

        /// <summary>
        /// #578 必修 6：宣告讀不出來時，整合還沒安裝也不能當成沒有這個來源；完全無關的整合登記壞了，計畫照常執行。
        /// </summary>
        [Fact]
        public async Task IntegrationUnreadable_OnlyRelatedPlansAreBlocked_578()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 100);
            Db(db =>
            {
                var other = new App { Key = "t-unrelated", NameI18n = new([KeyValuePair.Create("zh-TW", "無關的")]), Status = AppStatus.Open, IntegrationsJson = """
                    [ { "code": "x", "name": { "zh-TW": "無關" }, "with": [ { "id": "purchase", "modules": [ "pr" ] } ],
                        "fields": [ { "module": "m", "block": "main", "code": "f", "type": "text", "label": { "zh-TW": "f" }, "config": {} } ] } ]
                    """ };
                db.Set<App>().Add(other);
                db.SaveForTests();
                db.Set<AppIntegration>().Add(new AppIntegration { AppId = other.Id, Code = "x", Enabled = true, Installed = true, Status = "Active", ItemsJson = "{ broken" });
                return db.SaveForTests();
            });
            await RunAsync();
            var before = Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count());
            var kept = "";

            // 沒安裝、宣告的履約目標只剩模組名稱（必修 5）：不能因為對不到欄位就當成沒有這個來源
            Db(db =>
            {
                var app = db.Set<App>().Single(x => x.Key == "inventory");
                var row = db.Set<AppIntegration>().Single(r => r.AppId == app.Id && r.Code == "fromPurchase");
                (row.Installed, row.Enabled, row.Status, kept) = (false, false, "Disabled", app.IntegrationsJson!);
                app.IntegrationsJson = kept.Replace("\"target\":\"purchase/po-line.receivedQty\"", "\"target\":\"purchase/po-line\"");
                app.IntegrationsJson.Should().NotBe(kept);
                return db.SaveForTests();
            });
            await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable);
            Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count()).Should().Be(before);
            Db(db => { db.Set<App>().Single(x => x.Key == "inventory").IntegrationsJson = kept; return db.SaveForTests(); });

            foreach (var broken in new[] { false, true })
            {
                Db(db =>
                {
                    var app = db.Set<App>().Single(x => x.Key == "inventory");
                    var row = db.Set<AppIntegration>().Single(r => r.AppId == app.Id && r.Code == "fromPurchase");
                    (row.Installed, row.Enabled, row.Status) = (false, false, "Disabled");
                    if (broken) app.IntegrationsJson = "[ broken";
                    return db.SaveForTests();
                });
                await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable);
                Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count()).Should().Be(before);
            }
        }

        /// <summary>T-P59 第 2 步：擁有者自己的模組停用、履約來源沒接上，都指名是哪一個。</summary>
        [Fact]
        public async Task TP59_2_ModuleOff_OrTraceSourceMissing()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 100);
            var lines = Inv.Key("receipt-line");
            await OkAsync(await Admin.PostAsync($"{Base}/modules/{lines}/deactivate", null));
            (await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("進貨明細");
            await OkAsync(await Admin.PostAsync($"{Base}/modules/{lines}/activate", null));

            var ordered = FieldId((await KeysAsync(PrLine))["已轉採購量"]);
            Db(db =>
            {
                db.Set<TraceTotalSource>().RemoveRange(db.Set<TraceTotalSource>().Where(s => s.TargetFieldId == ordered));
                return db.SaveForTests();
            });
            (await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Unavailable)).Should().Contain("採購明細");
            await NothingHappenedAsync();
        }

        /// <summary>T-P49 第 8 步、T-P59 第 4 步：索引或表頭缺漏、索引是舊值，整次不執行；復原後照常。</summary>
        [Fact]
        public async Task TP49_8_TP59_4_IndexGapsOrStale_NotComputed()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var (item, other) = (await ItemAsync("螺絲包", 100, opening: 10), await ItemAsync("墊圈包", null));
            var po = await ConfirmedPoAsync(supplier, item, 30);
            var elsewhere = await ConfirmedPoAsync(supplier, other, 5);
            var line = await FirstLineAsync(po, PoLine);
            var (h, l) = (await KeysAsync(Po), await KeysAsync(PoLine));
            var m = await Inv.F("move");
            var move = R.Id((await Inv.MovesAsync()).Single(x => InventoryRig.Ref(x, m["品項"]) == item));

            async Task BlockedAsync(string why, long record, Action<System.Text.Json.Nodes.JsonObject>? json, Func<RecordIndex, bool>? index, string names)
            {
                var (values, rows) = Db(db => (db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().Single(r => r.Id == record).ValuesJson, db.Set<RecordIndex>().AsNoTracking().Where(i => i.RecordId == record).ToList()));
                Tamper(record, json, index);
                (await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, IndexIncomplete)).Should().Contain(names, why);
                Db(db =>
                {
                    db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == record).ValuesJson = values;
                    db.Set<RecordIndex>().RemoveRange(db.Set<RecordIndex>().Where(i => i.RecordId == record));
                    db.SaveForTests();
                    db.Set<RecordIndex>().AddRange(rows);
                    return db.SaveForTests();
                });
            }
            Func<RecordIndex, bool> Without(string key) => i => i.FieldId != FieldId(key);
            Func<RecordIndex, bool> Change(string key, Action<RecordIndex> to) => i => { if (i.FieldId == FieldId(key)) to(i); return true; };
            var qty = l["未進庫存單位量"];

            await BlockedAsync("數量索引遺失", line, null, Without(qty), "採購明細");
            await BlockedAsync("品項索引遺失", line, null, Without(l["品項"]), "採購明細");
            await BlockedAsync("表頭索引遺失", line, null, Without(l["採購單"]), "採購明細");
            await BlockedAsync("狀態不是選項", po, v => v[h["狀態"]] = "opt_999999999", null, "採購明細");
            await BlockedAsync("倉庫索引遺失", move, null, Without(m["倉庫"]), "庫存異動");
            await BlockedAsync("數量索引是舊值", line, null, Change(qty, i => i.ScaledValue = i.ScaledValue / 3), "採購明細");
            await BlockedAsync("品項索引指到別的品項", line, null, Change(l["品項"], i => i.RefKey = other.ToString()), "採購明細");
            await BlockedAsync("表頭索引指到別張單", line, null, Change(l["採購單"], i => i.RefKey = elsewhere.ToString()), "採購明細");
            Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == po).DeleteFlag = true; return db.SaveForTests(); });
            await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, IndexIncomplete);
            Db(db => { db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == po).DeleteFlag = false; return db.SaveForTests(); });
            await NothingHappenedAsync();

            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { Available = 10m, OpenPo = 30m, Qty = 60m }, "復原後照常");
        }

        /// <summary>T-P59 第 6 步：履約數量和來源單據對不上就不執行；關閉再開啟採購會重算，之後未轉的只算 60。</summary>
        [Fact]
        public async Task TP59_6_FulfilmentOutdated_UntilRecomputed()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var item = await ItemAsync("螺絲包", 200);
            var pr = await PrAsync(item, 100, supplier);
            await MovePrAsync(pr, "已送出");
            var line = await FirstLineAsync(pr, PrLine);
            await ToPoAsync(pr, (line, 40));

            var l = await KeysAsync(PrLine);
            Tamper(line, v => { v[l["已轉採購量"]] = 0; v[l["未轉量"]] = 100; v[l["未轉庫存單位量"]] = 100; }, i =>
            {
                var scale = i.ScaledValue / (decimal?)i.NumberValue;
                if (i.FieldId == FieldId(l["已轉採購量"])) (i.NumberValue, i.ScaledValue) = (0, 0);
                if (i.FieldId == FieldId(l["未轉量"]) || i.FieldId == FieldId(l["未轉庫存單位量"])) (i.NumberValue, i.ScaledValue) = (100, (long)(100 * scale!.Value));
                return true;
            });
            (await RejectedAsync(await PostRunAsync(), HttpStatusCode.Conflict, Outdated)).Should().Contain("請購明細").And.Contain("採購");
            await NothingHappenedAsync(requisitions: 1);

            await Rig.CloseAsync("purchase");
            await OkAsync(await Admin.PostAsync($"{Base}/apps/purchase/reopen", null));
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { OpenPr = 60m, OpenPo = 40m, Total = 100m, Qty = 100m });
        }

        /// <summary>T-P50、T-P36（補貨適用的部分）：有讀取權但看不完整、或產出欄位不能寫，整次擋下並指名；欄位定義唯讀不影響。</summary>
        [Fact]
        public async Task TP50_TP36_PartialSight_Forbidden()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            await ItemAsync("螺絲包", 100, supplier: supplier);
            const string Reader = "sales03";
            var who = App.AsUser(Reader);
            var group = await GroupAsync("補貨專員", Reader);
            string[] read = ["read"], add = ["read", "add"];
            async Task FullAsync()
            {
                foreach (var m in new[] { Run, Pr }) await GrantAsync(m, group, add);
                foreach (var m in new[] { Po, Inv.Key("move"), Inv.Key("reserve"), Inv.Key("warehouse"), Inv.Key("lot"), Inv.Key("receipt"), Inv.Key("preturn"), "master-unit", "master-partner" })
                    await GrantAsync(m, group, read);
                await GrantAsync(ItemModule, group, read, visible: ["最低量", "補貨量", "主要供應商"]);
            }
            await FullAsync();
            // 整句比對：只缺這一項，不是因為別的模組也讀不到才被擋
            async Task ForbiddenAsync(string module, string action)
            {
                (await RejectedAsync(await PostRunAsync(who), HttpStatusCode.Forbidden, Forbidden)).Should().Contain($"執行這個計畫需要「{module}」的{action}權限");
                await NothingHappenedAsync();
            }

            await GrantAsync(Pr, group, add, scope: "own");
            await ForbiddenAsync("請購單", "讀取");
            await GrantAsync(Pr, group, add);
            foreach (var (module, label, name) in new[]
                     {
                         (PoLine, "未進庫存單位量", "採購明細"), (PoLine, "已進貨量", "採購明細"), (PoLine, "換算率", "採購明細"),
                         (ItemModule, "供應方式", "品項"), ("master-item-uom", "啟用", "換算單位"),
                     })
            {
                var actions = module == ItemModule ? read : [];
                await GrantAsync(module, group, actions, hidden: [label]);
                await ForbiddenAsync(name, "讀取");
                await GrantAsync(module, group, actions);
            }
            await GrantAsync(PrLine, group, [], readOnly: ["供應商"]);
            await ForbiddenAsync("請購明細", "欄位寫入");
            await GrantAsync(PrLine, group, []);

            // 欄位定義本身唯讀、權限可寫：計畫照樣帶值
            var field = (await Rig.FieldsAsync(PrLine)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "供應商");
            var config = System.Text.Json.Nodes.JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
            config["readOnly"] = true;
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/fields/{field.GetProperty("id").GetInt64()}", new
            {
                type = field.GetProperty("type").GetString(), label = field.GetProperty("label"), config, blockId = field.GetProperty("blockId").GetInt64(),
            }));
            await RunAsync(who);
            var pr = (await ListAsync(Pr)).Should().ContainSingle().Subject;
            pr.GetProperty("createdUserId").GetString().Should().Be(Reader);
            (await LinesOfAsync(R.Id(pr), PrLine)).Single()["供應商"].GetInt64().Should().Be(supplier);
        }
    }
}
