using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #539 修正第三輪：追溯目標是子表時一路查到根表頭（必修 1）、上層記錄要屬於預期模組（必修 2）、期間鎖定公開總數與成員筆數同一次讀取（必修 3）、
/// 組回應途中表頭移出又移回時不回缺明細的成功結果（必修 4）。
/// </summary>
public partial class ScopedReadRaceTests
{
    /// <summary>
    /// 來源單據 H → 明細 L → 子表 S（S 有單價），主模組 M 的明細追溯參照指向 S。H 的資料範圍依 <paramref name="scope"/>：
    /// all（不限）、own（建立者，H 是業務的、L 與 S 是管理員建的）、field（記錄主體欄位，H 的負責人是業務）。
    /// 另建一筆 M 的記錄（業務的）當「錯指別的模組」的誘餌。
    /// </summary>
    private async Task<SubRig> SubLineRigAsync(string scope, bool secondLine = false)
    {
        await OpenAsync();
        var (head, line, sub, main) = (await CreateModule(_admin), await CreateModule(_admin), await CreateModule(_admin), await CreateModule(_admin));
        var subject = await AddField(_admin, head, "user");
        var lineLink = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        // 子表的明細欄位設計器不能建（只有積木包能定義子表，s2g5 C-05；也不能參照明細模組），先建指向來源單據的一般參照，再改成指向明細的明細欄位
        var subLink = await AddField(_admin, sub, "reference", new { refTarget = new { kind = "module", key = head } });
        var price = await AddField(_admin, sub, "decimal");
        var trace = await AddField(_admin, main, "reference", new { refTarget = new { kind = "module", key = head } });
        foreach (var m in new[] { head, line, sub, main }) await Activate(_admin, m);
        if (scope == "field")
            (await _admin.PutAsJsonAsync($"{Base}/modules/{head}/subject", new { personFieldId = subject.Id, departmentFieldId = (long?)null }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        await GrantAsync(head, scope == "all" ? "all" : "own");
        await GrantAsync(main, "all");
        _app.GrantBusinessGroups(line);
        _app.GrantBusinessGroups(sub);
        // 參照改成可手選的明細追溯、指向子表（設計器不能建，同 ConversionQuantityRig）
        Db(db =>
        {
            var link = db.Set<Field>().Single(f => f.Id == subLink.Id);
            link.Config = link.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, line), Relation = ReferenceRelation.Detail };
            var field = db.Set<Field>().Single(f => f.Id == trace.Id);
            field.Config = field.Config with
            {
                RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, sub), Relation = ReferenceRelation.LineTrace, LinePick = new LinePickConfig(null, null)
            };
        });
        var (headTitle, lineTitle, subTitle, mainTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line), await TitleKey(_admin, sub), await TitleKey(_admin, main));
        object LineRow(string lineName, string subName) => new
        {
            values = new Dictionary<string, object> { [lineTitle] = lineName },
            details = new Dictionary<string, object[]> { [sub] = [new { values = new Dictionary<string, object> { [subTitle] = subName, [price.Key!] = 98765 } }] }
        };
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "來源單", [subject.Key!] = scope == "field" ? Sales : "admin" },
            details = new Dictionary<string, object[]>
            {
                [line] = secondLine ? [LineRow("中層明細", "子表列"), LineRow("第二明細", "第二子表列")] : [LineRow("中層明細", "子表列")]
            }
        }), HttpStatusCode.Created)).RootElement;
        var headId = created.GetProperty("id").GetInt64();
        var lineRow = created.GetProperty("details").GetProperty(line)[0];
        var (lineId, subId) = (lineRow.GetProperty("id").GetInt64(), lineRow.GetProperty("details").GetProperty(sub)[0].GetProperty("id").GetInt64());
        if (scope == "own") SetOwner(headId, Sales);
        var decoy = await CreateAsync(_sales, main, new() { [mainTitle] = "誘餌" });
        var row = await CreateAsync(_sales, main, new() { [mainTitle] = "R-1" });
        SetRef(row, trace.Key!, subId);
        return new SubRig(scope, head, line, sub, main, subject, lineLink, subLink, price, trace, mainTitle, headId, lineId, subId, row, decoy);
    }

    private sealed record SubRig(
        string Scope, string Head, string Line, string Sub, string Main, (long Id, string Key, long BlockId) Subject,
        (long Id, string Key, long BlockId) LineLink, (long Id, string Key, long BlockId) SubLink, (long Id, string Key, long BlockId) Price,
        (long Id, string Key, long BlockId) Trace, string MainTitle, long HeadId, long LineId, long SubId, long Row, long Decoy);

    /// <summary>依情境破壞上層鏈：根表頭刪除、中層明細刪除、根表頭移出範圍（中層與子表建立者改成業務）、中層明細的上層參照錯指別的模組。</summary>
    private void Break(SubRig r, string broken)
    {
        switch (broken)
        {
            case "live":
                break;
            case "rootDeleted":
                SoftDelete(r.HeadId);
                break;
            case "midDeleted":
                SoftDelete(r.LineId);
                break;
            case "rootOutOfScope" when r.Scope == "own":
                SetOwner(r.HeadId, "admin");
                SetOwner(r.LineId, Sales);
                SetOwner(r.SubId, Sales);
                break;
            case "rootOutOfScope" when r.Scope == "field":
                SetUser(r.HeadId, r.Subject.Key, r.Subject.Id, "admin");
                SetOwner(r.LineId, Sales);
                SetOwner(r.SubId, Sales);
                break;
            case "midWrongModule":
                SetRef(r.LineId, r.LineLink.Key, r.Decoy);   // 誘餌是業務的、未刪除，但不是來源單據模組的記錄
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(broken), broken, r.Scope);
        }
    }

    /// <summary>直接改使用者欄位的值與索引鍵（模擬改了記錄主體）。</summary>
    private void SetUser(long id, string key, long fieldId, string user) => Db(db =>
    {
        var row = db.Set<Record>().Single(x => x.Id == id);
        var node = JsonNode.Parse(row.ValuesJson)!.AsObject();
        node[key] = user;
        row.ValuesJson = node.ToJsonString();
        db.Set<RecordIndex>().Where(i => i.RecordId == id && i.FieldId == fieldId).ExecuteUpdate(u => u.SetProperty(i => i.RefKey, user));
    });

    /// <summary>上層鏈成立與否的情境；最後一欄是讀者該看得到子表列的值（state 是參照解析該回的狀態）。</summary>
    public static TheoryData<string, string, string> SubLineCases => new()
    {
        { "all", "live", "ok" },
        { "all", "rootDeleted", "missing" },
        { "all", "midDeleted", "missing" },
        { "all", "midWrongModule", "missing" },
        { "own", "live", "ok" },
        { "own", "rootOutOfScope", "restricted" },
        { "own", "midWrongModule", "missing" },
        { "field", "live", "ok" },
        { "field", "rootOutOfScope", "restricted" },
    };

    // ---- 必修 1、2：報表、參照解析、挑選的目標是子表 ----

    [Theory]
    [MemberData(nameof(SubLineCases))]
    public async Task Report_via_sub_line_trace_is_authorized_by_the_root_header(string scope, string broken, string state)
    {
        var r = await SubLineRigAsync(scope);
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null,
            ["columns"] = new object[]
            {
                new { source = "main", fieldId = IdOf(r.MainTitle), viaFieldId = (long?)null },
                new { source = "main", fieldId = r.Price.Id, viaFieldId = (long?)r.Trace.Id }
            },
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        // 業務在上層鏈完整時建報表（建立時拒絕無權的目標），之後才破壞上層鏈
        var report = JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "經子表追溯", definition }),
            HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        Break(r, broken);

        var body = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{report}/run", new { range = (object?)null }), HttpStatusCode.OK);
        if (state == "ok") body.Should().Contain("98765", $"根表頭可讀、上層鏈成立（{scope}）時帶得出子表列的值");
        else body.Should().NotContain("98765", $"上層鏈不成立（{scope}／{broken}）");
        if (state == "missing") body.Should().Contain("（已刪除）", "任一層上層已刪除或錯指別的模組是 missing");
    }

    [Theory]
    [MemberData(nameof(SubLineCases))]
    public async Task Reference_to_sub_line_resolves_through_the_root_header(string scope, string broken, string state)
    {
        var r = await SubLineRigAsync(scope);
        Break(r, broken);
        var body = await Body(await _sales.GetAsync($"{Base}/records/{r.Row}"), HttpStatusCode.OK);
        var info = JsonDocument.Parse(body).RootElement.GetProperty("references").GetProperty(r.Trace.Key);
        info.GetProperty("state").GetString().Should().Be(state, $"{scope}／{broken}：{body}");
        if (state == "ok") info.GetProperty("title").GetString().Should().Contain("中層明細").And.Contain("子表列");
        else body.Should().NotContain("子表列").And.NotContain("中層明細");
    }

    [Theory]
    [MemberData(nameof(SubLineCases))]
    public async Task Line_pick_of_sub_line_follows_the_root_header(string scope, string broken, string state)
    {
        var r = await SubLineRigAsync(scope);
        Break(r, broken);
        var body = await Body(await _sales.GetAsync($"{Base}/fields/{r.Trace.Id}/line-options"), HttpStatusCode.OK);
        var ids = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
        if (state == "ok") ids.Should().Equal([r.SubId.ToString()], $"根表頭可讀、上層鏈成立（{scope}）時是候選：{body}");
        else ids.Should().BeEmpty($"上層鏈不成立（{scope}／{broken}）：{body}");
    }

    /// <summary>
    /// 明細的上層參照錯指別的模組的記錄（存量資料可能出現）：試跑的分組與 {f:} 不能揭露。業務對表頭範圍不限、誘餌是業務的未刪除記錄。
    /// </summary>
    [Fact]
    public async Task Check_scan_detail_row_pointing_at_another_module_is_not_disclosed()
    {
        await OpenAsync();
        var (head, line, other) = (await CreateModule(_admin), await CreateModule(_admin), await CreateModule(_admin));
        var link = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        var item = await AddField(_admin, line, "text");
        var qty = await AddField(_admin, line, "decimal");
        var note = await AddField(_admin, line, "text");
        foreach (var m in new[] { head, line, other }) await Activate(_admin, m);
        await GrantAsync(head, "all");
        await GrantAsync(other, "all");
        _app.GrantBusinessGroups(line);
        var (headTitle, lineTitle, otherTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line), await TitleKey(_admin, other));
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "單據" },
            details = new Dictionary<string, object[]>
            {
                [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "L", [item.Key] = "A", [qty.Key] = -2, [note.Key] = "錯指備註" } }]
            }
        }), HttpStatusCode.Created)).RootElement;
        var (id, lineId) = (created.GetProperty("id").GetInt64(), created.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64());
        var key = "scr3-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = Zh(key), moduleKey = line, active = true,
            definition = new
            {
                groupBy = new[] { item.Id }, function = "sum", fieldId = qty.Id,
                assert = new { op = "gte", limit = new { @const = 0 } }, message = Zh($"{{f:{note.Id}}} 不足")
            }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        Db(db =>
        {
            var sales = db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = sales, ProgramCode = SystemProgramCodes.Designer, CanRead = true });
        });
        (await Body(await _sales.PostAsync($"{Base}/checks/{key}/scan", null), HttpStatusCode.OK)).Should().Contain("錯指備註", "對照：上層正確時揭露");

        var decoy = await CreateAsync(_sales, other, new() { [otherTitle] = "誘餌" });
        SoftDelete(id);
        SetRef(lineId, link.Key, decoy);
        (await Body(await _sales.PostAsync($"{Base}/checks/{key}/scan", null), HttpStatusCode.OK)).Should().NotContain("錯指備註", "上層錯指別的模組");
    }

    // ---- 必修 3：期間鎖定公開總數與成員筆數同一次讀取 ----

    /// <summary>
    /// 計畫員有完整讀取權（不限範圍）。全量讀取之後：簽核結束（open 從 1 變 0），或另一筆期間內的單據被恢復（筆數從 1 變 2）。
    /// 公開的成員筆數取自同一次帶範圍的查詢（不沿用全量那次的 Id 清單），公開總數是成員未完成筆數的合計；擋不擋仍照全量判斷。
    /// </summary>
    [Theory]
    [InlineData("approvalEnded", 1, 0)]
    [InlineData("recordRestored", 2, 2)]
    public async Task Period_lock_preview_total_matches_members_from_one_read(string change, int records, int open)
    {
        var groupRes = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = $"鎖定-{Guid.NewGuid():N}"[..20], locale = "zh-TW" });
        var lockGroup = JsonDocument.Parse(await Body(groupRes, HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{lockGroup}/members", new { userIds = new[] { "planner01" } })).EnsureSuccessStatusCode();
        var rig = new PeriodLockRig(_app);
        var d = await rig.SetupAsync([lockGroup]);
        var doc = change == "approvalEnded" ? await rig.DocAsync(d, "2020-11-05", d.Posted) : await rig.DocAsync(d, "2020-11-05");
        var restored = change == "recordRestored" ? await rig.DocAsync(d, "2020-11-06") : 0;
        if (restored != 0) SoftDelete(restored);
        if (change == "approvalEnded")
            Db(db =>
            {
                var module = db.Set<Module>().Single(x => x.Key == d.Key);
                db.Set<ApprovalInstance>().Add(new ApprovalInstance
                {
                    RecordId = doc, ModuleId = module.Id, FromOptionId = d.Posted, ToOptionId = d.Cancel, InitiatorUserId = "admin",
                    Status = ApprovalInstanceStatus.Pending, TitleSnapshot = "D", SubmittedTime = new DateTime(2020, 11, 5, 9, 0, 0),
                    RowVersion = Guid.NewGuid().ToString(), OperationId = Guid.NewGuid().ToString()
                });
            });

        _app.HookMethods = [nameof(IRecordRepository.ListLiveValuesAsync)];
        _app.AfterScopeCheck = (doc, () =>
        {
            if (change == "approvalEnded")
                Db(db => db.Set<ApprovalInstance>().Where(i => i.RecordId == doc).ExecuteUpdate(u => u.SetProperty(i => i.Status, ApprovalInstanceStatus.Approved)));
            else
                Db(db => db.Set<Record>().Where(x => x.Id == restored).ExecuteUpdate(u => u.SetProperty(x => x.DeleteFlag, false)));
        });
        var body = await Body(await _app.AsUser("planner01").GetAsync($"{Base}/period-locks/{d.Code}/preview?through=2020-11-30"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在全量讀取時觸發");
        var root = JsonDocument.Parse(body).RootElement;
        var member = root.GetProperty("members")[0];
        member.GetProperty("scoped").GetBoolean().Should().BeFalse("完整讀取權");
        member.GetProperty("records").GetInt32().Should().Be(records, "帶範圍那次查詢讀到的集合：" + body);
        member.GetProperty("open").GetInt32().Should().Be(open, body);
        root.GetProperty("openTotal").GetInt32().Should().Be(open, "公開總數是成員未完成筆數的合計：" + body);
    }

    // ---- 必修 4：組回應途中表頭移出又移回 ----

    /// <summary>讀到表頭之後表頭移出範圍（明細因此被範圍排除），讀完明細之後又移回範圍：最後的確認會通過，但明細已少了。</summary>
    private void MoveOutThenBack(long id)
    {
        _app.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (id, () =>
        {
            SetOwner(id, "admin");
            _app.HookMethods = [nameof(IRecordRepository.ListByRefInScopeAsync)];
            _app.AfterScopeCheck = (id, () => SetOwner(id, Sales));
        });
    }

    [Fact]
    public async Task Record_moved_out_and_back_while_reading_details_is_not_found()
    {
        var (_, line, _, id, lineId) = await SalesDocWithLineAsync();
        JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK)).RootElement
            .GetProperty("details").GetProperty(line).EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).Should().Equal([lineId], "對照");

        MoveOutThenBack(id);
        var res = await _sales.GetAsync($"{Base}/records/{id}");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("兩個掛鉤都要觸發（讀表頭、讀明細）");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "明細在表頭移出範圍時被排除，不回缺明細的單據：" + body);
    }

    /// <summary>#589：兩列以上的子表走批次帶範圍查詢，每列只拿到自己的子表；讀子表時上層移出範圍要回報，不回缺子表的單據。</summary>
    [Theory]
    [InlineData("own")]
    [InlineData("field")]
    public async Task Issue589_Record_moved_out_and_back_while_reading_sub_lines_is_not_found(string scope)
    {
        var r = await SubLineRigAsync(scope, secondLine: true);
        var subTitle = await TitleKey(_admin, r.Sub);
        JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/records/{r.HeadId}"), HttpStatusCode.OK)).RootElement
            .GetProperty("details").GetProperty(r.Line).EnumerateArray()
            .Select(l => string.Join(",", l.GetProperty("details").GetProperty(r.Sub).EnumerateArray().Select(s => s.GetProperty("values").GetProperty(subTitle).GetString())))
            .Should().Equal(["子表列", "第二子表列"], "對照：每列只拿到自己的子表");

        void SetSubject(string user)
        {
            if (scope == "own") SetOwner(r.HeadId, user);
            else SetUser(r.HeadId, r.Subject.Key, r.Subject.Id, user);
        }
        _app.HookMethods = [nameof(IRecordRepository.ListByRefInScopeAsync)];
        _app.AfterScopeCheck = (r.HeadId, () =>
        {
            SetSubject("admin");   // 明細列已讀完，接著讀子表時表頭不在範圍內
            _app.HookMethods = [nameof(IRecordRepository.ListByRefKeysInScopeAsync)];
            _app.AfterScopeCheck = (r.LineId, () => SetSubject(Sales));
        });
        var res = await _sales.GetAsync($"{Base}/records/{r.HeadId}");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("兩個掛鉤都要觸發（讀明細、讀子表）");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "子表在表頭移出範圍時被排除，不回缺子表的單據：" + body);
    }

    [Fact]
    public async Task Print_moved_out_and_back_while_reading_loops_is_not_found()
    {
        var (head, line, lineTitle, id, _) = await SalesDocWithLineAsync(printExport: true);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{head}/print-templates", new
        {
            key = "move-back", name = Zh("移回"), body = $"<p>{{{{#each {line}}}}}<span>{{{{{lineTitle}}}}}</span>{{{{/each}}}}</p>", active = true
        })).EnsureSuccessStatusCode();
        (await Body(await _sales.GetAsync($"{Base}/records/{id}/print/move-back"), HttpStatusCode.OK)).Should().Contain("公開明細", "對照");

        MoveOutThenBack(id);
        var res = await _sales.GetAsync($"{Base}/records/{id}/print/move-back");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("兩個掛鉤都要觸發（讀表頭、讀明細）");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "不輸出缺明細的文件：" + body);
    }
}
