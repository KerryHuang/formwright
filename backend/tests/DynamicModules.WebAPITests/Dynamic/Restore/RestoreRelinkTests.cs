using System.Net;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>還原後接回刪除當時清空的參照（階段 5 設計 §8.3、U-18、D-28）。</summary>
[Trait("Category", "Postgres")]
public class RestoreRelinkTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly RestoreRig _rig = new(app);

    private static List<JsonElement> Skipped(JsonElement restored) => restored.GetProperty("skippedRelinks").EnumerateArray().ToList();

    private int Histories(long recordId, string cause) =>
        _rig.Query(db => db.Set<RecordHistory>().Count(h => h.RecordId == recordId && h.Cause == cause));

    /// <summary>T-V27：那一欄仍是空的 → 接回並記一筆「還原時接回參照」；已改成別的值 → 不接回、列在 skippedRelinks。</summary>
    [Fact]
    public async Task T_V27_仍空就接回_已改成別的值就列出來()
    {
        var (project, item) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        await _rig.OpenAsync(project, item);
        var p = await _rig.AddAsync(project, "專案");
        var other = await _rig.AddAsync(project, "別的專案");
        var kept = await _rig.AddAsync(item, "仍空", (by.Key, p));
        var changed = await _rig.AddAsync(item, "改掉了", (by.Key, p));
        await _rig.DeleteAsync(p);
        RestoreRig.Value(await _rig.GetAsync(kept), by.Key).Should().BeNull();
        await _rig.SetAsync(changed, (by.Key, other));

        var res = await _rig.RestoreOkAsync(p);

        RestoreRig.Value(await _rig.GetAsync(kept), by.Key)!.Value.GetInt64().Should().Be(p);
        RestoreRig.Value(await _rig.GetAsync(changed), by.Key)!.Value.GetInt64().Should().Be(other);
        var skipped = Skipped(res).Should().ContainSingle().Subject;
        skipped.GetProperty("recordId").GetInt64().Should().Be(changed);
        skipped.GetProperty("title").GetString().Should().Be("改掉了");
        skipped.GetProperty("reason").GetString().Should().Be("這個欄位已經改成別的值");
        res.GetProperty("hiddenSkipped").GetInt32().Should().Be(0);
        Histories(kept, HistoryCauses.RestoreRelink).Should().Be(1);
        Histories(changed, HistoryCauses.RestoreRelink).Should().Be(0);
    }

    /// <summary>
    /// T-V29h：同批多個接回候選，被擋的排在前面也不影響後面的；接回的模組有「修改時」的事件也不執行；彙總與索引正確；
    /// 沒有那筆記錄的修改權限仍可接回，不在它的可修改群組就列出來。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task T_V29h_被擋的只回滾那一筆_不觸發事件(bool blockedFirst)
    {
        var (project, item, log) = (await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        var amount = await AddField(_rig.Admin, item.Key, "decimal", new { scale = 0 });
        var status = await AddField(_rig.Admin, item.Key, "enum");
        var (open, locked, listed) = (await _rig.OptionAsync(status.Id, "處理中"), await _rig.OptionAsync(status.Id, "結案"), await _rig.OptionAsync(status.Id, "審查"));
        await _rig.OpenAsync(project, item, log);
        var sum = await AddField(_rig.Admin, project.Key, "rollup", new { rollup = new { sourceFieldId = by.Id, function = "sum", aggregateFieldId = amount.Id } });
        await _rig.PutOkAsync($"{Base}/modules/{item.Key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = open,
            states = new object[]
            {
                new { optionId = open }, new { optionId = locked, readOnly = true },
                new { optionId = listed, editGroupIds = new[] { await _rig.GroupAsync("sales-manager") } }
            },
            transitions = new object[] { new { from = open, to = locked, groupIds = Array.Empty<long>() }, new { from = open, to = listed, groupIds = Array.Empty<long>() } }
        });
        var p = await _rig.AddAsync(project, "專案");
        var ids = new Dictionary<string, long>();
        foreach (var name in blockedFirst ? new[] { "唯讀", "群組", "重複", "成功" } : ["成功", "重複", "群組", "唯讀"])
            ids[name] = await _rig.AddAsync(item, name, (by.Key, p), (amount.Key, name == "重複" ? 100 : 5));
        await _rig.DeleteAsync(p);
        await _rig.SetAsync(ids["唯讀"], (status.Key, $"opt_{locked}"));
        await _rig.SetAsync(ids["群組"], (status.Key, $"opt_{listed}"));
        // 刪除之後才設事件：刪除時清空參照本來就會觸發對方的「修改時」事件，先設的話每一筆都已記帳
        await _rig.LogEventAsync(item, log, "update");
        // 跨記錄檢查：同一專案的金額合計不得超過 50，「重複」接回就超過。沒有專案的不算（空值也自成一組，會連累離開那一組的寫入）
        await _rig.PostOkAsync($"{Base}/checks", new
        {
            key = "chk-" + Guid.NewGuid().ToString("N")[..8], name = RestoreRig.Zh("上限"), moduleKey = item.Key, active = true,
            definition = new
            {
                groupBy = new[] { by.Id }, function = "sum", fieldId = amount.Id, where = new { all = new[] { new { field = by.Id, op = "isNotEmpty", value = (object?)null } } },
                assert = new { op = "lte", limit = new { @const = 50, field = (long?)null, via = (long?)null } }, message = RestoreRig.Zh("合計超過上限")
            }
        });
        // 按下還原的人對 item 只有讀取權：刪除時清空它也不要求修改權限
        await _rig.PermissionsAsync(item.Key, [("sales", RestoreRig.Priv(edit: false), "all")]);
        var events = await _rig.CountAsync(log);

        var res = await _rig.RestoreOkAsync(p, app.AsUser("sales03"));

        Skipped(res).Select(s => s.GetProperty("title").GetString()).Should().BeEquivalentTo(["唯讀", "群組", "重複"], res.GetRawText());
        Skipped(res).Single(s => s.GetProperty("title").GetString() == "重複").GetProperty("reason").GetString().Should().Contain("合計超過上限");
        (await _rig.CountAsync(log)).Should().Be(events, "還原與接回都不觸發事件");
        foreach (var (name, id) in ids)
        {
            RestoreRig.Value(await _rig.GetAsync(id), by.Key).HasValue.Should().Be(name == "成功", name);
            Histories(id, HistoryCauses.RestoreRelink).Should().Be(name == "成功" ? 1 : 0, name);
            _rig.Query(db => db.Set<RecordIndex>().Any(i => i.RecordId == id && i.FieldId == by.Id)).Should().Be(name == "成功", name);
        }
        RestoreRig.Value(await _rig.GetAsync(p), sum.Key)!.Value.GetDecimal().Should().Be(5);
    }

    /// <summary>T-V29h：接回的那筆日期落在已鎖定期間 → 只有它不接回；沒鎖到的照常接回。</summary>
    [Fact]
    public async Task T_V29h_期間已鎖定的不接回()
    {
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        var project = await _rig.ModuleAsync();
        var by = await _rig.RefAsync(new RestoreRig.Mod(d.Key, d.Title), project, "setNull");
        await _rig.OpenAsync(project);
        var p = await _rig.AddAsync(project, "專案");
        var locked = await docs.DocAsync(d, "2020-01-05", d.Posted, 1);
        var open = await docs.DocAsync(d, "2020-03-05", d.Posted, 1);
        foreach (var id in new[] { locked, open }) await _rig.SetAsync(id, (by.Key, p));
        await _rig.DeleteAsync(p);
        await docs.LockAsync(d, "2020-01-31");

        var res = await _rig.RestoreOkAsync(p);

        Skipped(res).Select(s => s.GetProperty("recordId").GetInt64()).Should().Equal([locked], res.GetRawText());
        RestoreRig.Value(await _rig.GetAsync(locked), by.Key).HasValue.Should().BeFalse();
        RestoreRig.Value(await _rig.GetAsync(open), by.Key)!.Value.GetInt64().Should().Be(p);
        (Histories(locked, HistoryCauses.RestoreRelink), Histories(open, HistoryCauses.RestoreRelink)).Should().Be((0, 1));
    }

    /// <summary>T-V29i：看得到的列出來，資料範圍外的只給筆數，不含編號與標題。</summary>
    [Fact]
    public async Task T_V29i_範圍外的只給筆數()
    {
        var (project, item) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        await _rig.OpenAsync(project, item);
        await _rig.PermissionsAsync(item.Key, [("sales", RestoreRig.Priv(), "own")]);
        var p = await _rig.AddAsync(project, "專案");
        var other = await _rig.AddAsync(project, "別的專案");
        var sales = app.AsUser("sales03");
        var mine = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(sales, $"{Base}/modules/{item.Key}/records",
            new { values = new Dictionary<string, object?> { [item.Title] = "我的", [by.Key] = p } });
        mine.StatusCode.Should().Be(HttpStatusCode.Created, await mine.Content.ReadAsStringAsync());
        var seen = (await JsonOf(mine)).GetProperty("id").GetInt64();
        var hidden = new[] { await _rig.AddAsync(item, "機密一", (by.Key, p)), await _rig.AddAsync(item, "機密二", (by.Key, p)) };
        await _rig.DeleteAsync(p);
        foreach (var id in hidden.Append(seen)) await _rig.SetAsync(id, (by.Key, other));

        var res = await _rig.RestoreOkAsync(p, sales);

        Skipped(res).Select(s => s.GetProperty("recordId").GetInt64()).Should().Equal(seen);
        res.GetProperty("hiddenSkipped").GetInt32().Should().Be(2);
        res.GetRawText().Should().NotContain("機密").And.NotContain($":{hidden[0]},").And.NotContain($":{hidden[1]},");
    }

    /// <summary>沒接回的原因有好幾條時，分隔符號跟著語系走，不寫死全形分號（#597）。</summary>
    [Theory]
    [InlineData("zh-TW", "原因一；原因二")]
    [InlineData("en-US", "原因一; 原因二")]
    public async Task 沒接回的多個原因_分隔符號照語系(string locale, string expected)
    {
        var (project, item) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        await _rig.OpenAsync(project, item);
        var p = await _rig.AddAsync(project, "專案");
        await _rig.AddAsync(item, "一", (by.Key, p));
        await _rig.DeleteAsync(p);
        foreach (var (key, message) in new[] { ("a", "原因一"), ("b", "原因二") })
            await _rig.PostOkAsync($"{Base}/checks", new
            {
                key = $"chk-{key}-" + Guid.NewGuid().ToString("N")[..8], name = RestoreRig.Zh(message), moduleKey = item.Key, active = true,
                definition = new
                {
                    groupBy = new[] { by.Id }, function = "count", fieldId = (long?)null,
                    where = new { all = new[] { new { field = by.Id, op = "isNotEmpty", value = (object?)null } } },
                    assert = new { op = "lte", limit = new { @const = 0, field = (long?)null, via = (long?)null } }, message = RestoreRig.Zh(message)
                }
            });
        var client = app.AsUser("admin");
        client.DefaultRequestHeaders.Add("X-Locale", locale);

        var res = await _rig.RestoreOkAsync(p, client);

        Skipped(res).Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be(expected);
    }

    /// <summary>T-V29h：需要確認才能存的警告在接回時一律當成擋住，請求帶了確認也不代替使用者。</summary>
    [Fact]
    public async Task T_V29h_警告不代替使用者確認()
    {
        var (project, item) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(item, project, "setNull");
        await _rig.OpenAsync(project, item);
        var p = await _rig.AddAsync(project, "專案");
        var i = await _rig.AddAsync(item, "一", (by.Key, p));
        await _rig.DeleteAsync(p);
        var check = "chk-" + Guid.NewGuid().ToString("N")[..8];
        await _rig.PostOkAsync($"{Base}/checks", new
        {
            key = check, name = RestoreRig.Zh("提醒"), moduleKey = item.Key, active = true,
            definition = new
            {
                groupBy = new[] { by.Id }, function = "count", fieldId = (long?)null, where = (object?)null, severity = "warn",
                assert = new { op = "lte", limit = new { @const = 0, field = (long?)null, via = (long?)null } }, message = RestoreRig.Zh("要確認")
            }
        });
        var batch = _rig.Batch(p);
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/deleted-batches/{batch.Id}/restore")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { rowVersion = batch.RowVersion })
        };
        req.Headers.Add("X-Acknowledge", check);

        var res = await _rig.Admin.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Skipped(await JsonOf(res)).Should().ContainSingle().Which.GetProperty("recordId").GetInt64().Should().Be(i);
        RestoreRig.Value(await _rig.GetAsync(i), by.Key).Should().BeNull();
    }
}
