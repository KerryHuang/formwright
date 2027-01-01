using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.BrandService;
using DynamicModules.Application.Dynamic.PrintService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 公司識別的 Demo 資料（階段 5 設計 §11.5）：程式畫的「示」方塊字 Logo（淺、深各一張，虛構）、公司名稱與主色，以及報價單另一份帶 Logo 與公司名稱的
/// 列印範本（內建那份留給積木包更新的示範，不改它）。前三項是全站設定，只在 Demo 站與部署時的初始化指令寫，由呼叫端判斷；已經設過的不覆寫。
/// 任何一步失敗就回 Failed，由外層回滾。
/// </summary>
public static class DemoBrand
{
    private const string Admin = "admin";

    public const string PrimaryColor = "#0E7C66";
    /// <summary>Demo 站的公司名稱（虛構，帳號安全設計 §13.1）。</summary>
    public const string CompanyName = "示範科技";
    public const string QuoteTemplate = "quote-letterhead";
    private const string BuiltinQuoteTemplate = "quote-sheet";
    private const string QuoteHeader = "<table width=\"100%\"><tr><td>{{_logo}}</td><td align=\"right\"><strong>{{_siteName}}</strong></td></tr></table>";

    private const int Size = 128;

    /// <summary>「示」的筆畫（x、y、寬、高）；左右兩點用階梯狀的方塊。</summary>
    private static readonly (int X, int Y, int W, int H)[] Strokes =
    [
        (40, 26, 48, 10), (24, 50, 80, 10), (59, 50, 10, 52), (47, 92, 12, 10),
        (38, 70, 10, 10), (32, 78, 10, 10), (26, 86, 10, 10), (80, 70, 10, 10), (86, 78, 10, 10), (92, 86, 10, 10),
    ];

    /// <summary>128×128 PNG；深色背景那張把底色調亮、筆畫改深色。結果固定。</summary>
    public static byte[] Logo(bool dark)
    {
        (byte R, byte G, byte B) ground = dark ? ((byte)0x5C, (byte)0xD6, (byte)0xBB) : ((byte)0x0E, (byte)0x7C, (byte)0x66);
        (byte R, byte G, byte B) ink = dark ? ((byte)0x0B, (byte)0x2B, (byte)0x25) : ((byte)0xFF, (byte)0xFF, (byte)0xFF);
        var px = new byte[Size * Size * 3];
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var c = Strokes.Any(s => x >= s.X && x < s.X + s.W && y >= s.Y && y < s.Y + s.H) ? ink : ground;
                (px[(y * Size + x) * 3], px[(y * Size + x) * 3 + 1], px[(y * Size + x) * 3 + 2]) = (c.R, c.G, c.B);
            }
        return DemoDrawings.Encode(px, Size, Size);
    }

    /// <summary>公司名稱、Logo 與主色，還沒設的才寫；兩張 Logo 算一組，任一張設過就都不寫，免得兩種主題顯示不同公司的圖（#581）。</summary>
    public static async Task<ServiceResult?> SetIdentityAsync(BrandLogoWriter logos, ISystemSettingRepository settings, IUnitOfWork uow, CancellationToken ct)
    {
        // 直接用寫入器與設定，不走上傳指令：Demo 站的那支指令是唯讀的；檔案檢查和真的上傳是同一套
        string[] variants = (await BrandSettings.LogoFileIdsAsync(settings, ct)).Count > 0 ? [] : [BrandSettings.Light, BrandSettings.Dark];
        foreach (var variant in variants)
        {
            await using var png = new MemoryStream(Logo(variant == BrandSettings.Dark));
            if ((await logos.WriteAsync(variant, png, ct)).Rejected is { } rejected) return Failed(rejected);
        }
        foreach (var (key, value) in new[] { (SystemSetting.BrandPrimaryColor, PrimaryColor), (MailService.SiteName.Key, CompanyName) })
            if (await settings.GetValueAsync(key, ct) is null) await settings.SetAsync(key, value, ct);
        // 先存檔：SequentialWriter 每送一個指令前都會放掉追蹤中的實體，沒存的設定會不見
        await uow.CommitAsync(ct);
        return null;
    }

    public static async Task<ServiceResult?> AddQuoteTemplateAsync(DemoContext demo, CancellationToken ct)
    {
        if (demo.Sales is not { } sales) return null;
        using var _ = ActingScope.Begin(Admin, demo.Today.ToDateTime(new TimeOnly(9, 0)));
        var module = sales.Ids.ModuleKeys["quote"];
        var read = await demo.Sender.Send(new GetPrintTemplateDefinitionsRequest(module), ct);
        if (!read.IsSuccess) return Failed(read);
        var templates = ((IEnumerable<PrintTemplateResponse>)read.Data!).ToDictionary(t => t.Key);
        if (templates.ContainsKey(QuoteTemplate) || !templates.TryGetValue(BuiltinQuoteTemplate, out var sheet)) return null;
        var name = DemoText.Of("報價單（公司抬頭）", "Quote (with letterhead)", "ใบเสนอราคา (มีหัวจดหมายบริษัท)", "Báo giá (có tiêu đề công ty)");
        var created = await demo.Sender.Send(
            new CreatePrintTemplateRequest(module, new PrintTemplateInput(QuoteTemplate, name, QuoteHeader + sheet.Body, Active: true)), ct);
        return created.IsSuccess ? null : Failed(created);
    }

    private static ServiceResult Failed(ServiceResult r) => ServiceResult.Invalid(new Dictionary<string, string[]>
    {
        ["demo"] = [$"公司識別：{r.Message ?? string.Join("；", r.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}")))}"]
    });
}
