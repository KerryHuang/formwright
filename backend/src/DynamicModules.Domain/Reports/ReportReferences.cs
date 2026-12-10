using System.Text.Json;

namespace DynamicModules.Domain.Reports;

/// <summary>報表定義引用的模組與欄位，供刪除前的引用盤點使用。</summary>
public static class ReportReferences
{
    /// <summary>定義 JSON 無法解析時回 null，呼叫端要當成「引用了一切」（fail-closed）。</summary>
    public static ReportRefs? TryOf(string definitionJson)
    {
        try
        {
            return Of(ReportDefinition.Parse(definitionJson));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>任務資料來源的欄位是固定負數代碼，不引用任何模組或欄位。</summary>
    public static ReportRefs Of(ReportDefinition d)
    {
        if (!ReportDatasets.IsModule(d.Dataset)) return new ReportRefs(new HashSet<string>(), new HashSet<long>());
        var modules = new HashSet<string> { d.MainModuleKey };
        var fields = new HashSet<long>();
        void Add(ReportFieldRef? r)
        {
            if (r is null) return;
            fields.Add(r.FieldId);
            if (r.ViaFieldId is { } via) fields.Add(via);
        }
        if (d.Child is { } child)
        {
            modules.Add(child.ModuleKey);
            fields.Add(child.LinkFieldId);
        }
        foreach (var c in d.Columns ?? []) Add(c);
        foreach (var g in d.Groups ?? [])
        {
            Add(g.Field);
            Add(g.DueSoonDays);   // 到期門檻（s2g5 D-126，最終審查 A-C1）
        }
        foreach (var m in d.Measures ?? [])
        {
            Add(m.Field);
            Add(m.Condition?.Field);
        }
        foreach (var f in d.Filters ?? []) Add(f.Field);
        Add(d.PrimaryDateField);
        // 列結構（s3b4）：欄分組、列條件、改用的數值欄位與展開欄位
        foreach (var r in ReportLayoutRefs.Of(d.Layout)) Add(r);
        // 排序鍵不是量值 Id 時是欄位鍵（與 ReportRunner.AllRefs 同一套判斷）
        foreach (var s in d.Sort ?? [])
            if ((d.Measures ?? []).All(m => m.Id != s.Key)) Add(ReportFieldKeys.TryParse(s.Key));
        return new ReportRefs(modules, fields);
    }
}

public record ReportRefs(IReadOnlySet<string> ModuleKeys, IReadOnlySet<long> FieldIds);
