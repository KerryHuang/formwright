using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Text;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// apps/app.schema.json 是對外的最上層契約（套件設計 §15）：套件 record 的每個 section 都要列在 schema 裡，
/// formatVersion 的上限跟著 CurrentFormatVersion，防止 schema 再度落後（計畫 J12）。
/// </summary>
public class AppSchemaTests
{
    private static string SchemaPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "apps", "app.schema.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static JsonElement Schema() => JsonDocument.Parse(File.ReadAllText(SchemaPath())).RootElement.Clone();

    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(SchemaPath()));

    /// <summary>
    /// 拿內建積木包改 formatVersion 與第一個明細轉換的 lines.tolerancePercent，回傳 schema 與後端各自的判定。
    /// percent 是要寫進去的 JSON 字面值，C# null 表示不加鍵。後端只看指到這個鍵的錯誤；schema 判整份（不加鍵的案例保證基底整份合法）。
    /// </summary>
    private static (bool Schema, bool Server) Judge(bool integration, int format, string? percent)
    {
        var package = OlderBase(integration, format);
        var owner = integration ? package["integrations"]!.AsArray().First(x => x!["conversions"] is not null)! : package;
        var lines = owner["conversions"]!.AsArray().First(c => c!["lines"] is not null)!["lines"]!.AsObject();
        if (percent is not null) lines["tolerancePercent"] = JsonNode.Parse(percent);

        var parsed = AppJson.Parse(package.ToJsonString());
        parsed.Errors.Should().BeEmpty();
        var server = !AppPackageValidator.Validate(parsed.V2!).Errors.Any(e => e.Contains("lines.tolerancePercent"));
        return (Evaluator.Evaluate(package).IsValid, server);
    }

    /// <summary>內建積木包改成舊格式：拿掉該格式以後才有的鍵，整份在 schema 與伺服器都合法。</summary>
    private static JsonNode OlderBase(bool integration, int format)
    {
        var file = Path.Combine(Path.GetDirectoryName(SchemaPath())!, integration ? "inventory.app.json" : "sales.app.json");
        var package = JsonNode.Parse(File.ReadAllText(file))!;
        package["formatVersion"] = format;
        StripFormat22(package);
        // 格式 18 才有的鍵（s2f：狀態 amending、事件 amend、欄位設定 toleranceField／defaultChain）先拿掉，基底才合舊格式
        foreach (var state in package["workflows"]!.AsArray().SelectMany(w => w!["states"]?.AsArray() ?? []))
            state!.AsObject().Remove("amending");
        foreach (var ev in (package["events"]?.AsArray() ?? []).Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["events"]?.AsArray() ?? [])))
            ev!.AsObject().Remove("amend");
        var integrationFields = (package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["fields"]?.AsArray() ?? []);
        foreach (var config in package["modules"]!.AsArray().SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
                     .Concat(integrationFields).Concat((package["contributions"]?.AsArray() ?? []).SelectMany(c => c!["fields"]?.AsArray() ?? []))
                     .Select(f => f!["config"]).OfType<JsonObject>())
        {
            config.Remove("toleranceField");
            config.Remove("defaultChain");
            // 格式 19（s2g1）才有的鍵
            foreach (var key in new[] { "lookup", "scaleFrom", "perUnitOf", "derive", "lockWhenReferenced" }) config.Remove(key);
            // 格式 20（s2g2）才有的鍵；拿掉 linePick 的追溯欄位照舊格式改回唯讀
            if (config.Remove("linePick")) config["readOnly"] = true;
            config.Remove("derivedFrom");
        }
        // 格式 20（s2g3）才有的鍵：整合欄位的 refGuard、整合的 blockWhenSet、比兩個參照欄位的規則
        foreach (var integrationConfig in integrationFields.Select(f => f!["config"]).OfType<JsonObject>()) integrationConfig.Remove("refGuard");
        // 格式 21（s2g4）才有的整合欄位設定：履約欄位與公式（公式欄位改成小數，基底才合舊格式）
        foreach (var f in integrationFields.OfType<JsonObject>())
            if (f["config"] is JsonObject c && (c.Remove("traceTotal") | c.Remove("formula") | c.Remove("resultType")) && (string?)f["type"] == "formula")
                f["type"] = "decimal";
        foreach (var g in package["integrations"]?.AsArray() ?? []) g!.AsObject().Remove("blockWhenSet");
        foreach (var module in package["modules"]!.AsArray())
        {
            if (module!["rules"] is not JsonArray rules) continue;
            var references = module["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray())
                .Where(f => (string?)f!["type"] == "reference").Select(f => (string)f!["code"]!).ToHashSet();
            foreach (var rule in rules.Where(r => r!["condition"]?["value"] is JsonObject value && value["fieldRef"] is JsonValue fieldRef && references.Contains((string)fieldRef!)).ToList())
                rules.Remove(rule);
        }
        foreach (var conversion in (package["conversions"]?.AsArray() ?? [])
                     .Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["conversions"]?.AsArray() ?? [])))
            (conversion!["header"] as JsonObject)?.Remove("same");
        // 格式 21（s2g4）才有的鍵：分錄的餘額與佔用、整合事件的 activeIsPolicy、檢查等級；含 claim／release 效果的自動動作整個拿掉
        foreach (var ledger in package["ledgers"]?.AsArray() ?? []) { ledger!.AsObject().Remove("balance"); ledger.AsObject().Remove("allocation"); }
        foreach (var events in new[] { package["events"] as JsonArray }.Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["events"] as JsonArray)).OfType<JsonArray>())
        {
            foreach (var ev in events.Where(e => e!["effects"]!.AsArray().Any(fx => (string?)fx!["kind"] is "claim" or "release")).ToList()) events.Remove(ev);
            foreach (var ev in events) ev!.AsObject().Remove("activeIsPolicy");
        }
        foreach (var check in (package["checks"]?.AsArray() ?? []).Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["checks"]?.AsArray() ?? [])))
            check!.AsObject().Remove("severity");
        return package;
    }

    /// <summary>
    /// 格式 23（txh）才有的鍵拿掉：頂層 feeds、refGuard 的陣列與 eq（整個守衛拿掉）、defaultChain 一層的 flagged 與 onCreateOnly、
    /// fill.map[].convert，公式取位的欄位位數改成常數 2（對照 AppJson.Format23KeysInOlderFormat）。
    /// </summary>
    private static void StripFormat23(JsonNode package)
    {
        StripFormat32(package);
        package.AsObject().Remove("feeds");
        package.AsObject().Remove("periodLocks");   // 格式 25（s3b1）
        // 格式 30（s3c1）：應用程式積木包的 seedRecords（K-12）；效果的 lines（K-01）與 set 的 chain、lookup（K-02）整個效果拿掉
        if ((string?)package["manifest"]?["kind"] != "master") package.AsObject().Remove("seedRecords");
        static bool Uses30(JsonNode fx) => fx["lines"] is not null
            || (fx["set"]?.AsArray() ?? []).Any(s => s!["chain"] is not null || s["lookup"] is not null);
        foreach (var events in new[] { package["events"] as JsonArray }.Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["events"] as JsonArray)).OfType<JsonArray>())
            foreach (var ev in events)
                foreach (var fx in ev!["effects"]!.AsArray().Where(fx => Uses30(fx!)).ToList()) ev["effects"]!.AsArray().Remove(fx);
        // 格式 29（v1）：看板檢視整份拿掉（清單檢視沒有 display、board）
        foreach (var views in (package["modules"]?.AsArray() ?? []).Select(m => m!["views"]).OfType<JsonArray>())
            foreach (var v in views.Where(v => v!["display"] is not null || v["board"] is not null).ToList()) views.Remove(v);
        // 格式 31（hr1b）：模組 subject、檢視 mineOnly 拿掉，用了 isMe／userActive 的檢視整份拿掉，本部門範圍改回全部
        foreach (var module in (package["modules"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            module.Remove("subject");
            if (module["views"] is JsonArray mv)
            {
                foreach (var v in mv.Where(v => v!["filter"]?.ToJsonString() is { } f && (f.Contains("\"isMe\"") || f.Contains("\"userActive\""))).ToList()) mv.Remove(v);
                foreach (var v in mv.OfType<JsonObject>()) v.Remove("mineOnly");
            }
            foreach (var perm in (module["permissions"]?.AsArray() ?? []).OfType<JsonObject>())
                if ((string?)perm["scope"] is "department" or "departmentTree") perm["scope"] = "all";
        }
        foreach (var definition in (package["reports"]?.AsArray() ?? []).Select(r => r!["definition"]).OfType<JsonObject>())
        {
            definition.Remove("subtotals");   // 格式 26（s3b3）
            definition.Remove("topN");
            definition.Remove("layout");   // 格式 27（s3b4）
            foreach (var measure in (definition["measures"]?.AsArray() ?? []).OfType<JsonObject>()) measure.Remove("window");
        }
        var configs = (package["modules"]?.AsArray() ?? []).SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
            .Concat((package["contributions"]?.AsArray() ?? []).SelectMany(c => c!["fields"]?.AsArray() ?? []))
            .Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["fields"]?.AsArray() ?? []))
            .Select(f => f!["config"]).OfType<JsonObject>();
        foreach (var config in configs)
        {
            config.Remove("fromUser");   // 格式 28（hr1a 帶入使用者的部門）
            config.Remove("pattern");    // 格式 30（s3c1 文字欄位格式樣式）
            // 格式 24：只寫 activeField 的查表（#277），舊格式沒有這個寫法
            if (config["lookup"] is JsonObject { Count: 1 } lookup && lookup.ContainsKey("activeField")) config.Remove("lookup");
            if (config.ContainsKey("refGuard") && (config["refGuard"] is not JsonObject guard || guard.ContainsKey("eq"))) config.Remove("refGuard");
            foreach (var link in (config["defaultChain"] as JsonArray ?? []).OfType<JsonObject>()) { link.Remove("flagged"); link.Remove("onCreateOnly"); }
            foreach (var map in (config["fill"]?["map"] as JsonArray ?? []).OfType<JsonObject>()) map.Remove("convert");
            if (config["formula"] is JsonValue v && v.TryGetValue<string>(out var formula))
                config["formula"] = System.Text.RegularExpressions.Regex.Replace(
                    // 格式 30：公式的 {$parent.欄位}（s3c4 發票明細的未稅金額）換成常數
                    System.Text.RegularExpressions.Regex.Replace(formula, @"\{\$parent\.[^{}]+\}", "1"), @",\s*\{[^{}]+\}\)", ", 2)");
        }
    }

    /// <summary>
    /// 格式 42（ac2r、#531）才有的寫法拿掉：upgradeTogether、挑選的數字條件（where.op）與 remainingOnly，
    /// 同一目標、模組、追溯欄位的第二條加總（舊格式視為重複）。
    /// </summary>
    internal static void StripFormat42(JsonNode package)
    {
        StripFormat43(package);
        package.AsObject().Remove("upgradeTogether");
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        var fields = Objects(package["modules"]).SelectMany(m => Objects(m["blocks"])).SelectMany(b => Objects(b["fields"]))
            .Concat(Objects(package["contributions"]).SelectMany(c => Objects(c["fields"])))
            .Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["fields"])));
        foreach (var pick in fields.Select(f => f["config"]?["linePick"]).OfType<JsonObject>())
        {
            pick.Remove("remainingOnly");
            if (pick["where"] is JsonObject where && where.ContainsKey("op")) pick.Remove("where");
        }
        foreach (var holder in new[] { package.AsObject() }.Concat(Objects(package["integrations"])))
        {
            if (holder["traceTotals"] is not JsonArray totals) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var total in Objects(totals).Where(t => !seen.Add($"{t["target"]}|{t["module"]}|{t["trace"]}")).ToList()) totals.Remove(total);
        }
    }

    /// <summary>格式 43（s4p5）才有的內容拿掉：淨需求計畫與它的執行紀錄模組、整合的 planOutputs，與只為計畫宣告夥伴的整合。</summary>
    internal static void StripFormat43(JsonNode package)
    {
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        foreach (var plan in Objects(package["plans"]).Where(p => (string?)p["kind"] == "net")) package["plans"]!.AsArray().Remove(plan);
        if (package["plans"] is JsonArray { Count: 0 }) package.AsObject().Remove("plans");
        foreach (var m in Objects(package["modules"]).Where(m => ((string)m["code"]!).StartsWith("mrp-", StringComparison.Ordinal))) package["modules"]!.AsArray().Remove(m);
        foreach (var g in Objects(package["integrations"]))
        {
            g.Remove("planOutputs");
            if ((string?)g["code"] is "withPurchase" or "fromProduction" && g["fields"] is null && g["events"] is null) package["integrations"]!.AsArray().Remove(g);
        }
    }

    /// <summary>格式 41（s4p4）才有的內容拿掉：計畫 plans，與採購的執行紀錄模組、只宣告夥伴的整合。</summary>
    internal static void StripFormat41(JsonNode package)
    {
        StripFormat42(package);
        if (!package.AsObject().Remove("plans")) return;
        foreach (var m in package["modules"]!.AsArray().Where(m => ((string)m!["code"]!).StartsWith("reorder-", StringComparison.Ordinal)).ToList()) package["modules"]!.AsArray().Remove(m);
        foreach (var g in package["integrations"]!.AsArray().Where(g => (string?)g!["code"] == "fromInventory" && g["fields"] is null).ToList()) package["integrations"]!.AsArray().Remove(g);
    }

    /// <summary>格式 40（s4p3）才有的寫法拿掉（對照 AppJson.Format40Keys）：轉換明細的 limit（不寫＝always）、效果的 locksSource 與 inUseHint（不寫＝鎖來源）。</summary>
    internal static void StripFormat40(JsonNode package)
    {
        StripFormat41(package);
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        var conversions = Objects(package["conversions"]).Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["conversions"])));
        foreach (var lines in conversions.Select(c => c["lines"]).OfType<JsonObject>()) lines.Remove("limit");
        var events = Objects(package["events"]).Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["events"])));
        foreach (var fx in events.SelectMany(e => Objects(e["effects"]))) { fx.Remove("locksSource"); fx.Remove("inUseHint"); }
        // 工令用料、依物料表領料與用料預留整段在格式 40 上線（生產 3.4.0、庫存 4.8.0），降到舊格式時整段拿掉
        switch ((string?)package["manifest"]?["id"])
        {
            case "production": StripProductionMaterials(package); break;
            case "inventory": StripInventoryMaterials(package); break;
        }
    }

    /// <summary>生產 3.4.0（s4p3）的工令用料：用料明細、物料表明細的三個運算元欄位、帶出與重算事件、已領量檢查、toInventory 的已預留與缺量。</summary>
    internal static void StripProductionMaterials(JsonNode p)
    {
        static void RemoveWhere(JsonNode? array, Func<JsonNode, bool> match)
        {
            if (array is not JsonArray a) return;
            foreach (var n in a.Where(n => n is not null && match(n)).ToList()) a.Remove(n);
        }
        RemoveWhere(p["modules"], m => (string?)m["code"] == "wo-material");
        foreach (var m in (p["modules"] as JsonArray ?? []).Where(m => (string?)m!["code"] == "bom-line"))
            foreach (var b in m!["blocks"]!.AsArray())
                RemoveWhere(b!["fields"], f => (string?)f["code"] is "baseQty" or "stockUnit" or "stockDecimals");
        RemoveWhere(p["events"], e => ((string?)e["code"])!.StartsWith("prod-wo-materials-", StringComparison.Ordinal));
        RemoveWhere(p["checks"], c => (string?)c["code"] == "prod-wo-material-issued-not-negative");
        foreach (var g in (p["integrations"] as JsonArray ?? []).OfType<JsonObject>()) RemoveWhere(g["fields"], f => (string?)f["module"] == "wo-material");
    }

    /// <summary>庫存 4.8.0（s4p3）的工令轉領料單與用料預留：fromProduction 新增的欄位、轉換、加總來源、事件與檢查，領料明細的退回量。</summary>
    internal static void StripInventoryMaterials(JsonNode p)
    {
        static void RemoveWhere(JsonNode? array, Func<JsonNode, bool> match)
        {
            if (array is not JsonArray a) return;
            foreach (var n in a.Where(n => n is not null && match(n)).ToList()) a.Remove(n);
        }
        foreach (var m in (p["modules"] as JsonArray ?? []).Where(m => (string?)m!["code"] == "issue-line"))
            foreach (var b in m!["blocks"]!.AsArray()) RemoveWhere(b!["fields"], f => (string?)f["code"] == "returnQty");
        if ((p["integrations"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(g => (string?)g["code"] == "fromProduction") is not { } g0) return;
        g0["with"]![0]!["modules"] = new JsonArray("workorder");
        RemoveWhere(g0["fields"], f => (string?)f["code"] is "woMaterial" or "returnMaterial" or "materialLines" or "returnLines");
        g0.Remove("conversions");
        g0.Remove("traceTotals");
        RemoveWhere(g0["events"], e => ((string?)e["code"])!.StartsWith("inv-wo-", StringComparison.Ordinal));
        RemoveWhere(g0["checks"], c => (string?)c["code"] is "inv-issue-line-stock-qty" or "inv-issue-line-one-trace" or "inv-issue-no-return-material"
            or "inv-issue-return-no-source-material" or "inv-issue-material-needs-order");
    }

    /// <summary>格式 39（fl1）才有的寫法拿掉（對照 AppJson.Format39KeysInOlderFormat）：欄位 config.editableAfterBooking（不寫＝入帳後照鎖）、一般積木包欄位的 active: false（退役）。</summary>
    internal static void StripFormat39(JsonNode package)
    {
        StripFormat40(package);
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        var fields = Objects(package["modules"]).SelectMany(m => Objects(m["blocks"])).SelectMany(b => Objects(b["fields"]))
            .Concat(Objects(package["contributions"]).SelectMany(c => Objects(c["fields"])))
            .Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["fields"])));
        foreach (var config in fields.Select(f => f["config"]).OfType<JsonObject>()) config.Remove("editableAfterBooking");
        // 一般積木包退役的欄位（active: false）在 38 以下寫不出來：拿掉旗標（欄位照舊啟用）
        if ((string?)package["manifest"]?["kind"] != "master")
            foreach (var f in Objects(package["modules"]).SelectMany(m => Objects(m["blocks"])).SelectMany(b => Objects(b["fields"])))
                f.Remove("active");
    }

    /// <summary>格式 38（gr1）才有的寫法拿掉（對照 AppJson.Format38KeysInOlderFormat）：狀態的 editGroups（不寫＝有修改權限的人都能改）。</summary>
    internal static void StripFormat38(JsonNode package)
    {
        StripFormat39(package);
        foreach (var state in (package["workflows"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(w => (w["states"] as JsonArray ?? []).OfType<JsonObject>()))
            state.Remove("editGroups");
    }

    /// <summary>
    /// 格式 37（s4p2）才有的寫法拿掉（對照 AppJson.Format37KeysInOlderFormat）：頂層 structures、模組 copy、
    /// lockWhenReferenced 物件形（換回 by）、each 物件形的效果（整個效果拿掉，事件只剩它就整個拿掉）、查表的 date.orToday 與 value "$id"（整個查表拿掉）。
    /// </summary>
    internal static void StripFormat37(JsonNode package)
    {
        StripFormat38(package);
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        if ((string?)package["manifest"]?["id"] == "production") StripProductionBom(package);
        package.AsObject().Remove("structures");
        foreach (var m in Objects(package["modules"])) m.Remove("copy");
        var fields = Objects(package["modules"]).SelectMany(m => Objects(m["blocks"])).SelectMany(b => Objects(b["fields"]))
            .Concat(Objects(package["contributions"]).SelectMany(c => Objects(c["fields"])))
            .Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["fields"])));
        foreach (var config in fields.Select(f => f["config"]).OfType<JsonObject>())
        {
            if (config["lockWhenReferenced"] is JsonObject lockObj) config["lockWhenReferenced"] = lockObj["by"]!.DeepClone();
            static bool Newer(JsonNode? t) => t is JsonObject o && (o["date"]?["orToday"] is not null || o["value"]?.GetValue<string>() == "$id");
            if (Newer(config["lookup"])) config.Remove("lookup");
            if (config["defaultChain"] is JsonArray chain)
            {
                foreach (var link in Objects(chain).Where(l => Newer(l["lookup"]))) chain.Remove(link);
                if (chain.Count == 0) config.Remove("defaultChain");
            }
        }
        foreach (var events in new[] { package["events"] }.Concat(Objects(package["integrations"]).Select(g => g["events"])).OfType<JsonArray>())
            foreach (var e in Objects(events))
            {
                if (e["effects"] is not JsonArray effects) continue;
                foreach (var fx in Objects(effects).Where(fx => fx["each"] is JsonObject || fx.ContainsKey("trace") || fx.ContainsKey("sync"))) effects.Remove(fx);
                if (effects.Count == 0) events.Remove(e);
            }
    }

    /// <summary>
    /// 格式 36（s4p1）才有的寫法拿掉（對照 AppJson.Format36KeysInOlderFormat）：轉換明細的 groupBy、headerFromLines（不分組就是一次一張）。
    /// </summary>
    internal static void StripFormat36(JsonNode package)
    {
        StripFormat37(package);
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        foreach (var lines in Objects(package["conversions"]).Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["conversions"])))
                     .Select(c => c["lines"]).OfType<JsonObject>())
        {
            lines.Remove("groupBy");
            lines.Remove("headerFromLines");
        }
    }

    /// <summary>
    /// 格式 35（s3c5）才有的寫法拿掉（對照 AppJson.Format35KeysInOlderFormat）：用帳齡分段的報表整份拿掉（連同引用它的儀表板卡片不處理：內建套件沒有），
    /// headerTrace 欄位的 linePick、derive 拿掉（值改由一般參照的挑選寫入）。
    /// </summary>
    internal static void StripFormat35(JsonNode package)
    {
        StripFormat36(package);
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        static bool Aging(JsonObject g) => g.ContainsKey("ageBreaks") || g["bucket"]?.GetValue<string>() == "age";
        if (package["reports"] is JsonArray reports)
            foreach (var r in Objects(reports).Where(r => r["definition"] is JsonObject d
                         && (Objects(d["groups"]).Any(Aging) || d["layout"]?["columnGroup"] is JsonObject c && Aging(c))))
                reports.Remove(r);
        foreach (var config in Objects(package["modules"]).SelectMany(m => Objects(m["blocks"])).SelectMany(b => Objects(b["fields"]))
                     .Select(f => f["config"]).OfType<JsonObject>().Where(c => c["relation"]?.GetValue<string>() == "headerTrace"))
        {
            config.Remove("linePick");
            config.Remove("derive");
        }
    }

    /// <summary>
    /// 格式 34（s3c4）才有的寫法拿掉（對照 AppJson.Format34KeysInOlderFormat）：事件 set 的 $self、整合欄位 linePick 的 multiple／match／defaults、
    /// derivedFrom 讀夥伴欄位的整合欄位（連同引用它們的履約來源；整合只剩這些就整個拿掉）。
    /// </summary>
    internal static void StripFormat34(JsonNode package)
    {
        StripFormat35(package);
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        var events = Objects(package["events"]).Concat(Objects(package["integrations"]).SelectMany(g => Objects(g["events"])));
        foreach (var fx in events.SelectMany(e => Objects(e["effects"])))
            foreach (var sets in new[] { fx["set"] }.Concat(Objects(fx["lines"]).Select(l => l["set"])).OfType<JsonArray>())
                foreach (var s in sets.OfType<JsonObject>().Where(s => s["from"]?["field"]?.GetValue<string>() == "$self").ToList()) sets.Remove(s);
        foreach (var g in Objects(package["integrations"]))
        {
            var fields = g["fields"] as JsonArray;
            foreach (var f in Objects(fields))
                if (f["config"]?["linePick"] is JsonObject pick) { pick.Remove("multiple"); pick.Remove("match"); pick.Remove("defaults"); }
            var partnerDerived = Objects(fields).Where(f => f["config"]?["derivedFrom"]?["field"]?.GetValue<string>().Contains('/') == true)
                .Select(f => $"{f["module"]}.{f["code"]}").ToHashSet();
            if (partnerDerived.Count == 0) continue;
            // 推得自這些欄位的欄位、以它們追溯的履約來源一起拿掉
            foreach (var f in Objects(fields).Where(f => f["config"]?["derivedFrom"]?["field"]?.GetValue<string>() is { } df && partnerDerived.Contains(df)))
                partnerDerived.Add($"{f["module"]}.{f["code"]}");
            foreach (var f in Objects(fields).Where(f => partnerDerived.Contains($"{f["module"]}.{f["code"]}"))) fields!.Remove(f);
            if (g["traceTotals"] is JsonArray totals)
                foreach (var t in Objects(totals).Where(t => partnerDerived.Contains(t["trace"]!.GetValue<string>()))) totals.Remove(t);
        }
        if (package["integrations"] is JsonArray integrations)
            foreach (var g in Objects(integrations).Where(g => g["fields"] is JsonArray { Count: 0 } && (g["conversions"] as JsonArray)?.Count is null or 0)) integrations.Remove(g);
    }

    /// <summary>格式 33（#509）才有的寫法拿掉（對照 AppJson.Format33KeysInOlderFormat）：值寫成 {by, value} 的出廠記錄整筆拿掉。</summary>
    internal static void StripFormat33(JsonNode package)
    {
        StripFormat34(package);
        if (package["seedRecords"] is not JsonArray seeds) return;
        foreach (var seed in seeds.Where(s => s?["values"] is JsonObject values && values.Any(v => v.Value is JsonObject)).ToList())
            seeds.Remove(seed);
    }

    /// <summary>
    /// 格式 32（s3c3 核心二）才有的鍵拿掉（對照 AppJson.Format32KeysInOlderFormat）：頂層 traceTotals 與它計算的欄位（accepts 省略的履約欄位）、
    /// 表頭追溯欄位、linePick 的 multiple／match／defaults、defaultChain 一層的 when、不寫 lines 的自動轉移、轉換明細的 anyOf 與 where.onEmpty。
    /// </summary>
    internal static void StripFormat32(JsonNode package)
    {
        StripFormat33(package);
        package.AsObject().Remove("traceTotals");
        foreach (var fields in (package["modules"]?.AsArray() ?? []).SelectMany(m => m!["blocks"]!.AsArray()).Select(b => b!["fields"]!.AsArray())
                     .Concat((package["contributions"]?.AsArray() ?? []).Select(c => c!["fields"] as JsonArray).OfType<JsonArray>())
                     .Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["fields"] as JsonArray).OfType<JsonArray>()))
        {
            foreach (var f in fields.Where(f => f!["config"] is JsonObject c
                         && (c["traceTotal"] is JsonObject t && t["accepts"] is not JsonArray { Count: > 0 } || (string?)c["relation"] == "headerTrace")).ToList())
                fields.Remove(f);
            foreach (var config in fields.Select(f => f!["config"]).OfType<JsonObject>())
            {
                if (config["linePick"] is JsonObject pick) { pick.Remove("multiple"); pick.Remove("match"); pick.Remove("defaults"); }
                foreach (var link in (config["defaultChain"] as JsonArray ?? []).OfType<JsonObject>()) link.Remove("when");
            }
        }
        foreach (var t in (package["workflows"]?.AsArray() ?? []).SelectMany(w => w!["transitions"]?.AsArray() ?? []).OfType<JsonObject>())
            if (t["auto"] is JsonObject auto && auto["lines"] is null) t.Remove("auto");
        foreach (var lines in (package["conversions"]?.AsArray() ?? []).Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["conversions"]?.AsArray() ?? []))
                     .Select(c => c!["lines"]).OfType<JsonObject>())
        {
            lines.Remove("anyOf");
            (lines["where"] as JsonObject)?.Remove("onEmpty");
        }
    }

    /// <summary>
    /// 格式 22（s2g5）才有的鍵拿掉：子表模組（明細的明細，連同指向它的彙總欄位）、事件的 match／as／from.as／line via／eachWhere.is
    /// （用到的效果整個拿掉，連同沖銷它的效果）、餘額的 suggest、before 排除與 onlyIf、位數來源的 $parent 參照、
    /// 頂層與整合的 onEnter 檢查與 subLines。
    /// </summary>
    private static void StripFormat22(JsonNode package)
    {
        StripFormat23(package);   // 降到 21 以下，格式 23 的鍵也要先拿掉
        var modules = package["modules"]!.AsArray();
        var detailOf = modules.ToDictionary(m => (string)m!["code"]!, m => m!["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray())
            .FirstOrDefault(f => (string?)f!["config"]?["relation"] == "detail")?["config"]?["refTarget"]?["key"]?.GetValue<string>());
        var subLines = detailOf.Where(kv => kv.Value is { } parent && detailOf.GetValueOrDefault(parent) is not null).Select(kv => kv.Key).ToHashSet();
        foreach (var m in modules.Where(m => subLines.Contains((string)m!["code"]!)).ToList()) modules.Remove(m);
        // 列印範本的子表迴圈（D-125、r4 D-135）跟著子表模組拿掉
        foreach (var t in (package["printTemplates"]?.AsArray() ?? []).OfType<JsonObject>())
            foreach (var sub in subLines)
                t["body"] = System.Text.RegularExpressions.Regex.Replace((string)t["body"]!, $@"\{{\{{#each {System.Text.RegularExpressions.Regex.Escape(sub)}\}}\}}.*?\{{\{{/each\}}\}}", "");
        foreach (var fields in modules.SelectMany(m => m!["blocks"]!.AsArray()).Select(b => b!["fields"]!.AsArray()))
            foreach (var f in fields.Where(f => f!["config"]?["rollup"]?["sourceField"]?.GetValue<string>() is { } src && subLines.Contains(src[..src.IndexOf('.')])).ToList())
                fields.Remove(f);
        // 帶值鏈的 asSystem（系統快照）
        foreach (var link in modules.SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
                     .Concat((package["contributions"]?.AsArray() ?? []).SelectMany(c => c!["fields"]?.AsArray() ?? []))
                     .Select(f => f!["config"]?["defaultChain"]).OfType<JsonArray>().SelectMany(c => c).OfType<JsonObject>())
            link.Remove("asSystem");
        // 整合欄位的帶值鏈與布林型別（T-G50）
        foreach (var integrationFields in (package["integrations"]?.AsArray() ?? []).Select(g => g!["fields"] as JsonArray).OfType<JsonArray>())
        {
            foreach (var f in integrationFields.Where(f => (string?)f!["type"] == "boolean").ToList()) integrationFields.Remove(f);
            foreach (var config in integrationFields.Select(f => f!["config"]).OfType<JsonObject>()) config.Remove("defaultChain");
        }
        // 報表分組的空值顯示字與到期標示（s2g5 §10.5）
        foreach (var g in (package["reports"]?.AsArray() ?? []).SelectMany(r => r!["definition"]?["groups"]?.AsArray() ?? []).OfType<JsonObject>())
        {
            g.Remove("blankLabel");
            g.Remove("dueSoonDays");
        }
        foreach (var ledger in package["ledgers"]?.AsArray() ?? [])
            if (ledger!["balance"] is JsonObject balance)
            {
                balance.Remove("suggest");
                if (balance["exclude"] is JsonArray xs)
                {
                    foreach (var x in xs.Where(x => x!["before"] is not null).ToList()) xs.Remove(x);
                    foreach (var x in xs.OfType<JsonObject>()) x.Remove("onlyIf");   // fix2 C3：eq 排除條件上的成立前提
                }
            }
        // 位數來源經參照的 $parent.<表頭參照>（fix2 C3）：整個位數來源拿掉
        foreach (var config in modules.SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
                     .Concat((package["contributions"]?.AsArray() ?? []).SelectMany(c => c!["fields"]?.AsArray() ?? []))
                     .Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["fields"]?.AsArray() ?? []))
                     .Select(f => f!["config"]).OfType<JsonObject>())
            if (config["scaleFrom"]?["via"] is JsonArray via && via.Any(v => v?.GetValue<string>().StartsWith("$parent.") == true)) config.Remove("scaleFrom");
        static bool New(JsonNode fx) => fx["match"] is not null || fx["as"] is not null
            || (fx["set"]?.AsArray() ?? []).Any(s => s!["from"] is JsonObject from && (from["as"] is not null || from["via"] is not null && (string?)from["side"] == "line"));
        foreach (var events in new[] { package["events"] as JsonArray }.Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["events"] as JsonArray)).OfType<JsonArray>())
            foreach (var ev in events)
            {
                var effects = ev!["effects"]!.AsArray();
                var removed = effects.Where(fx => New(fx!) || fx!["each"]?.GetValue<string>() is { } each && subLines.Contains(each)).Select(fx => (string)fx!["code"]!).ToHashSet();
                foreach (var fx in effects.Where(fx => removed.Contains((string)fx!["code"]!)).ToList()) effects.Remove(fx);
                foreach (var fx in effects) if (fx!["eachWhere"] is JsonArray ws) { foreach (var w in ws.Where(w => w!["is"] is not null).ToList()) ws.Remove(w); if (ws.Count == 0) fx.AsObject().Remove("eachWhere"); }
            }
        // 沖銷被拿掉效果的 reverse 效果也拿掉
        var allEvents = new[] { package["events"] as JsonArray }.Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["events"] as JsonArray)).OfType<JsonArray>().SelectMany(a => a).ToList();
        var effectKeys = allEvents.SelectMany(e => e!["effects"]!.AsArray().Select(fx => $"{e!["code"]}/{fx!["code"]}")).ToHashSet();
        foreach (var ev in allEvents)
        {
            var effects = ev!["effects"]!.AsArray();
            foreach (var fx in effects.Where(fx => (string?)fx!["kind"] == "reverse" && fx["ofEffect"] is not null
                         && !effectKeys.Contains($"{fx["ofEvent"]}/{fx["ofEffect"]}")).ToList()) effects.Remove(fx);
        }
        // 效果全被拿掉的事件整個拿掉（格式 30 的 lines／chain）
        foreach (var events in new[] { package["events"] as JsonArray }.Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["events"] as JsonArray)).OfType<JsonArray>())
            foreach (var ev in events.Where(e => e!["effects"]!.AsArray().Count == 0).ToList()) events.Remove(ev);
        // 檢查與貢獻欄位上引用子表的地方
        // 頂層與整合位置一樣處理（fix2 C3）；onEnter 依鍵存在性判斷，值是 null 也拿掉
        foreach (var checks in new[] { package["checks"] as JsonArray }.Concat((package["integrations"]?.AsArray() ?? []).Select(g => g!["checks"] as JsonArray)).OfType<JsonArray>())
            foreach (var c in checks.Where(c => c!["module"]?.GetValue<string>() is { } cm && subLines.Contains(cm) || c!.AsObject().ContainsKey("onEnter")).ToList()) checks.Remove(c);
        foreach (var c in (package["conversions"]?.AsArray() ?? []).Concat((package["integrations"]?.AsArray() ?? []).SelectMany(g => g!["conversions"]?.AsArray() ?? [])))
            (c!["lines"] as JsonObject)?.Remove("subLines");
    }

    /// <summary>
    /// fix2 C3：每個格式 22 以上的內建積木包降到格式 21、剝掉格式 22 以後的鍵與寫法後，schema 與伺服器的舊格式閘門都要通過——
    /// 證明 StripFormat22 涵蓋伺服器認定的全部新鍵，後面「補一個新鍵就被拒」的測試才有乾淨的基底。
    /// </summary>
    [Fact]
    public void C3_StripFormat22_EveryBuiltinPackage_PassesFormat21Gates()
    {
        var dir = Path.GetDirectoryName(SchemaPath())!;
        var failures = new List<string>();
        foreach (var file in Directory.GetFiles(dir, "*.app.json"))
        {
            var package = JsonNode.Parse(File.ReadAllText(file))!;
            if ((int?)package["formatVersion"] is not >= 22) continue;
            package["formatVersion"] = 21;
            StripFormat22(package);
            var keys = AppJson.Parse(package.ToJsonString()).Errors;
            if (keys.Count > 0) failures.Add($"{Path.GetFileName(file)}（伺服器）：{string.Join("；", keys)}");
            if (!Evaluator.Evaluate(package).IsValid) failures.Add($"{Path.GetFileName(file)}（schema）");
        }
        failures.Should().BeEmpty(string.Join("\n", failures));
    }

    /// <summary>
    /// fix2 N13：格式 21 出現格式 22 的寫法，一般與整合位置都要 schema 與伺服器同案拒絕，值是 null 也算（依鍵存在性）。
    /// </summary>
    [Theory]
    [InlineData("scaleFromViaParent")]
    [InlineData("integrationSubLines")]
    [InlineData("integrationSubLinesNull")]
    [InlineData("topSubLinesNull")]
    [InlineData("excludeOnlyIfNull")]
    [InlineData("integrationOnEnterNull")]
    [InlineData("reportBlankLabel")]
    [InlineData("reportBlankLabelNull")]
    [InlineData("reportDueSoonDaysNull")]
    public void N13_Format21_NewKeys_RejectedBySchemaAndServer_GeneralAndIntegration(string change)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        package["formatVersion"] = 21;
        StripFormat22(package);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        var integration = package["integrations"]!.AsArray().OfType<JsonObject>().First(g => g["conversions"] is JsonArray { Count: > 0 });
        var integrationConversion = integration["conversions"]!.AsArray().OfType<JsonObject>().First(c => c["lines"] is JsonObject);
        string expected;
        switch (change)
        {
            case "scaleFromViaParent":
                var qty = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "receipt-line")!["blocks"]!.AsArray()
                    .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "qty")!;
                qty["config"]!["scaleFrom"] = JsonNode.Parse("""{ "via": ["$parent.supplier"], "field": "partner/partner.code" }""");
                expected = "$parent";
                break;
            case "integrationSubLines":
                integrationConversion["lines"]!["subLines"] = JsonNode.Parse("""{ "sourceModule": "a", "targetModule": "b", "copy": [] }""");
                expected = "subLines";
                break;
            case "integrationSubLinesNull":
                integrationConversion["lines"]!["subLines"] = null;
                expected = "subLines";
                break;
            case "topSubLinesNull":
                package["conversions"]!.AsArray().OfType<JsonObject>().First(c => c["lines"] is JsonObject)["lines"]!["subLines"] = null;
                expected = "subLines";
                break;
            case "reportBlankLabel" or "reportBlankLabelNull" or "reportDueSoonDaysNull":
                // 最終審查 F契1：報表分組的 blankLabel、dueSoonDays（含 null）是格式 22 的鍵
                var group = package["reports"]!.AsArray().SelectMany(r => r!["definition"]?["groups"]?.AsArray() ?? []).OfType<JsonObject>().First();
                if (change == "reportBlankLabel") group["blankLabel"] = JsonNode.Parse("""{ "zh-TW": "未分類" }""");
                else if (change == "reportBlankLabelNull") group["blankLabel"] = null;
                else group["dueSoonDays"] = null;
                expected = change == "reportDueSoonDaysNull" ? "dueSoonDays" : "blankLabel";
                break;
            case "excludeOnlyIfNull":
                package["ledgers"]!.AsArray().Select(l => l!["balance"]).OfType<JsonObject>().SelectMany(b => b["exclude"]?.AsArray() ?? []).OfType<JsonObject>().First()["onlyIf"] = null;
                expected = "onlyIf";
                break;
            default:
                if (integration["checks"] is not JsonArray ichecks) integration["checks"] = ichecks = new JsonArray();
                var top = package["checks"]!.AsArray().OfType<JsonObject>().First().DeepClone().AsObject();
                ichecks.Add(top);
                var schemaOk = Evaluator.Evaluate(package).IsValid;
                top["onEnter"] = null;
                schemaOk.Should().BeTrue("加入整合檢查本身合法");
                expected = "onEnter";
                break;
        }
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 舊格式不收");
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains(expected), "伺服器同樣拒絕");
    }

    /// <summary>最終審查 F契1：格式 22 的 subLines 帶 quantity 時 sourceField 必填，schema 與伺服器同案拒絕（頂層與整合轉換）。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FC1_Format22_SubLinesQuantityWithoutSourceField_RejectedBySchemaAndServer(bool integration)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        var withQuantity = package["conversions"]!.AsArray().OfType<JsonObject>()
            .First(c => c["lines"]?["subLines"]?["quantity"] is JsonObject).DeepClone().AsObject();
        var sub = withQuantity["lines"]!["subLines"]!.AsObject();
        sub.Remove("sourceField");
        withQuantity["code"] = "fc1-copy";
        if (integration)
        {
            var g = package["integrations"]!.AsArray().OfType<JsonObject>().First(g => g["conversions"] is JsonArray { Count: > 0 });
            g["conversions"]!.AsArray().Add(withQuantity);
        }
        else package["conversions"]!.AsArray().Add(withQuantity);
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema：quantity 要有 sourceField");
        var parsed = AppJson.Parse(package.ToJsonString());
        parsed.Errors.Should().BeEmpty();
        AppPackageValidator.Validate(parsed.V2!).Errors.Should().Contain(e => e.Contains("quantity"), "伺服器同樣拒絕");
    }

    /// <summary>s2g5 審查 R9：位數來源經參照時第一層寫 $parent.<表頭參照> 是格式 22 的寫法，格式 21 伺服器拒絕（格式 22 的合法案例見內建庫存套件）。</summary>
    [Fact]
    public void S2g5R9_Format21_ScaleFromViaParent_Rejected()
    {
        var package = OlderBase(integration: true, 21);
        var errorsBefore = AppPackageValidator.Validate(AppJson.Parse(package.ToJsonString()).V2!).Errors;
        errorsBefore.Should().BeEmpty(string.Join("\n", errorsBefore));
        var qty = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "receipt-line")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "qty")!;
        qty["config"]!["scaleFrom"] = JsonNode.Parse("""{ "via": ["$parent.supplier"], "field": "partner/partner.code" }""");
        var parsed = AppJson.Parse(package.ToJsonString());
        var errors = parsed.Errors.Count > 0 ? parsed.Errors : AppPackageValidator.Validate(parsed.V2!).Errors;
        // fix2 N13 起由格式閘門先擋（schema 同案見 N13_Format21_NewKeys_RejectedBySchemaAndServer_GeneralAndIntegration）
        errors.Should().Contain(e => e.Contains("receipt-line.qty") && e.Contains("$parent"), string.Join("\n", errors));
    }

    /// <summary>s3b4：格式 26 以下帶 layout 或量值 window，schema 與伺服器都拒絕；格式 27 照常收（內建套件本身就帶）。</summary>
    [Theory]
    [InlineData("production", "layout")]
    [InlineData("inventory", "window")]
    public void S3b4_Format26_LayoutAndWindow_RejectedBySchemaAndServer(string file, string key)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, file + ".app.json")))!;
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("格式 27 合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        StripFormat32(package);   // 庫存 4.3.0 起用格式 32 的鍵（s3c3）
        package["formatVersion"] = 26;
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 舊格式不收 " + key);
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains(key) && e.Contains("27"));
    }

    /// <summary>s2g5 審查 R14：格式 21 的餘額排除條件寫 before（沒有 suggest）——schema 與伺服器都拒絕。</summary>
    [Fact]
    public void S2g5R14_Format21_ExcludeBefore_RejectedBySchemaAndServer()
    {
        // OlderBase 會拿掉餘額（為了更舊的格式）；這裡只降到 21、只剝格式 22 的鍵
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        package["formatVersion"] = 21;
        StripFormat22(package);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        // 格式 21 的基底已剝掉 before 的排除條件：在有餘額的分錄補一條只寫 before 的排除條件
        var balance = package["ledgers"]!.AsArray().Select(l => l!["balance"]).OfType<JsonObject>().First();
        var via = balance["dims"]!.AsArray()[^1]!.GetValue<string>();
        if (balance["exclude"] is not JsonArray excludes) balance["exclude"] = excludes = new JsonArray();
        excludes.Add(JsonNode.Parse($$"""
            { "code": "r14-past", "name": { "zh-TW": "已過期" }, "active": true, "via": "{{via}}", "field": "lot.expiry", "before": "today" }
            """));
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 舊格式不收 before");
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains("before"), "伺服器同樣拒絕");
    }

    /// <summary>s2g5 審查 R8：排除條件的 onlyIf 是格式 22 的鍵，格式 21 出現時 schema 與伺服器都拒絕。</summary>
    [Fact]
    public void S2g5R8_Format21_ExcludeOnlyIf_RejectedBySchemaAndServer()
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        package["formatVersion"] = 21;
        StripFormat22(package);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        var exclude = package["ledgers"]!.AsArray().Select(l => l!["balance"]).OfType<JsonObject>().SelectMany(b => b["exclude"]?.AsArray() ?? []).OfType<JsonObject>().First();
        exclude["onlyIf"] = JsonNode.Parse("""{ "ref": "lot.item", "field": "item/item.expiryControlled", "eq": true }""");
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 舊格式不收 onlyIf");
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains("onlyIf"), "伺服器同樣拒絕");
    }

    /// <summary>
    /// 最終審查 F前2：排除條件的 soonDays（快到期門檻）是格式 22 的鍵，格式 21 出現時 schema 與伺服器都拒絕；
    /// 格式 22 沒配 before、或缺 ref 時兩邊同樣拒絕。
    /// </summary>
    [Theory]
    [InlineData("format21")]
    [InlineData("withoutBefore")]
    [InlineData("noRef")]
    public void FF2_ExcludeSoonDays_GatesAndShape_RejectedBySchemaAndServer(string change)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        if (change == "format21")
        {
            package["formatVersion"] = 21;
            StripFormat22(package);
            Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
            AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        }
        else
        {
            Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
            AppPackageValidator.Validate(AppJson.Parse(package.ToJsonString()).V2!).Errors.Should().BeEmpty();
        }
        var excludes = package["ledgers"]!.AsArray().Select(l => l!["balance"]).OfType<JsonObject>().SelectMany(b => b["exclude"]?.AsArray() ?? []).OfType<JsonObject>().ToList();
        var target = change == "withoutBefore" ? excludes.First(x => x["before"] is null) : excludes.FirstOrDefault(x => x["before"] is not null) ?? excludes.First();
        target["soonDays"] = change == "noRef"
            ? JsonNode.Parse("""{ "field": "item/item.expiryWarnDays" }""")
            : JsonNode.Parse("""{ "ref": "lot.item", "field": "item/item.expiryWarnDays" }""");
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 拒絕");
        var parsed = AppJson.Parse(package.ToJsonString());
        var errors = parsed.Errors.Count > 0 ? parsed.Errors : AppPackageValidator.Validate(parsed.V2!).Errors;
        errors.Should().Contain(e => e.Contains("soonDays"), string.Join("\n", errors));
    }

    /// <summary>s2g5 複審 G2：格式 22 排除條件的 soonDays，schema 與伺服器對同一份輸入判定一致（省略、合法收；null、缺鍵、錯型別都拒）。</summary>
    [Theory]
    [InlineData("omit", true)]
    [InlineData("valid", true)]
    [InlineData("null", false)]
    [InlineData("noField", false)]
    [InlineData("noRef", false)]
    [InlineData("string", false)]
    [InlineData("number", false)]
    [InlineData("array", false)]
    public void G2_ExcludeSoonDays_SchemaAndServerAgree(string change, bool valid)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        var excludes = package["ledgers"]!.AsArray().Select(l => l!["balance"]).OfType<JsonObject>().SelectMany(b => b["exclude"]?.AsArray() ?? []).OfType<JsonObject>().ToList();
        var target = excludes.First(x => x["before"] is not null);
        target.Remove("soonDays");
        if (change != "omit")
            target["soonDays"] = change switch
            {
                "valid" => JsonNode.Parse("""{ "ref": "lot.item", "field": "item/item.expiryWarnDays" }"""),
                "null" => null,
                "noField" => JsonNode.Parse("""{ "ref": "lot.item" }"""),
                "noRef" => JsonNode.Parse("""{ "field": "item/item.expiryWarnDays" }"""),
                "string" => JsonValue.Create("item/item.expiryWarnDays"),
                "number" => JsonValue.Create(30),
                _ => new JsonArray(),
            };
        Evaluator.Evaluate(package).IsValid.Should().Be(valid, "schema");
        AppParseResult parsed;
        try { parsed = AppJson.Parse(package.ToJsonString()); }
        catch (Exception ex) { throw new Xunit.Sdk.XunitException($"伺服器解析不可拋例外：{ex.Message}"); }
        var errors = parsed.Errors.Count > 0 ? parsed.Errors : AppPackageValidator.Validate(parsed.V2!).Errors;
        if (valid) errors.Should().BeEmpty(string.Join("\n", errors));
        else errors.Should().Contain(e => e.Contains("soonDays"), string.Join("\n", errors));
    }

    /// <summary>s2g5 fail-open 修正：帶值鏈的 asSystem 是格式 22 的鍵，格式 21 出現時 schema 與伺服器都拒絕（值是 false 也算）。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void S2g5_Format21_DefaultChainAsSystem_RejectedBySchemaAndServer(bool value)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        package["formatVersion"] = 21;
        StripFormat22(package);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        var link = package["modules"]!.AsArray().SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
            .Select(f => f!["config"]?["defaultChain"]).OfType<JsonArray>().SelectMany(c => c).OfType<JsonObject>().First(l => l["ref"] is not null);
        link["asSystem"] = value;
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 舊格式不收 asSystem");
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains("asSystem"), "伺服器同樣拒絕");
    }

    /// <summary>s2g5 T-G50：整合欄位的布林型別與帶值鏈是格式 22 起；21 帶了 schema 與伺服器同樣拒絕，22 兩邊都收。</summary>
    [Theory]
    [InlineData("boolean")]
    [InlineData("defaultChain")]
    public void S2g5_IntegrationFieldBooleanAndDefaultChain_Format22Only(string change)
    {
        var p = Production();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue("格式 22 的內建生產套件合法");
        AppPackageValidator.Validate(AppJson.Parse(p.ToJsonString()).V2!).Errors.Should().BeEmpty();

        p["formatVersion"] = 21;
        StripProductionLots(p);
        Evaluator.Evaluate(p).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(p.ToJsonString()).Errors.Should().BeEmpty();
        var fields = p["integrations"]!.AsArray().First(x => (string?)x!["code"] == "toInventory")!["fields"]!.AsArray();
        fields.Add(change == "boolean"
            ? JsonNode.Parse("""{ "module": "workorder", "block": "main", "code": "flag", "type": "boolean", "label": { "zh-TW": "旗標" }, "config": {} }""")
            : JsonNode.Parse("""{ "module": "workorder", "block": "main", "code": "noCopy", "type": "text", "label": { "zh-TW": "單號副本" }, "config": { "defaultChain": [ { "ref": "item", "field": "item/item.code" } ] } }"""));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse("schema 舊格式不收");
        AppJson.Parse(p.ToJsonString()).Errors.Should().Contain(e => e.Contains(change == "boolean" ? "布林型別" : "config.defaultChain"), "伺服器同樣拒絕");
    }

    /// <summary>整合欄位的帶值鏈：ref 要是同模組參照欄位、field 要在積木包、夥伴或主檔；不收 lookup 與 $parent。</summary>
    [Theory]
    [InlineData("refNotReference", "必須是 workorder 的參照欄位")]
    [InlineData("fieldUnknown", "不在積木包內")]
    [InlineData("partnerUndeclared", "沒有列在 with 或 requires.masters")]
    [InlineData("parent", "不收 lookup、$parent")]
    public void S2g5_IntegrationDefaultChain_ReferencesChecked(string change, string expected)
    {
        var p = Production();
        var field = p["integrations"]!.AsArray().First(x => (string?)x!["code"] == "toInventory")!["fields"]!.AsArray()
            .First(f => (string?)f!["module"] == "workorder" && (string?)f["code"] == "lotControlled")!;
        var link = field["config"]!["defaultChain"]![0]!;
        switch (change)
        {
            case "refNotReference": link["ref"] = "qty"; break;
            case "fieldUnknown": link["field"] = "workorder.nope"; break;
            case "partnerUndeclared": link["field"] = "purchase/po.no"; break;
            case "parent": link["ref"] = "$parent.item"; break;
        }
        AppPackageValidator.Validate(AppJson.Parse(p.ToJsonString()).V2!).Errors.Should().Contain(e => e.Contains(expected));
    }

    /// <summary>
    /// s2g5 審查 R13：格式 22 新結構無效時在轉換前就拒絕（400 的驗證錯誤），不拋例外、不靜默丟掉輸入；schema 同案也不合法。
    /// </summary>
    [Theory]
    [InlineData("suggestNull")]
    [InlineData("eqAndBefore")]
    [InlineData("beforeValue")]
    [InlineData("matchFieldNull")]
    [InlineData("asBlank")]
    [InlineData("onlyIfNoRef")]
    public void S2g5R13_Format22_InvalidNewShapes_Rejected(string change)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json")))!;
        var balance = package["ledgers"]!.AsArray().Select(l => l!["balance"]).OfType<JsonObject>().First(b => b["suggest"] is not null);
        var exclude = (balance["exclude"] as JsonArray)!.OfType<JsonObject>().First();
        var fx = package["events"]!.AsArray().SelectMany(e => e!["effects"]!.AsArray()).OfType<JsonObject>().First(x => x["match"] is not null);
        string expected;
        switch (change)
        {
            case "suggestNull": balance["suggest"] = JsonNode.Parse("""{ "order": [null] }"""); expected = "suggest.order"; break;
            case "eqAndBefore":
                var dated = (balance["exclude"] as JsonArray)!.OfType<JsonObject>().FirstOrDefault(x => x["before"] is not null) ?? exclude;
                dated["before"] = "today"; dated["eq"] = true; expected = "eq 與 before 只能擇一"; break;
            case "beforeValue":
                var other = (balance["exclude"] as JsonArray)!.OfType<JsonObject>().FirstOrDefault(x => x["before"] is not null) ?? exclude;
                other.Remove("eq"); other["before"] = "tomorrow"; expected = "before"; break;
            case "matchFieldNull": fx["match"]!["fields"] = JsonNode.Parse("[null]"); expected = "match.fields"; break;
            case "onlyIfNoRef": exclude["onlyIf"] = JsonNode.Parse("""{ "field": "item/item.expiryControlled", "eq": true }"""); expected = "onlyIf"; break;
            default: fx["as"] = " "; expected = ".as"; break;
        }
        Evaluator.Evaluate(package).IsValid.Should().BeFalse("schema 同案拒絕");
        var parsed = AppJson.Parse(package.ToJsonString());
        var errors = parsed.Errors.Count > 0 ? parsed.Errors : AppPackageValidator.Validate(parsed.V2!).Errors;
        errors.Should().Contain(e => e.Contains(expected), string.Join("\n", errors));
    }

    /// <summary>
    /// 審查 R8：格式 21 的新鍵以原始鍵存在性判斷（值是 null 也算），schema 與伺服器同案一致；頂層事件不收 activeIsPolicy（只給整合事件）。
    /// </summary>
    [Theory]
    [InlineData("traceTotal")]
    [InlineData("formula")]
    [InlineData("resultType")]
    public void R8_Format20_IntegrationFieldComputedKeyEvenNull_RejectedBySchemaAndServer(string key)
    {
        var package = OlderBase(integration: true, 20);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue("基底合法");
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
        package["integrations"]!.AsArray().SelectMany(g => g!["fields"]?.AsArray() ?? []).First()!["config"]!.AsObject()[key] = null;
        Evaluator.Evaluate(package).IsValid.Should().BeFalse($"schema 要拒絕格式 20 的 {key}: null");
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains(key) && e.Contains("formatVersion 21"));
    }

    /// <summary>複審 R8：頂層事件的 activeIsPolicy 依原始鍵判斷，值是 null 也拒絕，和 schema 一致。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void R8_Format21_ActiveIsPolicy_OnlyInIntegrationEvents_SchemaAgreesWithServer(bool? value)
    {
        var file = Path.Combine(Path.GetDirectoryName(SchemaPath())!, "inventory.app.json");
        var package = JsonNode.Parse(File.ReadAllText(file))!;
        package["formatVersion"]!.GetValue<int>().Should().BeGreaterThanOrEqualTo(22);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue();
        package["integrations"]!.AsArray().SelectMany(g => g!["events"]?.AsArray() ?? []).Should().Contain(e => e!["activeIsPolicy"] != null, "整合事件可以帶");

        package["events"]!.AsArray().First()!.AsObject()["activeIsPolicy"] = value;
        Evaluator.Evaluate(package).IsValid.Should().BeFalse($"頂層事件帶 activeIsPolicy: {value?.ToString() ?? "null"}，schema 拒絕");
        var parsed = AppJson.Parse(package.ToJsonString());
        var errors = parsed.V2 is null ? parsed.Errors : parsed.Errors.Concat(AppPackageValidator.Validate(parsed.V2).Errors).ToList();
        errors.Should().Contain(e => e.Contains("activeIsPolicy"), "伺服器要和 schema 一樣拒絕");
    }

    [Theory]
    [InlineData(14, null, true)]
    [InlineData(14, "5", true)]
    [InlineData(14, "2.5", true)]
    [InlineData(14, "2.55", true)]
    [InlineData(14, "0.07", true)]
    [InlineData(14, "99.99", true)]
    [InlineData(14, "0", true)]
    [InlineData(14, "100", true)]
    [InlineData(14, "null", true)]
    [InlineData(13, null, true)]
    [InlineData(13, "null", true)]   // 同 lines.where：顯式 null 視同沒寫
    [InlineData(13, "5", false)]
    [InlineData(13, "0", false)]
    [InlineData(12, "5", false)]
    [InlineData(14, "101", false)]
    [InlineData(14, "-1", false)]
    public void AppSchema_TolerancePercent_AgreesWithServer(int format, string? percent, bool valid)
    {
        foreach (var integration in new[] { false, true })
            Judge(integration, format, percent).Should().Be((valid, valid), $"integration={integration}");
    }

    /// <summary>
    /// 已知差異（#185）：兩位小數只寫在 description。multipleOf: 0.01 在 ajv 會把 0.07、2.55 這類合法值判錯
    /// （0.00～100.00 有 1363 個），標錯合法值比漏標嚴重；匯入時後端照樣拒絕。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppSchema_TolerancePercent_ThreeDecimals_OnlyServerRejects(bool integration) =>
        Judge(integration, 14, "2.555").Should().Be((true, false));

    /// <summary>已知差異（#185）：後端的 JSON 讀取器整份套件都收「字串寫的數字」，schema 只收數字（照正規寫法提示）。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppSchema_TolerancePercent_NumberAsString_OnlySchemaRejects(bool integration) =>
        Judge(integration, 14, "\"5\"").Should().Be((false, true));

    /// <summary>s2g4b：手動動作、排程觸發、變更調和模式是格式 21 的新鍵，20 以下整份拒絕（伺服器端）；21 不因這些鍵被拒。</summary>
    [Theory]
    [InlineData("""{ "on": "action", "from": ["draft"] }""", null, ".trigger: formatVersion 21 才支援 on action")]
    [InlineData("""{ "on": "schedule", "from": ["draft"], "at": "06:00", "orderBy": ["a-doc.no"] }""", null, ".trigger: formatVersion 21 才支援 at")]
    [InlineData("""{ "on": "transition", "from": ["draft"], "to": "sent" }""", """{ "mode": "ignore" }""", ".amend: formatVersion 21 才支援 mode")]
    public void Format21ManualKeys_RejectedInOlderFormat(string trigger, string? amend, string key)
    {
        string Package(int format) => $$"""
            { "format": "formwright-app", "formatVersion": {{format}},
              "manifest": { "id": "t-manual", "version": "1.0.0", "name": { "zh-TW": "測試" } }, "groups": [], "modules": [],
              "events": [ { "code": "e1", "name": { "zh-TW": "e1" }, "active": true, "source": "a-doc", "trigger": {{trigger}}, "when": null,
                "effects": []{{(amend is null ? "" : $", \"amend\": {amend}")}} } ] }
            """;
        var old = AppJson.Parse(Package(20));
        old.Errors.Should().Contain(e => e.Contains(key));
        AppJson.Parse(Package(21)).Errors.Should().NotContain(e => e.Contains("formatVersion 21"));
    }

    /// <summary>會寫進檔案的屬性：可設定的公開屬性（IsMaster 這類計算屬性不序列化）。</summary>
    private static IEnumerable<string> Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));

    private static IEnumerable<string> Keys(JsonElement properties) => properties.EnumerateObject().Select(p => p.Name);

    [Fact]
    public void AppSchema_TopLevelCoversEveryPackageSection()
    {
        var schema = Schema();
        Keys(schema.GetProperty("properties")).Should().Contain(Properties(typeof(AppPackageData)));
        schema.GetProperty("properties").GetProperty("formatVersion").GetProperty("enum").EnumerateArray().Select(v => v.GetInt32())
            .Should().Equal(Enumerable.Range(AppPackageData.MinFormatVersion, AppPackageData.CurrentFormatVersion - AppPackageData.MinFormatVersion + 1));

        // manifest 與 requires 也是 additionalProperties: false，格式 6 的 kind、requires.masters 要在
        var manifest = schema.GetProperty("$defs").GetProperty("manifest").GetProperty("properties");
        Keys(manifest).Should().Contain(Properties(typeof(AppManifest)));
        Keys(manifest.GetProperty("requires").GetProperty("properties")).Should().Contain(Properties(typeof(AppManifestRequires)));
    }

    [Fact]
    public void AppSchema_ApprovalFlowCoversBothShapes()
    {
        // 格式 9 的流程圖（fg6）：approvalFlows 的項目、節點、連線、通知收件人與範本也是 additionalProperties: false，record 的屬性都要在
        var defs = Schema().GetProperty("$defs");
        Keys(defs.GetProperty("approvalFlow").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalFlow)));
        Keys(defs.GetProperty("approvalStage").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalStage)));
        Keys(defs.GetProperty("approverSource").GetProperty("properties")).Should().Contain(Properties(typeof(AppApproverSource)));
        Keys(defs.GetProperty("approvalNode").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalNode)));
        Keys(defs.GetProperty("approvalEdge").GetProperty("properties")).Should().Contain(Properties(typeof(AppApprovalEdge)));
        Keys(defs.GetProperty("notifyRecipient").GetProperty("properties")).Should().Contain(Properties(typeof(AppNotifyRecipient)));
        Keys(defs.GetProperty("notifyTemplate").GetProperty("properties")).Should().Contain(Properties(typeof(AppNotifyTemplate)));
        defs.GetProperty("notifyRecipient").GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray()
            .Select(v => v.GetString()).Should().Equal("group", "initiator", "initiatorManager");
    }

    [Fact]
    public void AppSchema_FormatVersionBindsFlowShape()
    {
        // 與 AppPackageValidator.V8 一致（審查 🟢1）：格式 9 起 approvalFlows 只收 graph，格式 8 以下只收 sequence；schema 不比 C# 寬
        string? ShapeWhen(string bound, int value) => Schema().GetProperty("allOf").EnumerateArray()
            .Where(x => x.TryGetProperty("if", out var c) && c.GetProperty("properties").GetProperty("formatVersion").TryGetProperty(bound, out var v) && v.GetInt32() == value)
            .Select(x => x.GetProperty("then").GetProperty("properties").GetProperty("approvalFlows").GetProperty("items").GetProperty("properties")
                .GetProperty("shape").GetProperty("const").GetString())
            .SingleOrDefault();
        ShapeWhen("minimum", 9).Should().Be("graph");
        ShapeWhen("maximum", 8).Should().Be("sequence");
    }

    [Fact]
    public void AppSchema_Format10_LocaleKeysAreCodes_ReportNameAndFieldFlag()
    {
        // 名稱多語設計 §8：$defs/i18n 的語系鍵從四語 enum 改成代碼格式的 pattern（同 LocaleCode）；schema 只會比 C# 寬，格式 2–9 的四語限制在伺服器
        var defs = Schema().GetProperty("$defs");
        defs.GetProperty("i18n").GetProperty("propertyNames").GetProperty("$ref").GetString().Should().Be("#/$defs/localeCode");
        var pattern = new System.Text.RegularExpressions.Regex(defs.GetProperty("localeCode").GetProperty("pattern").GetString()!);
        foreach (var ok in new[] { "zh-TW", "ja", "zh-Hant-HK", "es-419" }) pattern.IsMatch(ok).Should().BeTrue(ok);
        foreach (var bad in new[] { "JA", "zh_TW", "x" }) pattern.IsMatch(bad).Should().BeFalse(bad);

        Keys(defs.GetProperty("report").GetProperty("properties")).Should().Contain(Properties(typeof(AppPackageReport)));
        var name = defs.GetProperty("report").GetProperty("properties").GetProperty("name").GetProperty("oneOf").EnumerateArray().ToList();
        name.Select(x => x.GetProperty("type").GetString()).Should().Equal("string", "object");
        name[0].GetProperty("maxLength").GetInt32().Should().Be(DynamicModules.Application.Dynamic.ReportService.Data.ReportRules.MaxNameLength);

        Keys(defs.GetProperty("field").GetProperty("properties")).Should().Contain(Properties(typeof(DynamicModules.Application.Dynamic.TemplateService.Data.TemplateField)));
        defs.GetProperty("field").GetProperty("properties").GetProperty("excludeFromAi").GetProperty("type").GetString().Should().Be("boolean");
    }

    /// <summary>
    /// #273：schema 與伺服器同一職責的代碼格式逐字相同，任一邊單獨改動就紅。OptionCode 在 schema 沒有對應的 pattern。
    /// </summary>
    [Theory]
    [InlineData("eventEffect/properties/as", CodeFormats.ResultName)]
    [InlineData("code", CodeFormats.MemberCode)]
    [InlineData("appId", CodeFormats.ModuleKey)]
    [InlineData("nodeId", CodeFormats.ItemCode)]
    public void AppSchema_CodePatterns_EqualCodeFormats(string def, string expected)
    {
        var node = def.Split('/').Aggregate(Schema().GetProperty("$defs"), (n, key) => n.GetProperty(key));
        node.GetProperty("pattern").GetString().Should().Be(expected);
    }

    /// <summary>
    /// schema 裡多語物件（語系鍵是代碼格式的）寫的語系鍵上限都等於伺服器的單一來源 I18nNameRules.MaxLocales（名稱多語設計 §15）。
    /// 通知範本內文（fg6）伺服器沒有這個上限，schema 也不寫，不在這裡檢查。
    /// </summary>
    [Fact]
    public void AppSchema_LocaleKeyCap_EqualsServerMaxLocales()
    {
        var caps = new List<int>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("propertyNames", out var names) && names.TryGetProperty("$ref", out var r) && r.GetString() == "#/$defs/localeCode")
                    if (e.TryGetProperty("maxProperties", out var max)) caps.Add(max.GetInt32());
                foreach (var p in e.EnumerateObject()) Walk(p.Value);
            }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var x in e.EnumerateArray()) Walk(x);
        }
        Walk(Schema());
        caps.Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(c => c == DynamicModules.Application.Common.I18nNameRules.MaxLocales);
    }

    [Fact]
    public void AppSchema_ManifestKind_ListsAppMasterTemplate() =>
        Schema().GetProperty("$defs").GetProperty("manifest").GetProperty("properties").GetProperty("kind").GetProperty("enum")
            .EnumerateArray().Select(v => v.GetString()).Should().Equal("app", "master", "template");

    // ---- 格式 17 的事件鍵（s2e §5.1；修正輪 1 必修 8）----

    /// <summary>
    /// 內建生產套件；這些測試驗的是格式 16–22 的鍵，所以把後來格式（27：良率月報的列結構）的內容拿掉、格式退回 22，基底才合舊格式。
    /// </summary>
    private static JsonNode Production()
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(SchemaPath())!, "production.app.json")))!;
        var reports = p["reports"]!.AsArray();
        foreach (var r in reports.Where(r => r!["definition"]?["layout"] is not null).ToList()) reports.Remove(r);
        p["formatVersion"] = 22;
        StripProductionBom(p);
        return p;
    }

    /// <summary>
    /// 生產 3.3.0（s4p2）的物料表整組拿掉：物料表三個模組、工令 bom 與末道序號帶值、製程追溯、帶出製程事件、同日唯一檢查、流程、用在哪裡報表、結構。
    /// 這些用到格式 30（公式 $parent）到 37 的寫法，舊格式的基底才合法。
    /// </summary>
    internal static void StripProductionBom(JsonNode p)
    {
        static void RemoveWhere(JsonNode? array, Func<JsonNode, bool> match)
        {
            if (array is not JsonArray a) return;
            foreach (var n in a.Where(n => n is not null && match(n)).ToList()) a.Remove(n);
        }
        string[] bomModules = ["bom", "bom-line", "bom-op"];
        RemoveWhere(p["modules"], m => bomModules.Contains((string?)m["code"]));
        foreach (var m in p["modules"]!.AsArray())
        {
            foreach (var b in m!["blocks"]!.AsArray())
            {
                RemoveWhere(b!["fields"], f => (string?)m["code"] == "workorder" && (string?)f["code"] == "bom" || (string?)m["code"] == "wo-op" && (string?)f["code"] == "bomOp");
                foreach (var f in b["fields"]!.AsArray().Where(f => (string?)m["code"] == "workorder" && (string?)f!["code"] == "finalSeq"))
                    f!["config"]!.AsObject().Remove("defaultChain");
            }
            foreach (var r in m["rules"]?.AsArray() ?? []) RemoveWhere(r!["targets"], t => (string?)t == "field:bom");
        }
        RemoveWhere(p["events"], e => ((string?)e["code"])!.StartsWith("prod-wo-ops-", StringComparison.Ordinal));
        StripProductionMaterials(p);   // 工令用料（s4p3）的來源追溯指向物料表明細
        StripFormat43(p);              // 淨需求計畫（s4p5）展開物料表
        RemoveWhere(p["checks"], c => (string?)c["code"] == "prod-bom-unique-from");
        RemoveWhere(p["workflows"], w => (string?)w["module"] == "bom");
        RemoveWhere(p["reports"], r => (string?)r["code"] == "prodBomWhereUsed");
        p.AsObject().Remove("structures");
    }

    /// <summary>生產 toInventory 的完工批號（s2g5 T-G50，格式 21、22 的鍵）拿掉，基底才合舊格式。</summary>
    private static void StripProductionLots(JsonNode p)
    {
        var g = p["integrations"]!.AsArray().First(x => (string?)x!["code"] == "toInventory")!;
        var added = new[] { "lotControlled", "expiryControlled", "shelfLifeDays", "lotNo", "lotExpiry", "shelfExpiry" };
        var fields = g["fields"]!.AsArray();
        foreach (var f in fields.Where(f => added.Contains((string?)f!["code"])).ToList()) fields.Remove(f);
        var events = g["events"]!.AsArray();
        foreach (var e in events.Where(e => ((string?)e!["code"])!.StartsWith("prod-receipt-lot", StringComparison.Ordinal)).ToList()) events.Remove(e);
        var undo = IntegrationEvent(p, "prod-receipt-reverse")["effects"]!.AsArray();
        foreach (var fx in undo.Where(fx => ((string?)fx!["code"])!.StartsWith("undo-lot", StringComparison.Ordinal)).ToList()) undo.Remove(fx);
        var receipt = IntegrationEvent(p, "prod-receipt");
        receipt["when"] = receipt["when"]!["all"]![0]!.DeepClone();
        var checks = g["checks"]!.AsArray();
        foreach (var c in checks.Where(c => (string?)c!["code"] == "prod-lot-expiry-required").ToList()) checks.Remove(c);
    }

    private static JsonNode IntegrationEvent(JsonNode p, string code) =>
        p["integrations"]!.AsArray().SelectMany(g => g!["events"]?.AsArray() ?? []).First(e => (string?)e!["code"] == code)!;

    [Fact]
    public void AppSchema_BuiltinPackagesValid()
    {
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(SchemaPath())!, "*.app.json"))
        {
            var r = Evaluator.Evaluate(JsonNode.Parse(File.ReadAllText(file)), new EvaluationOptions { OutputFormat = OutputFormat.List });
            r.IsValid.Should().BeTrue(Path.GetFileName(file) + " " + string.Join(" | ", (r.Details ?? []).Where(d => d.Errors is { Count: > 0 })
                .Select(d => $"{d.InstanceLocation} {d.EvaluationPath}: {string.Join(",", d.Errors!.Values)}")));
        }
    }

    [Theory]
    [InlineData("eachWhere.onEmpty", false)]
    [InlineData("eachWhere.empty", false)]
    [InlineData("eachWhere.inEmpty", false)]
    [InlineData("eachWhere.extraKey", false)]
    [InlineData("from.via.number", false)]
    [InlineData("from.side", false)]
    [InlineData("ofRecord.number", false)]
    [InlineData("catchUp.statesEmpty", false)]
    [InlineData("catchUp.extraKey", false)]
    [InlineData("catchUp.topLevel", false)]
    [InlineData("v16.eachWhere", false)]
    [InlineData("v16.via", false)]
    [InlineData("v16.row", false)]
    [InlineData("v16.ofRecord", false)]
    [InlineData("v16.catchUp", false)]
    [InlineData("v16.partnerSource", false)]
    [InlineData("v17.unchanged", true)]
    [InlineData("v16.none", true)]
    public void AppSchema_Format17EventKeys(string change, bool valid)
    {
        var p = Production();
        var order = IntegrationEvent(p, "prod-order-to-workorder");
        var receipt = IntegrationEvent(p, "prod-receipt");
        var reverse = IntegrationEvent(p, "prod-receipt-reverse");
        var each = order["effects"]![0]!["eachWhere"]!.AsArray();
        var viaFrom = receipt["effects"]![0]!["set"]![0]!["from"]!;
        var undo = reverse["effects"]![0]!;
        void V16()
        {
            p["formatVersion"] = 16;
            StripProductionLots(p);
        }
        switch (change)
        {
            case "eachWhere.onEmpty": each[1]!["onEmpty"] = "nope"; break;
            case "eachWhere.empty": order["effects"]![0]!["eachWhere"] = new JsonArray(); break;
            case "eachWhere.inEmpty": each[0]!["in"] = new JsonArray(); break;
            case "eachWhere.extraKey": each[0]!["x"] = 1; break;
            case "from.via.number": viaFrom["via"] = 1; break;
            case "from.side": viaFrom["side"] = "middle"; break;
            case "ofRecord.number": undo["ofRecord"] = 1; break;
            case "catchUp.statesEmpty": order["catchUp"]!["states"] = new JsonArray(); break;
            case "catchUp.extraKey": order["catchUp"]!["offset"] = 1; break;
            case "catchUp.topLevel":
                p["events"] = new JsonArray(JsonNode.Parse("""{ "code": "x", "catchUp": {} }""")); break;
            case "v16.eachWhere": V16(); receipt["effects"]![0]!["eachWhere"] = each.DeepClone(); viaFrom.AsObject().Remove("via"); RemoveOthers(); break;
            case "v16.via": V16(); RemoveOthers(keep: "via"); break;
            case "v16.row": V16(); RemoveOthers(keep: "row"); break;
            case "v16.ofRecord": V16(); RemoveOthers(keep: "ofRecord"); break;
            case "v16.catchUp": V16(); RemoveOthers(keep: "catchUp"); break;
            case "v16.partnerSource": V16(); RemoveOthers(keep: "source"); break;
            case "v16.none": V16(); RemoveOthers(); break;
        }
        Evaluator.Evaluate(p).IsValid.Should().Be(valid, change);

        // 只留下要測的那一個新鍵，其餘格式 17 的鍵拿掉，確認是那個鍵讓 16 被拒
        void RemoveOthers(string keep = "")
        {
            if (keep != "via") foreach (var s in receipt["effects"]![0]!["set"]!.AsArray()) s!["from"]?.AsObject().Remove("via");
            if (keep != "ofRecord") undo.AsObject().Remove("ofRecord");
            if (keep != "catchUp") order.AsObject().Remove("catchUp");
            order.AsObject().Remove("amend");   // 格式 18 的鍵（s2f），不在這組測試範圍
            order.AsObject().Remove("activeIsPolicy");   // 格式 21 的鍵（s4p5 起這個事件可由客戶停用）
            var fx = order["effects"]![0]!.AsObject();
            if (keep != "eachWhere" && change != "v16.eachWhere") fx.Remove("eachWhere");
            if (keep != "row") fx["set"]!.AsArray().RemoveAt(0);
            if (keep != "source") order["source"] = "sales-order";
        }
    }
}
