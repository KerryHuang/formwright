using System.Text.Json;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 24（#277）：查表可以只寫 activeField（只做啟用過濾）。23 以下照舊要求查表模組、條件與取值或候選（LookupShape）。
public static partial class AppPackageValidator
{
    public const int ActiveOnlyLookupFormatVersion = 24;

    /// <summary>整個物件只有字串的 activeField；多帶任何鍵（值是 null、false 也算）就照一般查表要求。</summary>
    private static bool IsActiveOnlyLookup(JsonElement lookup) =>
        lookup.ValueKind == JsonValueKind.Object && lookup.EnumerateObject().Count() == 1 && ConfigString(lookup, "activeField") is not null;
}
