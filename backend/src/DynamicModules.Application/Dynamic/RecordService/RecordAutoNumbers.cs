using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.AutoNumbers;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>驗證與公式都通過後才取號，最後才算標題與索引；交易回滾時號碼一併退回。</summary>
public static class RecordAutoNumbers
{
    public const string ParentScope = "parent";

    /// <summary>
    /// 明細列的列次（pb1 設計 D-08、D-17）：明細模組依表頭編號的自動編號欄位、讀者看得到時取它的值；沒有或看不到時用列 Id。
    /// 用欄位型別與編號範圍判斷，不看欄位代碼。
    /// </summary>
    public static string LineNoOf(Module lineModule, EffectivePermissions perms, long lineId, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values)
    {
        var seqField = lineModule.Blocks.SelectMany(b => b.Fields)
            .FirstOrDefault(f => f.Type == FieldType.AutoNumber && f.Config.Scope == ParentScope && perms.CanSee(f));
        return seqField is not null && values.TryGetValue(seqField.Key, out var v) && v is { } seq
               && seq.ValueKind is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number
            ? (seq.ValueKind == System.Text.Json.JsonValueKind.String ? seq.GetString()! : seq.GetRawText())
            : lineId.ToString();
    }

    /// <summary>同上，讀者看得到什麼由關卡決定。</summary>
    public static string LineNoOf(Module lineModule, VisibleRecord line)
    {
        var seqField = lineModule.Blocks.SelectMany(b => b.Fields)
            .FirstOrDefault(f => f.Type == FieldType.AutoNumber && f.Config.Scope == ParentScope && line.CanSee(f));
        return seqField is not null && line.Get(seqField).TryGet(out var v) && v is { ValueKind: JsonValueKind.String or JsonValueKind.Number } seq
            ? (seq.ValueKind == JsonValueKind.String ? seq.GetString()! : seq.GetRawText())
            : line.Id.ToString();
    }

    /// <param name="parentRecordId">明細列所屬表頭的 Id；Scope = parent 的欄位用它當期別（p + 表頭 Id），每張表頭從 1 起算。</param>
    public static async Task AssignAsync(
        INumberSequenceRepository sequences, Module module, Dictionary<string, JsonElement?> values, DateTime now,
        long? parentRecordId, CancellationToken ct)
    {
        foreach (var field in module.Blocks.SelectMany(b => b.Fields)
                     .Where(f => f.Status == FieldStatus.Active && f.Type == FieldType.AutoNumber))
        {
            // 設計器已驗證過格式；解析不了代表設定損毀，不能默默存出沒有編號的記錄
            if (!AutoNumberFormat.TryParse(field.Config.Format, out var format))
                throw new InvalidOperationException($"自動編號欄位 {field.Id} 的格式損毀：{field.Config.Format}");
            var period = field.Config.Scope == ParentScope
                ? $"p{parentRecordId ?? throw new InvalidOperationException($"自動編號欄位 {field.Id} 在表頭內編號，需要表頭 Id")}"
                : format.PeriodKey(now);
            var number = await sequences.NextAsync(module.Id, field.Id, period, ct);
            values[field.Key] = JsonSerializer.SerializeToElement(format.Render(now, number));
        }
    }
}
