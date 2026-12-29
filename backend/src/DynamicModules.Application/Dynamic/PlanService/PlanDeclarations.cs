using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>計畫的種類。</summary>
public static class PlanKinds { public const string Reorder = "reorder"; }

/// <summary>餘額來源的量：現有，或扣掉不計入的與已佔用的可用量。</summary>
public static class PlanMeasures { public const string OnHand = "onHand", Available = "available"; }

/// <summary>結果明細列出哪些對象。</summary>
public static class PlanRows { public const string BelowMin = "belowMin"; }

public static class PlanOutputs { public const string PerRun = "run", Split = "split"; }

/// <summary>帶值可以引用的計畫結果。</summary>
public static class PlanValues { public const string Subject = "$subject", Qty = "$qty", Unit = "$unit", Date = "$date"; }

/// <summary>App.PlansJson 的讀寫（同 StructureDeclarations）。</summary>
public static class PlanDeclarations
{
    public static List<AppPlan> Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<AppPlan>>(json, AppJson.StrictOptions) ?? [];

    public static string? ToJson(IReadOnlyCollection<AppPlan>? plans) =>
        plans is not { Count: > 0 } ? null : JsonSerializer.Serialize(plans, AppJson.StrictOptions);

    /// <summary>模組上記的計畫鍵（Module.PlanKey）：應用程式 id.計畫代碼。</summary>
    public static string KeyOf(string app, string code) => $"{app}.{code}";
}
