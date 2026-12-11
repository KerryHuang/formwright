namespace DynamicModules.Application.Dynamic.AppService;

// 格式 29（v1，階段 5 設計 §6.6）：檢視的 display 與 board（記錄看板）；28 以下帶了整份拒絕（AppJson.Format29KeysInOlderFormat，依原始鍵判斷、值是 null 也算）。
// 形狀與引用由 TemplateValidator 檢查。
public static partial class AppPackageValidator
{
    public const int BoardViewFormatVersion = 29;
}
