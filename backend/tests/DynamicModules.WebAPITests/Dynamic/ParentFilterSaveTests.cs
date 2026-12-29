using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using DynamicModules.WebAPITests.Dynamic.Mcp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>rf1 RF-04～RF-06：存檔時下層必須屬於本單的上層；畫面、匯入、MCP、轉換都經同一條寫入管線。</summary>
[Trait("Category", "Postgres")]
public class ParentFilterSaveTests : IDisposable
{
    private readonly ParentFilterRig _rig = new(NewApp());
    private long _alpha, _beta, _a1, _a2, _b1;

    public void Dispose() => _rig.Dispose();

    private async Task Seed()
    {
        await _rig.Open();
        await _rig.SetStandardFilters();
        _alpha = await _rig.CreateFirm("甲公司");
        _beta = await _rig.CreateFirm("乙公司");
        _a1 = await _rig.CreatePerson("甲一", _alpha);
        _a2 = await _rig.CreatePerson("甲二", _alpha);
        _b1 = await _rig.CreatePerson("乙一", _beta);
    }

    private const string Mismatch = "聯絡人必須屬於本單的客戶";

    private static async Task<Dictionary<string, string[]>> Errors(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject()
            .ToDictionary(e => e.Name, e => e.Value.EnumerateArray().Select(x => x.GetString()!).ToArray());
    }

    private static async Task Is(HttpStatusCode status, HttpResponseMessage res) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task<int> Count(string module) =>
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{module}/records/light"))).GetProperty("total").GetInt32();

    [Fact]
    public async Task Create_RejectsAChildOfAnotherParent_AndWritesNothing()
    {
        await Seed();
        var contact = await _rig.Key("pick-order", "聯絡人");

        (await Errors(await _rig.Post("pick-order", await _rig.Order("錯", _alpha, _b1))))[contact].Should().Equal(Mismatch);
        (await Errors(await _rig.Post("pick-order", await _rig.Order("沒有客戶", null, _b1))))[contact].Should().Equal(Mismatch);
        (await Count("pick-order")).Should().Be(0);

        await Is(HttpStatusCode.Created, await _rig.Post("pick-order", await _rig.Order("對", _beta, _b1)));
        await Is(HttpStatusCode.Created, await _rig.Post("pick-order", await _rig.Order("不填聯絡人", _alpha, null)));
        await Is(HttpStatusCode.Created, await _rig.Post("pick-order", await _rig.Order("都不填", null, null)));
    }

    [Fact]
    public async Task Message_FollowsTheRequestLocale()
    {
        await Seed();
        var english = _rig.App.AsUser();
        english.DefaultRequestHeaders.Add("X-Locale", "en-US");
        var errors = await Errors(await _rig.Post("pick-order", await _rig.Order("wrong", _alpha, _b1), client: english));
        errors[await _rig.Key("pick-order", "聯絡人")].Single().Should().Contain("must belong to this record's");
    }

    [Fact]
    public async Task UnchangedOldValues_AreNotRechecked()
    {
        await Seed();
        var order = await _rig.Create("pick-order", await _rig.Order("舊單", _alpha, _a1));
        await Is(HttpStatusCode.OK, await _rig.Put(_a1, new() { [await _rig.Key("pick-person", "所屬公司")] = _beta }));

        await Is(HttpStatusCode.OK, await _rig.Put(order, new() { [await _rig.Key("pick-order", "備註")] = "改備註" }));
        // 畫面存檔會把沒改的值一起送回來
        var resend = await _rig.Order("舊單", _alpha, _a1);
        resend[await _rig.Key("pick-order", "備註")] = "再改一次";
        await Is(HttpStatusCode.OK, await _rig.Put(order, resend));
        await Is(HttpStatusCode.OK, await _rig.Put(order, new() { [await _rig.Key("pick-order", "聯絡人")] = _a2 }));
        // 一改回已經搬走的那位就擋
        await Errors(await _rig.Put(order, new() { [await _rig.Key("pick-order", "聯絡人")] = _a1 }));
    }

    [Fact]
    public async Task ChangingOnlyTheParent_RechecksTheChild()
    {
        await Seed();
        var order = await _rig.Create("pick-order", await _rig.Order("單", _alpha, _a1));
        var customer = await _rig.Key("pick-order", "客戶");
        var contact = await _rig.Key("pick-order", "聯絡人");

        (await Errors(await _rig.Put(order, new() { [customer] = _beta })))[contact].Should().Equal(Mismatch);
        await Errors(await _rig.Put(order, new() { [customer] = null }));
        await Is(HttpStatusCode.OK, await _rig.Put(order, new() { [customer] = _beta, [contact] = _b1 }));
        await Is(HttpStatusCode.OK, await _rig.Put(order, new() { [customer] = _alpha, [contact] = null }));
    }

