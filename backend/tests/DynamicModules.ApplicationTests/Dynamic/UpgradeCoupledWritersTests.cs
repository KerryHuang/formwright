using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 事件與報表的原子套用（fl1 審查 P1-05、N4）：改了寫入方式的事件，和讀那個欄位、這次也列出的報表互為相依。
/// 報表的現況匯出不了（有對照列、但現況比對集合沒有它，預覽列為無法比對）時保守視為相依，不讓事件單獨套。
/// 只看定義結構，不認任何模組或報表代號（這裡的代號都是虛構的）。
/// </summary>
public class UpgradeCoupledWritersTests
{
    private static UpgradeItem Event(string code, string expr) =>
        new($"event:{code}", "events", "doc", null, new Dictionary<string, JsonNode?>
        {
            ["effects"] = JsonNode.Parse($$"""[ { "code": "e", "set": [ { "to": "log.amount", "formula": { "expr": "{{expr}}" } } ] } ]""")
        });

    private static UpgradeItem Report(string code, params string[] refs) =>
        new($"report:{code}", "reports", null, null, new Dictionary<string, JsonNode?> { ["def"] = JsonValue.Create(string.Join(",", refs)) })
        { Refs = refs.ToHashSet() };

    private static Dictionary<string, UpgradeItem> Of(params UpgradeItem[] items) => items.ToDictionary(i => i.Id);

    private static readonly UpgradeItem NewEvent = Event("post", "1"), OldEvent = Event("post", "{doc.amount}");

    [Fact]
    public void Exportable_customised_report_is_coupled_with_the_changed_event()
    {
        var n = Of(NewEvent, Report("sum", "log.amount"));
        var c = Of(OldEvent, Report("sum", "log.amount", "custom"));

        var coupled = UpgradeItems.CoupledWriters(n, c, n.Keys.ToHashSet());

        coupled["event:post"].Should().Equal("report:sum");
        coupled["report:sum"].Should().Equal("event:post");
    }

    [Fact]
    public void Installed_report_that_cannot_be_exported_is_still_coupled()
    {
        var n = Of(NewEvent, Report("sum", "log.amount"));
        var c = Of(OldEvent);   // 現況匯出不了這份報表（具體記錄篩選之類）
        var b = Of(OldEvent, Report("sum", "log.amount"));

        var coupled = UpgradeItems.CoupledWriters(n, c, n.Keys.ToHashSet(), b, new HashSet<string> { "sum" });

        coupled.Should().ContainKey("event:post").WhoseValue.Should().Equal("report:sum");
        coupled["report:sum"].Should().Equal("event:post");

        // 沒有對照列（應用程式沒裝過這份報表）＝新報表，照舊不因匯出問題相依
        UpgradeItems.CoupledWriters(n, c, n.Keys.ToHashSet(), b, new HashSet<string>()).Should().BeEmpty();
    }

    [Fact]
    public void Unexportable_report_with_unknown_baseline_is_coupled_fail_closed()
    {
        var n = Of(NewEvent, Report("sum", "other.field"));
        var c = Of(OldEvent);

        var coupled = UpgradeItems.CoupledWriters(n, c, n.Keys.ToHashSet(), baseline: null, new HashSet<string> { "sum" });

        coupled.Should().ContainKey("event:post", "基準版不明，無法證明不相依");
    }

    [Fact]
    public void Keeping_the_old_event_and_picking_only_the_new_report_is_coupled_both_ways()
    {
        var n = Of(NewEvent, Report("sum", "log.amount"));
        var c = Of(OldEvent, Report("sum", "log.amount"));

        var coupled = UpgradeItems.CoupledWriters(n, c, n.Keys.ToHashSet());

        coupled["report:sum"].Should().BeEquivalentTo(new[] { "event:post" }, "只選報表也要連帶事件");
    }

    [Fact]
    public void Report_not_reading_the_changed_field_is_not_coupled()
    {
        var n = Of(NewEvent, Report("sum", "other.field"));
        var c = Of(OldEvent, Report("sum", "other.field"));

        UpgradeItems.CoupledWriters(n, c, n.Keys.ToHashSet()).Should().BeEmpty();
    }
}
