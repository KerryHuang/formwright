using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Uploads;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.ThemeService;
using DynamicModules.Domain.Branding;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.BrandService;

/// <summary>公開讀取一張 Logo（登入頁要用，不需登入）：只認 light、dark，其餘與沒設都回 404。</summary>
public sealed record GetBrandLogoRequest(string? Variant) : IRequest<ServiceResult>;

public sealed record BrandLogoFile(byte[] Content, string ContentType, string Tag);

/// <summary>上傳並換掉一張 Logo。<paramref name="Content"/> 由呼叫端關閉。檔名與 Content-Type 不採信，所以不帶進來。</summary>
public sealed record UploadBrandLogoRequest(string? Variant, Stream Content)
    : IRequest<ServiceResult>, ITransactionalRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("theme.update", AuditTargets.Theme, null);
}

public sealed record RemoveBrandLogoRequest(string? Variant)
    : IRequest<ServiceResult>, ITransactionalRequest, ISystemAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("theme.update", AuditTargets.Theme, null);
}

public static class BrandMessages
{
    public static MessageRef LogoType => MessageRef.Of(MessageText.BrandLogoType);
    public static MessageRef LogoTooLarge => MessageRef.Of(MessageText.BrandLogoTooLarge, $"{LogoImage.MaxBytes / 1024} KB", LogoImage.MaxEdge);
    public static MessageRef ColorInvalid => MessageRef.Of(MessageText.BrandColorInvalid);
}

/// <summary>驗檔、寫進附件儲存並把 id 記進設定；上傳端點與 Demo 產生器共用。由呼叫端存檔。</summary>
public sealed class BrandLogoWriter(
    ISystemSettingRepository settings, IAttachmentStore store, IPolicyReader policies, AttachmentUploadTracker tracker)
{
    /// <summary>不合格時回錯誤，成功回新檔的附件 id。被換掉的舊檔不刪：交給清孤兒附件，交易回滾時舊 Logo 還在。</summary>
    public async Task<(ServiceResult? Rejected, string? FileId)> WriteAsync(string variant, Stream content, CancellationToken ct)
    {
        var key = BrandSettings.LogoKey(variant) ?? throw new ArgumentException($"未知的 Logo 種類：{variant}", nameof(variant));
        // 多讀一個位元組就知道有沒有超過，不必收完
        var buffer = new byte[LogoImage.MaxBytes + 1];
        var length = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > LogoImage.MaxBytes) return (ServiceResult.Invalid("file", BrandMessages.LogoTooLarge), null);
        var bytes = buffer.AsMemory(0, length);
        if (LogoImage.Inspect(bytes.Span) is not { } image) return (ServiceResult.Invalid("file", BrandMessages.LogoType), null);
        if (image.LongEdge > LogoImage.MaxEdge) return (ServiceResult.Invalid("file", BrandMessages.LogoTooLarge), null);
        if (!await AllowedAsync(image.Format, ct)) return (ServiceResult.Invalid("file", AttachmentRules.ExtensionRejected), null);

        var id = Guid.NewGuid().ToString("N");
        // 先登記再寫：寫到一半失敗也會被收掉
        tracker.Track(id);
        await using var source = new MemoryStream(buffer, 0, length, writable: false);
        if (await store.SaveAsync(id, source, LogoImage.MaxBytes, ct) is null) return (ServiceResult.Invalid("file", BrandMessages.LogoTooLarge), null);

        await settings.SetAsync(key, id, ct);
        return (null, id);
    }

    private async Task<bool> AllowedAsync(LogoFormat format, CancellationToken ct)
    {
        foreach (var ext in LogoImage.ExtensionsOf(format))
            if (await AttachmentRules.IsAllowedAsync(policies, ext, ct)) return true;
        return false;
    }
}

internal static class BrandAudit
{
    /// <summary>稽核記檔案的短碼，看得出換了哪一張，不寫附件 id。</summary>
    public static void Logo(AuditContext audit, string variant, string? before, string? after)
    {
        var name = variant == BrandSettings.Light ? "logoLight" : "logoDark";
        audit.Describe(
            new Dictionary<string, string?> { [name] = before is null ? null : BrandSettings.Fingerprint(before) },
            new Dictionary<string, string?> { [name] = after is null ? null : BrandSettings.Fingerprint(after) });
    }
}

public sealed class GetBrandLogoHandler(ISystemSettingRepository settings, IAttachmentStore store) : IRequestHandler<GetBrandLogoRequest, ServiceResult>
{
    private static readonly MessageRef Missing = MessageRef.Of(MessageText.AttachmentNotFound);

    public async Task<ServiceResult> Handle(GetBrandLogoRequest request, CancellationToken ct)
    {
        if (BrandSettings.LogoKey(request.Variant) is not { } key || await settings.GetValueAsync(key, ct) is not { } id) return ServiceResult.NotFound(Missing);
        await using var stream = store.OpenRead(id);
        if (stream is null) return ServiceResult.NotFound(Missing);
        var buffer = new byte[LogoImage.MaxBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        // 未登入就能讀，所以讀的時候再判一次：設定或檔案被換成別的內容時不回，也不會變成任意附件的下載點
        if (length > LogoImage.MaxBytes || LogoImage.Inspect(buffer.AsSpan(0, length)) is not { } image) return ServiceResult.NotFound(Missing);
        return ServiceResult.Success(new BrandLogoFile(buffer[..length], LogoImage.ContentTypeOf(image.Format), BrandSettings.Fingerprint(id)));
    }
}

/// <summary>管理員檢查由 SystemAdminBehavior 負責；Demo 站先擋（同全站外觀預設），再看環境有沒有開放上傳。</summary>
public sealed class UploadBrandLogoHandler(
    BrandLogoWriter writer, ISystemSettingRepository settings, IUnitOfWork uow, AuthSettings auth, AttachmentSettings attachments, AuditContext audit)
    : IRequestHandler<UploadBrandLogoRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UploadBrandLogoRequest request, CancellationToken ct)
    {
        if (auth.DemoLoginEnabled) return ServiceResult.Forbidden();
        if (!(attachments.UploadEnabled || ServerUploadScope.Active)) return AttachmentUploadGate.UploadDisabled(attachments);
        if (BrandSettings.LogoKey(request.Variant) is not { } key) return ServiceResult.Invalid("variant", MessageRef.Of(MessageText.BrandLogoVariantInvalid));
        var old = await settings.GetValueAsync(key, ct);
        var (rejected, fileId) = await writer.WriteAsync(request.Variant!, request.Content, ct);
        if (rejected is not null) return rejected;
        BrandAudit.Logo(audit, request.Variant!, old, fileId);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(await ThemeResolver.ReadDefaultsAsync(settings, ct));
    }
}

public sealed class RemoveBrandLogoHandler(ISystemSettingRepository settings, IUnitOfWork uow, AuthSettings auth, AuditContext audit)
    : IRequestHandler<RemoveBrandLogoRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RemoveBrandLogoRequest request, CancellationToken ct)
    {
        if (auth.DemoLoginEnabled) return ServiceResult.Forbidden();
        if (BrandSettings.LogoKey(request.Variant) is not { } key) return ServiceResult.Invalid("variant", MessageRef.Of(MessageText.BrandLogoVariantInvalid));
        if (await settings.GetValueAsync(key, ct) is { } old)
        {
            BrandAudit.Logo(audit, request.Variant!, old, null);
            await settings.RemoveAsync(key, ct);
            await uow.CommitAsync(ct);
        }
        else audit.Skip();
        return ServiceResult.Success(await ThemeResolver.ReadDefaultsAsync(settings, ct));
    }
}
