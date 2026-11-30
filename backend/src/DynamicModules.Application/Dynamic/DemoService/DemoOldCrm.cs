using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// Demo 的「較舊版本」客戶開發（套件更新設計 §11.1，T15）：從目錄版原文在 JSON 文字層推導，不另存舊套件檔（舊檔會隨目錄版演進而過期）。
/// 產出的文字就是 Demo 開啟的原文，也是基準。拿掉與改掉的都避開 Demo 情境與測試會用到的、被其他定義引用的代號：
/// <list type="bullet">
/// <item>拿掉「活動」類型的「線上」選項（升級預覽是新版新增）；</item>
/// <item>「潛在客戶」的「公司」泰文標籤換成舊譯名（只有新版改）；</item>
/// <item>「互動紀錄」的「主旨」繁中標籤換成舊名稱，開啟後再由 <see cref="DemoStructure"/> 以客戶身分改成第三個值（兩邊都改）；</item>
/// <item>任務規則「行銷活動派工」的繁中名稱換成舊名（只有新版改，示範任務規則可勾、只影響之後）；</item>
/// <item>往來對象貢獻的「產業」泰文標籤換成舊譯名（貢獻的只有新版改，§9.6.5 pkg1d2）。</item>
/// </list>
/// 銷售也以推導舊版開啟（<see cref="DeriveSales"/>，pb2 起報價單在銷售）：版號減一、列印範本「報價單」本文少最後一行備註
/// （只有新版改，示範長值的「檢視」，§9.6.5 pkg1d1b）。
/// 採購也以推導舊版開啟（<see cref="DerivePurchase"/>，pb4 D-17：設計案改成範本後不提供更新，這兩項示範搬到採購單）：版號減一，加上
/// <list type="bullet">
/// <item>採購單「草稿 → 已確認」少「主管」群組（新版多給群組，示範 transitionGroups 只列出、不能勾）：挑有兩個群組的轉移，
/// 拿掉後仍有「採購」，劇本由採購人員送簽不受影響（§9.6.5、複核 R6）；</item>
/// <item>大額簽核流程「總經理」關卡的繁中名稱換成舊名（只有新版改，Q27 下仍可勾；採購劇本留一張停在這一關的單，示範 inFlightApprovals）。</item>
/// </list>
/// 共用主檔「往來對象」也以推導舊版開啟（<see cref="DerivePartner"/>）：版號減一、「地址」的泰文標籤換成舊譯名，
/// 客戶開發、採購、庫存、銷售的更新頁都出現同一段主檔（§9.6.5 pkg1d2）。
/// 儀表板引用了客戶開發的兩份報表，所以不拿掉報表（§11.1 最後一點）。
/// </summary>
public static class DemoOldCrm
{
    public const string OldCompanyThai = "ชื่อบริษัท", OldSubject = "主題", CustomerSubject = "互動主旨", RemovedOption = "campaign.online";
    public const string NarrowedTransition = "transition:po:draft>confirmed", RemovedGroup = "manager";
    public const string RenamedFlow = "inv-po-large", RenamedStage = "gm", OldStageName = "總經理核准";
    public const string ShortenedTemplate = "quote-sheet", RemovedTemplateLine = "<p>備註：{{remark}}</p>";
    public const string RenamedTaskRule = "crm-campaign-tasks", OldTaskRuleName = "活動派工";
    public const string ContributedField = "industry", OldIndustryThai = "ประเภทอุตสาหกรรม";
    public const string PartnerId = "partner", PartnerField = "partner.address", OldAddressThai = "ที่อยู่ติดต่อ";

