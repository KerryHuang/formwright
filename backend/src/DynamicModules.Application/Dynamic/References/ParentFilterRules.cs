using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>上層過濾（config.parentFilter）在執行期的解讀：挑選清單、存檔驗證、schema 共用同一個判準。</summary>
public static class ParentFilterRules
{
    /// <summary>
    /// 上層欄位（本模組，scope 為 header 時是表頭模組）與目標模組的比對欄位；任一個已停用、不是指向動態模組的參照欄位或兩邊參照對象不同時回 null，
    /// 呼叫端一律當成沒有可選的候選（fail closed）。
    /// </summary>
    public static (Field Source, Field Matching)? Resolve(FieldConfig config, Module module, Module? header, Module? target)
    {
        if (config.ParentFilter is not { } filter) return null;
        var source = ActiveReference(filter.OnHeader ? header : module, filter.SourceFieldId);
        var matching = ActiveReference(target, filter.TargetFieldId);
        return source is { Config.RefTarget.Kind: ReferenceTarget.ModuleKind } && matching is not null
            && source.Config.RefTarget == matching.Config.RefTarget
            ? (source, matching)
            : null;
    }

    private static Field? ActiveReference(Module? module, long fieldId) =>
        module?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId
            && f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: not null });
}
