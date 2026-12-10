namespace DynamicModules.Application.Common.Security;

/// <summary>
/// 啟用中的系統管理員或「組織管理」（SYS00002）持有者能送的請求（HRM 設計 §7.3）：部門增改刪、調動使用者部門、工作日曆與班別維護。
/// 由 <see cref="Behaviors.SystemAdminBehavior{TReq,TRes}"/> 把關；讀不到權限輸入當成沒有（fail closed）。
/// </summary>
public interface IOrganizationAdminRequest { }
