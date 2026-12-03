using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Microsoft.EntityFrameworkCore;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2f 測試積木包 test-amend 的共用操作（套件見 <see cref="AppTestPackagesAmend"/>）。</summary>
public abstract class AmendTestKit : PartnerEventTestKit
{
    /// <summary>匯入並開啟 test-amend（套件群組 aPlanner 建成新群組），授權所有群組讀寫它的模組。</summary>
    protected async Task SetupAmendAsync(string? package = null)
    {
        await ImportOkAsync(package ?? A.Package());
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/{A.Id}/open",
            new { groupMap = new Dictionary<string, object> { [A.Planner] = new { mode = "create" } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        Grant(A.Doc, A.Line, A.Ref, A.Job, A.Ship, A.ShipLine);
    }

    /// <summary>套件限定欄位名（例 am-job.qty）→ 欄位 Id。</summary>
    protected long FieldIdOf(string name) => Db(db => db.Set<AppField>().AsNoTracking().Single(f => f.Name == name).FieldId);

    /// <summary>套件「模組.選項」（例 am-job.cancelled）→ 選項 Id。</summary>
    protected long OptionIdOf(string name) => Db(db => db.Set<AppOption>().AsNoTracking().Single(o => o.Name == name).OptionId);

    protected ModuleEvent EventOf(string key) => Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == key));

    /// <summary>草稿單據＋明細；每列（kind 選項代號 a／b、qty）。回（表頭 Id、列 Id 依建立順序）。</summary>
    protected async Task<(long Id, List<long> Lines)> DocAsync(string no, params (string Kind, decimal Qty)[] lines)
    {
        var rows = new List<Dictionary<string, object?>>();
        for (var i = 0; i < lines.Length; i++)
            rows.Add(new()
            {
                ["name"] = $"L{i + 1}", ["kind"] = await OptionAsync(A.Line, "kind", lines[i].Kind == "a" ? "甲" : "乙"),
                ["qty"] = lines[i].Qty, ["due"] = "2030-01-15", ["price"] = 100,
            });
        var id = await CreateAsync(A.Doc, new() { ["no"] = no }, new() { [A.Line] = rows });
        return (id, LineIds(await RecordAsync(id)));
    }

    protected static List<long> LineIds(JsonElement record) =>
        record.GetProperty("details").GetProperty(A.Line).EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).ToList();

    /// <summary>草稿單據確認（會建 am-job）。</summary>
    protected async Task<(long Id, List<long> Lines)> ConfirmedDocAsync(string no, params (string Kind, decimal Qty)[] lines)
    {
        var doc = await DocAsync(no, lines);
        var res = await SetStatusAsync(A.Doc, doc.Id, "已確認");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return doc;
    }

    /// <summary>轉到某狀態（選項標籤），可帶變更原因、其他表頭值（以標籤指定）與指定 rowVersion。</summary>
    protected async Task<HttpResponseMessage> TransitAsync(long id, string state, string? reason = null,
        Dictionary<string, object?>? extra = null, string? rowVersion = null, HttpClient? as_ = null)
    {
        var f = await FieldsByLabel(Admin, A.Doc);
        var values = new Dictionary<string, object?> { [f["status"]] = await OptionAsync(A.Doc, "status", state) };
        foreach (var (label, v) in extra ?? []) values[f[label]] = v;
        rowVersion ??= (await RecordAsync(id)).GetProperty("rowVersion").GetString();
        return await (as_ ?? Admin).PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion, amendReason = reason });
    }

    protected Task<HttpResponseMessage> EnterAsync(long id, string? reason = "客戶改量") => TransitAsync(id, "變更中", reason);

    protected List<RecordAmendment> Amendments(long recordId) =>
        Db(db => db.Set<RecordAmendment>().AsNoTracking().Where(a => a.RecordId == recordId).OrderBy(a => a.Seq).ToList());

    protected async Task<string> StatusLabelAsync(long id)
    {
        var f = await FieldsByLabel(Admin, A.Doc);
        var value = (await RecordAsync(id)).GetProperty("values").GetProperty(f["status"]).GetString();
        foreach (var label in new[] { "草稿", "已確認", "變更中", "變更中二", "已取消" })
        {
            try { if (await OptionAsync(A.Doc, "status", label) == value) return label; }
            catch (InvalidOperationException) { }   // 這個套件變體沒有該選項
        }
        return value ?? "";
    }

    protected static async Task<string> ErrorCodeAsync(HttpResponseMessage res) =>
        (await JsonOf(res)).TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";

    /// <summary>明細列的異動：Id 為 null 是新增；Delete 是刪除；值以欄位標籤指定。</summary>
    protected sealed record LineEdit(long? Id, Dictionary<string, object?>? Values = null, bool Delete = false);

    /// <summary>改表頭（以標籤指定）與明細列。</summary>
    protected async Task<HttpResponseMessage> EditAsync(long id, Dictionary<string, object?>? header = null, params LineEdit[] lines)
    {
        var f = await FieldsByLabel(Admin, A.Doc);
        var lf = await FieldsByLabel(Admin, A.Line);
        var record = await RecordAsync(id);
        var rowVersions = record.GetProperty("details").GetProperty(A.Line).EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetInt64(), r => r.GetProperty("rowVersion").GetString());
        var rows = lines.Select(l => (object)new Dictionary<string, object?>
        {
            ["id"] = l.Id, ["rowVersion"] = l.Id is { } rid ? rowVersions[rid] : null, ["_delete"] = l.Delete,
            ["values"] = l.Values?.ToDictionary(kv => lf[kv.Key], kv => kv.Value),
        }).ToArray();
        return await Admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = (header ?? []).ToDictionary(kv => f[kv.Key], kv => kv.Value),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = rows.Length == 0 ? null : new Dictionary<string, object[]> { [A.Line] = rows },
        });
    }

    /// <summary>明細列目前的值（以欄位標籤取）。</summary>
    protected async Task<JsonElement?> LineValueAsync(long docId, long lineId, string label)
    {
        var key = await KeyAsync(A.Line, label);
        var row = (await RecordAsync(docId)).GetProperty("details").GetProperty(A.Line).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == lineId);
        return row.GetProperty("values").TryGetProperty(key, out var v) ? v : null;
    }
}
