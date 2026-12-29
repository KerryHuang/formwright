using DynamicModules.Application.Dynamic.BrandService;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Domain.Branding;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>Demo 的公司識別（階段 5 設計 §11.5）：淺、深兩張方塊字 Logo、主色、帶公司抬頭的報價單範本。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class DemoBrandTests(DemoGeneratedFixture fx)
{
    [Fact]
    public async Task Demo_sets_both_logos_and_the_primary_color()
    {
        fx.Result.IsSuccess.Should().BeTrue();
        var settings = await fx.Host.Db.Context.Set<SystemSetting>().AsNoTracking().Where(s => s.Key.StartsWith("brand.")).ToDictionaryAsync(s => s.Key, s => s.Value);
        settings.Keys.Should().BeEquivalentTo([SystemSetting.BrandLogoLight, SystemSetting.BrandLogoDark, SystemSetting.BrandPrimaryColor]);
        settings[SystemSetting.BrandPrimaryColor].Should().Be("#0E7C66");
        settings[SystemSetting.BrandLogoLight].Should().NotBe(settings[SystemSetting.BrandLogoDark]);
    }

    [Fact]
    public async Task Demo_logos_can_be_read_back()
    {
        foreach (var (variant, dark) in new[] { ("light", false), ("dark", true) })
        {
            var logo = (await fx.Host.Send(new GetBrandLogoRequest(variant))).Data.Should().BeOfType<BrandLogoFile>().Subject;
            logo.Content.Should().Equal(DemoBrand.Logo(dark));
            logo.ContentType.Should().Be("image/png");
        }
    }

    [Fact]
    public async Task Demo_quote_sheet_prints_the_logo_and_company_name()
    {
        var bodies = await fx.Host.Db.Context.Set<PrintTemplate>().AsNoTracking().Where(t => t.Key == DemoBrand.QuoteTemplate).Select(t => t.Body).ToListAsync();
        bodies.Should().ContainSingle().Which.Should().Contain("{{_logo}}").And.Contain("{{_siteName}}").And.Contain("{{#each");
    }

    [Fact]
    public void Logos_are_valid_and_differ_for_dark_backgrounds()
    {
        foreach (var dark in new[] { false, true })
        {
            var png = DemoBrand.Logo(dark);
            LogoImage.Inspect(png).Should().Be(new LogoImageInfo(LogoFormat.Png, 128, 128));
            png.Length.Should().BeLessThan(LogoImage.MaxBytes);
            DemoBrand.Logo(dark).Should().Equal(png, "每次產生要一樣");
        }
        DemoBrand.Logo(true).Should().NotEqual(DemoBrand.Logo(false));
    }
}
