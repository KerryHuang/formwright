using System.Data.Common;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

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

    /// <summary>
    /// 不變式：比對的查詢次數不隨編號欄位個數與相異文字個數成長。標題一次（200 個以內），編號一次：
    /// 有任何一個編號欄位沒索引就整個範圍掃一趟、比對全部欄位；全部有索引就一次取候選。
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task TIM04_titles_and_every_number_field_take_one_query_each(bool firstIndexed, bool secondIndexed)
    {
        var r = await Build("rn5", firstIndexed);
        await MustAdd(r.Partner, FieldType.AutoNumber, new FieldConfig { Format = "D-{0000}", IsFilterable = secondIndexed }, "編號乙");
        await MustImport(r.Partner, K(r.Title), "晴空工坊");
        _queries.Count = 0;

        var p = await PreviewOrder(r, "晴空工坊", "C-0001", "c-0002", "D-0001", "X-1", "X-2", "X-3");

        p.Errors.Select(e => e.Line).Should().Equal(6, 7, 8);
        _queries.Count.Should().Be(2);
    }

    /// <summary>
    /// 不變式：一次查詢的條件總數（編號欄位數 × 值的個數）有上限，欄位再多也不會超過資料庫的限制；單一個值就超過時改成整個範圍掃一趟。
    /// 兩種資料庫都真的執行，結果照樣比得到最後一個欄位。
    /// </summary>
    [Theory]
    [InlineData(25, 45, 3)]
    [InlineData(500, 3, 3)]
    [InlineData(501, 3, 1)]
    public async Task TIM04_conditions_per_query_stay_bounded_however_many_number_fields(int fields, int values, int numberQueries)
    {
        var r = await Build("rn9", indexed: true);
        var module = (await Detail(r.Partner)).Id;
        var block = (await Detail(r.Partner)).Blocks[0].Id;
        var added = Enumerable.Range(2, fields - 1).Select(i => new Field
        {
            ModuleId = module, BlockId = block, Key = $"tmp{i}", LabelI18n = Text($"編號 {i}"), Type = FieldType.AutoNumber, Status = FieldStatus.Active, Sequence = 100 + i,
            Config = new FieldConfig { Format = $"Z{i}-{{0000}}", IsFilterable = true }
        }).ToList();
        Db.Context.AddRange(added);
        await Db.Context.SaveForTestsAsync();
        foreach (var field in added) field.Key = K(field.Id);
        // 只有最後一個欄位有值；逐欄取號太慢，直接寫資料列與索引
        var (last, made) = (added[^1], await Db.Context.Set<Record>().SingleAsync(x => x.Title == "C-0001 晨曦貿易"));
        made.ValuesJson = made.ValuesJson[..^1] + $",\"{last.Key}\":\"Z{fields}-0001\"}}";
        Db.Context.Add(new RecordIndex { RecordId = made.Id, FieldId = last.Id, TextValue = $"Z{fields}-0001" });
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();
        _queries.Count = 0;
        _queries.Conditions.Clear();

        var p = await PreviewOrder(r, [$"z{fields}-0001", "C-0002", .. Enumerable.Range(1, values - 2).Select(i => $"X-{i}")]);

        p.Errors.Select(e => e.Line).Should().Equal(Enumerable.Range(4, values - 2));
        _queries.Count.Should().Be(1 + numberQueries);
        _queries.Conditions.Should().OnlyContain(n => n <= 500);
        _queries.Conditions.Sum().Should().Be(fields > 500 ? 0 : fields * values, "每個值都比過每個欄位");
    }

    /// <summary>標題分批查、每批可能不只一頁，仍要分大小寫完全相同、同名算多筆。</summary>
    [Fact]
    public async Task TIM04_titles_are_matched_exactly_across_batches_and_pages()
    {
        var r = await Build("rn6", indexed: true);
        var names = Enumerable.Range(1, 230).Select(i => $"客戶 {i:000}").ToList();
        await MustImport(r.Partner, [K(r.Title), .. names, "Same", "Same", "Mixed Case"]);
        _queries.Count = 0;

        var p = await PreviewOrder(r, [.. names, "Same", "mixed case", "Mixed Case"]);

        p.Errors.Select(e => e.Errors[K(r.Customer)][0]).Should().Equal("「Same」有多筆同名資料", "找不到「mixed case」");
        _queries.Count.Should().Be(3, "標題兩批，沒命中的再比一次編號");
    }

    /// <summary>參照以整批開始時的比對結果為準（§5.7）：前面的列觸發的事件新增了同名的記錄，後面的列不改對它。</summary>
    [Fact]
    public async Task TIM04_records_created_by_earlier_rows_do_not_change_what_later_rows_refer_to()
    {
        var r = await Build("rn7", indexed: true);
        await AddEvent(Event("rn7-new", r.Order, OnCreate, Create("partner", r.Partner, null, Const(r.Title, "\"C-0002\""))));
        var second = Records(r.Partner)[1].Id.ToString();

        await MustImport(r.Order, $"{K(r.OrderTitle)},客戶", "1,C-0002", "2,C-0002");

        Records(r.Order).Select(o => Value(o, r.Customer)).Should().Equal(second, second);
        Records(r.Partner).Count(p => p.Title == "C-0002").Should().Be(2);
        (await PreviewOrder(r, "C-0002")).Errors.Single().Errors[K(r.Customer)].Should().Equal("「C-0002」有多筆同名資料");
    }

    /// <summary>使用者 id 整份檔案只查一次，不隨列數成長；匯入結束就不再共用。</summary>
    [Fact]
    public async Task User_ids_are_read_once_per_import()
    {
        var r = await Build("rn8", indexed: true);
        _userIdReads.Count = 0;
        await MustImport(r.Order, K(r.OrderTitle), "1", "2", "3", "4");
        _userIdReads.Count.Should().Be(1);

        using var scope = NewScope();
        var modules = scope.ServiceProvider.GetRequiredService<IModuleRepository>();
        using (modules.ShareUserIds()) await modules.ListUserIdsAsync(default);
        Db.Context.Add(new AppUser { UserId = "later01", DisplayName = "後來的人" });
        await Db.Context.SaveForTestsAsync();
        (await modules.ListUserIdsAsync(default)).Should().Contain("later01");
    }

    /// <summary>含轉移（一列兩個寫入請求）也只查一次；每次匯入各查各的，預覽看過的不沿用。</summary>
    [Fact]
    public async Task User_ids_are_read_once_even_when_every_row_also_transitions()
    {
        var r = await Build("rn10", indexed: true);
        var status = await MustAdd(r.Order, FieldType.Enum, label: "狀態");
        async Task<long> Option(string label) => ((OptionResponse)(await Send(new AddOptionRequest(status.Id, Text(label), null))).Data!).Id;
        var (draft, posted) = (await Option("草稿"), await Option("已過帳"));
        (await Send(new SaveWorkflowRequest(r.Order, new WorkflowInput(status.Id, draft, [new(draft), new(posted)], [new(draft, posted, [])])))).IsSuccess.Should().BeTrue();
        string[] lines = [$"{K(r.OrderTitle)},狀態", "1,已過帳", "2,已過帳", "3,已過帳"];

        _userIdReads.Count = 0;
        (await Preview(r.Order, lines)).Errors.Should().BeEmpty();
        _userIdReads.Count.Should().Be(1);
        await MustImport(r.Order, lines);
        _userIdReads.Count.Should().Be(2);
        Records(r.Order).Should().HaveCount(3).And.OnlyContain(o => Value(o, status.Id) == Opt(posted));
    }

    /// <summary>預覽後、確認前停用的使用者：確認重新檢查，報在那一列、整批不寫。</summary>
    [Fact]
    public async Task User_deactivated_after_the_preview_is_refused_when_importing()
    {
        var r = await Build("rn11", indexed: true);
        var person = await MustAdd(r.Order, FieldType.User, label: "負責人");
        string[] lines = [$"{K(r.OrderTitle)},負責人", "1,admin", $"2,{User}"];
        (await Preview(r.Order, lines)).Errors.Should().BeEmpty();
        (await Db.Context.Set<AppUser>().SingleAsync(u => u.UserId == User)).IsActive = false;
        await Db.Context.SaveForTestsAsync();
        Db.Context.ChangeTracker.Clear();

        var imported = await Import(r.Order, lines);

        imported.Errors.Should().ContainSingle();
        imported.Errors[$"rows[3].{person.Key}"].Should().Equal($"找不到使用者「{User}」");
        Records(r.Order).Should().BeEmpty();
    }

    private readonly Tally _queries = new(), _userIdReads = new();

    private sealed class Tally
    {
        public int Count { get; set; }
        /// <summary>每次查詢的條件個數。</summary>
        public List<int> Conditions { get; } = [];
    }

    protected override IReadOnlyList<IInterceptor> ExtraInterceptors => [new UserIdReads(_userIdReads)];

    /// <summary>數「只讀使用者 id」的查詢（<see cref="IModuleRepository.ListUserIdsAsync"/>）。</summary>
    private sealed class UserIdReads(Tally tally) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Regex.IsMatch(command.CommandText, "^SELECT \"?\\w+\"?\\.\"UserId\"\\s+FROM \"Dynamic_AppUser\" AS \"?\\w+\"?\\s*$")) tally.Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<RecordRepository>();
        services.AddScoped(sp => CountingRecords.Wrap(sp.GetRequiredService<RecordRepository>(), _queries));
    }

    /// <summary>數記錄分頁查詢的次數（走 Dapper，EF 的攔截器看不到）。</summary>
    public class CountingRecords : DispatchProxy
    {
        private IRecordRepository _inner = null!;
        private Tally _tally = null!;

        internal static IRecordRepository Wrap(IRecordRepository inner, object tally)
        {
            var proxy = Create<IRecordRepository, CountingRecords>();
            ((CountingRecords)(object)proxy)._inner = inner;
            ((CountingRecords)(object)proxy)._tally = (Tally)tally;
            return proxy;
        }

        private static int Leaves(ConditionNode? node) => node switch { null => 0, ConditionGroup g => g.Children.Sum(Leaves), _ => 1 };

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is nameof(IRecordRepository.QueryAsync) or nameof(IRecordRepository.QueryLightAsync))
            {
                _tally.Count++;
                _tally.Conditions.Add(Leaves(args!.OfType<RecordQuery>().Single().Filter));
            }
            try { return method.Invoke(_inner, args); }
            catch (TargetInvocationException e) { ExceptionDispatchInfo.Capture(e.InnerException!).Throw(); throw; }
        }
    }
}
