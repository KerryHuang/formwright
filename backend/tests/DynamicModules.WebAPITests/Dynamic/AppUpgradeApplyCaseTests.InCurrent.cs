using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeApplyCaseTests
{
    /// <summary>#95 S7：沒有基準時，現況已有的物件和新版不同標 inCurrent；新版新增、現況沒有的不標（確認框只提醒前者可能被取代）。</summary>
    [Fact]
    public async Task NoBaseline_ItemsTellWhetherTheObjectExistsNow_S7()
    {
        await OpenAsync();
        await NewVersionAsync(p =>
        {
            FieldNode(p, "customer", "phone")["label"]!["zh-TW"] = "聯絡電話";
            FieldsOf(p, "customer").Add(Tier());
        });
        RemoveBaseline();

        var preview = await PreviewAsync();
        var changed = Item(preview, "field:customer.phone");
        var added = Item(preview, "field:customer.tier");
        changed.GetProperty("category").GetString().Should().Be("noBaseline");
        added.GetProperty("category").GetString().Should().Be("noBaseline");
        changed.GetProperty("inCurrent").GetBoolean().Should().BeTrue();
        added.GetProperty("inCurrent").GetBoolean().Should().BeFalse();
    }
}
