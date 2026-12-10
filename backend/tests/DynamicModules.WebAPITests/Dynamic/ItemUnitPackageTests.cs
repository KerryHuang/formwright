using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1：品項主檔 2.0.0 的單位主檔、庫存單位、換算明細與預設採購、銷售單位（T-G5、T-G2 的主檔部分）。</summary>
public sealed class ItemUnitPackageTests : PartnerEventTestKit
{
    private const string Unit = "master-unit", Uom = "master-item-uom";

    private Task SetupAsync() => OpenAsync("sales");

    private async Task<long> UnitAsync(string code)
    {
        var key = await KeyAsync(Unit, "代碼");
        return Rows(Unit).Single(r => r.Values.GetProperty(key).GetString() == code).Id;
    }

    private static Dictionary<string, object?> UomRow(long unit, decimal ratio) => new() { ["單位"] = unit, ["換算率"] = ratio };

    private async Task<HttpResponseMessage> NewItemAsync(long stockUnit, Dictionary<string, object?>? extra = null,
        params Dictionary<string, object?>[] uom)
    {
        var values = new Dictionary<string, object?>(extra ?? [])
        {
            ["品號"] = "T-" + Guid.NewGuid().ToString("N")[..8], ["名稱"] = "氣泡水", ["庫存單位"] = stockUnit
        };
        var body = new Dictionary<string, object?> { ["values"] = await ByKeyAsync(ItemModule, values) };
        if (uom.Length > 0)
        {
            var rows = new List<object>();
            foreach (var r in uom) rows.Add(new { values = await ByKeyAsync(Uom, r) });
            body["details"] = new Dictionary<string, object> { [Uom] = rows };
        }
        return await Admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records", body);
    }

    private async Task<long> ItemOkAsync(long stockUnit, Dictionary<string, object?>? extra = null, params Dictionary<string, object?>[] uom)
    {
        var res = await NewItemAsync(stockUnit, extra, uom);
        var text = await BodyAsync(res, HttpStatusCode.Created);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetInt64();
    }

