namespace DynamicModules.Application.Dynamic.AppService;

// 格式 31（hr1b，HRM 設計 §8）：模組的 subject、權限 scope 的 department／departmentTree、檢視的 mineOnly、條件運算子 isMe／userActive；
// 30 以下帶了整份拒絕（AppJson.Format31KeysInOlderFormat，依原始 JSON 判斷、值是 null 也算）。欄位引用由 TemplateValidator 檢查。
public static partial class AppPackageValidator
{
    public const int SubjectFormatVersion = 31;
}
