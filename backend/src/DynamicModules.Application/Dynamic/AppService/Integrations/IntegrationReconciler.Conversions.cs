using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 整合轉換：安裝段、歸屬判斷與一致性比對。
public partial class IntegrationReconciler
{
    // ---- 轉換（pb1 D-14）：來源是夥伴、目標是擁有者，符號照套件轉換的同一套解析 ----
    private async Task<string?> EnsureConversionsAsync(
        AppIntegrationDecl decl, IntegrationItems old, IntegrationWorld world, IntegrationItems created, bool allowCreate, CancellationToken ct)
    {
        foreach (var c in decl.Conversions ?? [])
        {
            // fulfills（s2e §4.5 D-F2）：夥伴欄位不存在或沒宣告 traceTotal → Blocked
            if (c.Lines?.Fulfills is { } fulfills
                && !(world.IdMap().FieldIds.TryGetValue(fulfills, out var fulfillsId) && world.Fields.TryGetValue(fulfillsId, out var fulfillsField)
                     && fulfillsField.Config.TraceTotal is not null))
                return Why(MessageText.IntegrationFulfillsInvalid, fulfills);
            var input = AppFlowInstaller.ConversionInputOf(c, world.IdMap(), out var missing);
            if (input is null) return $"unbound: 轉換 {c.Code} 用到解析不到的 {string.Join("、", missing)}";
            var existing = await conversions.GetByKeyAsync(c.Code, ct);
            if (existing is null)
            {
                if (old.Conversions.Contains(c.Code) && !allowCreate) return Why(MessageText.IntegrationConversionMissingRetry, c.Code);
                var made = await sender.Send(new CreateConversionRequest(input), ct);
                if (!made.IsSuccess) return $"轉換 {c.Code}：{Describe(made)}";
                created.ConversionIds[c.Code] = ((ConversionResponse)made.Data!).Id;
            }
            else
            {
                // 登記過別的 id：整合的轉換被刪後，同代號的是客戶重建的，不認領（#179；舊登記沒有 id 照代號認）
                if (!old.Conversions.Contains(c.Code) || NotOwned(old, c.Code, existing)) return Why(MessageText.IntegrationConversionCodeTaken, c.Code);
                if (await ConversionConflictsAsync(existing, input, ct)) return Why(MessageText.IntegrationConversionChanged, c.Code);
                // 只還原整合自己停用的（suspendedActive）與管理員 retry；客戶自己停用的維持停用、不判 Blocked：
                // 轉換停用只少一個按鈕，不會讓兩邊資料對不上（和事件不同）
                if (!existing.Active && input.Active && (allowCreate || old.SuspendedActive?.Conversions.Contains(c.Code) == true))
                {
                    // 名稱保留現值：客戶改過的名稱不算定義衝突，恢復時不蓋回宣告值（同升級段保留開關，審查 T6 建議 6）；
                    // 允許超轉比例同樣是客戶的（超轉容許設計 D-08）
                    var enabled = await sender.Send(
                        new UpdateConversionRequest(c.Code, KeepsTolerance(ClearsSet(input), existing) with { Name = existing.NameI18n }), ct);
                    if (!enabled.IsSuccess) return $"轉換 {c.Code}：{Describe(enabled)}";
                }
                created.ConversionIds[c.Code] = existing.Id;
            }
            created.Conversions.Add(c.Code);
        }
        return null;
    }

    /// <summary>登記裡記了這個代號的轉換 id，而目前同代號的是另一個實體（#179）。</summary>
    internal static bool NotOwned(IntegrationItems items, string code, Conversion existing) =>
        items.ConversionIds.TryGetValue(code, out var known) && known != existing.Id;

    /// <summary>整合要啟停的轉換：同代號但不屬於整合（<see cref="NotOwned"/>）回 null，開關不動（#194）。</summary>
    private async Task<Conversion?> OwnedConversionAsync(IntegrationItems items, string code, CancellationToken ct) =>
        await conversions.GetByKeyAsync(code, ct) is { } c && !NotOwned(items, code, c) ? c : null;

    /// <summary>
    /// 登記的轉換代碼裡排除「存在但不屬於整合」的（不在的照列）：retry 的暫停紀錄與升級預覽的停用清單用（#194）。
    /// </summary>
    public async Task<List<string>> NotForeignConversionsAsync(IntegrationItems items, CancellationToken ct)
    {
        var codes = new List<string>();
        foreach (var code in items.Conversions)
            if (await conversions.GetByKeyAsync(code, ct) is not { } c || !NotOwned(items, code, c)) codes.Add(code);
        return codes;
    }

    private static bool DeclaredActive(AppIntegrationDecl decl, string conversionKey) =>
        (decl.Conversions ?? []).FirstOrDefault(x => x.Code == conversionKey)?.Active ?? false;

    /// <summary>轉換的定義、來源與目標模組和宣告不同（名稱、開關、允許超轉比例、數量上限時機不算：兩者都是設計器可改的客戶政策，超轉容許設計 D-08、s4p3 K-09）。</summary>
    private async Task<bool> ConversionConflictsAsync(Conversion existing, ConversionInput input, CancellationToken ct) =>
        Serialize(NoEmptySet(existing.Definition).WithTolerance(null).WithLimit(null)) != Serialize(NoEmptySet(input.Definition).WithTolerance(null).WithLimit(null))
        || (await modules.GetByKeyAsync(input.SourceModuleKey, includeChildren: false, ct))?.Id != existing.SourceModuleId
        || (await modules.GetByKeyAsync(input.TargetModuleKey, includeChildren: false, ct))?.Id != existing.TargetModuleId;

    /// <summary>固定值（header.set）空陣列與沒有視為相同：宣告沒寫 set 解析成 null，清掉後存的是空陣列（審查 T6 必修 5）。</summary>
    private static ConversionDefinition NoEmptySet(ConversionDefinition d) =>
        d with { Header = d.Header with { Set = d.Header.Set is { Count: 0 } ? null : d.Header.Set, Same = d.Header.Same is { Count: 0 } ? null : d.Header.Same } };

    /// <summary>照宣告更新整合轉換時保留資料庫現有的允許超轉比例與數量上限時機（超轉容許設計 D-08、TD-02；s4p3 K-09）。</summary>
    private static ConversionInput KeepsTolerance(ConversionInput input, Conversion existing) =>
        input with { Definition = input.Definition.WithTolerance(existing.Definition.Lines?.TolerancePercent).WithLimit(existing.Definition.Lines?.Limit) };

    /// <summary>
    /// 照宣告更新整合轉換：宣告沒有 set 時明確送空陣列。更新 handler 收到 null 會保留舊的固定值（設計器不編輯它），
    /// 新版拿掉 set 卻留著舊值，下一次調和就判定義不同、整合卡在 Blocked（審查 T6 必修 5）。
    /// </summary>
    private static ConversionInput ClearsSet(ConversionInput input) =>
        input with { Definition = input.Definition with { Header = input.Definition.Header with
        {
            Set = input.Definition.Header.Set ?? [], Same = input.Definition.Header.Same ?? []   // header.same 同理（s2g2 C-18）
        } } };
}
