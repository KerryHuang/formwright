using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>計畫的種類。</summary>
public static class PlanKinds { public const string Reorder = "reorder", Net = "net"; }

/// <summary>餘額來源的量：現有，或扣掉不計入的與已佔用的可用量。</summary>
public static class PlanMeasures { public const string OnHand = "onHand", Available = "available"; }

/// <summary>結果明細列出哪些對象。</summary>
public static class PlanRows { public const string BelowMin = "belowMin", Demand = "demand"; }

public static class PlanOutputs { public const string PerRun = "run", PerSubject = "subject", Split = "split"; }

/// <summary>帶值可以引用的計畫結果。</summary>
public static class PlanValues { public const string Subject = "$subject", Qty = "$qty", Unit = "$unit", Date = "$date", Origin = "$origin"; }

/// <summary>需求日與來源清單裡指到所屬表頭的寫法：$parent.&lt;欄位&gt;，或 $parent.$id（表頭本身）。</summary>
public static class PlanParent { public const string Prefix = "$parent.", Self = "$parent.$id"; }

/// <summary>App.PlansJson 的讀寫（同 StructureDeclarations）。</summary>
public static class PlanDeclarations
{
    public static List<AppPlan> Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : (JsonSerializer.Deserialize<List<AppPlan>>(json, AppJson.StrictOptions) ?? []).Select(p => p with { Outputs = Stored(p.Outputs)! }).ToList();

    /// <summary>
    /// 讀回存著的產出：舊版把每個對象一張的產出存成空的 lineSet，等於沒寫。在這裡改掉，匯出的檔案才能再匯入；外部新匯入的不經過這裡，照樣拒絕。
    /// </summary>
    public static List<AppPlanOutput>? Stored(List<AppPlanOutput>? outputs) =>
        outputs?.Select(o => o is { Per: PlanOutputs.PerSubject, LineSet.Count: 0 } ? o with { LineSet = null } : o).ToList();

    public static string? ToJson(IReadOnlyCollection<AppPlan>? plans) =>
        plans is not { Count: > 0 } ? null : JsonSerializer.Serialize(plans, AppJson.StrictOptions);

    /// <summary>模組上記的計畫鍵（Module.PlanKey）：應用程式 id.計畫代碼。</summary>
    public static string KeyOf(string app, string code) => $"{app}.{code}";

    /// <summary>別的積木包指到這個計畫的寫法（整合 planOutputs 的 plan）：應用程式 id/計畫代碼。</summary>
    public static string SymbolOf(string app, string code) => $"{app}/{code}";
}
