using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>刪除期間公式改過、還原時照現在的設定重算（階段 5 設計 §8.6a）：結果要和同模組沒刪過的單據一致。</summary>
[Trait("Category", "Postgres")]
public class RestoreFormulaTests(TestApp app) : IClassFixture<TestApp>, IDisposable
{
    private readonly RestoreRig _rig = new(app);

    /// <summary>各案例共用一個主機：調過的時鐘要還原。</summary>
    public void Dispose() => app.Clock.Fixed = null;

    /// <summary>單據（匯率、合計彙總、合計加匯率）＋明細（數量、金額公式）。</summary>
    private sealed record Doc(RestoreRig.Mod Head, RestoreRig.Mod Line, (long Id, string Key) Rate, (long Id, string Key) Qty,
        (long Id, string Key, long BlockId) Amount, string Total, string Grand);

    private async Task<Doc> DocAsync()
    {
        var (head, line) = (await _rig.ModuleAsync(), await _rig.ModuleAsync());
        var parent = await _rig.RefAsync(line, head, detail: true);
        var rate = await AddField(_rig.Admin, head.Key, "decimal", new { scale = 2 });
        var qty = await AddField(_rig.Admin, line.Key, "decimal", new { scale = 0 });
        var amount = await AddField(_rig.Admin, line.Key, "formula", new { formula = $"{{{qty.Id}}} * 2", resultType = "number", scale = 0, isFilterable = true });
        var total = await AddField(_rig.Admin, head.Key, "rollup", new { rollup = new { sourceFieldId = parent.Id, function = "sum", aggregateFieldId = amount.Id } });
        var grand = await AddField(_rig.Admin, head.Key, "formula", new { formula = $"{{{total.Id}}} + {{{rate.Id}}}", resultType = "number", scale = 2 });
        await _rig.OpenAsync(line, head);
        return new Doc(head, line, (rate.Id, rate.Key), (qty.Id, qty.Key), amount, total.Key, grand.Key);
    }