    [Fact]
    public async Task DetailRows_FollowTheHeader()
    {
        await Seed();
        var note = await _rig.Key("pick-row", "品項說明");
        var receiver = await _rig.Key("pick-row", "收件人");
        object Rows(params object[] rows) => new Dictionary<string, object> { ["pick-row"] = rows };
        object Row(string text, long person) => new { values = new Dictionary<string, object?> { [note] = text, [receiver] = person } };

        (await Errors(await _rig.Post("pick-order", await _rig.Order("明細錯", _alpha, null), Rows(Row("一", _a1), Row("二", _b1)))))
            .Should().ContainKey($"details.pick-row[1].{receiver}").WhoseValue.Should().Equal("收件人必須屬於本單的客戶");
        (await Count("pick-order")).Should().Be(0);

        var created = await _rig.Post("pick-order", await _rig.Order("明細對", _alpha, null), Rows(Row("一", _a1), Row("二", _a2)));
        await Is(HttpStatusCode.Created, created);
        var order = await JsonOf(created);
        var id = order.GetProperty("id").GetInt64();
        var rows = order.GetProperty("details").GetProperty("pick-row").EnumerateArray().ToList();
        object Change(JsonElement row, long? person = null, bool delete = false) => new Dictionary<string, object?>
        {
            ["id"] = row.GetProperty("id").GetInt64(), ["rowVersion"] = row.GetProperty("rowVersion").GetString(), ["_delete"] = delete,
            ["values"] = person is null ? null : new Dictionary<string, object?> { [receiver] = person }
        };
        var customer = await _rig.Key("pick-order", "客戶");

        // 表頭沒變：新增一列照樣驗
        await Errors(await _rig.Put(id, [], Rows(Row("三", _b1))));
        // 只改表頭客戶：沒送上來的既有列也要驗
        (await Errors(await _rig.Put(id, new() { [customer] = _beta })))
            .Should().ContainKey("details.pick-row").WhoseValue.Should().Contain("收件人必須屬於本單的客戶");
        // 改一列、漏一列：仍擋
        await Errors(await _rig.Put(id, new() { [customer] = _beta }, Rows(Change(rows[0], _b1))));
        // 一列改成新客戶的人、另一列刪掉：成功
        await Is(HttpStatusCode.OK, await _rig.Put(id, new() { [customer] = _beta }, Rows(Change(rows[0], _b1), Change(rows[1], delete: true))));
    }

    [Fact]
    public async Task Import_GoesThroughTheSameCheck()
    {
        await Seed();
        StringContent Csv(string contact) => new($"主旨,客戶,聯絡人\r\n匯入單,甲公司,{contact}\r\n", Encoding.UTF8, "text/csv");
        MultipartFormDataContent Upload(string contact)
        {
            var file = Csv(contact);
            file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            return new MultipartFormDataContent { { file, "file", "import.csv" } };
        }
        var bad = await _rig.Admin.PostAsync($"{Base}/modules/pick-order/import?commit=true", Upload("乙一"));
        (await Errors(bad)).Values.SelectMany(x => x).Should().Contain(Mismatch);
        (await Count("pick-order")).Should().Be(0);

        var good = await _rig.Admin.PostAsync($"{Base}/modules/pick-order/import?commit=true", Upload("甲一"));
        good.IsSuccessStatusCode.Should().BeTrue(await good.Content.ReadAsStringAsync());
        (await Count("pick-order")).Should().Be(1);
    }

