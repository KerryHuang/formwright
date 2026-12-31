using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 升級新增的履約欄位繼承同來源既有欄位的限制（ac2r 第二輪審查 C2）：新欄位加總同一批單據時，看不到既有欄位的人也看不到新的，
/// 不然可以從新欄位推回被隱藏的數字。
/// </summary>
public partial class TraceTotalFormulaUpgradeTests
{
    [Fact]
    public async Task New_total_from_the_same_source_inherits_the_strictest_field_restriction()
    {
        // 1.0.0：used、spare 都加總 jline（經 jline.equip）；1.1.0 再加同來源的 fresh，與不是履約欄位的 plain
        static void Spare(JsonObject p)
        {
            Fields(p, "equip").Add(JsonNode.Parse(Field("spare", "decimal", """{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none" } }""")));
            p["traceTotals"]!.AsArray().Add(JsonNode.Parse("""{ "target": "equip.spare", "module": "jline", "trace": "jline.equip", "sum": "jline.days" }"""));
        }
        static void Fresh(JsonObject p)
        {
            Fields(p, "equip").Add(JsonNode.Parse(Field("fresh", "decimal", """{ "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none" } }""")));
            Fields(p, "equip").Add(JsonNode.Parse(Field("plain", "decimal")));
            p["traceTotals"]!.AsArray().Add(JsonNode.Parse("""{ "target": "equip.fresh", "module": "jline", "trace": "jline.equip", "sum": "jline.days" }"""));
        }
        await OpenVariantAsync(Variant("1.0.0", "{days} * 1", Spare));
        var (used, spare) = (long.Parse((await Key("equip", "used"))[2..]), long.Parse((await Key("equip", "spare"))[2..]));
        var groups = Read(db =>
        {
            var made = new[] { "甲組", "乙組", "丙組" }.Select((name, i) => new PermissionGroup
                { Key = $"ttf-g{i}", NameI18n = new Domain.ValueObjects.I18nText([KeyValuePair.Create("zh-TW", name)]) }).ToList();
            db.Set<PermissionGroup>().AddRange(made);
            db.SaveForTests();
            // 甲：一個唯讀、一個隱藏 → 隱藏；乙：唯讀；丙：沒有限制
            db.Set<FieldPermission>().AddRange(
                new FieldPermission { FieldId = used, GroupId = made[0].Id, Access = FieldAccess.ReadOnly },
                new FieldPermission { FieldId = spare, GroupId = made[0].Id, Access = FieldAccess.Hidden },
                new FieldPermission { FieldId = used, GroupId = made[1].Id, Access = FieldAccess.ReadOnly });
            db.Set<Domain.Entities.Dynamic.Field>().Single(f => f.Id == used).ExcludeFromAi = true;
            db.SaveForTests();
            return made.Select(g => g.Id).ToArray();
        });

        var next = Variant("1.1.0", "{days} * 1", Spare, Fresh);
        await ImportAsync(next.ToJsonString());
        var preview = await JsonOf(await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { }));
        (long, string)[] Attached(string id) => preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id)
            .GetProperty("attachedPermissions").EnumerateArray().Select(a => (a.GetProperty("groupId").GetInt64(), a.GetProperty("effect").GetString()!)).ToArray();
        Attached("field:equip.fresh").Should().BeEquivalentTo([(groups[0], "hidden"), (groups[1], "readOnly")]);
        Attached("field:equip.plain").Should().BeEmpty();
        string[] Impacts(string id) => preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id)
            .TryGetProperty("impacts", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(m => m.GetProperty("code").GetString()!).ToArray() : [];
        Impacts("field:equip.fresh").Should().Equal("excludedFromAi");
        Impacts("field:equip.plain").Should().BeEmpty();

        var res = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "field:equip.fresh", "field:equip.plain" } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var (fresh, plain) = (long.Parse((await Key("equip", "fresh"))[2..]), long.Parse((await Key("equip", "plain"))[2..]));
        Read(db => db.Set<FieldPermission>().Where(x => x.FieldId == fresh).Select(x => new { x.GroupId, x.Access }).ToList())
            .Select(x => (x.GroupId, x.Access)).Should().BeEquivalentTo([(groups[0], FieldAccess.Hidden), (groups[1], FieldAccess.ReadOnly)]);
        Read(db => db.Set<FieldPermission>().Count(x => x.FieldId == plain)).Should().Be(0);
        Read(db => db.Set<Domain.Entities.Dynamic.Field>().Where(f => f.ExcludeFromAi && (f.Id == used || f.Id == spare || f.Id == fresh || f.Id == plain)).Select(f => f.Id).ToList())
            .Should().BeEquivalentTo([used, fresh], "同來源的既有欄位不提供給 AI，新欄位也不提供；預覽先說明");
        Read(db => db.Set<FieldPermission>().Count(x => x.FieldId == used || x.FieldId == spare)).Should().Be(3, "既有欄位的限制不動");
    }
}
