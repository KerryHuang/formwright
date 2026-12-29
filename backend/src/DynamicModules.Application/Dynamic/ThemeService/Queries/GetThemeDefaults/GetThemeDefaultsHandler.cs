using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ThemeService.Queries.GetThemeDefaults;

/// <summary>
/// 匿名可讀（登入頁）；公司名稱平常只回給已登入的人（au1a 審查次要：未登入的人看不到公司名稱），
/// 管理員放了淺色 Logo 之後登入頁要一起顯示（階段 5 設計 §11.2），才回給未登入的人。
/// </summary>
public class GetThemeDefaultsHandler(ISystemSettingRepository settings, ICurrentUser current) : IRequestHandler<GetThemeDefaultsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetThemeDefaultsRequest request, CancellationToken ct)
    {
        var defaults = await ThemeResolver.ReadDefaultsAsync(settings, ct);
        return ServiceResult.Success(string.IsNullOrEmpty(current.UserId) && defaults.Brand is not { HasLogoLight: true } ? defaults with { SiteName = null } : defaults);
    }
}
