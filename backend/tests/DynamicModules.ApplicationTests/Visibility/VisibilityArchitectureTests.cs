using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.TraceService;
using System.Reflection;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// 記錄讀取的架構規則（vg1 設計 §6）。新增讀取入口或新增直接用 <see cref="IRecordRepository"/> 的檔案時，
/// 要改走 <see cref="IRecordGate"/>；確定是執行端才加進清單並寫理由。待遷移的清單只能變短。
/// </summary>
public class VisibilityArchitectureTests
{
    private static readonly Assembly App = typeof(IRecordGate).Assembly;
    private static readonly string AppDir = Path.Combine(VisibilityLists.Backend, "src", "DynamicModules.Application");
    private static readonly string WebDir = Path.Combine(VisibilityLists.Backend, "src", "DynamicModules.WebAPI");

    private static IEnumerable<(string Path, string Text)> Sources(string dir) =>
        Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(dir, f).Replace('\\', '/'), f))
            .Where(f => !f.Item1.StartsWith("bin/") && !f.Item1.StartsWith("obj/"))
            .Select(f => (f.Item1, File.ReadAllText(f.f)));

    /// <summary>兩邊的差異：漏列與多列各自列出，都空才算一致。</summary>
    internal static List<string> Diff(IEnumerable<string> actual, IEnumerable<string> listed)
    {
        var (a, l) = (actual.ToList(), listed.ToList());
        return [.. a.Except(l).Select(x => "沒列：" + x), .. l.Except(a).Select(x => "多列：" + x),
            .. l.GroupBy(x => x).Where(g => g.Count() > 1).Select(g => "重複：" + g.Key)];
    }

    // ── VG-01（VG-A1）讀取入口 ──

    [Fact]
    public void VG01_讀取入口走得到記錄repository就要在待遷移清單()
    {
        var reach = new RecordReach([App]);
        var entries = reach.Entries().ToList();
        Assert.True(entries.Count > 50, $"只找到 {entries.Count} 個讀取入口，掃描壞了");
        var found = entries.Select(t => (t.FullName, Path: reach.From(t).Repository)).Where(x => x.Path is not null).ToList();
        var diff = Diff(found.Select(x => x.FullName!), VisibilityLists.Readers().Select(r => r.Type));
        Assert.True(diff.Count == 0, "讀取入口清單不一致（新的入口請改用 IRecordGate）：\n" + string.Join('\n',
            diff.Select(d => d + "\t" + found.FirstOrDefault(f => d.EndsWith("：" + f.FullName)).Path)));
    }

    /// <summary>和待遷移清單分開檢查：入口在清單上也不能多拿一個清單外的服務定位器。</summary>
    [Fact]
    public void VG01_讀取入口走不到清單外的服務定位器()
    {
        var reach = new RecordReach([App]);
        var found = reach.Entries().SelectMany(t => reach.From(t).Locators).Distinct().ToList();
        Assert.True(found.Count == 0, "清單外的服務定位器：\n" + string.Join('\n', found));
    }

    [Fact]
    public void VG01_Controller只轉送請求_整個WebAPI不碰記錄repository()
    {
        string[] allowed = ["IMediator", "ISender", "ClientIpResolver", "AttachmentUploadTracker", "ISecondStepTicketCodec", "IConfiguration", "AuthSettings"];
        var sources = Sources(WebDir).ToList();
        Assert.Empty(sources.Where(s => s.Text.Contains(nameof(IRecordRepository))).Select(s => s.Path));
        var injected = sources.Where(s => s.Path.StartsWith("Controllers/")).SelectMany(s => ControllerInjections.Of(s.Text)).ToList();
        Assert.True(injected.Select(x => x.Controller).Distinct().Count() > 20, $"只找到 {injected.Count} 個 Controller 注入，掃描壞了");
        Assert.Empty(injected.Where(x => !allowed.Contains(x.Type)).Select(x => $"{x.Controller} 注入 {x.Type}"));
    }

    [Fact]
    public void VG01_Controller掃描涵蓋主要建構子_一般建構子與動作參數注入()
    {
        const string source = """
            public class PrimaryController(IMediator mediator, Dictionary<string, IServiceProvider> map) : ControllerBase { }
            [Route("x")]
            public partial class PlainController : ControllerBase
            {
                private readonly IRecordStore _store;
                public PlainController(
                    [FromKeyedServices("a")] Some.Space.IRecordStore store, ISender? sender = null)
                {
                    _store = store;
                }
                public IActionResult Get([FromServices] IClock clock, long id) => new PlainController(null!, null).Ok();
                public object Locate() => HttpContext.RequestServices.GetService(typeof(object));
            }
            """;
        Assert.Equal(
        [
            ("PrimaryController", "IMediator"), ("PrimaryController", "Dictionary"),
            ("PlainController", "IRecordStore"), ("PlainController", "ISender"), ("PlainController", "IClock"), ("PlainController", "RequestServices"),
        ], ControllerInjections.Of(source));
    }

    [Fact]
    public void VG01_展開工具抓得到直接注入_間接注入與服務定位器()
    {
        var reach = new RecordReach([App, typeof(VisibilityArchitectureTests).Assembly]);
        Assert.NotNull(reach.From(typeof(DirectReader)).Repository);
        Assert.NotNull(reach.From(typeof(IndirectReader)).Repository);
        Assert.Single(reach.From(typeof(LocatorReader)).Locators);
        // 已經走得到 repository 的入口（在待遷移清單上）再注入定位器，兩種都要收到，不因參數順序或深度漏掉
        var (repository, locators) = reach.From(typeof(ListedReaderWithLocators));
        Assert.NotNull(repository);
        Assert.Equal(["ListedReaderWithLocators → IServiceScopeFactory", "ListedReaderWithLocators → LocatorReader → IServiceProvider"], locators);
        Assert.Null(reach.From(typeof(GatedReader)).Repository);
        Assert.Empty(reach.From(typeof(GatedReader)).Locators);
    }

    private sealed class DirectReader(IRecordRepository records) { public object Used => records; }
    private interface IStep;
    private sealed class Step(IRecordRepository records) : IStep { public object Used => records; }
    private sealed class IndirectReader(IEnumerable<IStep> steps) { public object Used => steps; }
    private sealed class LocatorReader(IServiceProvider services) { public object Used => services; }
    private sealed class ListedReaderWithLocators(IRecordRepository records, IServiceScopeFactory scopes, LocatorReader locator) { public object Used => (records, scopes, locator); }
    private sealed class GatedReader(IRecordGate gate) { public object Used => gate; }

    [Fact]
    public void VG01_邊界型別的公開成員不回傳記錄_服務定位器清單沒有多列()
    {
        foreach (var t in RecordReach.Boundaries.Keys.Where(t => t.Assembly == App))
            Assert.Empty(t.GetMembers().SelectMany(Returned).Where(LeaksRecord).Select(r => $"{t.Name} 回傳 {r}"));
        Assert.All(RecordReach.Boundaries.Values.Concat(RecordReach.ServiceLocators.Values), r => Assert.False(string.IsNullOrWhiteSpace(r)));
        var holders = App.GetTypes().Where(t => t.GetConstructors().SelectMany(c => c.GetParameters())
            .Any(p => p.ParameterType == typeof(IServiceProvider) || p.ParameterType.Name == "IServiceScopeFactory")).Select(t => t.Name).ToHashSet();
        Assert.DoesNotContain(RecordReach.ServiceLocators.Keys, k => !holders.Contains(k));
    }

    /// <summary>關卡與守衛以外的停止點只回計算結果：回文字、回值、組回應、或收可改的字典（寫錯誤訊息）都不行。</summary>
    [Fact]
    public void VG01_計算型的停止點不組文字_不組回應_不改錯誤字典()
    {
        var calculators = RecordReach.Boundaries.Keys
            .Where(t => t.Assembly == App && t != typeof(IRecordGate) && t != typeof(DynamicModules.Application.Common.Security.IDynamicAccessGuard)).ToList();
        Assert.NotEmpty(calculators);
        Assert.Empty(calculators.SelectMany(SpeaksOut));
    }

    [Fact]
    public void VG01_計算型停止點的守衛抓得到回傳字串_值_回應與修改錯誤字典() =>
        Assert.Equal(
            ["ErrorsAsync", "InternalErrorsAsync", "InternalLabel", "Label", "ProtectedLabel", "RawValueAsync", "ResponseAsync", "Tuple"],
            SpeaksOut(typeof(TalkingCalculator)).Select(x => x.Split('.')[1]).Order(StringComparer.Ordinal));

    private sealed record Answer(long Id, IReadOnlyList<string> Lines);

    private class TalkingCalculator
    {
        public string Label(long id) => id.ToString();
        public Task<(int Scale, string Name)?> Tuple() => Task.FromResult<(int, string)?>(null);
        public Task<IReadOnlyList<Answer>> ResponseAsync() => Task.FromResult<IReadOnlyList<Answer>>([]);
        public Task<System.Text.Json.JsonElement?> RawValueAsync() => Task.FromResult<System.Text.Json.JsonElement?>(null);
        public Task ErrorsAsync(Dictionary<string, string[]> errors) => Task.CompletedTask;
        // 同一個組件裡都呼叫得到，所以 internal 也算
        internal string InternalLabel(long id) => id.ToString();
        internal Task InternalErrorsAsync(Dictionary<string, string[]> errors) => Task.CompletedTask;
        protected internal string ProtectedLabel(long id) => id.ToString();
        // 以下是合法的計算
        public Task<Dictionary<string, int>?> ScalesAsync(IReadOnlyDictionary<string, string[]> row) => Task.FromResult<Dictionary<string, int>?>(null);
        public Task<(int Scale, IReadOnlyList<long> Path)?> ResolveAsync() => Task.FromResult<(int, IReadOnlyList<long>)?>(null);
        public Task<bool> AllowsAsync(string key) => Task.FromResult(key.Length > 0);
        public static string Format(int scale) => scale.ToString();
        internal Task<(int Scale, long? SourceId)?> InternalResolveAsync() => Task.FromResult<(int, long?)?>(null);
        private string OwnUse(long id) => id.ToString();
        public int Used => OwnUse(1).Length;
    }

    private static IEnumerable<string> SpeaksOut(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.IsPublic || m.IsAssembly || m.IsFamilyOrAssembly)
            .Where(m => CarriesText(m.ReturnType, []) || m.GetParameters().Any(p => p.ParameterType.IsByRef || IsMutableDictionary(p.ParameterType)))
            .Select(m => $"{type.Name}.{m.Name}");

    private static bool IsMutableDictionary(Type t) =>
        t.GetInterfaces().Append(t).Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));

    /// <summary>帶得出文字或欄位值的型別；字典的鍵是欄位鍵，不算。自家型別往公開屬性裡找。</summary>
    private static bool CarriesText(Type t, HashSet<Type> seen)
    {
        if (t == typeof(string) || t == typeof(object) || t.Namespace == "System.Text.Json") return true;
        if (t.HasElementType) return CarriesText(t.GetElementType()!, seen);
        if (t.IsGenericType)
        {
            var args = t.GetGenericArguments();
            return (t.Name.Contains("Dictionary", StringComparison.Ordinal) ? args.Skip(1) : args).Any(a => CarriesText(a, seen));
        }
        return t.Namespace?.StartsWith("DynamicModules", StringComparison.Ordinal) == true && seen.Add(t)
            && t.GetProperties().Any(p => CarriesText(p.PropertyType, seen));
    }

    // ── VG-02（VG-A2、VG-A3）原始碼清單與凍結基準 ──

    [Fact]
    public void VG02_直接使用記錄repository的檔案都已分類()
    {
        var files = VisibilityLists.Files();
        var diff = Diff(Sources(AppDir).Where(s => s.Text.Contains(nameof(IRecordRepository)) || s.Text.Contains(nameof(IDeletionRepository.ListRecordsWithKeysAsync)))
            .Select(s => s.Path), files.Select(f => f.Path));
        Assert.True(diff.Count == 0, "檔案清單不一致：\n" + string.Join('\n', diff));
        Assert.All(files, f => Assert.True(f.Kind switch
        {
            "gate" or "execute" => f.Unit == "-",
            "pending" => Regex.IsMatch(f.Unit, "^U[1-6]$"),
            _ => false,
        }, $"{f.Path} 的分類或單元不對：{f.Kind}、{f.Unit}"));
        Assert.All(VisibilityLists.Readers(), r => Assert.Matches("^U[1-6]$", r.Unit));
    }

    /// <summary>
    /// 記錄 repository 以外還有哪些 repository 方法交得出記錄（含包在結果型別裡的）：新增一個就要決定它的呼叫檔案歸誰管。
    /// </summary>
    [Fact]
    public void VG02_其他交得出記錄的repository方法都已列管()
    {
        var domain = typeof(IRecordRepository).Assembly;
        var interfaces = domain.GetTypes().Where(t => t.IsInterface && t.Name.EndsWith("Repository")).ToList();
        Assert.True(interfaces.Count > 10, $"只找到 {interfaces.Count} 個 repository 介面，掃描壞了");
        bool Carries(Type t) => LeaksRecord(t) || t.GetGenericArguments().Any(Carries)
            // 結果型別包著記錄；實體的導覽屬性（RecordHistory.Record）不算，歷程查詢不載入它
            || t.Namespace == typeof(IRecordRepository).Namespace && t.GetProperties().Any(p => LeaksRecord(p.PropertyType));
        var found = interfaces.Where(t => t != typeof(IRecordRepository))
            .SelectMany(t => t.GetMethods().Where(m => Carries(m.ReturnType)).Select(m => $"{t.Name}.{m.Name}")).Distinct();
        Assert.Equal([
            // 呼叫的檔案在 record-repository-files.txt
            $"{nameof(IDeletionRepository)}.{nameof(IDeletionRepository.ListRecordsWithKeysAsync)}",
            // 已刪除記錄的批次與成員：呼叫的檔案都在 Dynamic/RecordService/Deleted，給人看的值經 RecordGate 的 ByIdsWithDeletedAsync
            $"{nameof(IRecordDeleteBatchRepository)}.{nameof(IRecordDeleteBatchRepository.ListAnyAsync)}",
            $"{nameof(IRecordDeleteBatchRepository)}.{nameof(IRecordDeleteBatchRepository.ListAsync)}",
            $"{nameof(IRecordDeleteBatchRepository)}.{nameof(IRecordDeleteBatchRepository.ListMembersAsync)}",
            // 只有報表執行用（下一條斷言），隨 ReportRunner.cs 在 U5 遷移
            $"{nameof(IReportQueryRepository)}.{nameof(IReportQueryRepository.ListNarrowedAsync)}",
        ], found.Order(StringComparer.Ordinal));
        Assert.Equal(["Dynamic/ReportService/ReportRunner.Sql.cs"],
            Sources(AppDir).Where(s => s.Text.Contains(nameof(IReportQueryRepository.ListNarrowedAsync))).Select(s => s.Path));
    }

    [Fact]
    public void VG02_待遷移只減不增()
    {
        var pending = VisibilityLists.Readers().Select(r => "reader:" + r.Type)
            .Concat(VisibilityLists.Files().Where(f => f.Kind == "pending").Select(f => "file:" + f.Path));
        Assert.Empty(pending.Except(VisibilityLists.Baseline()));
    }

    /// <summary>
    /// 關卡交給舊元件的原始記錄（U3 的過渡出口）：只有清單上的檔案能碰，換成收 <see cref="VisibleRecord"/> 之後刪列。
    /// 出口本身是 internal，套件外與 WebAPI 拿不到。
    /// </summary>
    [Fact]
    public void VG02_原始記錄出口只有清單上的檔案能用()
    {
        var files = VisibilityLists.SourceRows();
        var diff = Diff(Sources(AppDir).Where(s => Regex.IsMatch(s.Text, @"\bSourceRow\b")).Select(s => s.Path), files.Select(f => f.Path));
        Assert.True(diff.Count == 0, "原始記錄出口的使用檔不一致：\n" + string.Join('\n', diff));
        Assert.All(files, f => Assert.Matches("^(U[4-6]|-)$", f.Unit));
        foreach (var t in new[] { typeof(VisibleRecord), typeof(LocatedRecord) })
            Assert.True(t.GetProperty("SourceRow", BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!.IsAssembly, t.Name);
    }

    /// <summary>
    /// 寫入者剛寫的內容不套範圍（<see cref="IRecordGate.Written"/>）：只有新增、修改的回應與編輯等級能開，讀取路徑拿它就繞過資料範圍。
    /// 關卡的欄位、參數不論取什麼名字都算；<c>permit.Written</c> 是計畫輸出的寫入許可，不是關卡。
    /// </summary>
    [Fact]
    public void VG02_不套範圍的寫入回應只有三個檔案能開()
    {
        Assert.Equal([
            "Dynamic/RecordService/Commands/CreateRecord/CreateRecordHandler.cs",
            "Dynamic/RecordService/Commands/UpdateRecord/UpdateRecordHandler.cs",
            "Dynamic/RecordService/RecordEditAccess.cs",
        ], Sources(AppDir).Where(s => Regex.IsMatch(s.Text, @"(?<!\bpermit)\s*\.Written\(")).Select(s => s.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void VG02_刪一筆加一筆_漏列與多列都抓得到()
    {
        Assert.Equal(["沒列：c", "多列：a"], Diff(["b", "c"], ["a", "b"]));
        Assert.Equal(["重複：a"], Diff(["a"], ["a", "a"]));
        Assert.Empty(Diff(["a"], ["a"]));
    }

    // ── VG-A4 型別 ──

    [Fact]
    public void VGA4_看得到的記錄拿不到原始內容_也不能自己建()
    {
        Type[] types = [typeof(VisibleRecord), typeof(IModuleView), typeof(IRecordGate), typeof(RecordLookup), typeof(VisibleRows),
            typeof(VisiblePage), typeof(VisibleChildren), typeof(VisibleChild), typeof(LocatedRecord), typeof(LightRows), typeof(LightRow), typeof(FieldValue), typeof(Disclosed)];
        Assert.Empty(typeof(VisibleRecord).GetConstructors());
        Assert.Empty(typeof(LocatedRecord).GetConstructors());
        Assert.All(new[] { typeof(FieldValue), typeof(Disclosed) }, t => Assert.Empty(t.GetConstructors()));
        Assert.DoesNotContain(types.SelectMany(t => t.GetMembers()).SelectMany(Returned), LeaksRecord);
        Assert.DoesNotContain(types.SelectMany(t => t.GetMembers()), m => m.Name.Contains(nameof(Record.ValuesJson)));
        Assert.True(default(Disclosed).IsHidden);
        Assert.True(default(FieldValue).IsHidden);
    }

    [Fact]
    public void VGA4_只有事件排程進入內部執行()
    {
        Assert.DoesNotContain(typeof(ScheduledRun).GetMethods(), m => m.Name == "Enter");
        Assert.Equal(["Dynamic/EventService/Manual/EventScheduleJob.cs"], Sources(AppDir)
            .Where(s => Regex.IsMatch(s.Text, @"ScheduledRun>\(\)\s*\.Enter\(")).Select(s => s.Path));
        // 能碰到它的檔案只有這三個：定義、註冊、入口
        Assert.Equal(["Common/Visibility/ReaderContext.cs", "DependencyInjection.cs", "Dynamic/EventService/Manual/EventScheduleJob.cs"],
            Sources(AppDir).Where(s => s.Text.Contains(nameof(ScheduledRun))).Select(s => s.Path).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Sources(WebDir), s => s.Text.Contains(nameof(ScheduledRun)));
    }

    /// <summary>由讀者可能看不到的欄位推得的數字，訊息工廠只收 <see cref="Disclosed"/>：傳裸數字編不過（設計第 8 節 U1）。</summary>
    [Theory]
    [InlineData(typeof(ConversionMessages), nameof(ConversionMessages.BelowConverted), "percent")]
    [InlineData(typeof(ConversionMessages), nameof(ConversionMessages.OverSource), "percent")]
    [InlineData(typeof(TraceTotalMessages), nameof(TraceTotalMessages.OverMax), "limit")]
    [InlineData(typeof(TraceTotalMessages), nameof(TraceTotalMessages.HeaderOverMax), "limit")]
    [InlineData(typeof(TraceTotalMessages), nameof(TraceTotalMessages.BelowSources), "sources")]
    public void VGA4_訊息工廠的推得數字是可隱藏型別(Type messages, string factory, string parameter)
    {
        var overloads = messages.GetMethods().Where(m => m.Name == factory).ToList();
        Assert.NotEmpty(overloads);
        Assert.All(overloads, m => Assert.Equal(typeof(Disclosed), m.GetParameters().Single(p => p.Name == parameter).ParameterType));
    }

    private static IEnumerable<Type> Returned(MemberInfo m) => m switch
    {
        MethodInfo x => [x.ReturnType],
        PropertyInfo x => [x.PropertyType],
        FieldInfo x => [x.FieldType],
        _ => [],
    };

    private static bool LeaksRecord(Type t) =>
        t == typeof(Record) || (t.HasElementType && LeaksRecord(t.GetElementType()!)) || t.GetGenericArguments().Any(LeaksRecord);
}