    private async Task<Dictionary<string, object?>> ByKeyAsync(string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, module);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value);
    }

    private static async Task<string> BodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    /// <summary>改品項表頭，並可刪除或新增換算列。</summary>
    private async Task<HttpResponseMessage> SaveItemAsync(long id, Dictionary<string, object?> header, long? deleteUom = null,
        Dictionary<string, object?>? addUom = null, Dictionary<string, object?>? updateUom = null)
    {
        var record = await RecordAsync(id);
        var body = new Dictionary<string, object?>
        {
            ["values"] = await ByKeyAsync(ItemModule, header),
            ["rowVersion"] = record.GetProperty("rowVersion").GetString()
        };
        var rows = new List<object>();
        if (deleteUom is { } rowId)
        {
            var row = record.GetProperty("details").GetProperty(Uom).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == rowId);
            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = rowId, ["rowVersion"] = row.GetProperty("rowVersion").GetString(), ["_delete"] = true,
                ["values"] = new Dictionary<string, object?>()
            });
        }
        if (addUom is not null) rows.Add(new { values = await ByKeyAsync(Uom, addUom) });
        if (updateUom is not null)
        {
            var row = record.GetProperty("details").GetProperty(Uom).EnumerateArray().Single();
            rows.Add(new
            {
                id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                values = await ByKeyAsync(Uom, updateUom)
            });
        }
        if (rows.Count > 0) body["details"] = new Dictionary<string, object> { [Uom] = rows };
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", body);
    }

    [Fact]
    public async Task ItemFields_InOrder()
    {
        await SetupAsync();
        var module = await JsonOf(await Admin.GetAsync($"{Base}/modules/{ItemModule}"));

        module.GetProperty("blocks")[0].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString())
            .Should().Equal("品號", "名稱", "品項類型", "分類", "庫存單位", "預設採購單位", "預設銷售單位", "參考售價（每預設銷售單位）", "進價（每預設採購單位）", "供應方式", "所屬款式", "啟用");
    }

    [Fact]
    public async Task Open_SeedsTwelveUnits_WithDecimals()
    {
        await SetupAsync();

        var code = await KeyAsync(Unit, "代碼");
        var decimals = await KeyAsync(Unit, "小數位");
        var units = Rows(Unit).ToDictionary(r => r.Values.GetProperty(code).GetString()!, r => r.Values.GetProperty(decimals).GetDecimal());
        units.Should().HaveCount(12);
        units["BTL"].Should().Be(0);
        units["KG"].Should().Be(3);
        units["HR"].Should().Be(2);
    }

    [Fact]
    public async Task UnitCodeDuplicate_400()
    {
        await SetupAsync();
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{Unit}/records", new
        {
            values = await ByKeyAsync(Unit, new() { ["代碼"] = "BTL", ["名稱"] = "另一種瓶", ["小數位"] = 0 })
        });

        (await BodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("單位代碼「BTL」已經有了");
    }

    private async Task<List<long>> PickableAsync(string module, string label)
    {
        var field = await KeyAsync(module, label);
        var light = await JsonOf(await Admin.GetAsync($"{Base}/modules/{Unit}/records/light?size=100&sourceModule={module}&sourceField={field}"));
        return light.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("key").GetString()!)).ToList();
    }

    /// <summary>#260：換算明細的單位對「啟用」是、空白、否的下拉與寫入，和同表單的庫存單位一致（空白視為啟用）。</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(null, true)]
    [InlineData(false, false)]
    public async Task UomUnit_ActiveValue_SameAsStockUnit(bool? active, bool selectable)
    {
        await SetupAsync();
        long bottle = await UnitAsync("BTL"), dozen = await UnitAsync("DZ");
        var item = await ItemOkAsync(bottle);
        await BodyAsync(await UpdateAsync(dozen, new() { ["啟用"] = active }, Unit), HttpStatusCode.OK);

        (await PickableAsync(Uom, "單位")).Contains(dozen).Should().Be(selectable);
        (await PickableAsync(ItemModule, "庫存單位")).Contains(dozen).Should().Be(selectable);

        var status = selectable ? HttpStatusCode.Created : HttpStatusCode.BadRequest;
        await BodyAsync(await NewItemAsync(bottle, null, UomRow(dozen, 12)), status);
        await BodyAsync(await NewItemAsync(dozen), status);
        await BodyAsync(await SaveItemAsync(item, [], addUom: UomRow(dozen, 12)), selectable ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
    }

    /// <summary>#260：已存的停用單位照舊顯示；同列改換算率、原值送回都能存，改選另一個停用單位才擋。</summary>
    [Fact]
    public async Task UomUnit_Disabled_StoredRowStillEditable()
    {
        await SetupAsync();
        long bottle = await UnitAsync("BTL"), dozen = await UnitAsync("DZ"), box = await UnitAsync("BOX");
        var item = await ItemOkAsync(bottle, null, UomRow(dozen, 12));
        await BodyAsync(await UpdateAsync(dozen, new() { ["啟用"] = false }, Unit), HttpStatusCode.OK);
        await BodyAsync(await UpdateAsync(box, new() { ["啟用"] = false }, Unit), HttpStatusCode.OK);
        var unitKey = await KeyAsync(Uom, "單位");

        await BodyAsync(await SaveItemAsync(item, new() { ["名稱"] = "氣泡水改名" }), HttpStatusCode.OK);
        await BodyAsync(await SaveItemAsync(item, [], updateUom: new() { ["換算率"] = 6 }), HttpStatusCode.OK);
        await BodyAsync(await SaveItemAsync(item, [], updateUom: UomRow(dozen, 8)), HttpStatusCode.OK);
        var change = await SaveItemAsync(item, [], updateUom: new() { ["單位"] = box });
        (await BodyAsync(change, HttpStatusCode.BadRequest)).Should().Contain(unitKey);

        var stored = (await RecordAsync(item)).GetProperty("details").GetProperty(Uom).EnumerateArray().Single();
        stored.GetProperty("values").GetProperty(unitKey).GetInt64().Should().Be(dozen);
        stored.GetProperty("references").GetProperty(unitKey).GetProperty("title").GetString().Should().Contain("打");
    }

    [Fact]
    public async Task UnitDecimals4_400()
    {
        await SetupAsync();
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{Unit}/records", new
        {
            values = await ByKeyAsync(Unit, new() { ["代碼"] = "X4", ["名稱"] = "四位", ["小數位"] = 4 })
        });

        (await BodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("小數位只能是 0 到 3");
    }

    [Fact]
    public async Task UomRatioZero_400()
    {
        await SetupAsync();
        var res = await NewItemAsync(await UnitAsync("BTL"), null, UomRow(await UnitAsync("BOX"), 0));

        (await BodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("換算率要大於 0");
    }

    [Fact]
    public async Task UomUnitDuplicate_400()
    {
        await SetupAsync();
        var box = await UnitAsync("BOX");
        var res = await NewItemAsync(await UnitAsync("BTL"), null, UomRow(box, 24), UomRow(box, 12));

        (await BodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain("同一品項的換算單位不能重複");
    }

    [Fact]
    public async Task UomUnitEqualsStockUnit_400_BothDirections()
    {
        await SetupAsync();
        long bottle = await UnitAsync("BTL"), box = await UnitAsync("BOX");
        var stockKey = await KeyAsync(ItemModule, "庫存單位");

        var same = await NewItemAsync(bottle, null, UomRow(bottle, 1));
        (await BodyAsync(same, HttpStatusCode.BadRequest)).Should().Contain(stockKey);

        var item = await ItemOkAsync(bottle, null, UomRow(box, 24));
        var change = await SaveItemAsync(item, new() { ["庫存單位"] = box });
        (await BodyAsync(change, HttpStatusCode.BadRequest)).Should().Contain(stockKey);

        var row = (await RecordAsync(item)).GetProperty("details").GetProperty(Uom).EnumerateArray().Single().GetProperty("id").GetInt64();
        await BodyAsync(await SaveItemAsync(item, new() { ["庫存單位"] = box }, deleteUom: row), HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("預設採購單位")]
    [InlineData("預設銷售單位")]
    public async Task DefaultUnit_NotStockOrUom_400(string field)
    {
        await SetupAsync();
        long bottle = await UnitAsync("BTL"), box = await UnitAsync("BOX");
        var item = await ItemOkAsync(bottle);

        var rejected = await SaveItemAsync(item, new() { [field] = box });
        (await BodyAsync(rejected, HttpStatusCode.BadRequest)).Should().Contain("可選的範圍");

        await BodyAsync(await SaveItemAsync(item, new() { [field] = box }, addUom: UomRow(box, 24)), HttpStatusCode.OK);
    }

    [Fact]
    public async Task UnitDecimals_ReferencedByItem_409()
    {
        await SetupAsync();
        var bottle = await UnitAsync("BTL");
        await ItemOkAsync(bottle);

        var res = await UpdateAsync(bottle, new() { ["小數位"] = 1 }, Unit);

        await BodyAsync(res, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task StockUnit_NoMoves_CanChange()
    {
        await SetupAsync();
        var item = await ItemOkAsync(await UnitAsync("BTL"));

        await BodyAsync(await SaveItemAsync(item, new() { ["庫存單位"] = await UnitAsync("EA") }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task SalesGroup_CanReadUnits()
    {
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/sales/open", new { groupMap = new { sales = new { mode = "create" } } });
        await BodyAsync(res, HttpStatusCode.Created);
        // 開啟銷售時，銷售的群組要拿到單位主檔的讀取權（否則選不到單位）
        var granted = Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == Unit).ProgramCode;
            return db.Set<GroupProgramPrivilege>().Count(x => x.ProgramCode == code && x.CanRead);
        });
        granted.Should().BeGreaterThan(0);
    }
}
