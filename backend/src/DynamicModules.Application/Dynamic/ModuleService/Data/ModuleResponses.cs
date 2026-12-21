using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ModuleService.Data;

/// <summary>AppName 是模組所屬積木包的名稱，只有清單帶；自己設計的模組是 null。</summary>
public record ModuleResponse(
    long Id, string Key, string ProgramCode, I18nText Name, string? Icon, I18nText? Section,
    long? TitleFieldId, string Status, int Version, ModuleKind Kind, string? HostEntityKey, string? DetailOf = null,
    string? TitleTemplate = null, bool TasksEnabled = true, I18nText? AppName = null,
    long? SubjectPersonFieldId = null, long? SubjectDepartmentFieldId = null);

public record ModuleDetailResponse(
    long Id, string Key, string ProgramCode, I18nText Name, string? Icon, I18nText? Section,
    long? TitleFieldId, string Status, int Version, List<BlockResponse> Blocks,
    ModuleKind Kind, string? HostEntityKey, string? DetailOf = null, string? TitleTemplate = null, bool TasksEnabled = true,
    long? SubjectPersonFieldId = null, long? SubjectDepartmentFieldId = null)
{
    /// <summary>複製記錄設定（s4p2 K-04）：積木包宣告，設計器唯讀顯示；沒開時省略。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModuleCopy? Copy { get; init; }
}

public record BlockResponse(long Id, I18nText Label, int Sequence, bool Collapsed, int Columns, List<FieldResponse> Fields);

public record FieldResponse(
    long Id, string Key, FieldType Type, I18nText Label, FieldConfig Config, long BlockId,
    int Sequence, string Status, List<OptionResponse> Options, int? PreservedRecordCount = null, bool ExcludeFromAi = false);

/// <summary>Value 是寫進記錄 JSON 的字串 opt_&lt;id&gt;。</summary>
public record OptionResponse(long Id, string Value, I18nText Label, string? Color, int Sequence, bool Active);

public static class ModuleMapper
{
    /// <param name="detailOf">模組沒載入欄位時（清單）由呼叫端提供表頭模組鍵；null 則從已載入的欄位推得。</param>
    public static ModuleResponse ToResponse(this Module m, string? detailOf = null) =>
        new(m.Id, m.Key, m.ProgramCode, m.NameI18n, m.Icon, m.SectionText(), m.TitleFieldId, m.Status.ToString(), m.Version, m.Kind, m.HostEntityKey,
            detailOf ?? ModuleRelations.ParentKeyOf(m), m.TitleTemplate, m.TasksEnabled,
            SubjectPersonFieldId: m.SubjectPersonFieldId, SubjectDepartmentFieldId: m.SubjectDepartmentFieldId);

    public static ModuleDetailResponse ToDetail(this Module m) =>
        new(m.Id, m.Key, m.ProgramCode, m.NameI18n, m.Icon, m.SectionText(), m.TitleFieldId, m.Status.ToString(), m.Version,
            m.Blocks.OrderBy(b => b.Sequence).ThenBy(b => b.Id).Select(ToResponse).ToList(), m.Kind, m.HostEntityKey,
            ModuleRelations.ParentKeyOf(m), m.TitleTemplate, m.TasksEnabled, m.SubjectPersonFieldId, m.SubjectDepartmentFieldId) { Copy = m.Copy };

    public static BlockResponse ToResponse(this Block b) =>
        new(b.Id, b.LabelI18n, b.Sequence, b.Collapsed, b.Columns,
            b.Fields.OrderBy(f => f.Sequence).ThenBy(f => f.Id).Select(ToResponse).ToList());

    public static FieldResponse ToResponse(this Field f) =>
        new(f.Id, f.Key, f.Type, f.LabelI18n, f.Config, f.BlockId, f.Sequence, f.Status.ToString(),
            f.Options.OrderBy(o => o.Sequence).ThenBy(o => o.Id).Select(ToResponse).ToList(), ExcludeFromAi: f.ExcludeFromAi);

    public static OptionResponse ToResponse(this FieldOption o) =>
        new(o.Id, $"opt_{o.Id}", o.LabelI18n, o.Color, o.Sequence, o.Active);
}
