using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 39（fl1，fl1 設計 §7）：欄位 config.editableAfterBooking（入帳後仍可補，F-01）。38 以下帶了整份拒絕（AppJson.Format39KeysInOlderFormat）。
// 這裡只驗形狀（布林、欄位型別、只收表頭、不是狀態欄位）；被公式、事件、彙總、帶值引用的資格守衛在開啟與升版存檔後由 AnnotationEligibility 判斷（同設計器）。
public static partial class AppPackageValidator
{
    public const int AnnotationFormatVersion = 39;

    /// <summary>格式 39 起一般積木包可以把自己的欄位標 active: false 退役（會計 1.5.0 停用折讓的 certPending 公式，因為它讀了改成入帳後可補的欄位）。</summary>
    public const int RetiredFieldFormatVersion = 39;

    /// <summary>config.editableAfterBooking：布林；true 不能用在公式、彙總、自動編號、附件欄位。</summary>
    private static void EditableAfterBookingShape(string at, TemplateField f, JsonElement value, List<string> errors)
    {
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { errors.Add($"{at}: config.editableAfterBooking 要寫 true 或 false"); return; }
        if (value.ValueKind == JsonValueKind.True && f.Type is FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment)
            errors.Add($"{at}: config.editableAfterBooking 不能用在公式、彙總、自動編號、附件欄位");
    }

    /// <summary>標了 editableAfterBooking 的欄位：所在模組不能是明細模組（有 relation: detail 的欄位），也不能是狀態流程的狀態欄位。</summary>
    private static void Format39Structure(AppPackageData p, List<string> errors)
    {
        foreach (var m in p.Modules.Where(m => m is not null))
        {
            var fields = m.Blocks.Where(b => b is not null).SelectMany(b => b.Fields.Where(f => f is not null)).ToList();
            var flagged = fields.Where(f => f.Config.ValueKind == JsonValueKind.Object
                && f.Config.TryGetProperty("editableAfterBooking", out var v) && v.ValueKind == JsonValueKind.True).ToList();
            if (flagged.Count == 0) continue;
            var detail = fields.Any(f => RelationOf(f.Config) == ReferenceRelation.Detail);
            var status = p.Workflows.FirstOrDefault(w => w?.Module == m.Code)?.StatusField;
            foreach (var f in flagged)
            {
                if (detail) errors.Add($"{m.Code}.{f.Code}: 只有表頭模組的欄位能設 config.editableAfterBooking");
                else if (f.Code == status) errors.Add($"{m.Code}.{f.Code}: 狀態欄位不能設 config.editableAfterBooking");
            }
        }
    }
}
