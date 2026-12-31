using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #198：匯出依轉換 id 認整合轉換。客戶自建的同代號轉換不能無聲漏掉（檔案放不下兩個同代號的轉換，列在警告），
/// 它的現值（允許超轉比例）也不能寫進整合宣告；匯出的檔案一定匯得回來。
/// </summary>
public partial class IntegrationConversionTests
{
    /// <summary>客戶經設計器 API 建一個兩端都是擁有者模組（t-doc → t-note）的轉換。</summary>
    private async Task CreateOwnConversionAsync(string code = P.Conversion)
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{P.TNote}"));
        var fromDoc = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "fromDoc").GetProperty("id").GetInt64();
        var res = await _admin.PostAsJsonAsync($"{Base}/conversions", new
        {
            key = code, name = new Dictionary<string, string> { ["zh-TW"] = "目標單轉附註單" },
            sourceModuleKey = P.TDoc, targetModuleKey = P.TNote, active = true,
            definition = new { sourceStates = Array.Empty<long>(), header = new { sourceFieldId = fromDoc, copy = Array.Empty<object>() } }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task<(JsonNode Package, List<string> Warnings)> ExportOwnerAsync()
    {
        var res = await _admin.GetAsync($"{Apps}/{P.Owner}/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var package = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        var warnings = await JsonOf(await _admin.GetAsync($"{Apps}/{P.Owner}/export/warnings"));
        return (package, warnings.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList());
    }

    private static List<string?> GeneralConversions(JsonNode package) =>
        (package["conversions"]?.AsArray() ?? []).Select(c => (string?)c!["code"]).ToList();

    private static JsonNode DeclaredConversion(JsonNode package) =>
        package["integrations"]!.AsArray().Single()!["conversions"]!.AsArray().Single(c => (string?)c!["code"] == P.Conversion)!;

    private async Task ReimportOkAsync(JsonNode package)
    {
        package["manifest"]!["version"] = "1.0.1";
        var res = await ImportAsync(package.ToJsonString());
        res.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CustomerRecreatedInScope_Export_WarnsAndStaysImportable_198()
    {
        await SetupAsync(P.OwnerPackage(withNote: true));
        var deleted = await _admin.DeleteAsync($"{Base}/conversions/{P.Conversion}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        await CreateOwnConversionAsync();

        var (package, warnings) = await ExportOwnerAsync();

        GeneralConversions(package).Should().NotContain(P.Conversion);
        DeclaredConversion(package)["source"]!.GetValue<string>().Should().Be($"{P.Partner}/p-doc");
        warnings.Should().ContainSingle(w => w.Contains(P.Conversion)).Which.Should().Contain("代號和整合的單據轉換相同");
        await ReimportOkAsync(package);
    }

    [Fact]
    public async Task CustomerConversionOnDeclaredCode_NeverInstalled_Export_StaysImportable_198()
    {
        // 夥伴沒開、整合沒安裝過（沒有登記）：客戶先用掉宣告的代號
        await ImportOkAsync(P.PartnerPackage());
        await ImportOkAsync(P.OwnerPackage(withNote: true));
        await OpenAsync(P.Owner);
        await CreateOwnConversionAsync();

        var (package, warnings) = await ExportOwnerAsync();

        await ReimportOkAsync(package);
        GeneralConversions(package).Should().NotContain(P.Conversion);
        warnings.Should().ContainSingle(w => w.Contains(P.Conversion));
    }

    [Fact]
    public async Task CustomerOtherCodeInScope_ExportedAsUsual_198()
    {
        await SetupAsync(P.OwnerPackage(withNote: true));
        await CreateOwnConversionAsync("t-doc-to-note");

        var (package, warnings) = await ExportOwnerAsync();

        GeneralConversions(package).Should().Equal("t-doc-to-note");
        warnings.Should().NotContain(w => w.Contains(P.Conversion));
        await ReimportOkAsync(package);
    }

    private void SetTolerance(long id, decimal percent) => Db(db =>
    {
        var c = db.Set<Conversion>().Single(x => x.Id == id);
        c.Definition = c.Definition with { Lines = c.Definition.Lines! with { TolerancePercent = percent } };
        return 0;
    });

    private long ModuleId(string key) => Db(db => db.Set<Module>().Single(m => m.Key == key).Id);

    [Fact]
    public async Task Export_DeclaredTolerance_KeptOverCustomerValue_198()
    {
        var declared = P.ConversionJson().Replace("\"quantity\":", "\"tolerancePercent\": 5, \"quantity\":");
        await SetupAsync(P.OwnerPackage(formatVersion: 14, conversions: $"[ {declared} ]"));
        SetTolerance(Recreate(), 25);

        var (package, _) = await ExportOwnerAsync();

        ((decimal?)DeclaredConversion(package)["lines"]!["tolerancePercent"]).Should().Be(5m);
    }

    [Fact]
    public async Task CustomerRecreatedTargetingUsedMaster_Export_Warns_198()
    {
        await SetupAsync(P.OwnerPackage(requiresItem: true));
        var id = Recreate();
        var source = ModuleId(P.TDoc);
        var target = Db(db => db.Set<App>().Include(a => a.Modules).Single(a => a.Key == "item").Modules.Single(m => m.Code == "item").ModuleId);
        // 匯出只看兩端模組判斷範圍，直接改資料庫即可
        Db(db =>
        {
            var c = db.Set<Conversion>().Single(x => x.Id == id);
            c.SourceModuleId = source;
            c.TargetModuleId = target;
            return 0;
        });

        var (package, warnings) = await ExportOwnerAsync();

        GeneralConversions(package).Should().NotContain(P.Conversion);
        warnings.Should().ContainSingle(w => w.Contains(P.Conversion)).Which.Should().Contain("代號和整合的單據轉換相同");
        await ReimportOkAsync(package);
    }

    [Fact]
    public async Task ConversionRecreatedDuringExport_ExportUsesOneSnapshot_198()
    {
        // 匯出沒有交易：讀完轉換清單後，另一個請求刪掉整合轉換、同代號重建。歸屬與比例都要取自同一次讀到的實體
        await SetupAsync(P.OwnerPackage(withNote: true));
        SetTolerance(StoredConversion().Id, 5);
        var note = ModuleId(P.TNote);
        var source = ModuleId(P.TDoc);
        using var scope = _app.Services.CreateScope();
        var repository = new ChangeAfterListConversions(scope.ServiceProvider.GetRequiredService<IConversionRepository>(), () =>
        {
            var id = Recreate();
            SetTolerance(id, 25);
            Db(db =>
            {
                var c = db.Set<Conversion>().Single(x => x.Id == id);
                c.SourceModuleId = source;
                c.TargetModuleId = note;
                return 0;
            });
        });
        var exporter = ActivatorUtilities.CreateInstance<AppExporter>(scope.ServiceProvider, repository);
        var app = await scope.ServiceProvider.GetRequiredService<IAppRepository>().GetByKeyAsync(P.Owner, default);

        var exported = await exporter.ExportAsync(app!, default);

        repository.Changed.Should().BeTrue();
        exported.Package.Integrations.Single().Conversions!.Single().Lines!.TolerancePercent.Should().Be(5m);
        exported.Package.Conversions.Should().BeEmpty();
        exported.Warnings.Should().NotContain(w => w.Contains(P.Conversion), "快照裡的同代號轉換屬於整合");
    }

    /// <summary>第一次讀完轉換清單後執行 <paramref name="change"/>（模擬匯出途中的並行寫入）。</summary>
    private sealed class ChangeAfterListConversions(IConversionRepository inner, Action change) : IConversionRepository
    {
        public bool Changed { get; private set; }

        public async Task<List<Conversion>> ListAsync(CancellationToken ct)
        {
            var list = await inner.ListAsync(ct);
            if (!Changed)
            {
                Changed = true;
                change();
            }
            return list;
        }

        public Task<Conversion?> GetByKeyAsync(string key, CancellationToken ct) => inner.GetByKeyAsync(key, ct);
        public Task<List<Conversion>> ListBySourceAsync(long sourceModuleId, CancellationToken ct) => inner.ListBySourceAsync(sourceModuleId, ct);
        public Task<List<Conversion>> ListTouchingAsync(long moduleId, CancellationToken ct) => inner.ListTouchingAsync(moduleId, ct);
        public void Add(Conversion c) => inner.Add(c);
        public void Remove(Conversion c) => inner.Remove(c);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_DeclaredTolerance_OnlyFromOwnedConversion_198(bool legacy)
    {
        await SetupAsync();
        if (legacy)
            Db(db =>
            {
                var row = db.Set<AppIntegration>().Single(x => x.Code == P.Integration);
                row.ItemsJson = (IntegrationItems.TryParse(row.ItemsJson)! with { ConversionIds = [] }).ToJson();
                return 0;
            });
        SetTolerance(Recreate(), 25);

        var (package, warnings) = await ExportOwnerAsync();

        var percent = (decimal?)DeclaredConversion(package)["lines"]!["tolerancePercent"];
        // 舊登記沒有 id：照代號認，比例照現值（超轉容許設計 D-08）；有 id 且不同：客戶的比例不寫進宣告
        percent.Should().Be(legacy ? 25m : null);
        // 來源是夥伴模組，一般規則本來就不匯出它，不用警告
        warnings.Should().NotContain(w => w.Contains(P.Conversion));
    }
}
