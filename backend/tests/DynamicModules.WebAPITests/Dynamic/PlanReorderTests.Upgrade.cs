using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    // ---- 內建目錄的變體 ----

    /// <summary>複製一份內建目錄，換掉採購套件，載入後刪掉暫存夾。</summary>
    /// <summary><paramref name="previousProduction"/>：現行的生產引用採購 3.5.0 的欄位與整合（s4p5），倒回舊版採購時生產一起換成前一版。</summary>
    private static AppCatalog CatalogWith(Func<string, string> change, bool previousProduction = false, string app = "purchase")
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dm-plan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json")) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            var path = Path.Combine(dir, $"{app}.app.json");
            File.WriteAllText(path, change(File.ReadAllText(path)));
            if (previousProduction) File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "production-3.4.0.json"), Path.Combine(dir, "production.app.json"), true);
            return AppCatalog.Load(dir);
        }
        finally { Directory.Delete(dir, true); }
    }

    private protected static Action<IServiceCollection> Use(AppCatalog catalog) => s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); };

    private static AppCatalog Next(string version, Action<JsonNode> change, string app = "purchase") => CatalogWith(text =>
    {
        var p = JsonNode.Parse(text)!;
        p["manifest"]!["version"] = version;
        change(p);
        return p.ToJsonString();
    }, app: app);

    private static JsonArray FieldsOf(JsonNode p, string module) =>
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]![0]!["fields"]!.AsArray();

    private static JsonNode NewField(string code, string type, string label, string config = "{}") => JsonNode.Parse(
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{label}}", "en-US": "{{label}}", "th": "{{label}}", "vi": "{{label}}" }, "config": {{config}} }""")!;

    /// <summary>重新啟動成新版目錄（接同一個資料庫）。</summary>
    private protected void Restart(string version, Action<JsonNode> change, string app = "purchase") =>
        SwitchTo(new TestApp(seedDemoPeople: false, sharedConnectionString: App.ConnectionString) { ExtraServices = Use(Next(version, change, app)) });

    private protected async Task<JsonElement> PreviewAsync(string app = "purchase") =>
        await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/apps/{app}/upgrade/preview", new { }), HttpStatusCode.OK);

    private protected async Task<string> UpgradeAsync(string app = "purchase")
    {
        var preview = await PreviewAsync(app);
        var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()).ToArray();
        return await OkAsync(await Admin.PostAsJsonAsync($"{Base}/apps/{app}/upgrade", new { token = preview.GetProperty("token").GetString(), items }));
    }

    /// <summary>計畫引用的保護、升版、匯出與不相干的應用程式。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Upgrade : PlanReorderTests
    {
        /// <summary>T-P51 前段：計畫用到的欄位不能停用、刪除、取消索引、改小數位；不影響計畫的改動照常。</summary>
        [Fact]
        public async Task TP51_ReferencedFields_Protected()
        {
            await OpenAsync();
            var field = (await Rig.FieldsAsync(PoLine)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "未進庫存單位量");
            var id = field.GetProperty("id").GetInt64();
            async Task<HttpResponseMessage> PutAsync(Action<JsonObject> change)
            {
                var config = JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
                change(config);
                return await Admin.PutAsJsonAsync($"{Base}/fields/{id}", new { type = "formula", label = field.GetProperty("label"), config, blockId = field.GetProperty("blockId").GetInt64() });
            }
            var responses = new Dictionary<string, HttpResponseMessage>
            {
                ["停用"] = await Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "inactive" }),
                ["取消索引"] = await PutAsync(c => (c["isFilterable"], c["isSortable"]) = (false, false)),
                ["改小數位"] = await PutAsync(c => c["scale"] = 1),
            };
            foreach (var (what, res) in responses)
            {
                var text = R.Text(await res.Content.ReadAsStringAsync());
                res.StatusCode.Should().Be(HttpStatusCode.Conflict, what + "：" + text);
                text.Should().Contain("計畫「安全庫存補貨」用到「未進庫存單位量」", what);
            }
            var check = await R.OkAsync(await Admin.GetAsync($"{Base}/fields/{id}/delete-check"), HttpStatusCode.OK);
            check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("plan");
            (await Rig.FieldsAsync(PoLine)).Should().Contain(f => f.GetProperty("id").GetInt64() == id && f.GetProperty("config").GetProperty("isFilterable").GetBoolean());
        }

        /// <summary>
        /// T-P51 後段、T-P60 第 6 步：只改名稱的升版保留啟用、時間、執行身分；匯出不帶客戶設定；產出多帶一個欄位就關閉排程並通知，重新開啟後照跑；
        /// 已有執行紀錄時，備註與產出單號不能改指、紀錄不能拿掉。
        /// </summary>
        [Fact]
        public async Task TP51_TP60_6_Upgrade_KeepsOrClosesSchedule()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            await ScheduleAsync(Buyer, "07:30");
            At(4, "07:40");
            await TickAsync();
            (await ListAsync(Run)).Should().ContainSingle();

            Restart("3.5.1", p => p["plans"]![0]!["name"]!["zh-TW"] = "低庫存補貨");
            await UpgradeAsync();
            var s = await SettingAsync();
            (s.GetProperty("name").GetString(), s.GetProperty("active").GetBoolean(), s.GetProperty("time").GetString(), s.GetProperty("runAsUserId").GetString(), s.GetProperty("closedByChange").GetBoolean())
                .Should().Be(("低庫存補貨", true, "07:30", Buyer, false));

            var plan = (await JsonOf(await Admin.GetAsync($"{Base}/apps/purchase/export"))).GetProperty("plans")[0];
            plan.GetProperty("schedule").EnumerateObject().Where(x => x.Value.ValueKind != JsonValueKind.Null).Select(x => x.Name).Should().Equal("time");
            plan.GetProperty("schedule").GetProperty("time").GetString().Should().Be("06:00", "客戶改的時間是設定，不是套件內容");
            plan.GetProperty("runLog").GetProperty("results").EnumerateObject().Should().HaveCount(7);
            (plan.GetProperty("runLog").GetProperty("rows").GetString(), plan.GetProperty("runLog").GetProperty("note").GetString(), plan.GetProperty("otherwise").GetArrayLength())
                .Should().Be(("belowMin", "reorder-run.note", 1));

            void MoreOutput(JsonNode p) => p["plans"]![0]!["outputs"]![0]!["lineSet"]!.AsArray().Add(JsonNode.Parse("""{ "to": "pr-line.note", "from": "item/item.name" }"""));
            Restart("3.5.2", MoreOutput);
            await UpgradeAsync();
            s = await SettingAsync();
            (s.GetProperty("active").GetBoolean(), s.GetProperty("time").GetString(), s.GetProperty("runAsUserId").GetString(), s.GetProperty("closedByChange").GetBoolean())
                .Should().Be((false, "07:30", Buyer, true));
            Notices("planChanged").Should().OnlyContain(n => n.UserId == "admin" && n.TitleSnapshot.Contains("安全庫存補貨") && n.Link == "/system/plans").And.ContainSingle();
            At(5, "07:40");
            await TickAsync();
            (await ListAsync(Run)).Should().ContainSingle("關閉後到時間不跑");
            await ScheduleAsync(Buyer, "07:30");
            (await SettingAsync()).GetProperty("closedByChange").GetBoolean().Should().BeFalse();
            await TickAsync();
            (await ListAsync(Run)).Should().HaveCount(2, "看過再開之後照跑");

            // 已有紀錄：改指備註、改指產出單號、拿掉計畫都擋下
            foreach (var (version, change) in new (string, Action<JsonNode>)[]
                     {
                         ("3.5.3", p => { MoreOutput(p); FieldsOf(p, "reorder-run").Add(NewField("note2", "textarea", "新備註")); p["plans"]![0]!["runLog"]!["note"] = "reorder-run.note2"; }),
                         ("3.5.4", p => { MoreOutput(p); FieldsOf(p, "reorder-run").Add(NewField("nos2", "textarea", "新單號", "{ \"readOnly\": true }")); p["plans"]![0]!["runLog"]!["header"]!["outputs"] = "reorder-run.nos2"; }),
                         ("3.5.5", p => p.AsObject().Remove("plans")),
                     })
            {
                Restart(version, change);
                var preview = await PreviewAsync();
                preview.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("code").GetString()).Should().Contain("planRunLog", version);
                var forced = await Admin.PostAsJsonAsync($"{Base}/apps/purchase/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() });
                forced.IsSuccessStatusCode.Should().BeFalse(version + "：不看預覽直接套用也要擋");
                (await SettingAsync()).GetProperty("active").GetBoolean().Should().BeTrue();
            }
        }

        /// <summary>
        /// D-98：遮罩依目前的宣告決定，所以有執行紀錄後，供給來源要都還在、對到同一欄、看的是同一份資料，合計也不能改指，否則舊欄位的數字會露出來。
        /// 新增來源可以升，舊紀錄照樣遮。
        /// </summary>
        [Fact]
        public async Task TP51_SupplyColumns_CannotBeRepointed_OnceRunsExist()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500, opening: 37);
            var run = (await RunAsync()).Id;
            var old = (await Rig.FieldsAsync(RunLine)).ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => "f_" + f.GetProperty("id").GetInt64());
            const string number = "{ \"scale\": 0, \"readOnly\": true }";
            JsonNode Log(JsonNode p) => p["plans"]![0]!["runLog"]!["columns"]!;
            JsonArray Supply(JsonNode p) => p["plans"]![0]!["supply"]!.AsArray();
            void Column(JsonNode p, string code, string label) => FieldsOf(p, "reorder-line").Add(NewField(code, "decimal", label, number));
            var n = 0;
            foreach (var (what, change) in new (string, Action<JsonNode>)[]
                     {
                         ("改指合計", p => { Column(p, "total2", "新合計"); Log(p)["total"] = "reorder-line.total2"; }),
                         ("改指可用量", p => { Column(p, "available2", "新可用量"); Log(p)["supply"]!["available"] = "reorder-line.available2"; }),
                         ("拿掉來源", p => { Supply(p).RemoveAt(2); Log(p)["supply"]!.AsObject().Remove("open-pr"); }),
                         ("兩來源欄位對調", p => (Log(p)["supply"]!["open-po"], Log(p)["supply"]!["open-pr"]) = ("reorder-line.openPr", "reorder-line.openPo")),
                         ("同代碼換來源", p => { var other = Supply(p)[1]!.DeepClone(); other["code"] = "open-pr"; Supply(p)[2] = other; }),
                         ("同代碼換成現有量", p => Supply(p)[0]!["measure"] = "onHand"),
                         ("同代碼改掛另一個整合", p =>
                         {
                             var other = p["integrations"]!.AsArray().Single(g => (string?)g!["code"] == "fromInventory")!.DeepClone();
                             other["code"] = "stock";
                             p["integrations"]!.AsArray().Add(other);
                             Supply(p)[0]!["integration"] = "stock";
                         }),
                     })
            {
                Restart($"3.5.{++n}", change);
                var preview = await PreviewAsync();
                preview.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("code").GetString()).Should().Contain("planRunLog", what);
                var forced = await Admin.PostAsJsonAsync($"{Base}/apps/purchase/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() });
                forced.IsSuccessStatusCode.Should().BeFalse(what + "：不看預覽直接套用也要擋");
            }

            Restart("3.5.9", p =>
            {
                Column(p, "openPr2", "草稿請購量");
                var extra = Supply(p)[2]!.DeepClone();
                (extra["code"], extra["headerStates"]) = ("open-pr2", new JsonArray("draft"));
                Supply(p).Add(extra);
                Log(p)["supply"]!["open-pr2"] = "reorder-line.openPr2";
            });
            (await PreviewAsync()).GetProperty("blockers").GetArrayLength().Should().Be(0, "只新增來源");
            await UpgradeAsync();
            await RunAsync();
            const string reader = "sales03";
            await MembersAsync("採購查詢", reader);
            var row = (await JsonOf(await App.AsUser(reader).GetAsync($"{Base}/records/{run}"))).GetProperty("details").GetProperty(RunLine)[0].GetProperty("values");
            row.TryGetProperty(old["最低量"], out _).Should().BeTrue();
            foreach (var label in new[] { "可用量", "供給合計" }) row.TryGetProperty(old[label], out _).Should().BeFalse(label);
        }

        /// <summary>D-99：排程關著（或從沒設定過）時升版改了範圍，管理員用升版前開著的頁面不能直接開啟，要先看過新的內容；只改名稱不受影響，也不發通知。</summary>
        [Fact]
        public async Task TP51_ClosedSchedule_StalePageRejected_WhenScopeChanged()
        {
            await OpenAsync();
            Task<HttpResponseMessage> PutAsync(string? version) => Admin.PutAsJsonAsync($"{Base}/plans/settings/{PlanKey}", new { active = true, time = "07:30", runAsUserId = Buyer, rowVersion = version });
            async Task<string?> VersionAsync() => (await SettingAsync()).TryGetProperty("rowVersion", out var v) ? v.GetString() : null;
            Action<JsonNode> Drop(int count) => p => { for (var i = 0; i < count; i++) p["plans"]![0]!["outputs"]![0]!["lineSet"]!.AsArray().RemoveAt(4 - i); };

            (await VersionAsync()).Should().BeNull();
            Restart("3.5.1", Drop(1));
            await UpgradeAsync();
            (await PutAsync(null)).StatusCode.Should().Be(HttpStatusCode.Conflict, "從沒設定過");
            await ScheduleAsync(Buyer, "07:30");
            await ScheduleAsync(Buyer, "07:30", active: false);

            var old = await VersionAsync();
            Restart("3.5.2", p => { Drop(1)(p); p["plans"]![0]!["name"]!["zh-TW"] = "低庫存補貨"; });
            await UpgradeAsync();
            (await VersionAsync()).Should().Be(old, "只改名稱");
            Restart("3.5.3", Drop(2));
            await UpgradeAsync();
            (await PutAsync(old)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await SettingAsync()).GetProperty("active").GetBoolean().Should().BeFalse();
            Notices("planChanged").Should().BeEmpty("本來就關著");
            await OkAsync(await PutAsync(await VersionAsync()));
        }

        /// <summary>
        /// D-99 跨兩次升版：計畫先拿掉、再以同代碼加回來（紀錄換了模組），拿掉之前開著的設定頁不能直接開啟新的排程；設定過（關著）與從沒設定過都一樣。
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TP51_PlanRemovedThenAddedBack_StalePageRejected(bool configured)
        {
            await OpenAsync(inventory: false);
            Task<HttpResponseMessage> PutAsync(string? version) => Admin.PutAsJsonAsync($"{Base}/plans/settings/{PlanKey}", new { active = true, time = "07:30", runAsUserId = Buyer, rowVersion = version });
            async Task<string?> VersionAsync() => (await SettingAsync()).TryGetProperty("rowVersion", out var v) ? v.GetString() : null;
            if (configured) await ScheduleAsync(Buyer, "07:30", active: false);
            var old = await VersionAsync();
            old.Should().Be(configured ? old : null);

            Restart("3.5.1", p => p.AsObject().Remove("plans"));
            await UpgradeAsync();
            (await PutAsync(old)).IsSuccessStatusCode.Should().BeFalse("計畫不在了");
            Restart("3.5.2", p =>
            {
                static JsonNode Renamed(JsonNode n) => JsonNode.Parse(n.ToJsonString().Replace("reorder-run", "reorder-run2", StringComparison.Ordinal).Replace("reorder-line", "reorder-line2", StringComparison.Ordinal))!;
                foreach (var m in p["modules"]!.AsArray().Where(m => (string?)m!["code"] is "reorder-run" or "reorder-line").ToList()) p["modules"]!.AsArray().Add(Renamed(m!));
                p["plans"] = Renamed(p["plans"]!);
            });
            await UpgradeAsync();
            (await PutAsync(old)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await SettingAsync()).GetProperty("active").GetBoolean().Should().BeFalse();
            await OkAsync(await PutAsync(await VersionAsync()));
        }

        /// <summary>執行紀錄上客戶已經用得到的一般欄位，升版不能變成依讀者遮住的欄位（客戶可能已經拿去加總或帶值）；同一版新加的欄位可以。</summary>
        [Fact]
        public async Task TP51_ExistingLogField_CannotBecomeMasked()
        {
            await OpenAsync(inventory: false);
            void Column(JsonNode p) => FieldsOf(p, "reorder-line").Add(NewField("spare", "decimal", "備用量", "{ \"scale\": 0, \"readOnly\": true }"));
            void Source(JsonNode p)
            {
                var plan = p["plans"]![0]!;
                var extra = plan["supply"]![2]!.DeepClone();
                (extra["code"], extra["headerStates"]) = ("open-pr2", new JsonArray("draft"));
                plan["supply"]!.AsArray().Add(extra);
                plan["runLog"]!["columns"]!["supply"]!["open-pr2"] = "reorder-line.spare";
            }
            Restart("3.5.1", Column);
            await UpgradeAsync();
            Restart("3.5.2", p => { Column(p); Source(p); });
            var preview = await PreviewAsync();
            var blocker = preview.GetProperty("blockers").EnumerateArray().Should().ContainSingle(b => b.GetProperty("code").GetString() == "planMaskField").Subject;
            blocker.GetProperty("detail").GetString().Should().Contain("備用量");
            var forced = await Admin.PostAsJsonAsync($"{Base}/apps/purchase/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() });
            forced.IsSuccessStatusCode.Should().BeFalse("不看預覽直接套用也要擋");
        }

        /// <summary>T-P59 第 3 步：匯出的採購套件再裝到另一套系統，補貨結果和 T-P27 相同。</summary>
        [Fact]
        public async Task TP59_3_ExportedPackage_SameResult()
        {
            await OpenAsync();
            var exported = await OkAsync(await Admin.GetAsync($"{Base}/apps/purchase/export"));
            var text = await (await Admin.GetAsync($"{Base}/apps/purchase/export")).Content.ReadAsStringAsync();
            exported.Should().NotBeEmpty();
            SwitchTo(Mcp.McpTestKit.NewApp(services: Use(CatalogWith(_ => text))));
            // 匯出的套件用來源系統的群組代碼，開啟時照它自己的群組對照
            var groups = JsonNode.Parse(text)!["groups"]!.AsArray().ToDictionary(g => (string)g!["code"]!, _ => new { mode = "create" });
            await OpenAsync(purchaseGroupMap: new { groupMap = groups });
            var top = await ItemAsync("桌面板", 10, supply: "自製");
            var unset = await ItemAsync("供應方式未填", 10, supply: null);
            var coming = await ItemAsync("自製在途已足", 10, supply: "自製");
            await PrAsync(coming, 10);
            (await RunAsync()).Rows.ToDictionary(r => r.Key, r => r.Value.Outcome).Should().BeEquivalentTo(new Dictionary<long, string>
                { [top] = "自製品，這版不產生建議", [unset] = "已建議", [coming] = "不需補" });
        }

        /// <summary>
        /// 採購掛在共用主檔「品項」上的兩條檢查屬於採購：匯出帶得走、升版不列成新增；關閉採購後品項照常存檔；
        /// 刪除採購時一起刪，客戶自己在品項上建、引用採購欄位的檢查仍會擋下。
        /// </summary>
        [Fact]
        public async Task TP59_ItemChecks_BelongToPurchase()
        {
            string[] own = ["pur-item-reorder-min", "pur-item-reorder-qty"];
            async Task<string[]> OnItemAsync() => (await JsonOf(await Admin.GetAsync($"{Base}/checks"))).EnumerateArray()
                .Where(c => c.GetProperty("moduleKey").GetString() == ItemModule).Select(c => c.GetProperty("key").GetString()!).Order().ToArray();
            await OpenAsync(inventory: false);
            // 銷售也用品項：採購關閉、刪除後品項仍可編輯，才看得到留下的檢查會不會擋存檔
            var create = new { mode = "create" };
            await OkAsync(await Admin.PostAsJsonAsync($"{Base}/apps/packages/sales/open", new { groupMap = new { sales = create, manager = create, viewer = create } }), HttpStatusCode.Created);
            var item = await ItemAsync("螺絲包", 10);
            (await OnItemAsync()).Should().Contain(own);

            var exported = await JsonOf(await Admin.GetAsync($"{Base}/apps/purchase/export"));
            exported.GetProperty("checks").EnumerateArray().Select(c => (c.GetProperty("code").GetString(), c.GetProperty("module").GetString()))
                .Should().BeEquivalentTo([(own[0], "item/item"), (own[1], "item/item")]);
            (await (await Admin.GetAsync($"{Base}/apps/item/export")).Content.ReadAsStringAsync()).Should().NotContain("pur-item-reorder", "別人掛上來的檢查不屬於主檔，也不必警告");

            Restart("3.5.1", p => p["plans"]![0]!["name"]!["zh-TW"] = "低庫存補貨");
            (await PreviewAsync()).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().NotContain(id => id!.StartsWith("check:"));

            // 客戶自己的檢查，引用採購貢獻的欄位
            var mine = await JsonOf(await Admin.GetAsync($"{Base}/checks/{own[0]}"));
            var body = JsonNode.Parse(mine.GetRawText())!.AsObject();
            body["key"] = "my-item-check";
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/checks", body));

            await OkAsync(await Admin.PostAsJsonAsync($"{Base}/apps/purchase/close", new { cascade = false }));
            await SetAsync(ItemModule, item, ("名稱", "螺絲包（改名）"));

            async Task<JsonElement> CheckAsync() => await JsonOf(await Admin.GetAsync($"{Base}/apps/purchase/delete-check"));
            (await CheckAsync()).GetProperty("blockers").EnumerateArray().Where(b => b.GetProperty("kind").GetString() == "check").Select(b => b.GetProperty("name").GetString())
                .Should().ContainSingle("只有客戶自己建的那條算外部引用");
            await OkAsync(await Admin.DeleteAsync($"{Base}/checks/my-item-check"));
            var ready = await CheckAsync();
            ready.GetProperty("canDelete").GetBoolean().Should().BeTrue(ready.GetRawText());
            await OkAsync(await Admin.DeleteAsync($"{Base}/apps/purchase?purged={ready.GetProperty("purgedTotal").GetInt32()}"));
            (await OnItemAsync()).Should().NotContain(own);
            await SetAsync(ItemModule, item, ("名稱", "螺絲包"));
        }

        /// <summary>
        /// D-95 的歸屬用「宣告的代號＝檢查的鍵」認，前提是安裝不改鍵：代號被客戶的檢查占用時整次升版回滾，不會換一個鍵裝進去，也不會把客戶的當成採購的。
        /// </summary>
        [Fact]
        public async Task TP59_CheckCodeTaken_UpgradeRolledBack_NotOwned()
        {
            await OpenAsync(inventory: false);
            const string code = "my-item-check";
            var body = JsonNode.Parse((await JsonOf(await Admin.GetAsync($"{Base}/checks/pur-item-reorder-min"))).GetRawText())!.AsObject();
            body["key"] = code;
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/checks", body));
            async Task<List<string?>> KeysOfAsync() => (await JsonOf(await Admin.GetAsync($"{Base}/checks"))).EnumerateArray().Select(c => c.GetProperty("key").GetString()).Order().ToList();
            var before = await KeysOfAsync();

            Restart("3.5.1", p =>
            {
                var check = p["checks"]![0]!.DeepClone();
                check["code"] = code;
                p["checks"]!.AsArray().Add(check);
            });
            var preview = await PreviewAsync();
            var items = preview.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Where(i => i == $"check:{code}").ToArray();
            items.Should().ContainSingle();
            var res = await Admin.PostAsJsonAsync($"{Base}/apps/purchase/upgrade", new { token = preview.GetProperty("token").GetString(), items });
            res.StatusCode.Should().Be(HttpStatusCode.Conflict);
            R.Text(await res.Content.ReadAsStringAsync()).Should().Contain("檢查代碼已存在");
            (await KeysOfAsync()).Should().Equal(before);
            (await JsonOf(await Admin.GetAsync($"{Base}/apps/purchase/export"))).GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("code").GetString()).Should().NotContain(code);
        }

        /// <summary>T-P40、鐵則 3 與 4：不開任何內建應用程式，和採購無關的套件照樣能用計畫（自己的帳、沒有批量與單位）。</summary>
        [Fact]
        public async Task TP40_UnrelatedPackage_OwnLedger()
        {
            await RefillPackage.OpenAsync(Admin);
            async Task<long> ThingAsync(string name, decimal min, decimal stock)
            {
                var id = await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, ("名稱", name), ("下限", min)));
                if (stock != 0) await CreateAsync(RefillPackage.Move, await ByLabelAsync(RefillPackage.Move, ("耗材", id), ("數量", stock)));
                return id;
            }
            var paper = await ThingAsync("試紙", 10, 4);
            await ThingAsync("燒杯", 5, 8);
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{RefillPackage.Run}/records", new { values = new { } }));
            var ask = R.Id((await ListAsync(RefillPackage.Ask)).Should().ContainSingle().Subject);
            var line = (await LinesOfAsync(ask, RefillPackage.AskLine)).Should().ContainSingle().Subject;
            (line["耗材"].GetInt64(), line["數量"].GetDecimal()).Should().Be((paper, 6m));
            (await SettingAsync(RefillPackage.PlanKey)).GetProperty("schedulable").GetBoolean().Should().BeTrue();
        }
    }

    /// <summary>升版前就有的單據（D-60）：主機先用採購 3.3.0 的目錄。</summary>
    [Trait("Category", "Postgres")]
    public sealed class UpgradeFrom330 : PlanReorderTests
    {
        public UpgradeFrom330() : base(Use(CatalogWith(_ => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apps-prev", "purchase-3.3.0.json")), previousProduction: true))) { }

        /// <summary>T-P52 第 5 步：已確認、已進貨 40 的舊採購單，升版加上未進量後已補算，補貨照常計入。</summary>
        [Fact]
        public async Task TP52_5_OldConfirmedOrder_Backfilled()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var item = await ItemAsync("螺絲包", 100);
            var po = await ConfirmedPoAsync(supplier, item, 100);
            await ReceiveAsync(po, 40);
            await ConsumeAsync(item, 40);
            var closed = await ConfirmedPoAsync(supplier, item, 30);
            await MovePoAsync(closed, "已結案");
            (await Rig.KeysAsync(PoLine)).Should().NotContainKey("未進庫存單位量");

            SwitchTo(new TestApp(seedDemoPeople: false, sharedConnectionString: App.ConnectionString));
            await UpgradeAsync();
            (await LinesOfAsync(po, PoLine)).Single()["未進庫存單位量"].GetDecimal().Should().Be(60m);
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 60m, Qty = 40m, Outcome = "已建議" });
        }
    }
}
