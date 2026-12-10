using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>核心工作日曆（HRM 設計 §6，驗收 T-HR04、T-HR05）：班別與例外日維護、CSV 匯入、公式讀日曆、簽核期限依工作時數。</summary>
[Trait("Category", "Postgres")]
public class WorkCalendarApiTests : IDisposable
{
    private const string Calendar = Base + "/work-calendar";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public WorkCalendarApiTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private static object Schedule(string code, string start = "20:00", string end = "05:00", object[]? breaks = null,
        bool isDefault = false, bool active = true, string[]? week = null) => new
    {
        code, name = Zh(code), start, end, breaks = breaks ?? [new { start = "00:00", end = "01:00" }],
        weekPattern = week ?? ["work", "work", "work", "work", "work", "rest", "off"], isDefault, active, sortOrder = 1
    };

    private async Task<JsonElement> Get(HttpClient? c = null) => await JsonOf(await (c ?? _admin).GetAsync(Calendar));

    private static async Task<string?> Message(HttpResponseMessage res) =>
        (await JsonOf(res)).TryGetProperty("message", out var m) ? m.GetString() : null;

    private static async Task<string> FirstError(HttpResponseMessage res, string key) =>
        (await JsonOf(res)).GetProperty("errors").GetProperty(key)[0].GetString()!;

