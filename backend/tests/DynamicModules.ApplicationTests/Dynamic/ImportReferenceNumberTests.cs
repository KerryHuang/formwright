using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>參照欄位填編號（im1 設計 §5.7，T-IM04）：標題優先，找不到才比讀者看得到的自動編號。</summary>
[Trait("Category", "Postgres")]
public class ImportReferenceNumberTests : ImportWriteTestBase
{
    private const string User = "importer02";
    private static readonly PrivilegesDto ReadOnlyAccess = new(true, false, false, false, false, false, false);
    private static readonly PrivilegesDto AddEdit = new(true, true, true, false, false, false, false);

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Db.Context.Add(new AppUser { UserId = User, DisplayName = "匯入測試員" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    private sealed record Rig(string Partner, long Title, long No, string Order, long OrderTitle, long Customer);

    /// <summary>往來對象 C-0001、C-0002…（標題是「編號 名稱」），訂單參照它。</summary>
    private async Task<Rig> Build(string p, bool indexed, string format = "C-{0000}")
    {
        await NewModule($"{p}-partner");
        var no = await MustAdd($"{p}-partner", FieldType.AutoNumber, new FieldConfig { Format = format, IsFilterable = indexed }, "編號");
        await Send(new ActivateModuleRequest($"{p}-partner"));
        await NewModule($"{p}-order");
        var customer = await MustAdd($"{p}-order", FieldType.Reference, RefTo($"{p}-partner"), "客戶");
        await Send(new ActivateModuleRequest($"{p}-order"));
        var title = await Title($"{p}-partner");
        await MustImport($"{p}-partner", K(title), "C-0001 晨曦貿易", "C-0002 遠山商行");
        return new Rig($"{p}-partner", title, no.Id, $"{p}-order", await Title($"{p}-order"), customer.Id);
    }

    private Task<Application.Dynamic.ImportService.Data.ImportPreviewResponse> PreviewOrder(Rig r, params string[] cells) =>
        Preview(r.Order, [$"{K(r.OrderTitle)},客戶", .. cells.Select(c => $"o,{c}")]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TIM04_number_is_found_ignoring_case_and_title_wins(bool indexed)
    {
        var r = await Build("rn1", indexed);
        var partners = Records(r.Partner);

        await MustImport(r.Order, $"{K(r.OrderTitle)},客戶", "1,C-0001", "2,c-0001", "3,C-0002", "4,C-0002 遠山商行");
        Records(r.Order).Select(o => Value(o, r.Customer)).Should().Equal(
            new[] { partners[0], partners[0], partners[1], partners[1] }.Select(x => x.Id.ToString()));
        (await PreviewOrder(r, "C-00", "C-0009")).Errors.Select(e => e.Errors[K(r.Customer)][0]).Should().Equal("找不到「C-00」", "找不到「C-0009」");

        // 另一筆的標題剛好就是這個編號：標題先命中，不報多筆
        await MustImport(r.Partner, K(r.Title), "C-0001");
        await MustImport(r.Order, $"{K(r.OrderTitle)},客戶", "5,C-0001");
        Value(Records(r.Order)[^1], r.Customer).Should().Be(Records(r.Partner)[^1].Id.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TIM04_non_ascii_letters_match_ignoring_case(bool indexed)
    {
        var r = await Build("rn2", indexed, "É-{0000}");
        (await PreviewOrder(r, "é-0001", " É-0002 ")).Errors.Should().BeEmpty();
    }

    /// <summary>權限不變式：看不到編號、或那筆不在資料範圍內，結果和不存在的編號一模一樣；看不到標題、看得到編號仍找得到。</summary>
    [Theory]
    [InlineData("hiddenNumber", true, false)]
    [InlineData("hiddenNumber", false, false)]
    [InlineData("outOfScope", true, false)]
    [InlineData("outOfScope", false, false)]
    [InlineData("noRead", true, false)]
    [InlineData("hiddenTitle", true, true)]
    [InlineData("hiddenTitle", false, true)]
    public async Task TIM04_only_what_the_reader_can_see_is_matched(string who, bool indexed, bool found)
    {
        var r = await Build("rn3", indexed);
        if (who != "noRead")
            await GrantModuleAsync(r.Partner, User, ReadOnlyAccess, who == "outOfScope" ? DataScope.Own : DataScope.All,
                who == "hiddenNumber" ? [r.No] : []);
        if (who == "hiddenTitle") await HideTitleAsync(r);
        await GrantModuleAsync(r.Order, User, AddEdit, DataScope.All);
        As(User);

        var p = await PreviewOrder(r, "C-0001", "C-0009");

        string Error(int line) => p.Errors.SingleOrDefault(e => e.Line == line)?.Errors[K(r.Customer)][0].Replace("C-0001", "?").Replace("C-0009", "?") ?? "";
        Error(3).Should().Be("找不到「?」");
        Error(2).Should().Be(found ? "" : Error(3));
    }

    /// <summary>權限畫面不讓人把標題欄位設成隱藏；直接寫資料列，代表任何「標題看不到」的狀態。</summary>
    private async Task HideTitleAsync(Rig r)
    {
        var group = Db.Context.Set<PermissionGroup>().AsNoTracking().Single(g => g.Key == $"{r.Partner}-{User}").Id;
        Db.Context.Add(new FieldPermission { FieldId = r.Title, GroupId = group, Access = FieldAccess.Hidden });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task TIM04_two_number_fields_matching_different_records_is_ambiguous()
    {
        await NewModule("rn4-partner");
        await MustAdd("rn4-partner", FieldType.AutoNumber, new FieldConfig { Format = "N{0000}" }, "編號甲");
        await Send(new ActivateModuleRequest("rn4-partner"));
        var title = await Title("rn4-partner");
        await MustImport("rn4-partner", K(title), "甲");
        // 後來才加的第二個編號欄位從 1 起算：第二筆的乙編號和第一筆的甲編號相同
        await MustAdd("rn4-partner", FieldType.AutoNumber, new FieldConfig { Format = "N{0000}" }, "編號乙");
        await MustImport("rn4-partner", K(title), "乙");
        await NewModule("rn4-order");
        var customer = await MustAdd("rn4-order", FieldType.Reference, RefTo("rn4-partner"), "客戶");
        await Send(new ActivateModuleRequest("rn4-order"));

        var p = await Preview("rn4-order", $"{K(await Title("rn4-order"))},客戶", "o,N0001");

        p.Errors.Single().Errors[K(customer.Id)].Should().Equal("「N0001」有多筆同名資料");
    }
}
