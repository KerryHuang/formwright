using DynamicModules.Application.Common;
using DynamicModules.Domain.Text;

namespace DynamicModules.Application.Dynamic.OrganizationService;

public static class OrganizationMessages
{
    public static MessageRef CodeInvalid => MessageRef.Of(MessageText.OrganizationCodeInvalid, CodeFormats.ItemCodeMax);
    public const string CodeExists = "部門代號已存在";
    public const string Cycle = "上級部門不能是自己或自己的下級部門";
    public static string TooDeep(int max) => $"部門最多 {max} 層";
    public static string HasDependents(int children, int members) => $"部門還有 {children} 個子部門、{members} 位成員，請先搬移";
    public const string InactiveDepartment = "停用的部門不能指派使用者";
    public const string ManagerInvalid = "主管必須是啟用中的使用者";
    public const string NotFound = "找不到部門";
    public const string UserNotFound = "使用者不存在";
}
