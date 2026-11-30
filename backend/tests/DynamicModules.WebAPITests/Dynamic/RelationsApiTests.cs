using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

public class RelationsApiTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>參照模組的值傳字串 id：能轉成整數就轉、存成數字；轉不了回 400（原本丟例外回 500）。</summary>
    [Fact]
    public async Task AStringRecordId_IsConvertedToANumber_ANonNumericOneIs400()
    {
        var admin = app.AsUser();
        var target = await CreateModule(admin);
        await Activate(admin, target);
        var source = await CreateModule(admin);
        var refField = await AddField(admin, source, "reference", new { refTarget = new { kind = "module", key = target } });
        await Activate(admin, source);
        var sourceTitle = await TitleKey(admin, source);
        var rec = await admin.PostAsJsonAsync($"{Base}/modules/{target}/records",
            new { values = new Dictionary<string, object> { [await TitleKey(admin, target)] = "申請" } });
        var id = (await JsonOf(rec)).GetProperty("id").GetInt64();

        var created = await admin.PostAsJsonAsync($"{Base}/modules/{source}/records",
            new { values = new Dictionary<string, object> { [sourceTitle] = "維修", [refField.Key] = id.ToString() } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        (await JsonOf(created)).GetProperty("values").GetProperty(refField.Key).GetInt64().Should().Be(id);

        foreach (var bad in new[] { "abc", "1.5" })
        {
            var res = await admin.PostAsJsonAsync($"{Base}/modules/{source}/records",
                new { values = new Dictionary<string, object> { [sourceTitle] = "維修", [refField.Key] = bad } });
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{bad}：{await res.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task Related_Endpoints_Roundtrip()
    {
        var admin = app.AsUser();
        var target = await CreateModule(admin);
        await Activate(admin, target);
        var targetTitle = await TitleKey(admin, target);
        var source = await CreateModule(admin);
        var refField = await AddField(admin, source, "reference", new { refTarget = new { kind = "module", key = target } });
        await Activate(admin, source);
        var sourceTitle = await TitleKey(admin, source);

        var rec = await admin.PostAsJsonAsync($"{Base}/modules/{target}/records",
            new { values = new Dictionary<string, object> { [targetTitle] = "申請" } });
        var id = (await JsonOf(rec)).GetProperty("id").GetInt64();
        (await admin.PostAsJsonAsync($"{Base}/modules/{source}/records",
            new { values = new Dictionary<string, object> { [sourceTitle] = "維修", [refField.Key] = id } }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var tabs = await admin.GetAsync($"{Base}/records/{id}/related");
        tabs.StatusCode.Should().Be(HttpStatusCode.OK);
        var tab = (await JsonOf(tabs))[0];
        tab.GetProperty("fieldId").GetInt64().Should().Be(refField.Id);
        tab.GetProperty("canAdd").GetBoolean().Should().BeTrue();

        var paged = await admin.GetAsync($"{Base}/records/{id}/related/{refField.Id}/paged?page=1&size=20");
        paged.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonOf(paged);
        body.GetProperty("totalCount").GetInt32().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("references").GetProperty(refField.Key)
            .GetProperty("state").GetString().Should().Be("ok");

        (await admin.GetAsync($"{Base}/records/{id}/related/999999/paged")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>#180 RTC-04：分頁 API 照欄位權限過濾 values；分頁畫面只用這份值與表單結構。</summary>
    [Fact]
    public async Task PagedRelated_LeavesOutFieldsTheReaderCannotSee()
    {
        var rig = await VisitRig.CreateAsync(app, hidden: rig => [rig.Cost.Id]);

        var item = await rig.SingleRowAsync();
        var values = item.GetProperty("values");
        values.GetProperty(rig.Note.Key).GetString().Should().Be("初訪");
        values.TryGetProperty(rig.Cost.Key, out _).Should().BeFalse();

        var schema = await GetOkAsync(app, rig.Reader, $"{Base}/modules/{rig.Visit}/schema");
        var keys = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Select(f => f.GetProperty("key").GetString()).ToList();
        keys.Should().Contain(rig.Note.Key).And.NotContain(rig.Cost.Key);
    }

    /// <summary>
    /// #180 RTC-05：標題欄位看不到時分頁 API 回空標題、其他欄照常。設定畫面與 API 都不讓人把標題欄位設為隱藏，
    /// 這裡直接寫例外列，釘住讀取端的 fail closed。
    /// </summary>
    [Fact]
    public async Task PagedRelated_HiddenTitleField_ReturnsEmptyTitleAndTheOtherValues()
    {
        var rig = await VisitRig.CreateAsync(app, hidden: _ => []);
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Add(new FieldPermission { FieldId = long.Parse(rig.Subject[2..]), GroupId = rig.GroupId, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }

        var item = await rig.SingleRowAsync();
        item.GetProperty("title").GetString().Should().BeEmpty();
        item.GetProperty("values").TryGetProperty(rig.Subject, out _).Should().BeFalse();
        item.GetProperty("values").GetProperty(rig.Note.Key).GetString().Should().Be("初訪");
    }

    /// <summary>#180 RTC-06：分頁的參照欄指向讀者看不到的模組時回 restricted、不帶標題。</summary>
    [Fact]
    public async Task PagedRelated_ReferenceToAnUnreadableModule_IsRestricted()
    {
        var rig = await VisitRig.CreateAsync(app, hidden: _ => []);

        var item = await rig.SingleRowAsync();
        var owner = item.GetProperty("references").GetProperty(rig.Owner.Key);
        owner.GetProperty("state").GetString().Should().Be("restricted");
        (owner.TryGetProperty("title", out var title) && title.ValueKind != JsonValueKind.Null).Should().BeFalse("看不到的目標不帶標題");
    }

    /// <summary>
    /// 自建模組「客戶」「拜訪」「員工」：群組 G（只有 u1）讀得到客戶與拜訪、讀不到員工；
    /// 客戶 C1 有一筆拜訪（cost 500、note「初訪」、owner 是員工 E1）。給價格權限，金額欄只受欄位例外影響。
    /// </summary>
    private sealed record VisitRig(
        string Visit, string Subject, (long Id, string Key, long BlockId) Cost, (long Id, string Key, long BlockId) Note,
        (long Id, string Key, long BlockId) Owner, long CustomerFieldId, long CustomerRecordId, long GroupId, HttpClient Reader)
    {
        public static async Task<VisitRig> CreateAsync(TestApp app, Func<VisitRig, long[]> hidden)
        {
            var admin = app.AsUser();
            var customer = await CreateModule(admin);
            await Activate(admin, customer);
            var employee = await CreateModule(admin);
            await Activate(admin, employee);
            var visit = await CreateModule(admin);
            var customerField = await AddField(admin, visit, "reference",
                new { showInList = true, refTarget = new { kind = "module", key = customer } });
            var cost = await AddField(admin, visit, "currency", new { showInList = true });
            var note = await AddField(admin, visit, "text", new { showInList = true });
            var owner = await AddField(admin, visit, "reference",
                new { showInList = true, refTarget = new { kind = "module", key = employee } });
            await Activate(admin, visit);

            var suffix = Guid.NewGuid().ToString("N")[..8];
            var group = await admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "拜訪讀者" + suffix });
            group.IsSuccessStatusCode.Should().BeTrue(await group.Content.ReadAsStringAsync());
            var groupId = (await JsonOf(group)).GetProperty("id").GetInt64();
            var user = "u" + suffix;
            var createdUser = await admin.PostAsJsonAsync($"{Base}/admin/users",
                new { userId = user, displayName = user, password = "temp-pass-1", groupIds = new[] { groupId }, isSystemAdmin = false });
            createdUser.IsSuccessStatusCode.Should().BeTrue(await createdUser.Content.ReadAsStringAsync());

            // 新帳號第一次登入要改密碼，改密碼流程不是這裡要測的
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
                db.Set<AppUser>().Single(u => u.UserId == user).MustChangePassword = false;
                db.SaveForTests();
            }

            var customerId = await CreateRecordAsync(admin, customer, new() { [await TitleKey(admin, customer)] = "C1" });
            var employeeId = await CreateRecordAsync(admin, employee, new() { [await TitleKey(admin, employee)] = "E1" });
            var subject = await TitleKey(admin, visit);
            await CreateRecordAsync(admin, visit, new()
            {
                [subject] = "V1", [customerField.Key] = customerId, [cost.Key] = 500, [note.Key] = "初訪", [owner.Key] = employeeId,
            });

            var rig = new VisitRig(visit, subject, cost, note, owner, customerField.Id, customerId, groupId, app.AsUser(user));
            var read = new { read = true, add = false, edit = false, delete = false, printExport = false, pricing = true, approve = false };
            foreach (var module in new[] { customer, visit })
            {
                var fields = module == visit
                    ? hidden(rig).Select(id => new { fieldId = id, groupId, access = "hidden" }).ToArray()
                    : [];
                var put = await admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
                {
                    groups = new[] { new { groupId, privileges = read, scope = "all" } },
                    users = Array.Empty<object>(), fields, options = Array.Empty<object>(),
                });
                put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            }
            return rig;
        }

        /// <summary>以讀者身分取客戶 C1 的「拜訪」分頁，回唯一那一列。</summary>
        public async Task<JsonElement> SingleRowAsync()
        {
            var res = await Reader.GetAsync($"{Base}/records/{CustomerRecordId}/related/{CustomerFieldId}/paged?page=1&size=10");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        }

        private static async Task<long> CreateRecordAsync(HttpClient c, string module, Dictionary<string, object> values)
        {
            var res = await c.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("id").GetInt64();
        }
    }
}