    [Fact]
    public async Task Mcp_CreateRecord_GoesThroughTheSameCheck()
    {
        await Seed();
        EnableMcp(_rig.App);
        EnsureUser(_rig.App, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        foreach (var module in new[] { "pick-firm", "pick-person", "pick-order" }) _rig.App.GrantBusinessGroups(module);
        await using var mcp = await ConnectAsync(_rig.App,
            IssueToken(_rig.App, "sales01", McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);
        async Task<JsonElement> Create(long contact) => (await mcp.CallToolAsync("create_record", new Dictionary<string, object?>
        {
            ["moduleKey"] = "pick-order", ["idempotencyKey"] = "k-" + Guid.NewGuid().ToString("N"),
            ["values"] = await _rig.Order("AI 建單", _alpha, contact)
        })).StructuredContent!.Value;

        var bad = await Create(_b1);
        bad.TryGetProperty("error", out _).Should().BeTrue(bad.GetRawText());
        bad.GetRawText().Should().Contain(await _rig.Key("pick-order", "聯絡人"));
        System.Text.RegularExpressions.Regex.Unescape(bad.GetRawText()).Should().Contain(Mismatch);
        (await Count("pick-order")).Should().Be(0);

        var good = await Create(_a1);
        good.TryGetProperty("error", out _).Should().BeFalse(good.GetRawText());
        (await Count("pick-order")).Should().Be(1);
    }

    [Fact]
    public async Task Conversion_CopiesBothValues_AndLaterEditsAreChecked()
    {
        await Seed();
        var order = await _rig.Create("pick-order", await _rig.Order("轉單", _alpha, _a1));
        var url = $"{Base}/records/{order}/conversions/pick-order-to-pickup/convert";
        var converted = await _rig.Admin.PostAsJsonAsync(url, new { });
        converted.IsSuccessStatusCode.Should().BeTrue(await converted.Content.ReadAsStringAsync());
        (await Count("pick-pickup")).Should().Be(1);
        var pickup = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/pick-pickup/records/light")))
            .GetProperty("items")[0].GetProperty("key").GetString()!;
        var record = await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{pickup}"));
        var customer = await _rig.Key("pick-pickup", "提貨客戶");
        record.GetRawText().Should().Contain(customer, await converted.Content.ReadAsStringAsync());
        var contact = await _rig.Key("pick-pickup", "提貨人");
        record.GetProperty("values").GetProperty(customer).GetInt64().Should().Be(_alpha);
        record.GetProperty("values").GetProperty(contact).GetInt64().Should().Be(_a1);
        (await JsonOf(converted)).GetProperty("notices").GetArrayLength().Should().Be(0);
        (await Errors(await _rig.Put(long.Parse(pickup), new() { [contact] = _b1 })))[contact].Should().Equal("提貨人必須屬於本單的提貨客戶");
    }

    [Fact]
    public async Task BrokenConfiguration_BlocksChanges_ButNotUntouchedRecords()
    {
        await Seed();
        var order = await _rig.Create("pick-order", await _rig.Order("單", _alpha, _a1));
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status", new { status = "inactive" }));
        var contact = await _rig.Key("pick-order", "聯絡人");

        await Is(HttpStatusCode.OK, await _rig.Put(order, new() { [await _rig.Key("pick-order", "備註")] = "照常" }));
        (await Errors(await _rig.Put(order, new() { [contact] = _a2 })))[contact].Single().Should().Contain("上層過濾設定已失效");
        await Is(HttpStatusCode.OK, await _rig.Put(order, new() { [contact] = null }));
    }

    /// <summary>R4：看不到的欄位，名稱不能出現在整個回應裡；照樣擋。</summary>
    private static async Task<Dictionary<string, string[]>> BlockedWithout(HttpResponseMessage res, string hiddenLabel)
    {
        var errors = await Errors(res);
        System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync()).Should().NotContain(hiddenLabel);
        return errors;
    }

    private async Task<HttpClient> Sales(string module, params string[] hidden)
    {
        await _rig.GrantSales("pick-firm");
        await _rig.GrantSales("pick-person");
        await _rig.GrantSales("pick-order");
        await _rig.GrantSales(module, hidden);
        return _rig.App.AsUser("sales01");
    }

    [Fact]
    public async Task Message_DoesNotNameAHiddenParent()
    {
        await Seed();
        var sales = await Sales("pick-order", "客戶");
        var values = await _rig.Order("看不到客戶", null, _b1);
        var errors = await BlockedWithout(await _rig.Post("pick-order", values, client: sales), "客戶");
        errors[await _rig.Key("pick-order", "聯絡人")].Single().Should().StartWith("聯絡人");
    }

    [Fact]
    public async Task Message_DoesNotNameAHiddenChild()
    {
        await Seed();
        var order = await _rig.Create("pick-order", await _rig.Order("看不到聯絡人", _alpha, _a1));
        var sales = await Sales("pick-order", "聯絡人");
        var customer = await _rig.Key("pick-order", "客戶");
        async Task<HttpResponseMessage> Change()
        {
            var current = await JsonOf(await sales.GetAsync($"{Base}/records/{order}"));
            return await sales.PutAsJsonAsync($"{Base}/records/{order}",
                new { values = new Dictionary<string, object?> { [customer] = _beta }, rowVersion = current.GetProperty("rowVersion").GetString() });
        }
        (await BlockedWithout(await Change(), "聯絡人")).Should().ContainKey("_record");
        // 設定失效的訊息同一條規則
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status", new { status = "inactive" }));
        (await BlockedWithout(await Change(), "聯絡人"))["_record"].Single().Should().Contain("已失效");
    }

    [Fact]
    public async Task Message_OnADetailRow_DoesNotNameAHiddenHeaderField()
    {
        await Seed();
        var sales = await Sales("pick-order", "客戶");
        var receiver = await _rig.Key("pick-row", "收件人");
        var rows = new Dictionary<string, object> { ["pick-row"] = new[] { new { values = new Dictionary<string, object?> { [receiver] = _b1 } } } };
        var errors = await BlockedWithout(await _rig.Post("pick-order", await _rig.Order("明細", null, null), rows, sales), "客戶");
        errors[$"details.pick-row[0].{receiver}"].Single().Should().StartWith("收件人");
    }

    /// <summary>R2：轉換時明確送 null 的下層不再從來源複製。</summary>
    [Fact]
    public async Task Conversion_AnExplicitNull_LeavesTheOptionalChildEmpty()
    {
        await Seed();
        var order = await _rig.Create("pick-order", await _rig.Order("轉單", _alpha, _a1));
        await Is(HttpStatusCode.OK, await _rig.Put(_a1, new() { [await _rig.Key("pick-person", "所屬公司")] = _beta }));
        var contact = await _rig.Key("pick-pickup", "提貨人");
        var converted = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{order}/conversions/pick-order-to-pickup/convert",
            new { values = new Dictionary<string, object?> { [contact] = null } });
        await Is(HttpStatusCode.Created, converted);
        var values = (await JsonOf(converted)).GetProperty("values");
        (values.TryGetProperty(contact, out var v) && v.ValueKind != JsonValueKind.Null).Should().BeFalse();
        values.GetProperty(await _rig.Key("pick-pickup", "提貨客戶")).GetInt64().Should().Be(_alpha);
    }