    private async Task<long> CreateAsync(Doc d, params decimal[] lines)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{d.Head.Key}/records", new
        {
            values = new Dictionary<string, object?> { [d.Head.Title] = "單", [d.Rate.Key] = 1.25m },
            details = new Dictionary<string, object[]>
            {
                [d.Line.Key] = lines.Select(q => (object)new { values = new Dictionary<string, object> { [d.Line.Title] = "列", [d.Qty.Key] = q } }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private Task ChangeAsync((long Id, string Key, long BlockId) field, object config) => _rig.PutOkAsync($"{Base}/fields/{field.Id}",
        new { type = "formula", label = RestoreRig.Zh("欄位"), config, blockId = field.BlockId });

    /// <summary>表頭與每列明細的值（參照表頭的欄位除外），可以直接和另一張比對。</summary>
    private async Task<(string Head, string[] Lines)> ValuesAsync(Doc d, long id)
    {
        var record = await _rig.GetAsync(id);
        string Text(JsonElement r, string? skip) => string.Join("；", r.GetProperty("values").EnumerateObject()
            .Where(p => p.Name != skip && p.Value.ValueKind != JsonValueKind.Null).OrderBy(p => p.Name).Select(p => $"{p.Name}={p.Value.GetRawText()}"));
        var link = _rig.Query(db => db.Set<Field>().Single(f => f.Type == FieldType.Reference && f.ModuleId == db.Set<Module>().Single(m => m.Key == d.Line.Key).Id).Key);
        return (Text(record, null), record.GetProperty("details").GetProperty(d.Line.Key).EnumerateArray().Select(l => Text(l, link)).ToArray());
    }

    private double[] AmountIndex(Doc d, long head) => _rig.Query(db =>
    {
        var link = db.Set<Field>().Single(f => f.Type == FieldType.Reference && f.ModuleId == db.Set<Module>().Single(m => m.Key == d.Line.Key).Id).Id;
        var lines = db.Set<RecordIndex>().Where(i => i.FieldId == link && i.RefKey == head.ToString()).Select(i => i.RecordId);
        return db.Set<RecordIndex>().Where(i => i.FieldId == d.Amount.Id && lines.Contains(i.RecordId)).Select(i => i.NumberValue!.Value).OrderBy(v => v).ToArray();
    });

    [Fact]
    public async Task 刪除後改公式_還原照新公式算_彙總與索引一起對()
    {
        var d = await DocAsync();
        var (kept, gone) = (await CreateAsync(d, 3, 4), await CreateAsync(d, 3, 4));
        await _rig.DeleteAsync(gone);
        // 公式、小數位都改；明細公式改成引用表頭
        await ChangeAsync(d.Amount, new { formula = $"{{{d.Qty.Id}}} * {{$parent.{d.Rate.Id}}} / 3", resultType = "number", scale = 3, isFilterable = true });

        await _rig.RestoreOkAsync(gone);

        var (expected, actual) = (await ValuesAsync(d, kept), await ValuesAsync(d, gone));
        actual.Head.Should().Be(expected.Head);
        actual.Lines.Should().Equal(expected.Lines);
        (await _rig.GetAsync(gone)).GetProperty("values").GetProperty(d.Total).GetDecimal().Should().Be(1.25m + 1.667m, "3×1.25÷3 與 4×1.25÷3 取三位");
        AmountIndex(d, gone).Should().Equal(AmountIndex(d, kept)).And.HaveCount(2);
    }

    [Fact]
    public async Task 刪除後新增公式欄位_還原時補算()
    {
        var d = await DocAsync();
        var (kept, gone) = (await CreateAsync(d, 5), await CreateAsync(d, 5));
        await _rig.DeleteAsync(gone);
        var twice = await AddField(_rig.Admin, d.Head.Key, "formula", new { formula = $"{{{d.Rate.Id}}} * 2", resultType = "number", scale = 2 });
        // 表頭公式先算，引用它的明細公式才會用新值
        var byHead = await AddField(_rig.Admin, d.Line.Key, "formula", new { formula = $"{{{d.Qty.Id}}} * {{$parent.{twice.Id}}}", resultType = "number", scale = 2 });

        await _rig.RestoreOkAsync(gone);

        var record = await _rig.GetAsync(gone);
        record.GetProperty("values").GetProperty(twice.Key).GetDecimal().Should().Be(2.5m);
        record.GetProperty("details").GetProperty(d.Line.Key)[0].GetProperty("values").GetProperty(byHead.Key).GetDecimal().Should().Be(12.5m);
        var (expected, actual) = (await ValuesAsync(d, kept), await ValuesAsync(d, gone));
        actual.Head.Should().Be(expected.Head);
        actual.Lines.Should().Equal(expected.Lines);
    }

    /// <summary>
    /// 把明細列掛到另一筆上層底下。產品沒有這個操作，只能直接改資料；用來做出「編號比表頭小的明細」，
    /// 批次成員依編號讀出時明細會排在表頭前面。
    /// </summary>
    private void Move(long row, long to) => _rig.Change(db =>
    {
        var record = db.Set<Record>().Single(r => r.Id == row);
        var link = db.Set<Field>().AsEnumerable().Single(f => f.ModuleId == record.ModuleId && f.Config.Relation == ReferenceRelation.Detail);
        var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
        values[link.Key] = to;
        record.ValuesJson = values.ToJsonString();
        db.Set<RecordIndex>().Single(i => i.RecordId == row && i.FieldId == link.Id).RefKey = to.ToString();
    });

    private decimal Stored(long id, string key) =>
        JsonNode.Parse(_rig.Query(db => db.Set<Record>().AsNoTracking().Single(r => r.Id == id).ValuesJson))![key]!.GetValue<decimal>();

    /// <summary>先算表頭、再算引用它的明細，和成員的編號順序無關。</summary>
    [Fact]
    public async Task 明細編號比表頭小_還原時仍先算表頭()
    {
        var d = await DocAsync();
        var twice = await AddField(_rig.Admin, d.Head.Key, "formula", new { formula = $"{{{d.Rate.Id}}} * 2", resultType = "number", scale = 2 });
        var byHead = await AddField(_rig.Admin, d.Line.Key, "formula", new { formula = $"{{{d.Qty.Id}}} * {{$parent.{twice.Id}}}", resultType = "number", scale = 2 });
        var first = await CreateAsync(d, 4);
        var line = (await _rig.GetAsync(first)).GetProperty("details").GetProperty(d.Line.Key)[0].GetProperty("id").GetInt64();
        var later = await CreateAsync(d);
        line.Should().BeLessThan(later);
        Move(line, later);
        await _rig.DeleteAsync(later);
        await ChangeAsync(twice, new { formula = $"{{{d.Rate.Id}}} * 4", resultType = "number", scale = 2 });

        await _rig.RestoreOkAsync(later);

        Stored(later, twice.Key).Should().Be(5m);
        Stored(line, byHead.Key).Should().Be(20m, "4 × 新的表頭公式 5");
    }

    /// <summary>表頭、明細、子表三層都用公式往上引用，編號由下往上遞增。三層單據只能由套件宣告，沿用子表核心測試的套件。</summary>
    [Fact]
    public async Task 三層單據編號由下往上_還原時由上往下算()
    {
        var imported = await _rig.Admin.PostAsync($"{Base}/apps/packages/import",
            new StringContent(SubLineCoreTests.Package(), System.Text.Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        await _rig.PostOkAsync($"{Base}/apps/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        const string doc = "tsl-doc", line = "tsl-line", alloc = "tsl-alloc";
        var (d, l, a) = (await FieldsByLabel(_rig.Admin, doc), await FieldsByLabel(_rig.Admin, line), await FieldsByLabel(_rig.Admin, alloc));
        var rate = await AddField(_rig.Admin, doc, "decimal", new { scale = 2 });
        var top = await AddField(_rig.Admin, doc, "formula", new { formula = $"{{{rate.Id}}} * 2", resultType = "number", scale = 2 });
        var mid = await AddField(_rig.Admin, line, "formula", new { formula = $"{{{l["數量"][2..]}}} * {{$parent.{top.Id}}}", resultType = "number", scale = 2 });
        var low = await AddField(_rig.Admin, alloc, "formula", new { formula = $"{{{a["數量"][2..]}}} * {{$parent.{mid.Id}}}", resultType = "number", scale = 2 });
        async Task<(long Doc, long Line, long Alloc)> NewAsync()
        {
            var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{doc}/records", new
            {
                values = new Dictionary<string, object> { [d["單號"]] = "單", [rate.Key] = 1.5m },
                details = new Dictionary<string, object[]>
                {
                    [line] = [new
                    {
                        values = new Dictionary<string, object> { [l["品名"]] = "列", [l["數量"]] = 2 },
                        details = new Dictionary<string, object[]> { [alloc] = [new { values = new Dictionary<string, object> { [a["代號"]] = "A", [a["數量"]] = 3 } }] }
                    }]
                }
            });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            var id = (await JsonOf(res)).GetProperty("id").GetInt64();
            var row = Child(line, id);
            return (id, row, Child(alloc, row));
        }
        var (one, two, three) = (await NewAsync(), await NewAsync(), await NewAsync());
        Move(one.Alloc, two.Line);
        Move(two.Line, three.Doc);
        new[] { one.Alloc, two.Line, three.Doc }.Should().BeInAscendingOrder();
        Stored(one.Alloc, low.Key).Should().Be(18m, "3 × (2 × (1.5 × 2))");
        await _rig.DeleteAsync(three.Doc);
        _rig.Batch(three.Doc).MemberCount.Should().Be(6, "表頭、兩列明細、三列分配");
        await ChangeAsync(top, new { formula = $"{{{rate.Id}}} * 4", resultType = "number", scale = 2 });

        await _rig.RestoreOkAsync(three.Doc);

        Stored(three.Doc, top.Key).Should().Be(6m);
        Stored(two.Line, mid.Key).Should().Be(12m, "2 × 新的表頭公式 6");
        Stored(one.Alloc, low.Key).Should().Be(36m, "3 × 新的明細公式 12");
    }

    /// <summary>某筆記錄底下唯一的一列。</summary>
    private long Child(string module, long parent) => _rig.Query(db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;   // 先查完：PostgreSQL 不能在讀取途中再下另一個查詢
        var link = db.Set<Field>().Where(f => f.ModuleId == moduleId).AsEnumerable().Single(f => f.Config.Relation == ReferenceRelation.Detail);
        return db.Set<RecordIndex>().Single(i => i.FieldId == link.Id && i.RefKey == parent.ToString()).RecordId;
    });

    /// <summary>
    /// 跨記錄檢查看的是重算後的值：刪除時的舊值不撞，照新公式算出來就和現有的一筆重複，整批不還原。
    /// 公式欄位不能當分組欄位，用「等於某值的最多一筆」表達不可重複。
    /// </summary>
    [Fact]
    public async Task 重算後的公式值撞到唯一檢查_整批不還原()
    {
        var d = await DocAsync();
        await CreateAsync(d, 5);
        var gone = await CreateAsync(d, 5, 1);
        await _rig.DeleteAsync(gone);
        object Times(int by) => new { formula = $"{{{d.Qty.Id}}} * {by}", resultType = "number", scale = 0, isFilterable = true };
        await ChangeAsync(d.Amount, Times(4));
        await _rig.PostOkAsync($"{Base}/checks", new
        {
            key = "chk-" + Guid.NewGuid().ToString("N")[..8], name = RestoreRig.Zh("金額 20 只能一筆"), moduleKey = d.Line.Key, active = true,
            definition = new
            {
                groupBy = Array.Empty<long>(), function = "count", fieldId = (long?)null,
                where = new { all = new[] { new { field = d.Amount.Id, op = "eq", value = 20 } } },
                assert = new { op = "lte", limit = new { @const = 1, field = (long?)null, via = (long?)null } }, message = RestoreRig.Zh("金額 20 已經有一筆")
            }
        });

        (await _rig.RejectedAsync(gone, HttpStatusCode.BadRequest)).Should().Contain("金額 20 已經有一筆");
        (await _rig.CountAsync(d.Head)).Should().Be(1, "表頭也沒有回來");
        AmountIndex(d, gone).Should().Equal([2d, 10d], "索引也退回刪除時的值");

        // 公式改回去就不撞了：擋的是重算後的值，不是刪除時的值
        await ChangeAsync(d.Amount, Times(2));
        await _rig.RestoreOkAsync(gone);
    }

    /// <summary>已固定的單據（這裡是唯讀的取消狀態）不隨公式變更重算，還原後也保留原值，和同狀態沒刪過的一樣。</summary>
    [Fact]
    public async Task 已固定的單據還原後保留原值()
    {
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        var amount = await AddField(_rig.Admin, d.Line, "formula", new { formula = $"{{{d.QtyId}}} * 2", resultType = "number", scale = 0 });
        var link = _rig.Query(db => db.Set<Field>().Single(f => f.Type == FieldType.Reference && f.ModuleId == db.Set<Module>().Single(m => m.Key == d.Line).Id).Id);
        var total = await AddField(_rig.Admin, d.Key, "rollup", new { rollup = new { sourceFieldId = link, function = "sum", aggregateFieldId = amount.Id } });
        var grand = await AddField(_rig.Admin, d.Key, "formula", new { formula = $"{{{total.Id}}} + 1", resultType = "number", scale = 0 });
        var (kept, gone) = (await docs.DocAsync(d, "2020-01-05", null, 4), await docs.DocAsync(d, "2020-01-05", null, 4));
        (await docs.SetAsync(kept, new() { [d.Status] = $"opt_{d.Cancel}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await _rig.DeleteAsync(gone);
        // 取消是唯讀、本來刪不掉；已刪除的單據會變成取消狀態只有直接改資料這一種來路
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == gone);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[d.Status] = $"opt_{d.Cancel}";
            record.ValuesJson = values.ToJsonString();
        });
        await ChangeAsync(amount, new { formula = $"{{{d.QtyId}}} * 100", resultType = "number", scale = 0 });
        await ChangeAsync(grand, new { formula = $"{{{total.Id}}} + 5000", resultType = "number", scale = 0 });

        await _rig.RestoreOkAsync(gone);

        foreach (var id in new[] { kept, gone })
        {
            var record = await _rig.GetAsync(id);
            var values = record.GetProperty("values");
            (record.GetProperty("details").GetProperty(d.Line)[0].GetProperty("values").GetProperty(amount.Key).GetDecimal(),
                values.GetProperty(total.Key).GetDecimal(), values.GetProperty(grand.Key).GetDecimal()).Should().Be((8m, 8m, 9m), id == kept ? "沒刪過的" : "還原的");
        }
    }

    /// <summary>
    /// 核准後鎖定的記錄，刪除後才新增履約衍生公式，又有簽核流程用它當條件（公式因此在鎖定欄位裡）：還原時補算是系統重算，
    /// 不是有人改鎖定欄位，不能被簽核後盾擋下。履約欄位設計器不能宣告，直接改庫。
    /// 營運時區在刪除前、後往前或往回調，「刪除後才新增」的時間比較會失準：有存值的在任何情況都不能被改寫，只接受漏補或多補空白（#597 第二輪）。
    /// </summary>
    /// <param name="beforeDelete">建好欄位之後、刪除之前，牆上時間跳幾小時。</param>
    /// <param name="afterDelete">刪除之後、改公式與新增欄位之前，牆上時間再跳幾小時。</param>
    /// <param name="blankFilled">核准時算出空白的那一個會不會被補上。</param>
    /// <param name="newFilled">刪除後才新增的那一個會不會補上。</param>
    [Theory]
    [InlineData(0, 0, false, true)]
    [InlineData(-5, 0, true, true)]
    [InlineData(5, 0, false, true)]
    [InlineData(0, -5, false, false)]
    [InlineData(0, 5, false, true)]
    public async Task 簽核鎖定的記錄_刪除後新增履約衍生公式_還原時補算(int beforeDelete, int afterDelete, bool blankFilled, bool newFilled)
    {
        var wall = new DateTime(2026, 12, 30, 12, 0, 0);
        void Tick(int hours = 0) => app.Clock.Fixed = wall = wall.AddHours(hours).AddMinutes(1);
        Tick();
        var m = await _rig.ModuleAsync();
        var status = await AddField(_rig.Admin, m.Key, "enum");
        var (open, done) = (await _rig.OptionAsync(status.Id, "處理中"), await _rig.OptionAsync(status.Id, "核准"));
        var got = await AddField(_rig.Admin, m.Key, "decimal", new { scale = 0 });
        var locked = await AddField(_rig.Admin, m.Key, "formula", new { formula = $"{{{got.Id}}} + 1", resultType = "number", scale = 0 });
        // 除以 0 算出空白：刪除前就有的欄位沒有值，不是「還沒算過」（#597）
        var blank = await AddField(_rig.Admin, m.Key, "formula", new { formula = $"{{{got.Id}}} / 0", resultType = "number", scale = 0 });
        await _rig.OpenAsync(m);
        object Workflow(object? approval) => new
        {
            statusFieldId = status.Id, initialOptionId = open, states = new[] { new { optionId = open }, new { optionId = done } },
            transitions = new[] { new { from = open, to = done, groupIds = Array.Empty<long>(), approval } }
        };
        var sales = await _rig.GroupAsync("sales");
        Task FlowAsync(string key, int priority, object? when) => _rig.PostOkAsync($"{Base}/approval-flows?module={m.Key}", new
        {
            key = $"{key}-{m.Key}", name = RestoreRig.Zh("流程"), toOptionId = done, priority, active = true,
            definition = new
            {
                shape = "sequence", when,
                stages = new[]
                {
                    new
                    {
                        code = "lead", name = RestoreRig.Zh("業務"), approvers = new { source = "group", groupIds = new[] { sales } },
                        mode = "any", editableFields = Array.Empty<long>(), dueHours = (int?)24, onEmpty = "fallback"
                    }
                }
            }
        });
        await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", Workflow(null));
        await FlowAsync("all", 1, null);
        await _rig.PutOkAsync($"{Base}/modules/{m.Key}/workflow", Workflow(new { required = true, noMatch = "block" }));
        var id = await _rig.AddAsync(m, "單", (got.Key, 3));
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == id);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[status.Key] = $"opt_{done}";   // 已核准
            record.ValuesJson = values.ToJsonString();
            var field = db.Set<Field>().Single(f => f.Id == got.Id);
            field.Config = field.Config with { TraceTotal = new DynamicModules.Domain.ValueObjects.TraceTotalConfig("baseline", null, null, []) };
            // 沒有來源單據，數量 3 全是人工基準量；少了它，履約欄位會被重算成 0
            db.Set<TraceTotalBaseline>().Add(new TraceTotalBaseline { RecordId = id, FieldId = got.Id, Qty = 3, UpdatedBy = "admin", UpdatedTimeUtc = DateTime.UtcNow });
        });
        Tick(beforeDelete);
        await _rig.DeleteAsync(id);
        Tick(afterDelete);
        await ChangeAsync(locked, new { formula = $"{{{got.Id}}} + 100", resultType = "number", scale = 0 });
        await ChangeAsync(blank, new { formula = $"{{{got.Id}}} * 5", resultType = "number", scale = 0 });
        var derived = await AddField(_rig.Admin, m.Key, "formula", new { formula = $"{{{got.Id}}} * 2", resultType = "number", scale = 0 });
        await FlowAsync("big", 2, new { all = new[] { new { field = derived.Id, op = "gt", value = 0 } } });

        await _rig.RestoreOkAsync(id);

        Stored(id, locked.Key).Should().Be(4m, "已有的公式保留核准時的值");
        var restored = await _rig.GetAsync(id);
        (RestoreRig.Value(restored, derived.Key)?.GetDecimal()).Should().Be(newFilled ? 6m : null, "刪除後才新增的履約衍生公式");
        // 空白不留值，分不出是「算過是空白」還是「還沒算過」：時區往回調過就會多補這一個，不是改寫
        (RestoreRig.Value(restored, blank.Key)?.GetDecimal()).Should().Be(blankFilled ? 15m : null, "核准時算出來就是空白");
    }

    /// <summary>已固定的記錄，刪除時被清空的來源沒接回來：是資料變了，筆數要跟著少，不能留著舊的彙總。一筆都沒接回時，沒有接回的寫入會順帶重算，全靠還原自己算。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task 已固定的單據_沒接回的來源不留在彙總裡(int relinked)
    {
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        var note = await _rig.ModuleAsync();
        var by = await _rig.RefAsync(note, new RestoreRig.Mod(d.Key, d.Title), "setNull");
        await _rig.OpenAsync(note);
        var count = await AddField(_rig.Admin, d.Key, "rollup", new { rollup = new { sourceFieldId = by.Id, function = "count" } });
        var (doc, other) = (await docs.DocAsync(d, "2020-01-05"), await docs.DocAsync(d, "2020-01-05"));
        for (var i = 0; i < relinked; i++) await _rig.AddAsync(note, "仍空", (by.Key, doc));
        var moved = await _rig.AddAsync(note, "改掉了", (by.Key, doc));
        await _rig.DeleteAsync(doc);
        await _rig.SetAsync(moved, (by.Key, other));
        _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == doc);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[d.Status] = $"opt_{d.Cancel}";
            record.ValuesJson = values.ToJsonString();
        });

        (await _rig.RestoreOkAsync(doc)).GetProperty("skippedRelinks").GetArrayLength().Should().Be(1);

        RestoreRig.Value(await _rig.GetAsync(doc), count.Key)!.Value.GetDecimal().Should().Be(relinked);
        RestoreRig.Value(await _rig.GetAsync(other), count.Key)!.Value.GetDecimal().Should().Be(1);
    }

    /// <summary>
    /// 已固定的單據保留舊值，公式卻改了結果型別（數字、日期雙向）：值不動，索引對不上就留空，還原與改公式都不能失敗（#597 第三輪）。
    /// 履約衍生的公式在刪除前往回調時區時也走同一條。沒刪過的同狀態單據一起比：重建索引的每條路徑要一致。
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, -5)]
    [InlineData(false, -5)]
    public async Task 已固定的單據_公式改結果型別_保留舊值且索引留空(bool toDate, int beforeDelete)
    {
        var wall = new DateTime(2026, 12, 30, 12, 0, 0);
        void Tick(int hours = 0) => app.Clock.Fixed = wall = wall.AddHours(hours).AddMinutes(1);
        Tick();
        var docs = new PeriodLockRig(app);
        var d = await docs.SetupAsync();
        var got = await AddField(_rig.Admin, d.Key, "decimal", new { scale = 0 });
        var number = new { formula = $"{{{got.Id}}} + 1", resultType = "number", scale = 0, isFilterable = true };
        var date = new { formula = $"DATEADD({{{d.DateId}}}, {{{got.Id}}})", resultType = "date", isFilterable = true };
        var (before, after) = toDate ? ((object)number, (object)date) : (date, number);
        var calc = await AddField(_rig.Admin, d.Key, "formula", before);
        var old = toDate ? "4" : "\"2020-01-08\"";
        var (kept, gone) = (await docs.DocAsync(d, "2020-01-05"), await docs.DocAsync(d, "2020-01-05"));
        string Raw(long id) => JsonNode.Parse(_rig.Query(db => db.Set<Record>().AsNoTracking().Single(r => r.Id == id).ValuesJson))![calc.Key]!.ToJsonString();
        int Indexed(long id) => _rig.Query(db => db.Set<RecordIndex>().Count(i => i.FieldId == calc.Id && i.RecordId == id));
        foreach (var id in new[] { kept, gone })
        {
            (await docs.SetAsync(id, new() { [got.Key] = 3 })).StatusCode.Should().Be(HttpStatusCode.OK);
            (Raw(id), Indexed(id)).Should().Be((old, 1), "改型別之前有值也有索引");
        }
        _rig.Change(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == got.Id);
            field.Config = field.Config with { TraceTotal = new DynamicModules.Domain.ValueObjects.TraceTotalConfig("baseline", null, null, []) };
            // 沒有來源單據，數量 3 全是人工基準量；少了它，還原時履約欄位會被重算成 0、公式跟著變
            foreach (var id in new[] { kept, gone })
                db.Set<TraceTotalBaseline>().Add(new TraceTotalBaseline { RecordId = id, FieldId = got.Id, Qty = 3, UpdatedBy = "admin", UpdatedTimeUtc = DateTime.UtcNow });
        });
        // 取消是唯讀、本來刪不掉：刪除後才直接改成取消
        void Cancel(long id) => _rig.Change(db =>
        {
            var record = db.Set<Record>().Single(x => x.Id == id);
            var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[d.Status] = $"opt_{d.Cancel}";
            record.ValuesJson = values.ToJsonString();
        });
        Cancel(kept);
        Tick(beforeDelete);
        await _rig.DeleteAsync(gone);
        Cancel(gone);
        Tick();

        await ChangeAsync(calc, after);
        await _rig.RestoreOkAsync(gone);

        foreach (var id in new[] { kept, gone })
            (Raw(id), Indexed(id)).Should().Be((old, 0), id == kept ? "沒刪過的" : "還原的");

        await ChangeAsync(calc, before);
        foreach (var id in new[] { kept, gone })
            (Raw(id), Indexed(id)).Should().Be((old, 1), "型別改回來，索引跟著回來");
    }

    /// <summary>刪除期間公式的結果型別改了，已刪除記錄存的還是舊型別的值：之後重建這個欄位的索引不能失敗，還原後用新型別的值。</summary>
    [Fact]
    public async Task 刪除後公式改結果型別_重建索引不失敗()
    {
        var m = await _rig.ModuleAsync();
        var date = await AddField(_rig.Admin, m.Key, "date");
        var formula = await AddField(_rig.Admin, m.Key, "formula", new { formula = "1 + 1", resultType = "number", scale = 0 });
        await _rig.OpenAsync(m);
        var id = await _rig.AddAsync(m, "甲", (date.Key, "2020-01-31"));
        await _rig.DeleteAsync(id);
        var next = $"DATEADD({{{date.Id}}}, 1)";
        await ChangeAsync(formula, new { formula = next, resultType = "date" });
        await ChangeAsync(formula, new { formula = next, resultType = "date", isFilterable = true });

        await _rig.RestoreOkAsync(id);

        RestoreRig.Value(await _rig.GetAsync(id), formula.Key)!.Value.GetString().Should().Be("2020-02-01");
        _rig.Query(db => db.Set<RecordIndex>().Single(i => i.FieldId == formula.Id && i.RecordId == id).DateValue).Should().Be(new DateTime(2020, 2, 1));
    }
}
