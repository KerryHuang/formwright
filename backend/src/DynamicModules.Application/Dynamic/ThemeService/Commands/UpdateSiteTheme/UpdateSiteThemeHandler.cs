using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ThemeService.Data;
using DynamicModules.Domain.Branding;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.ThemeService.Commands.UpdateSiteTheme;

/// <summary>管理員檢查由 SystemAdminBehavior 負責；檢查順序同 UpdateMyThemeHandler（Demo 站先於允許值）。</summary>
public class UpdateSiteThemeHandler(ISystemSettingRepository settings, IUnitOfWork uow, AuthSettings auth, Common.Audit.AuditContext audit)
    : IRequestHandler<UpdateSiteThemeRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateSiteThemeRequest request, CancellationToken ct)
    {
        if (auth.DemoLoginEnabled) return ServiceResult.Forbidden();

        var mode = ThemeOptions.NormalizeMode(request.Mode);
        var style = ThemeOptions.NormalizeStyle(request.Style);
        var errors = new Dictionary<string, string[]>();
        if (request.Mode is not null && mode is null) errors["mode"] = ["不是允許的模式"];
        if (request.Style is not null && style is null) errors["style"] = ["不是允許的風格"];
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        var siteName = request.SiteName?.Trim();
        switch (MailService.SiteName.Problem(siteName))
        {
            case MessageText.TooLong:
                return ServiceResult.Invalid("siteName", MessageRef.Of(MessageText.TooLong, MailService.SiteName.MaxLength));
            case MessageText.SiteNameControlChars:
                return ServiceResult.Invalid("siteName", MessageRef.Of(MessageText.SiteNameControlChars));
        }

        var color = string.IsNullOrEmpty(request.PrimaryColor) ? null : BrandColor.Normalize(request.PrimaryColor);
        if (color is null && !string.IsNullOrEmpty(request.PrimaryColor)) return ServiceResult.Invalid("primaryColor", BrandService.BrandMessages.ColorInvalid);

        var (before, after) = (new Dictionary<string, string?>(), new Dictionary<string, string?>());
        var oldName = await MailService.SiteName.ReadAsync(settings, ct);
        if (siteName is not null && siteName != (oldName ?? ""))
        {
            if (siteName.Length == 0) await settings.RemoveAsync(MailService.SiteName.Key, ct);
            else await settings.SetAsync(MailService.SiteName.Key, siteName, ct);
            (before["siteName"], after["siteName"]) = (oldName, siteName.Length == 0 ? null : siteName);
        }
        var oldColor = await settings.GetValueAsync(SystemSetting.BrandPrimaryColor, ct);
        if (request.PrimaryColor is not null && color != oldColor)
        {
            if (color is null) await settings.RemoveAsync(SystemSetting.BrandPrimaryColor, ct);
            else await settings.SetAsync(SystemSetting.BrandPrimaryColor, color, ct);
            (before["primaryColor"], after["primaryColor"]) = (oldColor, color);
        }
        // 沒送的不寫：兩位管理員先後改不同項目時，不會把對方剛改的蓋回舊值（#581）；送了但和現在一樣的也不算改
        foreach (var (name, key, value) in new[] { ("mode", SystemSetting.ThemeDefaultMode, mode), ("style", SystemSetting.ThemeDefaultStyle, style) })
        {
            var old = await settings.GetValueAsync(key, ct);
            if (value is null || value == old) continue;
            await settings.SetAsync(key, value, ct);
            (before[name], after[name]) = (old, value);
        }
        if (after.Count > 0) audit.Describe(before, after);
        else audit.Skip(); // 沒有改到任何設定
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await ThemeResolver.ReadDefaultsAsync(settings, ct));
    }
}
