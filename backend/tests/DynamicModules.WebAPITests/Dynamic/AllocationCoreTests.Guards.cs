using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4 審查 R3：餘額與佔用定義引用的欄位（數量、維度、排除條件的旗標）不能停用、刪除、取消索引；
/// 定義失效（繞過守衛，例如直接改資料庫）時執行期 fail closed，不把既有佔用當 0。
/// </summary>
public sealed partial class AllocationCoreTests
{
    private async Task<JsonElement> FieldAsync(string module, string label)
    {
        var key = (await FieldsByLabel(_admin, module))[label];
        return (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == key);
    }

    private async Task<HttpResponseMessage> DeactivateAsync(string module, string label) =>
        await _admin.PutAsJsonAsync($"{Base}/fields/{(await FieldAsync(module, label)).GetProperty("id").GetInt64()}/status", new { status = "inactive" });

    [Theory]
    [InlineData(Stock, "數量")]
    [InlineData(Stock, "物件")]
    [InlineData(Hold, "數量")]
    [InlineData(Hold, "物件")]
    [InlineData(Thing, "暫停")]
    public async Task R3_FieldUsedByBalanceOrAllocation_CannotDeactivateOrDelete(string module, string label)
    {
        await SetupAsync();
        var deactivate = await DeactivateAsync(module, label);
        deactivate.IsSuccessStatusCode.Should().BeFalse(await Body(deactivate));
        (await FieldAsync(module, label)).GetProperty("status").GetString().Should().BeEquivalentTo("active");

        // 刪除盤點（fix2 已知問題）：繞過停用守衛直接改庫成停用，再看刪除預檢列出分錄設定，帶 purged 走真刪除也被擋
        var id = (await FieldAsync(module, label)).GetProperty("id").GetInt64();
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            (await db.Set<Field>().SingleAsync(f => f.Id == id)).Status = FieldStatus.Inactive;
            await db.SaveChangesAsync();
        }
        var preview = await _admin.GetAsync($"{Base}/fields/{id}/delete-check");
        var check = await JsonOf(preview);
        check.GetProperty("canDelete").GetBoolean().Should().BeFalse(await Body(preview));
        check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("ledger", await Body(preview));
        var delete = await _admin.DeleteAsync($"{Base}/fields/{id}?purged={check.GetProperty("purge").GetProperty("records").GetInt32()}");
        delete.IsSuccessStatusCode.Should().BeFalse(await Body(delete));
        (await Body(delete)).Should().NotContain("'purged'", "要被守衛擋，不是被參數驗證擋");
    }

    [Theory]
    [InlineData(Stock)]
    [InlineData(Hold)]
    public async Task R3_QuantityField_CannotDropIndex(string module)
    {
        await SetupAsync();
        var f = await FieldAsync(module, "數量");
        var config = JsonSerializer.Deserialize<Dictionary<string, object?>>(f.GetProperty("config").GetRawText())!;
        config["isFilterable"] = false;
        config["isSortable"] = false;
        var res = await _admin.PutAsJsonAsync($"{Base}/fields/{f.GetProperty("id").GetInt64()}", new
        {
            type = f.GetProperty("type").GetString(), label = new Dictionary<string, string> { ["zh-TW"] = "數量" }, config,
            blockId = f.GetProperty("blockId").GetInt64()
        });
        res.IsSuccessStatusCode.Should().BeFalse(await Body(res));
        (await FieldAsync(module, "數量")).GetProperty("config").GetProperty("isFilterable").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task R3_BrokenDefinition_FailsClosed_NoZeroAllocation()
    {
        var thing = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 8));
        (await SendDocAsync(doc)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AvailableAsync(thing)).Should().Be(2m);

        // 繞過守衛取消佔用數量的索引（模擬舊資料或直接改庫）
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var qtyKey = (await FieldsByLabel(_admin, Hold))["數量"];
            var field = await db.Set<Field>().SingleAsync(x => x.Key == qtyKey);
            field.Config = field.Config with { IsFilterable = false, IsSortable = false };
            await db.SaveChangesAsync();
        }

        var single = await _admin.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing}");
        single.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(single));
        (await Body(single)).Should().Contain("AllocationDefinitionBroken");
        var report = await _admin.GetAsync($"{Base}/allocations/{Hold}/availability");
        report.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(report));

        var another = await CreateAsync(Doc, ("物件", thing), ("數量", 5));
        var sent = await SendDocAsync(another);
        sent.StatusCode.Should().Be(HttpStatusCode.Conflict, "定義失效時不能當成沒有佔用而再佔一次：" + await Body(sent));
    }

    /// <summary>複審 R3：數量索引整筆不存在（不是值空白）也算索引不完整，fail closed，不當成 0。</summary>
    [Fact]
    public async Task R3_QtyIndexRowMissing_FailsClosed_NotZero()
    {
        var thing = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 8));
        (await SendDocAsync(doc)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AvailableAsync(thing)).Should().Be(2m);

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var qtyKey = (await FieldsByLabel(_admin, Hold))["數量"];
            var field = await db.Set<Field>().SingleAsync(x => x.Key == qtyKey);
            var removed = await db.Set<RecordIndex>().Where(i => i.FieldId == field.Id).ToListAsync();
            removed.Should().NotBeEmpty();
            db.Set<RecordIndex>().RemoveRange(removed);
            await db.SaveChangesAsync();
        }

        var single = await _admin.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing}");
        single.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(single));
        (await Body(single)).Should().Contain("AllocationIndexIncomplete");
        (await _admin.GetAsync($"{Base}/allocations/{Hold}/availability")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var another = await CreateAsync(Doc, ("物件", thing), ("數量", 8));
        var sent = await SendDocAsync(another);
        sent.StatusCode.Should().Be(HttpStatusCode.Conflict, "索引缺失時不能當成沒有佔用而再佔 8：" + await Body(sent));
    }
}
