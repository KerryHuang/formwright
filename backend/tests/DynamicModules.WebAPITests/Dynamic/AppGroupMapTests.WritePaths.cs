using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.AppTestPackagesGroupMap;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 可寫欄位的各種寫入路徑（v4 第五輪）：設定成唯讀的欄位仍可經轉換、履約手記、簽核寫入，套件的唯讀不能讓成員默默失去它們；
/// 和套件宣告比時，修改只能由宣告的修改涵蓋。一律驗存進去的值。
/// </summary>
public partial class AppGroupMapTests
{
    private string Key(string name) => $"f_{FieldId(name)}";

    private static List<string> RefusedFields(JsonElement preview, string module) => preview.GetProperty("notApplied").EnumerateArray()
        .Where(n => n.GetProperty("kind").GetString() == "field" && n.GetProperty("moduleKey").GetString() == module)
        .Select(n => $"{n.GetProperty("name").GetProperty("zh-TW").GetString()}:{n.GetProperty("reason").GetString()}").ToList();

    private async Task<JsonElement> StoredAsync(long id) => await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}"));

    private static string? ValueOf(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;

    /// <summary>管理員建一張來源單，這個人轉成單據；回存進去的（表頭註記、批次、最早日期、明細來源品名、子表列），轉不成是 null。</summary>
    private async Task<string?> ConvertAsync(string user)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/gm-src/records", new
        {
            values = new Dictionary<string, object> { [Key("src.title")] = "來源甲" },
            details = new Dictionary<string, object> { ["gm-src-line"] = new[] { new
            {
                values = new Dictionary<string, object>
                    { [Key("src-line.name")] = "品甲", [Key("src-line.batch")] = "B1", [Key("src-line.day")] = "2026-12-01", [Key("src-line.qty")] = 3 },
                details = new Dictionary<string, object> { ["gm-src-sub"] = new[] { new { values = new Dictionary<string, object>
                    { [Key("src-sub.name")] = "批甲", [Key("src-sub.qty")] = 3 } } } }
            } } }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var source = await JsonOf(res);
        var line = source.GetProperty("details").GetProperty("gm-src-line")[0].GetProperty("id").GetInt64();
        var converted = await _rig.App.AsUser(user).PostAsJsonAsync($"{Base}/records/{source.GetProperty("id").GetInt64()}/conversions/gm-src-doc/convert",
            new { lines = new[] { new { sourceLineId = line, quantity = 3 } } });
        if (converted.StatusCode != HttpStatusCode.Created) return null;
        var stored = await StoredAsync((await JsonOf(converted)).GetProperty("id").GetInt64());
        var row = stored.GetProperty("details").GetProperty("gm-line")[0];
        var subs = row.TryGetProperty("details", out var d) && d.TryGetProperty("gm-line-sub", out var list) ? list.EnumerateArray().ToList() : [];
        return string.Join("|", ValueOf(stored, Key("doc.stamp")), ValueOf(stored, Key("doc.batch")), ValueOf(stored, Key("doc.due")), ValueOf(row, Key("line.remark")),
            string.Join(",", subs.Select(x => $"{ValueOf(x, Key("line-sub.remark"))}/{ValueOf(x, Key("line-sub.qty"))}/{ValueOf(x, Key("line-sub.from")) is not null}")));
    }

    private const string Converted = "來源甲|B1|2026-12-01|品甲|批甲/3/True";

    private async Task GivePathsAsync(params string[] actions)
    {
        await SavePermissionsAsync("gm-doc", b => SetGroup(b, Grant(Target, "all", actions)));
        await SavePermissionsAsync("gm-src", b => SetGroup(b, Grant(Target, "all", "read", "edit")));
    }

    /// <summary>單據轉換填入目標欄位只看群組的欄位權限、不看欄位本身的唯讀設定：套件對它宣告唯讀，成員轉出來的單據就會少值（分組欄位則整張轉不了）。</summary>
    [Theory]
    [InlineData("doc.stamp", "gm-doc", "來源註記")]
    [InlineData("doc.batch", "gm-doc", "批次")]
    [InlineData("doc.due", "gm-doc", "最早日期")]
    [InlineData("line.remark", "gm-line", "來源品名")]
    [InlineData("line-sub.remark", "gm-line-sub", "來源批號")]
    [InlineData("line-sub.from", "gm-line-sub", "來源子列")]
    [InlineData("line-sub.qty", "gm-line-sub", "批量")]
    public async Task ReadOnlyFieldFilledByAConversion_StaysWritable(string field, string module, string label)
    {
        await OpenAsync(package: GmPaths(field));
        await GivePathsAsync("read", "add", "edit");
        AddUser("m01", Target);
        (await ConvertAsync("m01")).Should().Be(Converted);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await ConvertAsync("m01")).Should().Be(Converted, "套用後轉換不能少值");
        RefusedFields(preview, module).Should().Equal($"{label}:wouldTighten");
        AccessRefused(preview, "gm-doc").Should().BeEmpty();
    }

    /// <summary>轉換是新增：原本不能新增的人沒有經轉換寫入的能力；只有讀取的人也寫不了關卡以外的欄位。唯讀照樣套上，不能誤擋。</summary>
    [Theory]
    [InlineData("doc.stamp", "read,edit")]
    [InlineData("doc.stamp", "read")]
    [InlineData("doc.cost", "read")]
    public async Task ReadOnlyIsApplied_WhenNobodyCouldWriteTheField(string field, string had)
    {
        await OpenAsync(package: GmPaths(field));
        await GivePathsAsync(had.Split(','));
        AddUser("m01", Target);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        preview.GetProperty("notApplied").GetArrayLength().Should().Be(0, preview.ToString());
        Rows("gm-doc", Target).Should().Contain($"p:{Target}:TrueTrueTrueFalseFalseFalseFalse").And.Contain($"f:{FieldId(field)}:{Target}:ReadOnly");
    }

    /// <summary>履約欄位一定設定成唯讀，但可以人工記基準量，只看群組的欄位權限。</summary>
    [Fact]
    public async Task FulfillmentFieldRecordedByHand_StaysWritable()
    {
        await OpenAsync(package: GmPaths("line.got"));
        await GivePathsAsync("read", "add", "edit");
        AddUser("m01", Target);
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/gm-doc/records", new
        {
            values = new Dictionary<string, object> { [Key("doc.title")] = "單據" },
            details = new Dictionary<string, object> { ["gm-line"] = new[] { new { values = new Dictionary<string, object> { [Key("line.name")] = "品甲", [Key("line.qty")] = 10 } } } }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        async Task<string?> RecordAsync(int got)
        {
            var now = await StoredAsync(id);
            var line = now.GetProperty("details").GetProperty("gm-line")[0];
            var put = await _rig.App.AsUser("m01").PutAsJsonAsync($"{Base}/records/{id}", new
            {
                values = new Dictionary<string, object>(), rowVersion = now.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object> { ["gm-line"] = new[] { new { id = line.GetProperty("id").GetInt64(),
                    rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [Key("line.got")] = got } } } }
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            return ValueOf((await StoredAsync(id)).GetProperty("details").GetProperty("gm-line")[0], Key("line.got"));
        }
        (await RecordAsync(4)).Should().Be("4");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await RecordAsync(6)).Should().Be("6", "套用後仍能手記");
        RefusedFields(preview, "gm-line").Should().Equal("已交:wouldTighten");
    }

    /// <summary>主管關卡直接指定 m01，不經群組，不讓別的授權混進來。</summary>
    private async Task SignedByM01Async()
    {
        await MapOkAsync("boss", AddGroup("signers"));
        _rig.Db(db =>
        {
            var version = db.Set<ApprovalFlowVersion>().Single(v => v.Id == db.Set<ApprovalFlow>().Single(f => f.Key == "gm-doc-ok").CurrentVersionId);
            version.Definition = version.Definition with { Nodes = [.. version.Definition.Nodes!.Select(n => n.Id == "lead" ? n with { Approvers = new(ApprovalSources.Users, UserIds: ["m01"]) } : n)] };
        });
        AddUser("m01", Target);
    }

    /// <summary>管理員送簽一張單據，m01 同意時填這個欄位；回存進去的值，沒存進去是 null。</summary>
    private async Task<string?> ApproveAsync(string field, object value)
    {
        var id = (await _rig.CreateRecordAsync(_rig.Admin, "gm-doc", new Dictionary<string, object> { [Key("doc.title")] = "送簽" })).GetProperty("id").GetInt64();
        var submit = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit",
            new { to = OptionId("doc.done"), recordRowVersion = (await StoredAsync(id)).GetProperty("rowVersion").GetString() });
        submit.IsSuccessStatusCode.Should().BeTrue(await submit.Content.ReadAsStringAsync());
        var current = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/records/{id}/approval"))).GetProperty("current");
        var task = current.GetProperty("stages")[0].GetProperty("tasks")[0].GetProperty("id").GetInt64();
        await _rig.App.AsUser("m01").PostAsJsonAsync($"{Base}/approval-tasks/{task}/approve",
            new { rowVersion = current.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [Key(field)] = value } });
        return ValueOf(await StoredAsync(id), Key(field));
    }

    /// <summary>
    /// 簽核人在關卡可以改的欄位只看欄位權限，不需要新增或修改權：只有讀取的簽核人，套件的唯讀也不能讓他改不了。
    /// sign 本身設定成唯讀，不會因為套件給了修改就能在表單填，動作照給；memo 是一般欄位，限制套不上又給修改就會多得，整組不給。
    /// </summary>
    [Theory]
    [InlineData("doc.sign", "簽核補充", false)]
    [InlineData("doc.memo", "備註", true)]
    public async Task FieldEditedWhileApproving_StaysWritable_ForApproversWithoutEdit(string field, string label, bool whole)
    {
        await OpenAsync(package: GmPaths(field));
        await GivePathsAsync("read");
        await SignedByM01Async();
        (await ApproveAsync(field, "簽核前")).Should().Be("簽核前");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await ApproveAsync(field, "簽核後")).Should().Be("簽核後", "套用後簽核時仍能改");
        RefusedFields(preview, "gm-doc").Should().Equal($"{label}:wouldTighten");
        AccessRefused(preview, "gm-doc").Select(n => n.GetProperty("reason").GetString()).Should().Equal(whole ? ["fieldExposed"] : []);
    }

    /// <summary>沒有讀取權的簽核人靠臨時讀取看得到金額；套件給了讀取卻不給金額，之後改用自己的讀取權，金額就改不了：這是失去，整組不給。</summary>
    [Fact]
    public async Task AmountEditedWhileApproving_StaysWritable_WhenThePackageGivesReadWithoutPricing()
    {
        await OpenAsync(package: GmPaths("doc.stamp"));
        await SignedByM01Async();
        (await ApproveAsync("doc.price", 100)).Should().Be("100");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await ApproveAsync("doc.price", 200)).Should().Be("200", "套用後簽核時仍能改金額");
        AccessRefused(preview, "gm-doc").Select(n => n.GetProperty("reason").GetString()).Should().Equal("wouldTighten");
    }

    /// <summary>有讀取、沒有金額權的簽核人本來就改不了金額，套件對金額設唯讀沒有讓他失去什麼，照樣套上。</summary>
    [Fact]
    public async Task AmountTheApproverCannotSee_CanBeMadeReadOnly()
    {
        await OpenAsync(package: GmPaths("doc.price"));
        await GivePathsAsync("read");
        await SignedByM01Async();
        (await ApproveAsync("doc.price", 100)).Should().BeNull("沒有金額權，簽核時改不了");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await ApproveAsync("doc.price", 200)).Should().BeNull();
        preview.GetProperty("notApplied").GetArrayLength().Should().Be(0, preview.ToString());
        Rows("gm-doc", Target).Should().Contain($"p:{Target}:TrueTrueTrueFalseFalseFalseFalse").And.Contain($"f:{FieldId("doc.price")}:{Target}:ReadOnly");
    }

    /// <summary>簽核可編輯只和現在的成員比：沒有人的群組（含新建的）沒有人會失去，套件的唯讀照樣套上、動作照給。</summary>
    [Fact]
    public async Task FieldEditedWhileApproving_DoesNotBlockAGroupWithoutMembers()
    {
        await OpenAsync(package: GmPaths("doc.memo"));
        var empty = AddGroup("empty");

        var preview = await PreviewOkAsync("staff", empty);
        var created = await JsonOf(await PreviewAsync(new { group = "staff", mode = "create", name = "新的一組" }));
        await MapOkAsync("staff", empty);

        preview.GetProperty("notApplied").GetArrayLength().Should().Be(0, preview.ToString());
        created.GetProperty("notApplied").GetArrayLength().Should().Be(0, created.ToString());
        Rows("gm-doc", empty).Should().Contain($"p:{empty}:TrueTrueTrueFalseFalseFalseFalse").And.Contain($"f:{FieldId("doc.memo")}:{empty}:ReadOnly");
    }

    // ---- 別的群組沒生效的限制，簽核時也不能因此看到或改到（#599 審查必修 1） ----

    /// <summary>承辦與主管對同一個欄位各自宣告限制；承辦給的動作由 <paramref name="gives"/> 決定（空的是只有欄位限制）。</summary>
    private static string GmSigned(string field, string? staff, string boss, params string[] gives)
    {
        var p = JsonNode.Parse(GmPaths(field))!;
        p["fieldAccess"] = new JsonArray([.. new[] { ("staff", staff), ("boss", boss) }.Where(x => x.Item2 is not null)
            .Select(x => (JsonNode)new JsonObject { ["field"] = field, ["group"] = x.Item1, ["access"] = x.Item2 })]);
        var privileges = new JsonObject();
        foreach (var a in new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }) privileges[a] = gives.Contains(a);
        var rows = p["modules"]![0]!["permissions"]!.AsArray();
        rows.Remove(rows.Single(r => r!["group"]!.GetValue<string>() == "staff"));
        if (gives.Length > 0) rows.Add(new JsonObject { ["group"] = "staff", ["scope"] = "all", ["privileges"] = privileges });
        return p.ToJsonString();
    }

    /// <summary>關卡改成直接指定 m01；他屬於這些群組。</summary>
    private void SignerIs(params long[] groups)
    {
        _rig.Db(db =>
        {
            var version = db.Set<ApprovalFlowVersion>().Single(v => v.Id == db.Set<ApprovalFlow>().Single(f => f.Key == "gm-doc-ok").CurrentVersionId);
            version.Definition = version.Definition with { Nodes = [.. version.Definition.Nodes!.Select(n => n.Id == "lead" ? n with { Approvers = new(ApprovalSources.Users, UserIds: ["m01"]) } : n)] };
        });
        AddUser("m01", groups);
    }

    /// <summary>輪到 m01 簽核一張單據時，他打開來看不看得到這個欄位。</summary>
    private async Task<bool> SignerSeesAsync(string field, object value)
    {
        var id = (await _rig.CreateRecordAsync(_rig.Admin, "gm-doc", new Dictionary<string, object> { [Key("doc.title")] = "送簽", [Key(field)] = value })).GetProperty("id").GetInt64();
        var submit = await _rig.Admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit",
            new { to = OptionId("doc.done"), recordRowVersion = (await StoredAsync(id)).GetProperty("rowVersion").GetString() });
        submit.IsSuccessStatusCode.Should().BeTrue(await submit.Content.ReadAsStringAsync());
        var res = await _rig.App.AsUser("m01").GetAsync($"{Base}/records/{id}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, "簽核人有臨時讀取");
        return ValueOf(await JsonOf(res), Key(field)) is not null;
    }

    /// <summary>
    /// 主管要對這個群組隱藏備註、現在有生效；承辦對同一個群組只要唯讀。群組沒有模組權限、成員靠臨時讀取簽核：放寬成唯讀，他簽核時就看得到了，所以不放寬。
    /// 主管沒有要隱藏時照放寬（隱藏是管理員自己設的）。
    /// </summary>
    [Theory]
    [InlineData("hidden", false)]
    [InlineData("readOnly", true)]
    public async Task RelaxingAHiddenField_DoesNotShowItToSigners_WhenAnotherGroupHidesIt_599(string boss, bool relaxed)
    {
        await OpenAsync(package: GmSigned("doc.memo", "readOnly", boss));
        await MapOkAsync("boss", Target);
        await SavePermissionsAsync("gm-doc", b =>
        {
            SetGroup(b, Grant(Target, "all"));
            var fields = b["fields"]!.AsArray();
            foreach (var f in fields.Where(f => f!["fieldId"]!.GetValue<long>() == FieldId("doc.memo") && f["groupId"]!.GetValue<long>() == Target).ToList()) fields.Remove(f);
            SetField(b, FieldId("doc.memo"), Target, "hidden");
        });
        SignerIs(Target);
        (await SignerSeesAsync("doc.memo", "內部備註")).Should().BeFalse();

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await SignerSeesAsync("doc.memo", "內部備註")).Should().Be(relaxed);
        RefusedFields(preview, "gm-doc").Should().Equal(relaxed ? [] : ["備註:fieldExposed"]);
    }

    /// <summary>
    /// 主管要對他的群組把核定金額設唯讀。成員有讀取、沒有金額權，簽核時改不了金額；承辦給了讀取與金額，他簽核時就改得了，套件沒有要給他，所以不給。
    /// 限制生效中，或簽核人不在主管的群組，都照給。
    /// </summary>
    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, true)]
    public async Task NewlyEditableWhileApproving_IsBlockedByAnotherGroupsRestriction_599(bool limited, bool alsoOther, bool given, bool edits)
    {
        await OpenAsync(staff: "skip", package: GmSigned("doc.price", null, "readOnly", "read", "pricing"));
        var other = AddGroup("leads");
        await MapOkAsync("boss", other);
        await SavePermissionsAsync("gm-doc", b =>
        {
            SetGroup(b, Grant(other, "all", "read"));
            SetGroup(b, Grant(Target, "all", "read"));
            var fields = b["fields"]!.AsArray();
            foreach (var f in fields.Where(f => f!["groupId"]!.GetValue<long>() == other).ToList()) fields.Remove(f);
            if (limited) SetField(b, FieldId("doc.price"), other, "readOnly");
        });
        SignerIs(alsoOther ? [Target, other] : [Target]);
        (await ApproveAsync("doc.price", 100)).Should().BeNull("沒有金額權，簽核時改不了");

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        (await ApproveAsync("doc.price", 200)).Should().Be(edits ? "200" : null);
        AccessRefused(preview, "gm-doc").Select(n => n.GetProperty("reason").GetString()).Should().Equal(given ? [] : ["fieldExposed"]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>哪些唯讀欄位寫得進去由流程、轉換與欄位設定決定：預覽後改了，就要重新預覽。</summary>
    [Theory]
    [InlineData("flow")]
    [InlineData("conversion")]
    [InlineData("readOnly")]
    public async Task WritePathsChangedAfterThePreview_Is409Stale(string change)
    {
        await OpenAsync(package: GmPaths("doc.stamp"));
        await GivePathsAsync("read", "edit");
        AddUser("m01", Target);
        var token = (await PreviewOkAsync("staff", Target)).GetProperty("token").GetString();
        var (sign, stamp) = (FieldId("doc.sign"), FieldId("doc.stamp"));
        _rig.Db(db =>
        {
            switch (change)
            {
                case "flow":
                    var version = db.Set<ApprovalFlowVersion>().Single(v => v.Id == db.Set<ApprovalFlow>().Single(f => f.Key == "gm-doc-ok").CurrentVersionId);
                    version.Definition = version.Definition with { Nodes = [.. version.Definition.Nodes!.Select(n => n.Id == "lead" ? n with { EditableFields = [sign] } : n)] };
                    break;
                case "conversion":
                    var c = db.Set<Conversion>().Single(x => x.Key == "gm-src-doc");
                    c.Definition = c.Definition with { Header = c.Definition.Header with { Copy = [.. c.Definition.Header.Copy.Where(m => m.To != stamp)] } };
                    break;
                default:
                    var f = db.Set<Field>().Single(x => x.Id == sign);
                    f.Config = f.Config with { ReadOnly = false };
                    break;
            }
        });

        var res = await ApplyAsync("staff", new { mode = "map", groupId = Target, token });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("groupMapStale");
    }

    // ---- 和套件宣告比：修改只能由宣告的修改涵蓋，新增由宣告的新增或修改涵蓋 ----

    /// <summary>貢獻欄位原本沒有人看得到，能不能寫全看套件宣告：只宣告新增，不能因為目標群組原本有修改，就連別人的記錄也能改。</summary>
    [Theory]
    [InlineData("read+add:all", "edit", "wouldExceed", "")]
    [InlineData("read+add:all,edit:own", "edit", "wouldExceed", "")]
    [InlineData("read+add:all,edit:own", "add", null, "add")]
    [InlineData("read+edit:all", "add", null, "add,edit")]
    [InlineData("read+edit:all", "edit", null, "edit")]
    public async Task ContributedField_IsEditableOnlyWhenThePackageDeclaresEdit(string declared, string had, string? refused, string writes)
    {
        await OpenAsync(package: GmContributing(declared));
        await SavePermissionsAsync(Partner, b =>
        {
            SetGroup(b, Grant(Target, "all", "read", had));
            SetField(b, _rig.FieldId("bp", "partner.phone"), Target, "hidden");
        });
        AddUser("m01", Target);
        var (name, grade) = ($"f_{_rig.FieldId("bp", "partner.name")}", Key("bp/partner.grade"));
        var foreign = (await _rig.CreateRecordAsync(_rig.Admin, Partner, new Dictionary<string, object> { [name] = "甲公司" })).GetProperty("id").GetInt64();

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        var written = new List<string>();
        var client = _rig.App.AsUser("m01");
        var added = await client.PostAsJsonAsync($"{Base}/modules/{Partner}/records", new { values = new Dictionary<string, object> { [name] = "乙公司", [grade] = "A" } });
        if (added.IsSuccessStatusCode && ValueOf(await StoredAsync((await JsonOf(added)).GetProperty("id").GetInt64()), grade) == "A") written.Add("add");
        await client.PutAsJsonAsync($"{Base}/records/{foreign}",
            new { values = new Dictionary<string, object> { [grade] = "B" }, rowVersion = (await StoredAsync(foreign)).GetProperty("rowVersion").GetString() });
        if (ValueOf(await StoredAsync(foreign), grade) == "B") written.Add("edit");
        string.Join(",", written).Should().Be(writes, $"{declared}／原有 {had}");
        AccessRefused(preview, Partner).Select(n => n.GetProperty("reason").GetString()).Should().Equal(refused is null ? [] : [refused]);
        await _rig.AssertIntegrityAsync();
    }

    /// <summary>內建會計的主管對共用主檔只宣告修改：目標群組原本有新增，貢獻欄位在新增時也能填，由宣告的修改涵蓋，不能因此整組不給。</summary>
    [Fact]
    public async Task BuiltinAccountingManager_DeclaringOnlyEdit_IsNotRefused()
    {
        await _rig.OpenOkAsync("accounting", AccountingRig.GroupMap);
        var masters = _rig.Db(db => db.Set<App>().Where(a => a.Key == "partner" || a.Key == "item" || a.Key == "tax")
            .SelectMany(a => a.Modules.Where(m => m.Code == a.Key)).Join(db.Set<Module>(), m => m.ModuleId, m => m.Id, (_, m) => m.Key).ToList());
        masters.Should().HaveCount(3);
        foreach (var key in masters) await SavePermissionsAsync(key, b => SetGroup(b, Grant(Target, "all", "read", "add")));

        var preview = await PreviewOkAsync("manager", Target, "accounting");
        await MapOkAsync("manager", Target, "accounting");

        foreach (var key in masters)
        {
            AccessRefused(preview, key).Should().BeEmpty(key);
            Rows(key, Target).Should().Contain($"p:{Target}:TrueTrueTrueFalseTrueTrueFalse", key);
        }
    }

    // ---- 一般模組對同一群組宣告多列 ----

    /// <summary>一般模組只存得下一個範圍：多列範圍彼此無法比較就不給，不能看哪一列寫在前面；比得出最寬的，照逐動作的上限判斷。</summary>
    [Theory]
    [InlineData("read:group,edit:department", "notComparable")]
    [InlineData("edit:department,read:group", "notComparable")]
    [InlineData("read:own,add:department,edit:group", "notComparable")]
    [InlineData("edit:group,read:own,add:department", "notComparable")]
    [InlineData("read:group,add:department,edit:-", "wouldExceed")]
    [InlineData("edit:-,add:department,read:group", "wouldExceed")]
    [InlineData("read:-,edit:group", "wouldExceed")]
    [InlineData("read:-,add:all,edit:-", null)]
    public async Task RowsOfTheSameGroup_DoNotDependOnTheirOrder(string rows, string? refused)
    {
        await OpenAsync(staff: "skip", package: GmRows(rows));

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        var entry = AccessRefused(preview, "gm-extra");
        entry.Select(n => n.GetProperty("reason").GetString()).Should().Equal(refused is null ? [] : [refused]);
        if (refused is null) Rows("gm-extra", Target).Should().Equal($"p:{Target}:TrueTrueTrueFalseFalseFalseFalse", $"s:{Target}:All");
        else Rows("gm-extra", Target).Should().BeEmpty();
        if (refused == "notComparable") Strings(entry[0], "scopes").Should().Equal("group", "department");
    }

    /// <summary>目標群組現在的範圍已經涵蓋套件宣告的每一種：範圍不用選，不能因為宣告彼此無法比較就說不給。</summary>
    [Fact]
    public async Task IncomparableRows_AreFine_WhenTheTargetAlreadyCoversThemAll()
    {
        await OpenAsync(staff: "skip", package: GmRows("read:group,edit:department"));
        await SavePermissionsAsync("gm-extra", b => SetGroup(b, Grant(Target, "all", "read", "edit")));
        var before = Rows("gm-extra", Target);

        var preview = await PreviewOkAsync("staff", Target);
        await MapOkAsync("staff", Target);

        AccessRefused(preview, "gm-extra").Should().BeEmpty();
        Rows("gm-extra", Target).Should().Equal(before);
    }
}