    public static string Derive(string catalogText)
    {
        var root = JsonNode.Parse(catalogText)!.AsObject();
        var manifest = root["manifest"]!.AsObject();
        manifest["version"] = Older(manifest["version"]!.GetValue<string>());
        foreach (var module in root["modules"]!.AsArray())
            foreach (var field in module!["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()))
            {
                var name = $"{module["code"]}.{field!["code"]}";
                if (name == "lead.company") field["label"]!["th"] = OldCompanyThai;
                if (name == "activity.subject") field["label"]!["zh-TW"] = OldSubject;
                if (name == "campaign.kind" && field["options"] is JsonArray options)
                    options.Remove(options.First(o => $"campaign.{o!["code"]}" == RemovedOption));
            }
        foreach (var r in root["taskRules"]!.AsArray().Where(r => (string?)r!["code"] == RenamedTaskRule))
            r!["name"]!["zh-TW"] = OldTaskRuleName;
        foreach (var c in root["contributions"]!.AsArray().Where(c => (string?)c!["master"] == PartnerId))
            foreach (var f in c!["fields"]!.AsArray().Where(f => (string?)f!["code"] == ContributedField))
                f!["label"]!["th"] = OldIndustryThai;
        return Write(root);
    }

    /// <summary>推導舊版的採購：版號減一、採購單「草稿 → 已確認」少主管群組、大額簽核流程的總經理關卡用舊名（只改繁中，都是只有新版改）。</summary>
    public static string DerivePurchase(string catalogText)
    {
        var root = JsonNode.Parse(catalogText)!.AsObject();
        var manifest = root["manifest"]!.AsObject();
        manifest["version"] = Older(manifest["version"]!.GetValue<string>());
        foreach (var wf in root["workflows"]!.AsArray())
            foreach (var t in wf!["transitions"]!.AsArray())
                if ($"transition:{wf["module"]}:{t!["from"]}>{t["to"]}" == NarrowedTransition && t["groups"] is JsonArray groups)
                    groups.Remove(groups.First(g => g!.GetValue<string>() == RemovedGroup));
        foreach (var flow in root["approvalFlows"]!.AsArray().Where(f => (string?)f!["code"] == RenamedFlow))
            // 格式 10 起內建套件的流程是圖（名稱多語設計 §24）：關卡是簽核節點
            flow!["nodes"]!.AsArray().First(n => (string?)n!["id"] == RenamedStage)!["name"]!["zh-TW"] = OldStageName;
        return Write(root);
    }

    /// <summary>推導舊版的銷售：版號減一、列印範本「報價單」本文少最後一行備註（只有新版改）。</summary>
    public static string DeriveSales(string catalogText)
    {
        var root = JsonNode.Parse(catalogText)!.AsObject();
        var manifest = root["manifest"]!.AsObject();
        manifest["version"] = Older(manifest["version"]!.GetValue<string>());
        foreach (var t in root["printTemplates"]!.AsArray().Where(t => (string?)t!["code"] == ShortenedTemplate))
            t!["body"] = t["body"]!.GetValue<string>().Replace(RemovedTemplateLine, "");
        return Write(root);
    }

    /// <summary>推導舊版的共用主檔「往來對象」：版號減一、「地址」的泰文標籤換成舊譯名（只有新版改）。</summary>
    public static string DerivePartner(string catalogText)
    {
        var root = JsonNode.Parse(catalogText)!.AsObject();
        var manifest = root["manifest"]!.AsObject();
        manifest["version"] = Older(manifest["version"]!.GetValue<string>());
        foreach (var module in root["modules"]!.AsArray())
            foreach (var field in module!["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()))
                if ($"{module["code"]}.{field!["code"]}" == PartnerField) field["label"]!["th"] = OldAddressThai;
        return Write(root);
    }

    private static string Write(JsonNode root) =>
        root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>比目錄版小一版：修訂號減一，修訂號是 0 時次版號減一、修訂號 99。</summary>
    public static string Older(string version)
    {
        var p = version.Split('.').Select(int.Parse).ToArray();
        return p[2] > 0 ? $"{p[0]}.{p[1]}.{p[2] - 1}" : p[1] > 0 ? $"{p[0]}.{p[1] - 1}.99" : $"{p[0] - 1}.99.99";
    }
}
