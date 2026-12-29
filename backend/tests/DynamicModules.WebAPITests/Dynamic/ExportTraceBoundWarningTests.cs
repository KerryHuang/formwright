using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>#558：匯出時履約欄位（traceTotal）的上下限引用了沒匯出的欄位，拿掉設定要列警告。</summary>
public sealed class ExportTraceBoundWarningTests : IDisposable
{
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private async Task OpenOwnerAsync()
    {
        await _rig.ImportAsync(P.OwnerPackage());
        await _rig.OpenOkAsync(P.Owner, new { groupMap = new { } });
    }

    private void Deactivate(string label) => _rig.Db(db =>
    {
        var module = db.Set<Module>().Single(m => m.Key == P.PlanLine);
        var blocks = db.Set<Block>().Where(b => b.ModuleId == module.Id).Select(b => b.Id).ToList();
        var field = db.Set<Field>().ToList().Single(f => blocks.Contains(f.BlockId) && f.LabelI18n.Resolve("zh-TW") == label);
        field.Status = FieldStatus.Inactive;
    });

    private static string Max(string label) => $"「{label}」的上限引用了停用或未匯出的欄位，未匯出這個設定，匯入後不再限制上限";

    private static string Min(string label) => $"「{label}」的下限引用了停用或未匯出的欄位，未匯出這個設定，匯入後不再限制下限";

    [Theory]
    [InlineData("qty", "got", true)]
    [InlineData("got", "made", false)]
    public async Task BoundFieldNotExported_WarningNamesFieldAndSetting_558(string removed, string owner, bool max)
    {
        await OpenOwnerAsync();
        Deactivate(removed);

        var (exported, warnings) = await _rig.ExportAsync(P.Owner);

        warnings.Should().Contain(max ? Max(owner) : Min(owner));
        var line = exported.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "plan-line");
        var config = line.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == owner).GetProperty("config");
        config.GetProperty("traceTotal").TryGetProperty(max ? "max" : "min", out _).Should().BeFalse();
    }

    /// <summary>反例：上下限引用的欄位都有匯出時，不多任何上下限警告。</summary>
    [Fact]
    public async Task AllBoundFieldsExported_NoBoundWarning_558()
    {
        await OpenOwnerAsync();

        var (_, warnings) = await _rig.ExportAsync(P.Owner);

        warnings.Should().NotContain(w => w.Contains("限制上限") || w.Contains("限制下限"));
    }
}
