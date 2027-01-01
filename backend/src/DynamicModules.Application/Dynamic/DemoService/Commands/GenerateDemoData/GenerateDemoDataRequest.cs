using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;

/// <summary>
/// 產生 Demo 資料（整批一個交易，任何一步失敗全部回滾）。不是 IDesignerRequest：設計器權限由觸發端把關；
/// 它以管理員身分開套件、寫欄位權限與示範帳號的群組成員，等於批次授權，所以自己宣告權限設定＋系統管理員（權限軸設計 M4、T13）：
/// 背景工作帶不到前台的寫入許可，要自己的 behavior 開。內層指令以 ActingScope 切換身分送出。Progress 每完成一個步驟回報一次（完成數、總數）；步驟含建示範人員與結構，總數從第一次回報就固定。
/// InitializingSite：部署時的初始化指令（<c>--generate-demo-data</c>）才給 true，會連公司識別（名稱、Logo、主色）一起寫；
/// 只由伺服器內部設定，不從請求帶入。
/// RequestedBy：手動發起的人（#616），handler 在交易內再查一次他的資格；null 是沒有發起人（啟動時自動產生、初始化指令）。同樣不從請求帶入。
/// </summary>
public record GenerateDemoDataRequest(DateOnly Today, IProgress<(int Done, int Total)>? Progress = null, bool InitializingSite = false,
    string? RequestedBy = null)
    : IRequest<ServiceResult>, ITransactionalRequest, ISystemAdminRequest, IPermissionAdminRequest;

/// <summary>Steps：整次產生的步驟總數，同進度回報的總數。</summary>
public record DemoGenerateResult(int Steps);

/// <summary>409 的附加資料：每一項衝突一則訊息。</summary>
public record DemoConflicts(List<string> Items);