    [Fact]
    public async Task Factory_default_schedule_exists_and_everyone_can_read()
    {
        var cal = await Get(_app.AsUser("sales01"));
        var day = cal.GetProperty("schedules").EnumerateArray().Single();
        day.GetProperty("code").GetString().Should().Be("day");
        day.GetProperty("isDefault").GetBoolean().Should().BeTrue();
        day.GetProperty("start").GetString().Should().Be("09:00");
        day.GetProperty("end").GetString().Should().Be("18:00");
        day.GetProperty("dailyHours").GetDecimal().Should().Be(8m);
        day.GetProperty("weekPattern").EnumerateArray().Select(x => x.GetString()).Should()
            .Equal("work", "work", "work", "work", "work", "rest", "off");
        cal.GetProperty("days").GetArrayLength().Should().Be(0, "不內建國定假日（apps.md HRM-N7）");
        cal.GetProperty("maxBreaks").GetInt32().Should().Be(3);
        DateOnly.ParseExact(cal.GetProperty("today").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        cal.GetProperty("weekStart").GetString().Should().Be("monday", "政策 calendar.weekStart 的出廠值；月曆照它排");
    }

    [Fact]
    public async Task Schedules_validation_default_rules_and_permissions()
    {
        var sales = _app.AsUser("sales01");
        (await sales.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var many = new object[] { new { start = "21:00", end = "21:10" }, new { start = "22:00", end = "22:10" }, new { start = "23:00", end = "23:10" }, new { start = "00:00", end = "00:10" } };
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night", breaks: many)), "breaks"))
            .Should().Be("休息時段最多 3 段");
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night", breaks: [new { start = "06:00", end = "07:00" }])), "breaks"))
            .Should().Be("休息時段必須落在上下班時間之內");
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules",
            Schedule("night", breaks: [new { start = "00:00", end = "01:00" }, new { start = "00:30", end = "01:30" }])), "breaks"))
            .Should().Be("休息時段不能重疊");
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night", week: ["work"])), "weekPattern"))
            .Should().Be("每週七天都要設定為工作日、休息日或例假");
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night", start: "8:00")), "start"))
            .Should().Be("時間格式要是 HH:mm");
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("Night")), "code"))
            .Should().StartWith("班別代號只能用");

        var created = await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night"));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var night = await JsonOf(created);
        night.GetProperty("dailyHours").GetDecimal().Should().Be(8m);
        var nightId = night.GetProperty("id").GetInt64();
        (await FirstError(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night")), "code")).Should().Be("班別代號已存在");
        (await FirstError(await _admin.PutAsJsonAsync($"{Calendar}/schedules/{nightId}", Schedule("night2")), "code")).Should().Be("班別代號建立後不能修改");

        var dayId = (await Get()).GetProperty("schedules").EnumerateArray().Single(s => s.GetProperty("code").GetString() == "day").GetProperty("id").GetInt64();
        var dayBody = Schedule("day", "09:00", "18:00", [new { start = "12:00", end = "13:00" }], isDefault: true, active: false);
        (await FirstError(await _admin.PutAsJsonAsync($"{Calendar}/schedules/{dayId}", dayBody), "active")).Should().Be("預設班別不能刪除或停用");
        (await FirstError(await _admin.PutAsJsonAsync($"{Calendar}/schedules/{dayId}",
            Schedule("day", "09:00", "18:00", [new { start = "12:00", end = "13:00" }], isDefault: false)), "isDefault"))
            .Should().Be("要改預設班別，請把另一個班別設成預設");
        var deleteDefault = await _admin.DeleteAsync($"{Calendar}/schedules/{dayId}");
        deleteDefault.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Message(deleteDefault)).Should().Be("預設班別不能刪除或停用");

        // 改由夜班當預設：日班的預設自動取消（最多一筆）
        (await _admin.PutAsJsonAsync($"{Calendar}/schedules/{nightId}", Schedule("night", isDefault: true))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Get()).GetProperty("schedules").EnumerateArray().Where(s => s.GetProperty("isDefault").GetBoolean())
            .Select(s => s.GetProperty("code").GetString()).Should().Equal("night");
        (await _admin.DeleteAsync($"{Calendar}/schedules/{dayId}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Delete_schedule_referenced_by_formula_code_is_blocked()
    {
        var nightId = (await JsonOf(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule("night")))).GetProperty("id").GetInt64();
        var key = await CreateModule(_admin);
        await AddField(_admin, key, "date");
        var d = await AddField(_admin, key, "date");
        await AddField(_admin, key, "formula", new { formula = $"SHIFTHOURS(\"night\") + DATEDIFF({{{d.Id}}}, {{{d.Id}}})", resultType = "number" });
        var blocked = await _admin.DeleteAsync($"{Calendar}/schedules/{nightId}");
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Message(blocked)).Should().Be("班別「night」被 1 個公式欄位或事件公式以代號引用，不能刪除");
    }

    private async Task<long> NewSchedule(string code) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Calendar}/schedules", Schedule(code)))).GetProperty("id").GetInt64();

    /// <summary>審查 r2 #2：停用的公式欄位、事件的 set／amount 公式都算引用；只在比較裡出現的同名文字不算。</summary>
    [Fact]
    public async Task Delete_guard_covers_inactive_formulas_and_event_formulas_but_not_plain_text()
    {
        var key = await CreateModule(_admin);
        var nightId = await NewSchedule("night");
        var inactive = await AddField(_admin, key, "formula", new { formula = "SHIFTHOURS(\"night\")", resultType = "number" });
        (await _admin.PutAsJsonAsync($"{Base}/fields/{inactive.Id}/status", new { status = "inactive" })).EnsureSuccessStatusCode();
        var blocked = await _admin.DeleteAsync($"{Calendar}/schedules/{nightId}");
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, "停用的公式隨時可能重新啟用");
        (await Message(blocked)).Should().Be("班別「night」被 1 個公式欄位或事件公式以代號引用，不能刪除");

        var lateId = await NewSchedule("late");
        var target = await CreateModule(_admin);
        var targetTitle = long.Parse((await TitleKey(_admin, target))[2..], CultureInfo.InvariantCulture);
        var hours = await AddField(_admin, target, "decimal");
        await Activate(_admin, key);
        await Activate(_admin, target);
        object Event(string code) => new
        {
            key = "ev-late", name = Zh("排班時數"), sourceModuleKey = key, active = false,
            definition = new
            {
                trigger = new { on = "create" },
                effects = new[]
                {
                    new
                    {
                        code = "mk", kind = "create", targetModuleKey = target,
                        set = new object[] { new { to = hours.Id, formula = new { side = "header", expr = $"SHIFTHOURS(\"{code}\")" } }, new { to = targetTitle, @const = "T" } },
                    },
                },
            },
        };
        // 事件公式存檔也檢查代號存在（同公式欄位）
        (await FirstError(await _admin.PostAsJsonAsync($"{Base}/events", Event("nope")), "definition.effects[0].set[0].formula"))
            .Should().Be("公式不正確：找不到班別代號「nope」");
        var ev = await _admin.PostAsJsonAsync($"{Base}/events", Event("late"));
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        var byEvent = await _admin.DeleteAsync($"{Calendar}/schedules/{lateId}");
        byEvent.StatusCode.Should().Be(HttpStatusCode.Conflict, "停用的事件也算");
        (await Message(byEvent)).Should().Be("班別「late」被 1 個公式欄位或事件公式以代號引用，不能刪除");

        // 只在比較裡寫到同名文字，不是班別參數
        var eveId = await NewSchedule("eve");
        await AddField(_admin, key, "formula", new { formula = "IF(DAYKIND(TODAY()) = \"eve\", 1, 0)", resultType = "number" });
        (await _admin.DeleteAsync($"{Calendar}/schedules/{eveId}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>審查 r2 #2：停用期間班別不見了（例如早期資料），重新啟用公式欄位要重驗班別，不能進整批重算。</summary>
    [Fact]
    public async Task Reactivating_formula_rechecks_schedule_codes()
    {
        var key = await CreateModule(_admin);
        await NewSchedule("swing");
        var f = await AddField(_admin, key, "formula", new { formula = "SHIFTHOURS(\"swing\")", resultType = "number" });
        (await _admin.PutAsJsonAsync($"{Base}/fields/{f.Id}/status", new { status = "inactive" })).EnsureSuccessStatusCode();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<WorkSchedule>().Remove(db.Set<WorkSchedule>().Single(s => s.Code == "swing"));
            db.SaveForTests();
        }
        var res = await _admin.PutAsJsonAsync($"{Base}/fields/{f.Id}/status", new { status = "active" });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FirstError(res, "Status")).Should().Be("公式不正確：找不到班別代號「swing」");
    }

    [Fact]
    public async Task Formula_with_unknown_schedule_code_is_rejected_on_add_and_update()
    {
        var key = await CreateModule(_admin);
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"));
        var blockId = module.GetProperty("blocks")[0].GetProperty("id").GetInt64();
        object Body(string formula) => new
        {
            blockId, type = "formula", label = new Dictionary<string, string> { ["zh-TW"] = "時數" }, config = new { formula, resultType = "number" }
        };

        var added = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/fields", Body("SHIFTHOURS(\"nigth\")"));
        added.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FirstError(added, "Config.Formula")).Should().Be("公式不正確：找不到班別代號「nigth」");

        var ok = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/fields", Body("SHIFTHOURS(\"day\")"));
        ok.IsSuccessStatusCode.Should().BeTrue();
        var id = (await JsonOf(ok)).GetProperty("id").GetInt64();
        var updated = await _admin.PutAsJsonAsync($"{Base}/fields/{id}", Body("SHIFTHOURS() + WORKDAYS(TODAY(), TODAY(), \"nope\")"));
        updated.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FirstError(updated, "Config.Formula")).Should().Be("公式不正確：找不到班別代號「nope」");
    }

    [Fact]
    public async Task Record_formula_reads_calendar_and_rejects_too_long_range()
    {
        (await _admin.PutAsJsonAsync($"{Calendar}/days/2025-12-25", new { kind = "holiday", name = Zh("公司休假") })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _admin.PutAsJsonAsync($"{Calendar}/days/2025-12-27", new { kind = "workday", name = Zh("補班") })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await FirstError(await _admin.PutAsJsonAsync($"{Calendar}/days/2025-12-28", new { kind = "nope" }), "kind")).Should().Be("例外日只能是放假或補班");
        (await _app.AsUser("sales01").PutAsJsonAsync($"{Calendar}/days/2025-12-28", new { kind = "holiday" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var from = await AddField(_admin, key, "date");
        var to = await AddField(_admin, key, "date");
        var days = await AddField(_admin, key, "formula", new { formula = $"WORKDAYS({{{from.Id}}}, {{{to.Id}}})", resultType = "number", scale = 0 });
        await Activate(_admin, key);

        var ok = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new
        {
            values = new Dictionary<string, object> { [title] = "a", [from.Key] = "2025-12-22", [to.Key] = "2025-12-28" }
        });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        (await JsonOf(ok)).GetProperty("values").GetProperty(days.Key).GetDecimal().Should().Be(5m, "T-HR01：12/25 放假、12/27 補班");

        var tooLong = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new
        {
            values = new Dictionary<string, object> { [title] = "b", [from.Key] = "2025-01-01", [to.Key] = "2026-01-03" }
        });
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FirstError(tooLong, days.Key)).Should().Be("區間過長（最長 366 天）");

        // 移除例外日：照班別
        (await _admin.PutAsJsonAsync($"{Calendar}/days/2025-12-27", new { kind = (string?)null })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Get()).GetProperty("days").EnumerateArray().Select(x => x.GetProperty("date").GetString()).Should().Equal("2025-12-25");
    }

    private static MultipartFormDataContent Csv(string text)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(text)), "file", "calendar.csv");
        return form;
    }

    /// <summary>T-HR04：政府格式 CSV（含一列日期格式錯誤），預覽列出新增、覆蓋、移除與錯誤列，確認後只寫入正確列；一般使用者 403。</summary>
    [Fact]
    public async Task T_HR04_Import_government_csv()
    {
        // 匯入前已有：元旦（會被覆蓋名稱）、颱風假（政府檔說照常上班 → 移除）
        (await _admin.PutAsJsonAsync($"{Calendar}/days/2026-01-01", new { kind = "holiday", name = Zh("元旦") })).EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync($"{Calendar}/days/2026-01-02", new { kind = "holiday", name = Zh("颱風假") })).EnsureSuccessStatusCode();
        const string csv = "西元日期,星期,是否放假,備註\n" +
                           "20260101,四,2,開國紀念日\n" +   // 第 2 列：覆蓋
                           "20260102,五,0,\n" +             // 第 3 列：和班別相同 → 移除既有例外日
                           "20260103,六,2,\n" +             // 第 4 列：和班別相同、沒有例外日 → 略過
                           "2026-13-01,一,0,\n" +           // 第 5 列：日期錯
                           "20260207,六,0,補行上班\n" +       // 第 6 列：新增補班
                           "20260216,一,1,\n";               // 第 7 列：是否放假錯

        (await _app.AsUser("sales01").PostAsync($"{Calendar}/import", Csv(csv))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var preview = await _admin.PostAsync($"{Calendar}/import", Csv(csv));
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var p = await JsonOf(preview);
        p.GetProperty("changes").EnumerateArray().Select(c => $"{c.GetProperty("line").GetInt32()}:{c.GetProperty("date").GetString()}:{c.GetProperty("change").GetString()}")
            .Should().Equal("2:2026-01-01:update", "3:2026-01-02:remove", "6:2026-02-07:add");
        p.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("message").GetString()).Should()
            .Equal("第 5 列：日期格式不正確", "第 7 列：是否放假只能填 是、否、2 或 0");
        p.GetProperty("skipped").GetInt32().Should().Be(1);
        (await Get()).GetProperty("days").GetArrayLength().Should().Be(2, "預覽不寫入");

        var confirm = await _admin.PostAsync($"{Calendar}/import?commit=true&fingerprint={Uri.EscapeDataString(p.GetProperty("fingerprint").GetString()!)}", Csv(csv));
        confirm.StatusCode.Should().Be(HttpStatusCode.OK, await confirm.Content.ReadAsStringAsync());
        var after = (await Get()).GetProperty("days").EnumerateArray()
            .Select(d => $"{d.GetProperty("date").GetString()}:{d.GetProperty("kind").GetString()}:{d.GetProperty("name").GetProperty("zh-TW").GetString()}");
        after.Should().Equal("2026-01-01:holiday:開國紀念日", "2026-02-07:workday:補行上班");

        // 檔案層級錯誤
        (await FirstError(await _admin.PostAsync($"{Calendar}/import", Csv("日期,是否放假,名稱\n")), "file")).Should().Be("檔案沒有資料列");
    }

    /// <summary>審查 r2 #3：確認要帶回預覽的指紋；預覽後例外日、預設班別或檔案變了就 409 calendarImportStale，要重新預覽。</summary>
    [Fact]
    public async Task Import_confirm_is_bound_to_the_previewed_state()
    {
        const string csv = "日期,是否放假,名稱\n2026-01-02,否,\n2026-01-05,是,公司旅遊\n";   // 週五照班別（預覽：略過）、週一放假
        async Task<string> Preview(string text = csv) =>
            (await JsonOf(await _admin.PostAsync($"{Calendar}/import", Csv(text)))).GetProperty("fingerprint").GetString()!;
        Task<HttpResponseMessage> Confirm(string? fp, string text = csv) =>
            _admin.PostAsync($"{Calendar}/import?commit=true" + (fp is null ? "" : $"&fingerprint={Uri.EscapeDataString(fp)}"), Csv(text));
        async Task ExpectStale(HttpResponseMessage res)
        {
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
            var body = await JsonOf(res);
            body.GetProperty("code").GetString().Should().Be("calendarImportStale");
            body.GetProperty("message").GetString().Should().Be("工作日曆或匯入檔在預覽後有變動，請重新預覽後再確認");
        }

        var first = await Preview();
        first.Should().NotBeNullOrEmpty();
        (await Preview()).Should().Be(first, "同樣的檔案與日曆，指紋相同");
        await ExpectStale(await Confirm(null));

        // 另一位管理員把預覽時略過的那天設成放假：確認會變成「移除」，使用者沒看過，擋下
        (await _admin.PutAsJsonAsync($"{Calendar}/days/2026-01-02", new { kind = "holiday", name = Zh("颱風假") })).EnsureSuccessStatusCode();
        await ExpectStale(await Confirm(first));
        (await Get()).GetProperty("days").EnumerateArray().Select(d => d.GetProperty("date").GetString()).Should().Equal("2026-01-02");

        // 換了檔案也擋
        var second = await Preview();
        second.Should().NotBe(first);
        await ExpectStale(await Confirm(second, csv + "2026-01-06,是,\n"));

        // 預設班別的週型態變了也擋（同一個檔案的判定會跟著變）
        var dayId = (await Get()).GetProperty("schedules").EnumerateArray().Single().GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Calendar}/schedules/{dayId}", Schedule("day", "09:00", "18:00", [new { start = "12:00", end = "13:00" }],
            isDefault: true, week: ["work", "work", "work", "work", "rest", "rest", "off"]))).EnsureSuccessStatusCode();
        await ExpectStale(await Confirm(second));

        (await Confirm(await Preview())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Get()).GetProperty("days").EnumerateArray().Select(d => d.GetProperty("date").GetString()).Should().Equal("2026-01-02", "2026-01-05");
    }

    /// <summary>T-HR05：模組覆寫 approval.dueBasis = workHours、dueHours 8、週五 17:00 送出 → 下週一 17:00；改回 calendar 後舊任務不變、新送出是週六 01:00。</summary>
    [Fact]
    public async Task T_HR05_Due_time_in_work_hours()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var status = await AddField(_admin, key, "enum");
        async Task<long> Option(string label) =>
            (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options", new { label = Zh(label), color = (string?)null })))
            .GetProperty("id").GetInt64();
        var draft = await Option("草稿");
        var done = await Option("已核准");
        await Activate(_admin, key);
        _app.GrantBusinessGroups(key);
        var sales = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        object Workflow(bool approval) => new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = done } },
            transitions = new[] { new { from = draft, to = done, groupIds = Array.Empty<long>(), approval = approval ? new { required = true, noMatch = "block" } : null } }
        };
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", Workflow(false))).EnsureSuccessStatusCode();
        var flow = await _admin.PostAsJsonAsync($"{Base}/approval-flows?module={key}", new
        {
            key = "f-" + key, name = Zh("流程"), toOptionId = done, priority = 1, active = true,
            definition = new
            {
                shape = "sequence",
                stages = new[]
                {
                    new { code = "lead", name = Zh("主管"), approvers = new { source = "group", groupIds = new[] { sales } }, mode = "any",
                        editableFields = Array.Empty<long>(), dueHours = (int?)8, onEmpty = "fallback" }
                }
            }
        });
        flow.StatusCode.Should().Be(HttpStatusCode.Created, await flow.Content.ReadAsStringAsync());
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", Workflow(true))).EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/policies/approval.dueBasis", new { value = "workHours" })).EnsureSuccessStatusCode();

        async Task<(long Id, DateTime Due)> SubmitDue()
        {
            var created = await JsonOf(await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new { values = new Dictionary<string, object> { [title] = "單據" } }));
            var id = created.GetProperty("id").GetInt64();
            var res = await _admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit", new { to = done, recordRowVersion = created.GetProperty("rowVersion").GetString() });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return (id, await DueOf(id));
        }
        async Task<DateTime> DueOf(long id) =>
            DateTime.Parse((await JsonOf(await _admin.GetAsync($"{Base}/records/{id}/approval"))).GetProperty("current").GetProperty("stages")[0]
                .GetProperty("dueTime").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        _app.Clock.Fixed = new DateTime(2026, 12, 11, 17, 0, 0);   // 週五 17:00
        var (firstId, first) = await SubmitDue();
        first.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture).Should().Be("2026-12-14 17:00", "週五最後一小時＋週一 7 小時");

        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/policies/approval.dueBasis", new { value = "calendar" })).EnsureSuccessStatusCode();
        var (_, second) = await SubmitDue();
        second.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture).Should().Be("2026-12-12 01:00");
        (await DueOf(firstId)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture).Should().Be("2026-12-14 17:00", "改政策不重算進行中的期限");

        // 審查 r2 #8：預設班別整週不上班時算不出工作時數，退回日曆時數（送出時間＋dueHours）
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}/policies/approval.dueBasis", new { value = "workHours" })).EnsureSuccessStatusCode();
        var dayId = (await Get()).GetProperty("schedules").EnumerateArray().Single().GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Calendar}/schedules/{dayId}", Schedule("day", "09:00", "18:00", [new { start = "12:00", end = "13:00" }],
            isDefault: true, week: ["off", "off", "off", "off", "off", "rest", "off"]))).EnsureSuccessStatusCode();
        var (_, third) = await SubmitDue();
        third.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture).Should().Be("2026-12-12 01:00");
    }
}
