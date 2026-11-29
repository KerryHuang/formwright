using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 狀態機的取消類狀態經設計器存檔（pb1 設計 D-04、D-05；驗收 PB1-18、PB1-19）：取消類必須唯讀、不能是起始狀態；
/// 狀態上有未刪除記錄時不能改取消類旗標，沒有記錄（含只有已刪除的記錄）時可以改，重讀狀態機帶 cancelled。
/// </summary>
[Trait("Category", "Postgres")]
public class WorkflowCancelledApiTests : IClassFixture<TestApp>
{
    private const string NotReadOnly = "取消類狀態必須同時是唯讀狀態";
    private const string InitialCancelled = "起始狀態不能是取消類狀態";
    private const string HasRecords = "這個狀態已有記錄，不能變更取消類設定；請先把記錄移出這個狀態";

    private readonly HttpClient _admin;

    public WorkflowCancelledApiTests(TestApp app) => _admin = app.AsUser("admin");

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<long> Option(long fieldId, string label) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    private sealed record Doc(string Key, string Title, string Status, long StatusId, long Draft, long Void);

    private async Task<Doc> Setup()
    {
        var key = await CreateModule(_admin);
        var status = await AddField(_admin, key, "enum");
        var draft = await Option(status.Id, "草稿");
        var @void = await Option(status.Id, "作廢");
        await Activate(_admin, key);
        return new Doc(key, await TitleKey(_admin, key), status.Key, status.Id, draft, @void);
    }

    private Task<HttpResponseMessage> Save(Doc d, bool voidReadOnly, bool voidCancelled, long? initial = null) =>
        _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/workflow", new
        {
            statusFieldId = d.StatusId, initialOptionId = initial ?? d.Draft,
            states = new object[] { new { optionId = d.Draft }, new { optionId = d.Void, readOnly = voidReadOnly, cancelled = voidCancelled } },
            transitions = new[] { new { from = d.Draft, to = d.Void, groupIds = Array.Empty<long>() } }
        });

    private static async Task<string[]> Errors(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateArray().Select(e => e.GetString()!)).ToArray();
    }

    /// <summary>新增一筆記錄並轉到作廢，回記錄 Id。</summary>
    private async Task<long> RecordInVoid(Doc d)
    {
        var created = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{d.Key}/records",
            new { values = new Dictionary<string, object> { [d.Title] = "t" } }));
        var id = created.GetProperty("id").GetInt64();
        var moved = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object> { [d.Status] = $"opt_{d.Void}" }, rowVersion = created.GetProperty("rowVersion").GetString()
        });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        return id;
    }

    private async Task<bool> VoidCancelled(Doc d)
    {
        var wf = await JsonOf(await _admin.GetAsync($"{Base}/modules/{d.Key}/workflow"));
        return wf.GetProperty("states").EnumerateArray().Single(s => s.GetProperty("optionId").GetInt64() == d.Void)
            .GetProperty("cancelled").GetBoolean();
    }

    [Fact]
    public async Task SaveWorkflow_CancelledWithoutReadOnly_Returns400()
    {
        var d = await Setup();
        (await Errors(await Save(d, voidReadOnly: false, voidCancelled: true))).Should().Contain(NotReadOnly);
    }

    [Fact]
    public async Task SaveWorkflow_InitialStateCancelled_Returns400()
    {
        var d = await Setup();
        (await Errors(await Save(d, voidReadOnly: true, voidCancelled: true, initial: d.Void))).Should().Contain(InitialCancelled);
    }

    [Fact]
    public async Task SaveWorkflow_ToggleCancelledWithRecords_Returns400()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await RecordInVoid(d);

        // PB1-18：關掉取消類
        (await Errors(await Save(d, voidReadOnly: true, voidCancelled: false))).Should().Contain(HasRecords);
        (await VoidCancelled(d)).Should().BeTrue();
    }

    [Fact]
    public async Task SaveWorkflow_TurnOnCancelledWithRecords_Returns400()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: false)).StatusCode.Should().Be(HttpStatusCode.OK);
        await RecordInVoid(d);

        (await Errors(await Save(d, voidReadOnly: true, voidCancelled: true))).Should().Contain(HasRecords);
        (await VoidCancelled(d)).Should().BeFalse();
        // 不改旗標的存檔照常可以
        (await Save(d, voidReadOnly: true, voidCancelled: false)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SaveWorkflow_ToggleCancelledNoRecords_Persists()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: false)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await VoidCancelled(d)).Should().BeFalse();

        // PB1-19
        var res = await Save(d, voidReadOnly: true, voidCancelled: true);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await VoidCancelled(d)).Should().BeTrue();
    }

    [Fact]
    public async Task SaveWorkflow_ToggleCancelled_DeletedRecordsDoNotCount()
    {
        var d = await Setup();
        // 作廢先不唯讀，記錄停在作廢時才刪得掉
        (await Save(d, voidReadOnly: false, voidCancelled: false)).StatusCode.Should().Be(HttpStatusCode.OK);
        var id = await RecordInVoid(d);
        var version = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("rowVersion").GetString();
        (await _admin.DeleteAsync($"{Base}/records/{id}?rowVersion={version}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await Save(d, voidReadOnly: true, voidCancelled: true);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await VoidCancelled(d)).Should().BeTrue();
    }

    [Fact]
    public async Task SaveWorkflow_RemoveCancelledStateWithRecords_Returns400()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await RecordInVoid(d);

        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/workflow", new
        {
            statusFieldId = d.StatusId, initialOptionId = d.Draft,
            states = new object[] { new { optionId = d.Draft } }, transitions = Array.Empty<object>()
        });
        (await Errors(res)).Should().Contain(HasRecords);
        (await VoidCancelled(d)).Should().BeTrue();
    }

    [Fact]
    public async Task SaveWorkflow_ChangeStatusFieldWithCancelledRecords_Returns400()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await RecordInVoid(d);
        var other = await AddField(_admin, d.Key, "enum");
        var open = await Option(other.Id, "開啟");

        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{d.Key}/workflow", new
        {
            statusFieldId = other.Id, initialOptionId = open,
            states = new object[] { new { optionId = open } }, transitions = Array.Empty<object>()
        });
        (await Errors(res)).Should().Contain(HasRecords);
        (await VoidCancelled(d)).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteWorkflow_WithCancelledRecords_Returns400()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await RecordInVoid(d);

        // 刪掉狀態機等於所有記錄都不再是取消類：取消單會重新佔量，照 D-05 擋
        (await Errors(await _admin.DeleteAsync($"{Base}/modules/{d.Key}/workflow"))).Should().Contain(HasRecords);
        (await VoidCancelled(d)).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteWorkflow_NoCancelledRecords_Succeeds()
    {
        var d = await Setup();
        (await Save(d, voidReadOnly: true, voidCancelled: true)).StatusCode.Should().Be(HttpStatusCode.OK);
        await _admin.PostAsJsonAsync($"{Base}/modules/{d.Key}/records", new { values = new Dictionary<string, object> { [d.Title] = "t" } });

        var res = await _admin.DeleteAsync($"{Base}/modules/{d.Key}/workflow");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await _admin.GetAsync($"{Base}/modules/{d.Key}/workflow")).StatusCode.Should().NotBe(HttpStatusCode.OK);
    }
}
