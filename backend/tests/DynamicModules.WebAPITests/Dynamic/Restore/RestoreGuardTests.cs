using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>還原的業務守衛（階段 5 設計 §8.3 第 1 到 8 點）：每一種都整批不變、沒有「還原」歷程（<see cref="RestoreRig.RejectedAsync"/> 一起驗）。</summary>
[Trait("Category", "Postgres")]
public class RestoreGuardTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly RestoreRig _rig = new(app);
    private readonly PeriodLockRig _docs = new(app);
    private readonly TraceTotalRig _trace = new(app);

    /// <summary>T-V28：參照目標已刪 → 附清單並說要先還原誰；先還原它之後就能還原。</summary>
    [Fact]
    public async Task T_V28_參照目標已刪_列出要先還原誰()
    {
        var (customer, contact) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(contact, customer, "restrict");
        await _rig.OpenAsync(customer, contact);
        var c = await _rig.AddAsync(customer, "日光商行");
        var p = await _rig.AddAsync(contact, "聯絡人", (by.Key, c));
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(c);

        var res = await _rig.RestoreAsync(p);
        var body = await JsonOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        body.GetProperty("code").GetString().Should().Be("RestoreTargetMissing");
        body.GetProperty("message").GetString().Should().Be("「欄位」指向的「日光商行」已刪除，請先還原它");
        body.GetProperty("missing")[0].GetProperty("targetId").GetInt64().Should().Be(c);
        await _rig.RejectedAsync(p, HttpStatusCode.Conflict, "RestoreTargetMissing");

        await _rig.RestoreOkAsync(c);
        await _rig.RestoreOkAsync(p);
    }

    /// <summary>T-V28：參照目標已永久清除 → RestoreTargetPurged。</summary>
    [Fact]
    public async Task T_V28_參照目標已永久清除()
    {
        var (customer, contact) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(contact, customer, "restrict");
        await _rig.OpenAsync(customer, contact);
        var c = await _rig.AddAsync(customer, "日光商行");
        var p = await _rig.AddAsync(contact, "聯絡人", (by.Key, c));
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(c);
        HardDelete(c);

        (await _rig.RejectedAsync(p, HttpStatusCode.Conflict, "RestoreTargetPurged")).Should().Be("「欄位」指向的資料已永久清除，不能還原");
    }

    /// <summary>清單只列 10 筆：訊息先講已永久清除的，清單也要先列它，不能被前面只是刪除的擠掉。</summary>
    [Fact]
    public async Task 缺少的參照超過上限_已永久清除的排在前面()
    {
        var (item, head, line) = (await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync());
        await _rig.RefAsync(line, head, detail: true);
        var by = await _rig.RefAsync(line, item, "restrict");
        await _rig.OpenAsync(item, line, head);
        var items = new List<long>();
        for (var i = 0; i < 12; i++) items.Add(await _rig.AddAsync(item, $"品項{i}"));
        var created = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{head.Key}/records", new
        {
            values = new Dictionary<string, object> { [head.Title] = "單" },
            details = new Dictionary<string, object[]>
            {
                [line.Key] = items.Select(id => (object)new { values = new Dictionary<string, object> { [line.Title] = "列", [by.Key] = id } }).ToArray()
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var doc = (await JsonOf(created)).GetProperty("id").GetInt64();
        await _rig.DeleteAsync(doc);
        foreach (var id in items) await _rig.DeleteAsync(id);
        HardDelete(items[^1]);

        var body = await JsonOf(await _rig.RestoreAsync(doc));

        body.GetProperty("code").GetString().Should().Be("RestoreTargetPurged");
        body.GetProperty("missing").EnumerateArray().Select(m => m.GetProperty("targetId").GetInt64()).Should().Equal([items[^1], .. items.Take(9)]);
        body.GetProperty("missingTotal").GetInt32().Should().Be(12);
    }

    /// <summary>T-V28：整數型的追溯欄位不是參照型別，照樣要查目標還在不在。</summary>
    [Fact]
    public async Task T_V28_整數型追溯的來源明細已永久清除()
    {
        var conv = new ConversionQuantityRig(app);
        var c = await conv.SetupAsync();
        var key = await conv.DefineAsync(c);
        var s = await conv.NewSourceAsync(c, "PO-1", 10);
        var target = await conv.ConvertAsync(s, key, (s.LineId, 4));
        await _rig.DeleteAsync(target);
        // 表頭留著，只清掉來源明細：只有整數型的追溯欄位認得出它不在了
        HardDelete(s.LineId);

        await _rig.RejectedAsync(target, HttpStatusCode.Conflict, "RestoreTargetPurged");
        // 整數型欄位沒有參照目標，模組鍵要從轉換設定來，不能是空字串（#597）
        var upstream = _rig.Query(db => db.Set<Conversion>().Single(x => x.Key == key)).Definition.Lines!.SourceModuleKey;
        (await JsonOf(await _rig.RestoreAsync(target))).GetProperty("missing").EnumerateArray()
            .Select(m => m.GetProperty("targetModuleKey").GetString()).Should().Equal(upstream);
    }

    /// <summary>
    /// 兩個轉換共用同一個整數追溯欄位（#597 第二輪）：看目標單據的表頭記著從哪個來源轉來，認得出是哪一個才回模組；認不出來就不帶模組（API 省略 null），不猜第一個。
    /// </summary>
    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    [InlineData("both")]     // 兩個來源表頭都有值
    [InlineData("neither")]  // 兩個來源表頭都沒有值
    public async Task 兩個轉換共用整數追溯欄位_依表頭追溯辨識來源模組(string traced)
    {
        var conv = new ConversionQuantityRig(app);
        var one = await conv.SetupAsync();
        var two = await conv.SecondSourceAsync(one);
        var keys = (One: await conv.DefineAsync(one), Two: await conv.DefineAsync(two));
        var from = traced == "second" ? two : one;
        var s = await conv.NewSourceAsync(from, "PO-1", 10);
        var other = await conv.NewSourceAsync(two, "PO-2", 10);
        var target = await conv.ConvertAsync(s, traced == "second" ? keys.Two : keys.One, (s.LineId, 4));
        if (traced is "both" or "neither") _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(r => r.Id == target);
            var values = System.Text.Json.Nodes.JsonNode.Parse(record.ValuesJson)!.AsObject();
            if (traced == "both") values[$"f_{two.DstFromId}"] = other.Id;
            else values.Remove($"f_{one.DstFromId}");
            record.ValuesJson = values.ToJsonString();
        });
        await _rig.DeleteAsync(target);
        HardDelete(s.LineId);

        var body = await JsonOf(await _rig.RestoreAsync(target));

        body.GetProperty("code").GetString().Should().Be("RestoreTargetPurged");
        TargetModuleShouldBe(body, traced switch { "first" => one.SrcLine, "second" => two.SrcLine, _ => null });
    }

    /// <summary>
    /// 要靠表頭辨識來源時，判斷用到的追溯欄位有一個看不到就不帶模組（#597 第三輪）：帶了等於透露看不到的欄位有沒有值。
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]    // 有值的那個看不到
    [InlineData(false, true)]    // 沒有值的那個看不到
    [InlineData(true, true)]
    public async Task 兩個轉換共用整數追溯欄位_表頭追溯欄位看不到就不帶模組(bool hideTraced, bool hideOther)
    {
        var conv = new ConversionQuantityRig(app);
        var one = await conv.SetupAsync();
        var two = await conv.SecondSourceAsync(one);
        var key = await conv.DefineAsync(one);
        await conv.DefineAsync(two);
        var s = await conv.NewSourceAsync(one, "PO-1", 10);
        var target = await conv.ConvertAsync(s, key, (s.LineId, 4));
        await _rig.DeleteAsync(target);
        HardDelete(s.LineId);
        if (hideTraced) await HideFromSalesAsync(one.DstFromId);
        if (hideOther) await HideFromSalesAsync(two.DstFromId);

        var body = await JsonOf(await _rig.RestoreAsync(target, app.AsUser("sales01")));

        body.GetProperty("code").GetString().Should().Be("RestoreTargetPurged");
        TargetModuleShouldBe(body, hideTraced || hideOther ? null : one.SrcLine);
    }

    /// <summary>
    /// 兩個轉換的來源是同一個明細模組：要說的是來源模組，答案沒有歧義，照常帶（主控裁決，#597 第三輪）；不必看表頭，欄位隱藏也一樣。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 兩個轉換同一來源模組_照常回模組(bool hideTraced)
    {
        var conv = new ConversionQuantityRig(app);
        var c = await conv.SetupAsync();
        var key = await conv.DefineAsync(c);
        await conv.DefineAsync(c);
        var s = await conv.NewSourceAsync(c, "PO-1", 10);
        var target = await conv.ConvertAsync(s, key, (s.LineId, 4));
        await _rig.DeleteAsync(target);
        HardDelete(s.LineId);
        if (hideTraced) await HideFromSalesAsync(c.DstFromId);

        TargetModuleShouldBe(await JsonOf(await _rig.RestoreAsync(target, app.AsUser("sales01"))), c.SrcLine);
    }

    private async Task HideFromSalesAsync(long fieldId)
    {
        var group = await _rig.GroupAsync("sales");
        _rig.Change(db => db.Set<FieldPermission>().Add(new FieldPermission { FieldId = fieldId, GroupId = group, Access = FieldAccess.Hidden }));
    }

    /// <summary>同一個來源單據的兩種明細轉進同一個目標欄位：表頭追溯分不出是哪一種，不帶模組。</summary>
    [Fact]
    public async Task 同一來源表頭的兩種明細共用整數追溯欄位_回未知()
    {
        var conv = new ConversionQuantityRig(app);
        var one = await conv.SetupAsync();
        var two = await conv.SecondLineAsync(one);
        var key = await conv.DefineAsync(one);
        await conv.DefineAsync(two);
        var s = await conv.NewSourceAsync(one, "PO-1", 10);
        var target = await conv.ConvertAsync(s, key, (s.LineId, 4));
        await _rig.DeleteAsync(target);
        HardDelete(s.LineId);

        TargetModuleShouldBe(await JsonOf(await _rig.RestoreAsync(target)), null);
    }

    /// <summary>缺少的參照目標恰有一筆；<paramref name="module"/> 是 null 時要「沒有這個鍵」，明確的 null 與空字串都不算。</summary>
    private static void TargetModuleShouldBe(JsonElement body, string? module)
    {
        var row = body.GetProperty("missing").EnumerateArray().Should().ContainSingle().Subject;
        row.TryGetProperty("targetModuleKey", out var key).Should().Be(module is not null);
        if (module is not null) key.GetString().Should().Be(module);
    }

    /// <summary>T-V28：唯一檢查的值刪除後已被新記錄使用 → 400 與該檢查的訊息；同批兩筆互撞也擋。</summary>
    [Fact]
    public async Task T_V28_唯一值已被新記錄使用_或同批互撞()
    {
        var parent = await _rig.ModuleAsync();
        var m = await _rig.ModuleAsync();
        var no = await AddField(_rig.Admin, m.Key, "text", new { isFilterable = true });
        var by = await _rig.RefAsync(m, parent, "cascade");
        await _rig.OpenAsync(parent, m);
        var p = await _rig.AddAsync(parent, "主");
        var a = await _rig.AddAsync(m, "舊", (no.Key, "12345678"));
        await _rig.AddAsync(m, "一", (no.Key, "777"), (by.Key, p));
        await _rig.AddAsync(m, "二", (no.Key, "777"), (by.Key, p));
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(a);
        await _rig.UniqueAsync(m, no.Id, "這個編號已經有人用了");
        await _rig.AddAsync(m, "新", (no.Key, "12345678"));

        (await _rig.RejectedAsync(a, HttpStatusCode.BadRequest)).Should().Contain("這個編號已經有人用了");
        (await _rig.RejectedAsync(p, HttpStatusCode.BadRequest)).Should().Contain("這個編號已經有人用了", "同批兩筆互撞");
    }

    /// <summary>§8.3 第 5 點：擴充資料對應的項目已有另一筆資料。</summary>
    [Fact]
    public async Task 擴充資料對應的項目已有另一筆()
    {
        var key = NewKey();
        await _rig.PostOkAsync($"{Base}/modules", new { key, name = RestoreRig.Zh("擴充"), kind = "extension", hostEntityKey = "test.entity" });
        var note = await AddField(_rig.Admin, key, "text");
        await Activate(_rig.Admin, key);
        async Task<long> AddAsync(string value)
        {
            var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
                new { hostKey = "E-0005", values = new Dictionary<string, object> { [note.Key] = value } });
            res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("id").GetInt64();
        }
        var old = await AddAsync("舊");
        await _rig.DeleteAsync(old);
        await AddAsync("新");

        await _rig.RejectedAsync(old, HttpStatusCode.Conflict, "RestoreHostTaken");
    }

    /// <summary>T-V29o：批次內一筆子記錄已不在（模組被刪除）→ RestoreIncomplete，不還原半套。</summary>
    [Fact]
    public async Task T_V29o_連帶記錄的模組已被刪除_不還原半套()
    {
        var (parent, child) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(child, parent, "cascade");
        await _rig.OpenAsync(parent, child);
        var p = await _rig.AddAsync(parent, "主");
        await _rig.AddAsync(child, "子", (by.Key, p));
        await _rig.DeleteAsync(p);
        var check = await GetOkAsync(app, _rig.Admin, $"{Base}/modules/{child.Key}/delete-check");
        (await _rig.Admin.PostAsync($"{Base}/modules/{child.Key}/deactivate", null)).IsSuccessStatusCode.Should().BeTrue();
        var gone = await _rig.Admin.DeleteAsync($"{Base}/modules/{child.Key}?purged={check.GetProperty("purge").GetProperty("records").GetInt32()}");
        gone.IsSuccessStatusCode.Should().BeTrue(await gone.Content.ReadAsStringAsync());

        await _rig.RejectedAsync(p, HttpStatusCode.Conflict, "RestoreIncomplete");
        // 預覽也不能當成完整的一批列出來（#597；和永久清除交錯時成員同樣會少）
        var preview = await _rig.Admin.GetAsync($"{Base}/deleted-batches/{_rig.Batch(p).Id}");
        preview.StatusCode.Should().Be(HttpStatusCode.Conflict, await preview.Content.ReadAsStringAsync());
        (await JsonOf(preview)).GetProperty("code").GetString().Should().Be("RestoreIncomplete");
    }

    /// <summary>T-V29g：日期落在已鎖定期間 → 409；解鎖後可以還原。</summary>
    [Fact]
    public async Task T_V29g_期間已鎖定()
    {
        var d = await _docs.SetupAsync();
        var id = await _docs.DocAsync(d, "2020-01-05", d.Posted, 1);
        await _rig.DeleteAsync(id);
        await _docs.LockAsync(d, "2020-01-31");

        await _rig.RejectedAsync(id, HttpStatusCode.Conflict, "periodLocked");
        await _docs.UnlockAsync(d, null);
        await _rig.RestoreOkAsync(id);
    }

    /// <summary>T-V29g：連帶成員是唯讀狀態的單據 → 409；根記錄自己在唯讀狀態 → 409。流程在刪除之後才改成唯讀。</summary>
    [Fact]
    public async Task T_V29g_狀態唯讀()
    {
        var parent = await _rig.ModuleAsync();
        var (doc, state) = await WithWorkflowAsync(parent, "cascade");
        var p = await _rig.AddAsync(parent, "主");
        await _rig.AddAsync(doc.Mod, "單", (doc.Parent, p));
        var own = await _rig.AddAsync(doc.Mod, "獨立");
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(own);
        await state(new { readOnly = true });

        (await _rig.RejectedAsync(own, HttpStatusCode.Conflict)).Should().Be("此狀態的單據不可還原");
        (await _rig.RejectedAsync(p, HttpStatusCode.Conflict)).Should().Be("會一起還原的記錄裡，有處於唯讀狀態的單據，不能還原");
    }

    /// <summary>T-V29g：不在狀態的可修改群組 → 403（根記錄、連帶成員各一）；明細解析不出表頭 → 403。</summary>
    [Fact]
    public async Task T_V29g_不在可修改群組_或明細沒有表頭()
    {
        var parent = await _rig.ModuleAsync();
        var (doc, state) = await WithWorkflowAsync(parent, "cascade");
        var sales = app.AsUser("sales01");
        var p = await _rig.AddAsync(parent, "主");
        await _rig.AddAsync(doc.Mod, "單", (doc.Parent, p));
        var own = await _rig.AddAsync(doc.Mod, "獨立");
        await _rig.DeleteAsync(p);
        await _rig.DeleteAsync(own);
        await state(new { editGroupIds = new[] { await _rig.GroupAsync("sales-manager") } });

        await _rig.RejectedAsync(own, HttpStatusCode.Forbidden, "StateEditForbidden", sales);
        await _rig.RejectedAsync(p, HttpStatusCode.Forbidden, "StateEditForbidden", sales);

        var d = await _docs.SetupAsync();
        var id = await _docs.DocAsync(d, "2020-01-05", null, 1);
        await _rig.DeleteAsync(id);
        _rig.Change(db =>
        {
            var line = db.Set<Record>().Single(r => r.DeleteBatchId == _rig.Batch(id).Id && r.Id != id);
            var values = JsonNode.Parse(line.ValuesJson)!.AsObject();
            foreach (var key in values.Where(kv => kv.Value?.ToJsonString() == id.ToString()).Select(kv => kv.Key).ToList()) values.Remove(key);
            line.ValuesJson = values.ToJsonString();
        });
        await _rig.RejectedAsync(id, HttpStatusCode.Forbidden, "StateEditForbidden");
    }

    /// <summary>T-V29g：簽核中 → 409（簽核中本來刪不掉，只有直接改資料才會變成這樣，守衛照樣要擋）；簽核結束後可以還原。</summary>
    [Fact]
    public async Task T_V29g_簽核中()
    {
        var m = await _rig.ModuleAsync();
        var status = await AddField(_rig.Admin, m.Key, "enum");
        var (open, done) = (await _rig.OptionAsync(status.Id, "處理中"), await _rig.OptionAsync(status.Id, "核准"));
        await _rig.OpenAsync(m);
        object Workflow(object? approval) => new
        {
            statusFieldId = status.Id, initialOptionId = open, states = new[] { new { optionId = open }, new { optionId = done } },
            transitions = new[] { new { from = open, to = done, groupIds = Array.Empty<long>(), approval } }
        };
        await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", Workflow(null));
        await _rig.PostOkAsync($"{Base}/approval-flows?module={m.Key}", new
        {
            key = "f-" + m.Key, name = RestoreRig.Zh("流程"), toOptionId = done, priority = 1, active = true,
            definition = new
            {
                shape = "sequence", when = (object?)null,
                stages = new[]
                {
                    new
                    {
                        code = "lead", name = RestoreRig.Zh("業務"), approvers = new { source = "group", groupIds = new[] { await _rig.GroupAsync("sales") } },
                        mode = "any", editableFields = Array.Empty<long>(), dueHours = (int?)24, onEmpty = "fallback"
                    }
                }
            }
        });
        await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", Workflow(new { required = true, noMatch = "block" }));
        var id = await _rig.AddAsync(m, "單");
        await _rig.DeleteAsync(id);
        _rig.Change(db => db.Set<ApprovalInstance>().Add(new ApprovalInstance
        {
            RecordId = id, ModuleId = db.Set<Module>().Single(x => x.Key == m.Key).Id, FromOptionId = open, ToOptionId = done,
            InitiatorUserId = "admin", TitleSnapshot = "單", RowVersion = "1", OperationId = "op"
        }));

        (await _rig.RejectedAsync(id, HttpStatusCode.Conflict)).Should().Contain("簽核");

        _rig.Change(db => db.Set<ApprovalInstance>().Single(a => a.RecordId == id).Status = ApprovalInstanceStatus.Withdrawn);
        await _rig.RestoreOkAsync(id);
    }

    /// <summary>
    /// 連帶刪除的明細列，表頭在刪除後核准鎖定：公式重算後有變也只有重算那次寫入不算人改的，取消刪除本身照樣被簽核擋下（400，#597）。
    /// </summary>
    [Fact]
    public async Task 重算有變_取消刪除仍被簽核擋下()
    {
        var (project, head, line) = (await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var parent = await _rig.RefAsync(line, head, detail: true);
        var by = await _rig.RefAsync(line, project, "cascade");
        var qty = await AddField(_rig.Admin, line.Key, "decimal", new { scale = 0 });
        var amount = await AddField(_rig.Admin, line.Key, "formula", new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0 });
        var total = await AddField(_rig.Admin, head.Key, "rollup", new { rollup = new { sourceFieldId = parent.Id, function = "sum", aggregateFieldId = qty.Id } });
        var status = await AddField(_rig.Admin, head.Key, "enum");
        var (open, done) = (await _rig.OptionAsync(status.Id, "處理中"), await _rig.OptionAsync(status.Id, "核准"));
        await _rig.OpenAsync(project, line, head);
        await ApprovalAsync(head, status.Id, open, done, total.Id);
        var p = await _rig.AddAsync(project, "專案");
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{head.Key}/records", new
        {
            values = new Dictionary<string, object?> { [head.Title] = "單" },
            details = new Dictionary<string, object[]> { [line.Key] = [new { values = new Dictionary<string, object> { [line.Title] = "列", [qty.Key] = 3, [by.Key] = p } }] }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var doc = (await JsonOf(res)).GetProperty("id").GetInt64();
        await _rig.DeleteAsync(p);
        _rig.Batch(p).MemberCount.Should().Be(2, "專案與連帶的明細列");
        void Status(long option) => _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == doc);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[status.Key] = $"opt_{option}";
            record.ValuesJson = values.ToJsonString();
        });
        Status(done);
        await _rig.PutOkAsync($"{Base}/fields/{amount.Id}", new
        {
            type = "formula", label = RestoreRig.Zh("欄位"), blockId = amount.BlockId,
            config = new { formula = $"{{{qty.Id}}} * 100", resultType = "number", scale = 0 }
        });

        await _rig.RejectedAsync(p, HttpStatusCode.BadRequest);
        (await JsonOf(await _rig.RestoreAsync(p))).GetProperty("errors").TryGetProperty($"details.{line.Key}", out _).Should().BeTrue("擋下的是簽核的明細鎖定");

        // 表頭退回沒鎖定的狀態就能還原，而且公式真的重算過：前面擋下時確實是「重算有變」
        Status(open);
        await _rig.RestoreOkAsync(p);
        (await _rig.GetAsync(doc)).GetProperty("details").GetProperty(line.Key)[0].GetProperty("values").GetProperty(amount.Key).GetDecimal().Should().Be(300m);
    }

    /// <summary>狀態「處理中 → 核准」要簽核的流程；核准後鎖定。適用條件看明細合計，明細才跟著一起鎖。</summary>
    private async Task ApprovalAsync(RestoreRig.Mod m, long statusId, long open, long done, long totalId)
    {
        object Workflow(object? approval) => new
        {
            statusFieldId = statusId, initialOptionId = open, states = new[] { new { optionId = open }, new { optionId = done } },
            transitions = new[] { new { from = open, to = done, groupIds = Array.Empty<long>(), approval } }
        };
        await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", Workflow(null));
        await _rig.PostOkAsync($"{Base}/approval-flows?module={m.Key}", new
        {
            key = "f-" + m.Key, name = RestoreRig.Zh("流程"), toOptionId = done, priority = 1, active = true,
            definition = new
            {
                shape = "sequence", when = new { all = new[] { new { field = totalId, op = "gte", value = 0 } } },
                stages = new[]
                {
                    new
                    {
                        code = "lead", name = RestoreRig.Zh("業務"), approvers = new { source = "group", groupIds = new[] { await _rig.GroupAsync("sales") } },
                        mode = "any", editableFields = Array.Empty<long>(), dueHours = (int?)24, onEmpty = "fallback"
                    }
                }
            }
        });
        await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", Workflow(new { required = true, noMatch = "block" }));
    }

    /// <summary>T-V29g：已有事實（根記錄與連帶成員）→ 409；連帶成員的模組關閉 → 409。</summary>
    [Fact]
    public async Task T_V29g_已有事實_或連帶成員的模組關閉()
    {
        var (parent, child) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var by = await _rig.RefAsync(child, parent, "cascade");
        await _rig.OpenAsync(parent, child);
        var p = await _rig.AddAsync(parent, "主");
        var c = await _rig.AddAsync(child, "子", (by.Key, p));
        await _rig.DeleteAsync(p);
        void Fact(long source) => _rig.Change(db => db.Set<EventFact>().Add(new EventFact
        {
            EventKey = "t", EffectCode = "e", SourceRecordId = source, ItemKey = 0, TargetRecordId = source + 1000000, OperationId = "op"
        }));
        void Clear() => _rig.Change(db => db.Set<EventFact>().RemoveRange(db.Set<EventFact>().Where(f => f.EventKey == "t")));

        Fact(p);
        (await _rig.RejectedAsync(p, HttpStatusCode.Conflict)).Should().Contain("已記帳");
        Clear();
        Fact(c);
        (await _rig.RejectedAsync(p, HttpStatusCode.Conflict)).Should().Be("會一起還原的記錄裡，有已記帳的單據，不能還原");
        Clear();
        SetStatus(child.Key, ModuleStatus.Closed);
        await _rig.RejectedAsync(p, HttpStatusCode.Conflict);
        SetStatus(child.Key, ModuleStatus.Active);
        SetStatus(parent.Key, ModuleStatus.Closed);
        await _rig.RejectedAsync(p, HttpStatusCode.Conflict);
        SetStatus(parent.Key, ModuleStatus.Active);
        await _rig.RestoreOkAsync(p);
    }

    /// <summary>T-V29f：來源已取消 → 409（看不到來源時不帶標題）；來源鎖定下游 → 409；重開後可以還原。</summary>
    [Fact]
    public async Task T_V29f_來源已取消或鎖定下游()
    {
        var r = await _trace.SetupAsync();
        await TargetWorkflowAsync(r, new { optionId = r.Closed, readOnly = true, cancelled = true });
        var t = await _trace.TargetAsync(r, 10);
        var ship = await _trace.ShipOkAsync(r, r.Draft, (t.Lines[0], 4));
        await _rig.DeleteAsync(ship);
        await _rig.SetAsync(t.Id, (r.TgtStatus, $"opt_{r.Closed}"));
        (await _rig.RejectedAsync(ship, HttpStatusCode.Conflict, "RestoreUpstreamCancelled")).Should().Be("來源單據「T」已取消，不能還原");

        // 狀態已有記錄時不能改取消類設定，鎖定下游另開一組
        r = await _trace.SetupAsync();
        await TargetWorkflowAsync(r, new { optionId = r.Closed, readOnly = true, locksDownstream = true });
        t = await _trace.TargetAsync(r, 10);
        ship = await _trace.ShipOkAsync(r, r.Draft, (t.Lines[0], 4));
        await _rig.DeleteAsync(ship);
        await _rig.SetAsync(t.Id, (r.TgtStatus, $"opt_{r.Closed}"));
        (await _rig.RejectedAsync(ship, HttpStatusCode.Conflict)).Should().StartWith("上游單據已結案：");

        await _rig.SetAsync(t.Id, (r.TgtStatus, $"opt_{r.Open}"));
        await _rig.RestoreOkAsync(ship);
    }

    /// <summary>
    /// #637：還原被來源擋下時，造成拒絕的來源一筆都看不到（沒有讀取權、範圍外、狀態隱藏）就是乾淨的通用 409，和其他看不到原因的情況分不出來；
    /// 看得到的人整份回應不變。
    /// </summary>
    [Theory]
    [InlineData("cancelled", "unreadable")]
    [InlineData("cancelled", "outside")]
    [InlineData("cancelled", "status")]
    [InlineData("locked", "unreadable")]
    [InlineData("locked", "outside")]
    [InlineData("locked", "status")]
    public async Task V637_RestoreBlockedByUpstream_HiddenReason_IsGeneric(string state, string hidden)
    {
        var r = await _trace.SetupAsync();
        await TargetWorkflowAsync(r, state == "cancelled"
            ? new { optionId = r.Closed, readOnly = true, cancelled = true } : new { optionId = r.Closed, readOnly = true, locksDownstream = true });
        var t = await _trace.TargetAsync(r, 10);
        var ship = await _trace.ShipOkAsync(r, r.Draft, (t.Lines[0], 4));
        await _rig.DeleteAsync(ship);
        await _rig.SetAsync(t.Id, (r.TgtStatus, $"opt_{r.Closed}"));

        var seen = await VisibilityTestKit.OutcomeAsync(await _rig.RestoreAsync(ship));
        if (state == "cancelled") seen.Should().Be("""409 {"message":"來源單據「T」已取消，不能還原","code":"RestoreUpstreamCancelled"}""");
        else seen.Should().StartWith("409 ").And.Contain("上游單據已結案：");

        await HideTargetAsync(r, hidden);
        await _rig.RejectedAsync(ship, HttpStatusCode.Conflict, client: app.AsUser("sales01"));
        await VisibilityTestKit.ShouldBeGenericAsync(await _rig.RestoreAsync(ship, app.AsUser("sales01")), $"{state}／{hidden}");
    }

    /// <summary>#637：兩張來源都取消、只看得到其中一張：不論先檢查到哪一張，都只說看得到的那張。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task V637_RestoreBlockedByTwoUpstreams_NamesTheVisibleOne(int visible)
    {
        var r = await _trace.SetupAsync();
        await TargetWorkflowAsync(r, new { optionId = r.Closed, readOnly = true, cancelled = true });
        var targets = new[] { await _trace.TargetAsync(r, 10), await _trace.TargetAsync(r, 10) };
        await _rig.SetAsync(targets[0].Id, (r.TgtTitle, "甲來源"));
        await _rig.SetAsync(targets[1].Id, (r.TgtTitle, "乙來源"));
        var ship = await _trace.ShipOkAsync(r, r.Draft, (targets[0].Lines[0], 4), (targets[1].Lines[0], 3));
        await _rig.DeleteAsync(ship);
        foreach (var t in targets) await _rig.SetAsync(t.Id, (r.TgtStatus, $"opt_{r.Closed}"));
        await HideTargetAsync(r, "outside");
        _trace.Db(db => db.Set<Record>().Single(x => x.Id == targets[visible].Id).OwnerUserId = "sales01");

        (await VisibilityTestKit.OutcomeAsync(await _rig.RestoreAsync(ship, app.AsUser("sales01"))))
            .Should().Be($$"""409 {"message":"來源單據「{{(visible == 0 ? "甲來源" : "乙來源")}}」已取消，不能還原","code":"RestoreUpstreamCancelled"}""");
    }

    /// <summary>
    /// #637：一張來源（甲）已取消、另一張（乙）鎖定下游。同一筆記錄指向兩張時，先說看得到的取消來源，再說看得到的鎖定來源，都看不到才是通用結果，
    /// 和兩張的先後無關；分別由兩列明細指向時照日誌順序，說第一個看得到的。
    /// </summary>
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, false, false)]
    public async Task V637_RestoreBlockedByCancelledAndLocked_NamesTheVisibleOne(bool sameRecord, bool cancelledFirst, bool cancelledVisible, bool lockedVisible)
    {
        var r = await _trace.SetupAsync();
        var status = long.Parse(r.TgtStatus[2..]);
        var voided = await _rig.OptionAsync(status, "作廢");
        object T(long from, long to) => new { from, to, groupIds = Array.Empty<long>() };
        await _rig.PutOkAsync($"{Base}/modules/{r.Tgt}/workflow", new
        {
            statusFieldId = status, initialOptionId = r.Open,
            states = new object[]
            {
                new { optionId = r.Open }, new { optionId = r.Closed, readOnly = true, locksDownstream = true }, new { optionId = voided, readOnly = true, cancelled = true }
            },
            transitions = new[] { T(r.Open, r.Closed), T(r.Closed, r.Open), T(r.Open, voided) }
        });
        var (first, second) = (await _trace.TargetAsync(r, 10), await _trace.TargetAsync(r, 10));
        var (cancelled, locked) = cancelledFirst ? (first, second) : (second, first);
        await _rig.SetAsync(cancelled.Id, (r.TgtTitle, "甲來源"));
        await _rig.SetAsync(locked.Id, (r.TgtTitle, "乙來源"));
        long ship;
        if (sameRecord)
        {
            // 表頭的兩個追溯欄位；明細指向沒問題的第三張
            ship = await _trace.ShipOkAsync(r, r.Draft, ((await _trace.TargetAsync(r, 10)).Lines[0], 4));
            var target = new RestoreRig.Mod(r.Tgt, r.TgtTitle);
            var holder = new RestoreRig.Mod(r.Ship, r.ShipTitle);
            var (a, b) = (await _rig.RefAsync(holder, target), await _rig.RefAsync(holder, target));
            await _rig.SetAsync(ship, (a.Key, first.Id), (b.Key, second.Id));
            _rig.Change(db =>
            {
                foreach (var f in db.Set<Field>().Where(f => f.Id == a.Id || f.Id == b.Id).ToList()) f.Config = f.Config with { Relation = ReferenceRelation.HeaderTrace };
            });
        }
        else ship = await _trace.ShipOkAsync(r, r.Draft, (first.Lines[0], 4), (second.Lines[0], 3));
        await _rig.DeleteAsync(ship);
        await _rig.SetAsync(cancelled.Id, (r.TgtStatus, $"opt_{voided}"));
        await _rig.SetAsync(locked.Id, (r.TgtStatus, $"opt_{r.Closed}"));
        await HideTargetAsync(r, "outside");
        _trace.Db(db =>
        {
            if (cancelledVisible) db.Set<Record>().Single(x => x.Id == cancelled.Id).OwnerUserId = "sales01";
            if (lockedVisible) db.Set<Record>().Single(x => x.Id == locked.Id).OwnerUserId = "sales01";
        });

        var sales = app.AsUser("sales01");
        await _rig.RejectedAsync(ship, HttpStatusCode.Conflict, client: sales);
        var outcome = await VisibilityTestKit.OutcomeAsync(await _rig.RestoreAsync(ship, sales));
        if (cancelledVisible && (sameRecord || cancelledFirst || !lockedVisible))
            outcome.Should().Be("""409 {"message":"來源單據「甲來源」已取消，不能還原","code":"RestoreUpstreamCancelled"}""");
        else if (lockedVisible) outcome.Should().StartWith("""409 {"message":"上游單據已結案：""").And.Contain("乙來源").And.NotContain("甲來源").And.NotContain("code");
        else await VisibilityTestKit.ShouldBeGenericAsync(await _rig.RestoreAsync(ship, sales), "兩張都看不到");
    }

    /// <summary>業務看不到來源的狀態：沒有讀取權、範圍只到本人（來源都是管理員建的）、狀態欄位隱藏。</summary>
    private async Task HideTargetAsync(TraceTotalRig.Rig r, string how)
    {
        if (how == "unreadable") await _rig.PermissionsAsync(r.Tgt, []);
        else if (how == "outside") await _rig.PermissionsAsync(r.Tgt, [("sales", RestoreRig.Priv(), "own")]);
        else await _rig.PermissionsAsync(r.Tgt, [("sales", RestoreRig.Priv(), "all")],
            new { fieldId = long.Parse(r.TgtStatus[2..]), groupId = await _rig.GroupAsync("sales"), access = "hidden" });
    }

    /// <summary>T-V29f：還原的單據自己是取消狀態時不占數量，來源已取消也放行。</summary>
    [Fact]
    public async Task T_V29f_自己是取消狀態時可以還原()
    {
        var r = await _trace.SetupAsync();
        await TargetWorkflowAsync(r, new { optionId = r.Closed, readOnly = true, cancelled = true });
        var t = await _trace.TargetAsync(r, 10);
        var ship = await _trace.ShipOkAsync(r, r.Draft, (t.Lines[0], 4));
        await _rig.DeleteAsync(ship);
        // 取消類是唯讀、本來刪不掉；已刪除的單據會變成取消狀態只有直接改資料（例：匯入舊資料）這一種來路
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == ship);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[r.ShipStatus] = $"opt_{r.Void}";
            record.ValuesJson = values.ToJsonString();
        });
        await _rig.SetAsync(t.Id, (r.TgtStatus, $"opt_{r.Closed}"));

        await _rig.RestoreOkAsync(ship);
    }

    private Task TargetWorkflowAsync(TraceTotalRig.Rig r, object closed) => _rig.PutOkAsync($"{Base}/modules/{r.Tgt}/workflow", new
    {
        statusFieldId = long.Parse(r.TgtStatus[2..]), initialOptionId = r.Open, states = new[] { new { optionId = r.Open }, closed },
        transitions = new object[] { new { from = r.Open, to = r.Closed, groupIds = Array.Empty<long>() }, new { from = r.Closed, to = r.Open, groupIds = Array.Empty<long>() } }
    });

    private sealed record StateDoc(RestoreRig.Mod Mod, string Parent);

    /// <summary>有狀態流程的模組，參照 <paramref name="parent"/>；回傳的函式改起始狀態的設定（readOnly、editGroupIds）。</summary>
    private async Task<(StateDoc Doc, Func<object, Task> SetState)> WithWorkflowAsync(RestoreRig.Mod parent, string onDelete)
    {
        var m = await _rig.ModuleAsync();
        var by = await _rig.RefAsync(m, parent, onDelete);
        var status = await AddField(_rig.Admin, m.Key, "enum");
        var (open, done) = (await _rig.OptionAsync(status.Id, "處理中"), await _rig.OptionAsync(status.Id, "完成"));
        await _rig.OpenAsync(parent, m);
        async Task SaveAsync(object state)
        {
            var node = JsonSerializer.SerializeToNode(state)!.AsObject();
            node["optionId"] = open;
            await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", new
            {
                statusFieldId = status.Id, initialOptionId = open, states = new object[] { node, new { optionId = done } },
                transitions = new object[] { new { from = open, to = done, groupIds = Array.Empty<long>() } }
            });
        }
        await SaveAsync(new { });
        return (new StateDoc(m, by.Key), SaveAsync);
    }

    private void SetStatus(string moduleKey, ModuleStatus status) => _rig.Change(db => db.Set<Module>().Single(m => m.Key == moduleKey).Status = status);

    /// <summary>直接硬刪一筆（模擬已到期清除）。</summary>
    private void HardDelete(long id) => _rig.Change(db =>
    {
        db.Set<RecordIndex>().RemoveRange(db.Set<RecordIndex>().Where(i => i.RecordId == id));
        db.Set<RecordHistory>().RemoveRange(db.Set<RecordHistory>().Where(h => h.RecordId == id));
        db.Set<Record>().Remove(db.Set<Record>().Single(r => r.Id == id));
    });
}
