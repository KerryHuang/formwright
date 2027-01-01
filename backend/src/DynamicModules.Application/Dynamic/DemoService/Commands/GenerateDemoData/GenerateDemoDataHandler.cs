using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Uploads;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;

/// <summary>衝突檢查（交易已由 TransactionBehavior 開始）→ 規劃各情境的步驟 → 建示範人員 → 建結構 → 依模擬時間排序執行。</summary>
public class GenerateDemoDataHandler(DemoPreflight preflight, IDemoPeople people, DemoStructure structure,
    ISystemSettingRepository settings, IUnitOfWork uow, AuthSettings auth, BrandService.BrandLogoWriter logos, IServiceProvider services, IDynamicAccessGuard guard)
    : IRequestHandler<GenerateDemoDataRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GenerateDemoDataRequest request, CancellationToken ct)
    {
        // 這裡以管理員身分跑，behavior 重查的是管理員；發起人的資格可能在排隊等寫入鎖時被撤銷，已在交易內、還沒寫任何東西就再查一次（#616）
        if (request.RequestedBy is { } requester && !await StillAllowedAsync(requester, ct))
            return ServiceResult.Forbidden(MessageRef.Of(MessageText.DemoRequesterRevoked));

        var conflicts = await preflight.ConflictsAsync(ct);
        if (conflicts.Count > 0)
            return ServiceResult.ConflictWith("已有相同的資料，未產生 Demo 資料", new DemoConflicts([.. conflicts]));

        // 情境規劃是純函式、只看開哪些應用程式，所以先規劃：進度的總步數從第一次回報就固定
        var steps = DemoTimeline.Plan(request.Today, DemoCatalog.ScenariosFor(DemoCatalog.AppIds));
        // 示範人員＋建結構＋劇本＋客戶修改＋個人設定示範
        var progress = new StepProgress(request.Progress, 1 + DemoStructure.StepCount + steps.Count + 2);

        await people.AddAsync(ct);
        // 公司識別（階段 5 設計 §11.5）是全站設定、只有系統管理員能改：一般安裝站由設計者產生 Demo 資料時完全不碰（沒設過的也不寫），
        // 只有 Demo 站與部署時的初始化指令才寫
        if ((auth.DemoLoginEnabled || request.InitializingSite) && await DemoBrand.SetIdentityAsync(logos, settings, uow, ct) is { } notSet) return notSet;
        progress.Step();

        var (context, failed) = await structure.BuildAsync(request.Today, ct, progress.Step);
        if (failed is not null) return failed;

        // 時間軸裡有上傳設計圖與留言附件：Demo 站的環境停用上傳，伺服器自己寫入時略過那個開關（其餘檢查照常）
        using (ServerUploadScope.Begin())
            failed = await DemoTimeline.RunAsync(context!, steps, progress, ct);
        if (failed is not null) return failed;
        // 客戶修改客戶開發（升級預覽的示範，套件更新設計 §11.1）排在情境之後
        if (context!.Crm is { } crm && await structure.CustomizeCrmAsync(crm.Ids, ct) is { } customized) return customized;
        progress.Step();
        // 個人設定與客戶層調整的示範（個人權限、檢視、儀表板、任務規則、下拉連動、停用選項）
        failed = await DemoShowcase.ApplyAsync(context!, ct);
        if (failed is not null) return failed;
        progress.Step();
        // 工作日曆（HRM hr0）：夜班、停用班別、今年與明年的放假與補班；沒有應用程式也做（平台功能）
        failed = await DemoWorkCalendar.ApplyAsync(context!, ct);
        if (failed is not null) return failed;
        // 帶公司抬頭的報價單範本（階段 5 設計 §11.5）；沒設公司識別的站印出來抬頭是空的
        failed = await DemoBrand.AddQuoteTemplateAsync(context!, ct);
        if (failed is not null) return failed;
        // 已刪除的記錄（階段 5 設計 §8.7）：可以還原與還原被擋的各一種
        failed = await DemoDeletedRecords.ApplyAsync(context!, ct);
        if (failed is not null) return failed;
        // 庫存月結的初始鎖定（s3b2）：所有庫存單據都產生完之後才鎖，鎖定的月份以前不能再寫入
        failed = await DemoPeriodLocks.ApplyAsync(context!, ct);
        if (failed is not null) return failed;
        // 維運中心的示範（O3 §13.4）只在 Demo 站：客戶安裝產生 Demo 資料時不寫同意標記
        if (auth.DemoLoginEnabled) await services.GetRequiredService<DemoOpsCenter>().ApplyAsync(ct);
        // AI 服務連接器的展示列（mcp4b），同樣只在 Demo 站
        if (auth.DemoLoginEnabled) await services.GetRequiredService<DemoMcpConnectors>().ApplyAsync(ct);
        // 資料日期停在這天；Demo 登入開啟時報表以它為基準日
        await settings.SetAsync(SystemSetting.DemoGeneratedOn, request.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ct);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(new DemoGenerateResult(progress.Total));
    }

    /// <summary>和按下時相同的條件（<see cref="StartDemoData.StartDemoDataRequest"/>）：設計器的新增與修改，加上權限設定。</summary>
    private async Task<bool> StillAllowedAsync(string requester, CancellationToken ct)
    {
        using var _ = ActingScope.Begin(requester);
        var designer = await guard.DesignerActionsAsync(ct);
        return designer.Contains(PermissionAction.Add) && designer.Contains(PermissionAction.Edit) && await guard.IsPermissionAdminAsync(ct);
    }

    /// <summary>整次產生共用的進度：每完成一步加一。時間軸回報的是它自己的序號，這裡只當作「又完成一步」。</summary>
    private sealed class StepProgress(IProgress<(int Done, int Total)>? target, int total) : IProgress<(int, int)>
    {
        private int _done;

        public int Total => total;

        public void Step() => target?.Report((++_done, total));

        void IProgress<(int, int)>.Report((int, int) timelineStep) => Step();
    }
}
