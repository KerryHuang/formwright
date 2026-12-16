using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 34（s3c4，s3c 設計 §6.5、§7.3.2）：
// - 事件 set[].from 寫 {"side": "header", "field": "$self"}：值是來源記錄本身的 Id（分錄帶來源發票），只能用在 create 效果（含明細樣板）；
//   目的欄位要是指向來源模組的一般參照，安裝時由 EventValidator 驗。
// - 整合欄位的 derivedFrom 可以經手選追溯讀夥伴模組的欄位（trace 指向夥伴模組、field 寫 <夥伴 id>/<模組>.<欄位>），
//   夥伴要在同一個整合的 with 裡（依出貨開票的發票明細推得出貨明細的來源訂單明細）。
// - 整合欄位的 linePick 也收 K-07 的 multiple、match、defaults（發票一次挑多張出貨單的明細，格式 32 只開放給套件欄位）。
// 33 以下帶了整份拒絕。
public static partial class AppPackageValidator
{
    public const int SelfAndPartnerDeriveFormatVersion = 34;

    private static void Format34Structure(AppPackageData p, List<string> errors)
    {
        var events = p.Events.Where(e => e is not null).Select(e => (Event: e, At: $"events[{e.Code}]"))
            .Concat(p.Integrations.Where(g => g is not null)
                .SelectMany(g => g.Events.Where(e => e is not null).Select(e => (Event: e, At: $"integrations[{g.Code}].events[{e.Code}]"))));
        foreach (var (e, at) in events)
            foreach (var fx in e.Effects.Where(x => x is not null))
            {
                var fat = $"{at}.effects[{fx.Code}]";
                var sets = fx.Set.Select(s => (Set: s, At: $"{fat}.set[{s?.To}]"))
                    .Concat((fx.Lines ?? []).Where(l => l is not null).SelectMany((l, i) => (l.Set ?? []).Select(s => (Set: s, At: $"{fat}.lines[{i}].set[{s?.To}]"))));
                foreach (var (s, sat) in sets.Where(x => x.Set?.From?.Field == EventFrom.SelfSymbol))
                {
                    if (p.FormatVersion < SelfAndPartnerDeriveFormatVersion) { errors.Add($"{sat}: formatVersion {SelfAndPartnerDeriveFormatVersion} 才支援 $self"); continue; }
                    if (fx.Kind != "create") errors.Add($"{sat}: $self 只能用在 create 效果");
                    if (s!.From!.Side != "header") errors.Add($"{sat}: $self 的 side 必須是 header");
                    if (s.From.Via is not null) errors.Add($"{sat}: $self 不能和 via 一起用");
                }
            }
    }
}
