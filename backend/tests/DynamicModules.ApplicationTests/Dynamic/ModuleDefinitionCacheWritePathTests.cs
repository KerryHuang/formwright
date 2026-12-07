using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Commands;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.ApplicationTests.Dynamic.Demo;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>模組定義快取（#264）在真實寫入路徑之後讀到新定義：先在同一個交易、同一個 scope 讀熱快取，寫入後再讀。</summary>
[Trait("Category", "Postgres")]
public class ModuleDefinitionCacheDesignerTests : DesignerTestBase
{
    [Fact]
    public async Task DesignerFieldUpdate_NextReadSeesNewDefinition()
    {
        var module = await NewModule("cache-design", activate: true);
        var field = await MustAdd(module, FieldType.Text, label: "備註");
        var repo = Svc<IModuleRepository>();
        await using var tx = await Svc<ITransactionManager>().BeginAsync(default);
        async Task<Field> Listed() => (await repo.ListWithFieldsAsync(default)).SelectMany(m => m.Blocks).SelectMany(b => b.Fields)
            .Single(f => f.Id == field.Id);
        async Task<Field> Full() => (await repo.GetByKeyAsync(module, includeChildren: true, default))!.Blocks.SelectMany(b => b.Fields)
            .Single(f => f.Id == field.Id);
        (await Listed()).Config.Required.Should().BeFalse();
        (await Full()).Config.Required.Should().BeFalse();

        (await Update(field, new FieldConfig { Required = true })).IsSuccess.Should().BeTrue();

        (await Listed()).Config.Required.Should().BeTrue();
        (await Full()).Config.Required.Should().BeTrue();

        var added = await MustAdd(module, FieldType.Text, label: "新欄位");
        (await repo.ListWithFieldsAsync(default)).SelectMany(m => m.Blocks).SelectMany(b => b.Fields).Should().Contain(f => f.Id == added.Id);
        (await repo.GetByKeyAsync(module, includeChildren: true, default))!.Blocks.SelectMany(b => b.Fields).Should().Contain(f => f.Id == added.Id);
    }
}

[Trait("Category", "Postgres")]
public class ModuleDefinitionCacheUpgradeTests
{
    private const string OldThai = "ชื่อบริษัทเก่า";

    [Fact]
    public async Task PackageUpgrade_NextReadSeesNewDefinition()
    {
        await using var host = await DemoTestHost.CreateAsync();
        var create = new GroupMapEntry("create", null);
        var steward = new Dictionary<string, GroupMapEntry> { ["steward"] = create };
        var opened = await host.Send(new OpenAppRequest("crm", new OpenAppBody(
            null, null, new() { ["sales"] = create, ["manager"] = create }, null,
            new() { ["partner"] = steward, ["contact"] = steward, ["item"] = steward })));
        opened.IsSuccess.Should().BeTrue(opened.Message);

        // 退回「舊版」：現況與基準的同一個欄位標籤一起改掉、版號改小（同 AppUpgradeApplyTests 的做法）
        var db = host.Db.Context;
        var app = await db.Set<App>().SingleAsync(a => a.Key == "crm");
        app.PackageVersion = "1.0.0";
        var fieldId = (await host.Services.GetRequiredService<IAppRepository>().GetBindingsAsync(app.Id, default)).Fields["lead.company"];
        var field = await db.Set<Field>().SingleAsync(f => f.Id == fieldId);
        var newThai = field.LabelI18n.Values.Single(v => v.Key == "th").Value;
        field.LabelI18n = new I18nText(field.LabelI18n.Values.Where(v => v.Key != "th").Append(KeyValuePair.Create("th", OldThai)));
        var baseline = await db.Set<AppBaseline>().SingleAsync(b => b.AppId == app.Id);
        var package = JsonNode.Parse(baseline.PackageJson)!;
        package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "lead")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "company")!["label"]!["th"] = OldThai;
        baseline.PackageJson = package.ToJsonString();
        db.SaveForTests();
        db.ChangeTracker.Clear();

        var repo = host.Services.GetRequiredService<IModuleRepository>();
        await using var tx = await host.Services.GetRequiredService<ITransactionManager>().BeginAsync(default);
        string Thai(Field f) => f.LabelI18n.Values.Single(v => v.Key == "th").Value;
        async Task<Field> Listed() => (await repo.ListWithFieldsAsync(default)).SelectMany(m => m.Blocks).SelectMany(b => b.Fields)
            .Single(f => f.Id == fieldId);
        var moduleId = (await Listed()).ModuleId;
        async Task<Field> Full() => (await repo.GetByIdAsync(moduleId, includeChildren: true, default))!.Blocks.SelectMany(b => b.Fields)
            .Single(f => f.Id == fieldId);
        Thai(await Listed()).Should().Be(OldThai);
        Thai(await Full()).Should().Be(OldThai);

        var preview = (UpgradePreview)(await host.Send(new PreviewAppUpgradeRequest("crm", new UpgradeBody(null, null)))).Data!;
        var items = preview.Items.Where(i => i.Applicable && i.DefaultSelected).Select(i => i.Id).ToList();
        var applied = await host.Send(new ApplyAppUpgradeRequest("crm", new UpgradeApplyBody(preview.Token, items, null, null)));
        applied.IsSuccess.Should().BeTrue(applied.Message);

        Thai(await Listed()).Should().Be(newThai);
        Thai(await Full()).Should().Be(newThai);
    }
}