    [Fact]
    public async Task Approval_ChangingAnEditableParent_BlocksAMismatchedChild()
    {
        await Seed();
        var status = await AddField(_rig.Admin, "pick-order", "enum");
        async Task<long> Option(string label) => (await JsonOf(await _rig.Admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
            new { label = Zh(label), color = (string?)null }))).GetProperty("id").GetInt64();
        var draft = await Option("草稿");
        var done = await Option("已核准");
        var order = await _rig.Create("pick-order", await _rig.Order("簽核", _alpha, _a1));
        object Workflow(bool approval) => new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = done } },
            transitions = new[] { new { from = draft, to = done, groupIds = Array.Empty<long>(), approval = approval ? new { required = true, noMatch = "block" } : null } }
        };
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/modules/pick-order/workflow", Workflow(false)));
        await _rig.GrantSales("pick-order");
        var flow = await _rig.Admin.PostAsJsonAsync($"{Base}/approval-flows?module=pick-order", new
        {
            key = "f-pick", name = Zh("流程"), toOptionId = done, priority = 1, active = true,
            definition = new
            {
                shape = "sequence",
                stages = new[]
                {
                    new
                    {
                        code = "lead", name = Zh("主管"), approvers = new { source = "users", userIds = new[] { "sales01" } }, mode = "any",
                        editableFields = new[] { await _rig.Id("pick-order", "客戶") }, onEmpty = "fallback"
                    }
                }
            }
        });
        await Is(HttpStatusCode.Created, flow);
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/modules/pick-order/workflow", Workflow(true)));
        var record = await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{order}"));
        var submitted = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{order}/approval/submit",
            new { to = done, recordRowVersion = record.GetProperty("rowVersion").GetString() });
        submitted.IsSuccessStatusCode.Should().BeTrue(await submitted.Content.ReadAsStringAsync());
        async Task<JsonElement> Current() => (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{order}/approval"))).GetProperty("current");
        var current = await Current();
        var task = current.GetProperty("stages")[0].GetProperty("tasks")[0].GetProperty("id").GetInt64();
        var customer = await _rig.Key("pick-order", "客戶");

        Task<HttpResponseMessage> Approve() => _rig.App.AsUser("sales01").PostAsJsonAsync($"{Base}/approval-tasks/{task}/approve",
            new { rowVersion = current.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?> { [customer] = _beta } });
        // 簽核人讀不到客戶所在的模組：和他自己存檔一樣不能選（vg1 設計 §7.3）；讀得到之後才輪到上層過濾
        (await Errors(await Approve())).Values.SelectMany(x => x).Should().Equal("參照的資料不存在或無權選取");
        await _rig.GrantSales("pick-firm");
        (await Errors(await Approve())).Values.SelectMany(x => x).Should().Contain(Mismatch);
        (await Current()).GetProperty("status").GetString().Should().Be("pending");
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{order}"))).GetProperty("values").GetProperty(customer).GetInt64().Should().Be(_alpha);
    }

    /// <summary>pb2 D-14：沖銷照原分錄複製，不重驗上層過濾（表頭與明細都是）；一般新增照常擋。</summary>
    [Fact]
    public async Task Reversal_CopiesTheOriginal_EvenWhenTheRelationChanged()
    {
        await Seed();
        var reversal = await AddField(_rig.Admin, "pick-order", "reference", new { refTarget = new { kind = "module", key = "pick-order" }, readOnly = true });
        var quantity = await AddField(_rig.Admin, "pick-order", "decimal");
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/modules/pick-order/ledger",
            new { reversalFieldId = reversal.Id, negate = new[] { quantity.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }));
        var values = await _rig.Order("分錄", _alpha, _a1);
        values[quantity.Key] = 3;
        var receiver = await _rig.Key("pick-row", "收件人");
        var order = await JsonOf(await _rig.Post("pick-order", values,
            new Dictionary<string, object> { ["pick-row"] = new[] { new { values = new Dictionary<string, object?> { [receiver] = _a2 } } } }));
        var company = await _rig.Key("pick-person", "所屬公司");
        await Is(HttpStatusCode.OK, await _rig.Put(_a1, new() { [company] = _beta }));
        await Is(HttpStatusCode.OK, await _rig.Put(_a2, new() { [company] = _beta }));

        var reversed = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{order.GetProperty("id").GetInt64()}/reverse", new { });

        await Is(HttpStatusCode.Created, reversed);
        var body = await JsonOf(reversed);
        var stored = body.GetProperty("values");
        stored.GetProperty(await _rig.Key("pick-order", "客戶")).GetInt64().Should().Be(_alpha);
        stored.GetProperty(await _rig.Key("pick-order", "聯絡人")).GetInt64().Should().Be(_a1);
        stored.GetProperty(quantity.Key).GetDecimal().Should().Be(-3);
        body.GetProperty("details").GetProperty("pick-row")[0].GetProperty("values").GetProperty(receiver).GetInt64().Should().Be(_a2);
        (await Count("pick-order")).Should().Be(2);
        // 一般新增沒有因此放寬
        (await Errors(await _rig.Post("pick-order", await _rig.Order("照常擋", _alpha, _a1))))[await _rig.Key("pick-order", "聯絡人")]
            .Should().Equal(Mismatch);
    }

    /// <summary>PB2-22：沖銷時自己在 values 指定的聯絡人不能蓋掉原值，不產生沖銷紀錄。</summary>
    [Fact]
    public async Task Reversal_OverrideReferenceValue_Rejected()
    {
        await Seed();
        await SetOrderLedger();
        var created = await _rig.Post("pick-order", await _rig.Order("分錄二", _alpha, _a1));
        await Is(HttpStatusCode.Created, created);
        var order = (await JsonOf(created)).GetProperty("id").GetInt64();
        await Is(HttpStatusCode.OK, await _rig.Put(_a1, new() { [await _rig.Key("pick-person", "所屬公司")] = _beta }));
        var contact = await _rig.Key("pick-order", "聯絡人");

        var errors = await Errors(await _rig.Admin.PostAsJsonAsync($"{Base}/records/{order}/reverse",
            new { values = new Dictionary<string, object?> { [contact] = _b1 } }));

        errors.Should().ContainSingle().Which.Key.Should().Be($"values.{contact}");
        errors[$"values.{contact}"].Should().Equal("沖銷必須精確抵銷原紀錄，這個欄位不能覆寫；只能覆寫說明性欄位（文字、日期、布林、附件等）");
        (await Count("pick-order")).Should().Be(1);
    }

    /// <summary>訂貨單設成流水帳（沖銷欄位唯讀、數量取負號）。</summary>
    private async Task SetOrderLedger()
    {
        var reversal = await AddField(_rig.Admin, "pick-order", "reference", new { refTarget = new { kind = "module", key = "pick-order" }, readOnly = true });
        var quantity = await AddField(_rig.Admin, "pick-order", "decimal");
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/modules/pick-order/ledger",
            new { reversalFieldId = reversal.Id, negate = new[] { quantity.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }));
    }

    private object Receivers(string key, long person) =>
        new Dictionary<string, object> { ["pick-row"] = new[] { new { values = new Dictionary<string, object?> { [key] = person } } } };

    private static bool HasValue(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null;

    private async Task<JsonElement> StoredValues(long id) =>
        (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");

    private static Task<HttpResponseMessage> Reverse(HttpClient client, long id, object? body = null) =>
        client.PostAsJsonAsync($"{Base}/records/{id}/reverse", body ?? new { });

    /// <summary>#172：操作者看不到的上層欄位照抄原值，聯絡人之後換了公司也沖得掉；回應照欄位權限遮罩。</summary>
    [Theory]
    [InlineData(false)] // 同一筆的上層
    [InlineData(true)]  // 明細依表頭的上層
    public async Task Reversal_WithAParentTheOperatorCannotSee_CopiesIt(bool onDetailRow)
    {
        await Seed();
        await SetOrderLedger();
        var receiver = await _rig.Key("pick-row", "收件人");
        var contact = await _rig.Key("pick-order", "聯絡人");
        var customer = await _rig.Key("pick-order", "客戶");
        var created = await _rig.Post("pick-order", await _rig.Order("分錄", _alpha, onDetailRow ? null : _a1),
            onDetailRow ? Receivers(receiver, _a2) : null);
        await Is(HttpStatusCode.Created, created);
        var order = (await JsonOf(created)).GetProperty("id").GetInt64();
        await Is(HttpStatusCode.OK, await _rig.Put(onDetailRow ? _a2 : _a1, new() { [await _rig.Key("pick-person", "所屬公司")] = _beta }));
        var sales = await Sales("pick-order", "客戶");

        var reversed = await Reverse(sales, order);

        await Is(HttpStatusCode.Created, reversed);
        var body = await JsonOf(reversed);
        body.GetProperty("values").TryGetProperty(customer, out _).Should().BeFalse();
        body.GetProperty("references").TryGetProperty(customer, out _).Should().BeFalse();
        System.Text.RegularExpressions.Regex.Unescape(body.GetRawText()).Should().NotContain("甲公司");
        var id = body.GetProperty("id").GetInt64();
        var stored = await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}"));
        stored.GetProperty("values").GetProperty(customer).GetInt64().Should().Be(_alpha);
        if (onDetailRow)
            stored.GetProperty("details").GetProperty("pick-row")[0].GetProperty("values").GetProperty(receiver).GetInt64().Should().Be(_a2);
        else stored.GetProperty("values").GetProperty(contact).GetInt64().Should().Be(_a1);
    }

    /// <summary>#172：看不到的欄位照抄原值，請求的 values 蓋不掉。</summary>
    [Theory]
    [InlineData("客戶", "沖銷必須精確抵銷原紀錄，這個欄位不能覆寫；只能覆寫說明性欄位（文字、日期、布林、附件等）")]
    [InlineData("備註", "沒有權限修改這個欄位")]
    public async Task Reversal_CannotOverrideAHiddenField(string label, string message)
    {
        await Seed();
        await SetOrderLedger();
        var key = await _rig.Key("pick-order", label);
        var values = await _rig.Order("分錄", _alpha, _a1);
        var memo = await _rig.Key("pick-order", "備註");
        values[memo] = "內部備註";
        var order = await _rig.Create("pick-order", values);
        var sales = await Sales("pick-order", label);

        var errors = await Errors(await Reverse(sales, order,
            new { values = new Dictionary<string, object?> { [key] = label == "客戶" ? _beta : "改掉" } }));

        errors[$"values.{key}"].Should().Equal(message);
        (await Count("pick-order")).Should().Be(1);

        var reversed = await Reverse(sales, order);
        await Is(HttpStatusCode.Created, reversed);
        var body = await JsonOf(reversed);
        body.GetProperty("values").TryGetProperty(key, out _).Should().BeFalse();
        var stored = await StoredValues(body.GetProperty("id").GetInt64());
        stored.GetProperty(memo).GetString().Should().Be("內部備註");
        stored.GetProperty(await _rig.Key("pick-order", "客戶")).GetInt64().Should().Be(_alpha);
    }

    /// <summary>明細模組的動作權限沿用表頭，這裡只能設欄位隱藏。</summary>
    private async Task HideRowField(string label)
    {
        var salesId = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/modules/pick-row/permissions", new
        {
            groups = Array.Empty<object>(), users = Array.Empty<object>(),
            fields = new[] { new { fieldId = await _rig.Id("pick-row", label), groupId = salesId, access = "hidden" } },
            options = Array.Empty<object>()
        }));
    }

    /// <summary>#172：看不到的明細欄位同樣照抄、回應不帶。</summary>
    [Fact]
    public async Task Reversal_CopiesAHiddenDetailField()
    {
        await Seed();
        await SetOrderLedger();
        var receiver = await _rig.Key("pick-row", "收件人");
        var created = await _rig.Post("pick-order", await _rig.Order("分錄", _alpha, _a1), Receivers(receiver, _a2));
        await Is(HttpStatusCode.Created, created);
        var order = (await JsonOf(created)).GetProperty("id").GetInt64();
        var sales = await Sales("pick-order");
        await HideRowField("收件人");

        var reversed = await Reverse(sales, order);

        await Is(HttpStatusCode.Created, reversed);
        var body = await JsonOf(reversed);
        body.GetProperty("details").GetProperty("pick-row")[0].GetProperty("values").TryGetProperty(receiver, out _).Should().BeFalse();
        var stored = await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{body.GetProperty("id").GetInt64()}"));
        stored.GetProperty("details").GetProperty("pick-row")[0].GetProperty("values").GetProperty(receiver).GetInt64().Should().Be(_a2);
    }

    /// <summary>#172：看不到的參照欄位照抄時，不看操作者讀不讀得到目標模組。</summary>
    [Fact]
    public async Task Reversal_CopiesAHiddenReference_WhoseTargetTheOperatorCannotRead()
    {
        await Seed();
        await SetOrderLedger();
        var order = await _rig.Create("pick-order", await _rig.Order("分錄", _alpha, _a1));
        await _rig.GrantSales("pick-person");
        await _rig.GrantSales("pick-order", "客戶");
        var sales = _rig.App.AsUser("sales01");
        (await sales.GetAsync($"{Base}/records/{_alpha}")).StatusCode.Should().NotBe(HttpStatusCode.OK);

        var reversed = await Reverse(sales, order);

        await Is(HttpStatusCode.Created, reversed);
        var stored = await StoredValues((await JsonOf(reversed)).GetProperty("id").GetInt64());
        stored.GetProperty(await _rig.Key("pick-order", "客戶")).GetInt64().Should().Be(_alpha);
    }

    /// <summary>#172：看不到的選項欄位照抄時，不看操作者能不能選那個選項。</summary>
    [Fact]
    public async Task Reversal_CopiesAHiddenOption_TheOperatorCannotSelect()
    {
        await Seed();
        await SetOrderLedger();
        var level = await AddField(_rig.Admin, "pick-order", "enum");
        var option = (await JsonOf(await _rig.Admin.PostAsJsonAsync($"{Base}/fields/{level.Id}/options",
            new { label = Zh("限定"), color = (string?)null }))).GetProperty("id").GetInt64();
        var values = await _rig.Order("分錄", _alpha, _a1);
        values[level.Key] = $"opt_{option}";
        var order = await _rig.Create("pick-order", values);
        await _rig.GrantSales("pick-firm");
        await _rig.GrantSales("pick-person");
        var groups = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/groups"))).EnumerateArray().ToList();
        long GroupId(JsonElement g) => g.GetProperty("id").GetInt64();
        var salesId = GroupId(groups.Single(g => g.GetProperty("key").GetString() == "sales"));
        var otherId = GroupId(groups.First(g => g.GetProperty("key").GetString() != "sales"));
        await Is(HttpStatusCode.OK, await _rig.Admin.PutAsJsonAsync($"{Base}/modules/pick-order/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add = true, edit = true, delete = false, printExport = false, pricing = false, approve = false }, scope = "all" } },
            users = Array.Empty<object>(), fields = new[] { new { fieldId = level.Id, groupId = salesId, access = "hidden" } },
            options = new[] { new { optionId = option, groupIds = new[] { otherId } } }
        }));

        var reversed = await Reverse(_rig.App.AsUser("sales01"), order);

        await Is(HttpStatusCode.Created, reversed);
        var stored = await StoredValues((await JsonOf(reversed)).GetProperty("id").GetInt64());
        stored.GetProperty(level.Key).GetString().Should().Be($"opt_{option}");
    }

    private const string HiddenCopyFailed = "有欄位和本單目前的資料不符，無法存檔，請聯絡系統管理員";

    private async Task Configure(long fieldId, Func<FieldConfig, FieldConfig> change)
    {
        using var scope = _rig.App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var field = db.Set<Field>().Single(f => f.Id == fieldId);
        field.Config = change(field.Config);
        await db.SaveChangesAsync();
    }

    /// <summary>#172：看不到的照抄欄位驗證失敗時，錯誤掛整筆紀錄、訊息不帶欄名，不透露是哪個欄位。</summary>
    [Theory]
    [InlineData("備註")] // 照抄值超過後來縮短的長度上限
    [InlineData("客戶")] // 上層過濾用到的欄位空白照抄，後來改成必填
    [InlineData("收件人")] // 明細：同一條路徑，錯誤掛在那一列
    public async Task Reversal_InvalidHiddenCopy_DoesNotNameTheField(string label)
    {
        await Seed();
        await SetOrderLedger();
        var onRow = label == "收件人";
        var values = await _rig.Order("分錄", label == "客戶" ? null : _alpha, null);
        values[await _rig.Key("pick-order", "備註")] = "內部備註";
        var note = await _rig.Key("pick-row", "品項說明");
        var created = await _rig.Post("pick-order", values, onRow
            ? new Dictionary<string, object> { ["pick-row"] = new[] { new { values = new Dictionary<string, object?> { [note] = "明細內容" } } } }
            : null);
        await Is(HttpStatusCode.Created, created);
        var order = (await JsonOf(created)).GetProperty("id").GetInt64();
        var sales = await Sales("pick-order", onRow ? [] : [label]);
        if (onRow) await HideRowField(label);
        await Configure(await _rig.Id(onRow ? "pick-row" : "pick-order", label),
            c => label == "備註" ? c with { MaxLength = 2 } : c with { Required = true });

        var res = await Reverse(sales, order);

        var errors = await BlockedWithout(res, label);
        var key = onRow ? "details.pick-row[0]._record" : "_record";
        errors.Should().ContainSingle().Which.Key.Should().Be(key);
        errors[key].Should().Equal(HiddenCopyFailed);
        (await Count("pick-order")).Should().Be(1);
    }

    /// <summary>非上層過濾的欄位原紀錄空白時不照抄，隱藏的人不受後來加上的必填影響。</summary>
    [Fact]
    public async Task Reversal_ABlankHiddenFieldLaterRequired_StillReverses()
    {
        await Seed();
        await SetOrderLedger();
        var order = await _rig.Create("pick-order", await _rig.Order("分錄", _alpha, _a1));
        var sales = await Sales("pick-order", "備註");
        await Configure(await _rig.Id("pick-order", "備註"), c => c with { Required = true });

        await Is(HttpStatusCode.Created, await Reverse(sales, order));
    }

    /// <summary>#172 的放行只限看不到的欄位：看得到客戶、讀不到客戶模組的人照舊擋在客戶欄。</summary>
    [Fact]
    public async Task Reversal_AVisibleReference_WhoseTargetTheOperatorCannotRead_IsStillRejected()
    {
        await Seed();
        await SetOrderLedger();
        var order = await _rig.Create("pick-order", await _rig.Order("分錄", _alpha, null));
        await _rig.GrantSales("pick-person");
        await _rig.GrantSales("pick-order");
        var sales = _rig.App.AsUser("sales01");
        (await sales.GetAsync($"{Base}/records/{_alpha}")).StatusCode.Should().NotBe(HttpStatusCode.OK);

        var errors = await Errors(await Reverse(sales, order));

        errors.Should().ContainKey(await _rig.Key("pick-order", "客戶"));
        (await Count("pick-order")).Should().Be(1);
    }

    /// <summary>原分錄的上層本來就空白（過濾設定之前存的舊資料）：照原樣複製，沖得掉。</summary>
    [Fact]
    public async Task Reversal_OfAnEntryWhoseParentWasAlreadyBlank_CopiesItAsIs()
    {
        await Seed();
        await SetOrderLedger();
        await Is(HttpStatusCode.OK, await _rig.SetFilter("pick-order", "聯絡人", null));
        await Is(HttpStatusCode.OK, await _rig.SetFilter("pick-row", "收件人", null));
        var receiver = await _rig.Key("pick-row", "收件人");
        var created = await _rig.Post("pick-order", await _rig.Order("舊分錄", null, _a1), Receivers(receiver, _a2));
        await Is(HttpStatusCode.Created, created);
        var order = (await JsonOf(created)).GetProperty("id").GetInt64();
        await _rig.SetStandardFilters();

        var reversed = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{order}/reverse", new { });

        await Is(HttpStatusCode.Created, reversed);
        var body = await JsonOf(reversed);
        var values = body.GetProperty("values");
        values.GetProperty(await _rig.Key("pick-order", "聯絡人")).GetInt64().Should().Be(_a1);
        var customer = await _rig.Key("pick-order", "客戶");
        (values.TryGetProperty(customer, out var v) && v.ValueKind != JsonValueKind.Null).Should().BeFalse();
        body.GetProperty("details").GetProperty("pick-row")[0].GetProperty("values").GetProperty(receiver).GetInt64().Should().Be(_a2);
    }

    /// <summary>
    /// 和上層過濾無關的參照欄位照原本行為：原分錄空白時由預設值補上。欄位 API 不收參照欄位的預設值，直接寫進資料庫模擬既有資料。
    /// </summary>
    [Theory]
    [InlineData("pick-order")] // 表頭
    [InlineData("pick-row")]   // 明細
    public async Task Reversal_FillsTheDefaultOfAReferenceOutsideAnyParentFilter(string module)
    {
        await Seed();
        await SetOrderLedger();
        var referrer = await AddField(_rig.Admin, module, "reference", new { refTarget = new { kind = "module", key = "pick-person" } });
        var receiver = await _rig.Key("pick-row", "收件人");
        var created = await _rig.Post("pick-order", await _rig.Order("分錄", _alpha, _a1), Receivers(receiver, _a2));
        await Is(HttpStatusCode.Created, created);
        var order = (await JsonOf(created)).GetProperty("id").GetInt64();
        using (var scope = _rig.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var field = db.Set<Field>().Single(f => f.Id == referrer.Id);
            field.Config = field.Config with { Required = true, DefaultValue = JsonSerializer.SerializeToElement(_b1) };
            await db.SaveChangesAsync();
        }

        var reversed = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{order}/reverse", new { });

        await Is(HttpStatusCode.Created, reversed);
        var body = await JsonOf(reversed);
        var stored = module == "pick-order" ? body : body.GetProperty("details").GetProperty(module)[0];
        stored.GetProperty("values").GetProperty(referrer.Key).GetInt64().Should().Be(_b1);
    }

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };
}
