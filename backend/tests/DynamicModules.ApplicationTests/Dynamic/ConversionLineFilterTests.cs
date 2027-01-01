using System.Text.Json;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 明細條件 <c>lines.where</c> 的單列判斷（pb1 設計 D-09、D-10）：判斷不到（via 空白、指向的記錄已刪除、條件欄位沒有值）一律不符合；
/// 值在選項裡才符合；沒有 via 時看明細自己的下拉欄位。品項模組（類型：實物／服務）與明細模組（參照品項、自己的分類）都是自建的。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionLineFilterTests : DesignerTestBase
{
    private sealed record Rig(Module Line, long Via, long ItemType, long Goods, long Service, long LineKind, long KindA, long KindB, long ItemTitle);

    private async Task<long> Option(long fieldId, string label) =>
        ((OptionResponse)(await Send(new AddOptionRequest(fieldId, Text(label), null))).Data!).Id;

    private async Task<Rig> Build()
    {
        await NewModule("wf-item");
        var itemType = await MustAdd("wf-item", FieldType.Enum, label: "品項類型");
        var goods = await Option(itemType.Id, "實物");
        var service = await Option(itemType.Id, "服務");
        (await Send(new DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest("wf-item"))).IsSuccess.Should().BeTrue();

        await NewModule("wf-line");
        var via = await MustAdd("wf-line", FieldType.Reference, RefTo("wf-item"), "品項");
        var kind = await MustAdd("wf-line", FieldType.Enum, label: "分類");
        var a = await Option(kind.Id, "甲");
        var b = await Option(kind.Id, "乙");
        (await Send(new DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest("wf-line"))).IsSuccess.Should().BeTrue();

        var line = (await Svc<IModuleRepository>().GetByKeyAsync("wf-line", includeChildren: true, default))!;
        return new Rig(line, via.Id, itemType.Id, goods, service, kind.Id, a, b, (await Detail("wf-item")).TitleFieldId!.Value);
    }

    private async Task<DynamicRecordResponse> Item(Rig r, long? type)
    {
        var values = new Dictionary<string, JsonElement?> { [$"f_{r.ItemTitle}"] = J("\"A-100\"") };
        if (type is { } t) values[$"f_{r.ItemType}"] = J($"\"opt_{t}\"");
        var created = await Send(new CreateRecordRequest("wf-item", values));
        created.IsCreated.Should().BeTrue(created.Message);
        return (DynamicRecordResponse)created.Data!;
    }

    private async Task<bool> Matches(Rig r, ConversionLineWhere where, Dictionary<string, JsonElement?> line)
    {
        using var scope = NewScope();
        return await scope.ServiceProvider.GetRequiredService<ConversionLineFilter>().MatchesAsync(where, r.Line, line, default);
    }

    private static Dictionary<string, JsonElement?> Via(Rig r, long? itemId) =>
        itemId is { } id ? new() { [$"f_{r.Via}"] = J(id.ToString()) } : new();

    [Fact]
    public async Task Where_ViaEmpty_NotMatch()
    {
        var r = await Build();
        (await Matches(r, new ConversionLineWhere(r.Via, r.ItemType, [r.Goods, r.Service]), Via(r, null))).Should().BeFalse();
    }

    [Fact]
    public async Task Where_ViaDeleted_NotMatch()
    {
        var r = await Build();
        var item = await Item(r, r.Goods);
        var where = new ConversionLineWhere(r.Via, r.ItemType, [r.Goods]);
        (await Matches(r, where, Via(r, item.Id))).Should().BeTrue();
        (await Send(new DeleteRecordRequest(item.Id, item.RowVersion))).IsSuccess.Should().BeTrue();
        (await Matches(r, where, Via(r, item.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Where_FieldNoValue_NotMatch()
    {
        var r = await Build();
        var item = await Item(r, null);
        (await Matches(r, new ConversionLineWhere(r.Via, r.ItemType, [r.Goods, r.Service]), Via(r, item.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Where_OptionNotIn_NotMatch()
    {
        var r = await Build();
        var item = await Item(r, r.Service);
        (await Matches(r, new ConversionLineWhere(r.Via, r.ItemType, [r.Goods]), Via(r, item.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Where_OptionIn_Match()
    {
        var r = await Build();
        var item = await Item(r, r.Goods);
        (await Matches(r, new ConversionLineWhere(r.Via, r.ItemType, [r.Goods]), Via(r, item.Id))).Should().BeTrue();
        // 品項 Id 不存在（或不屬於 via 的目標模組）也算判斷不到
        (await Matches(r, new ConversionLineWhere(r.Via, r.ItemType, [r.Goods]), Via(r, item.Id + 100_000))).Should().BeFalse();
    }

    [Fact]
    public async Task Where_SameTargetInOneRequest_ReadOnce()
    {
        var r = await Build();
        var item = await Item(r, r.Goods);
        var where = new ConversionLineWhere(r.Via, r.ItemType, [r.Goods]);
        using var request = NewScope();
        var filter = request.ServiceProvider.GetRequiredService<ConversionLineFilter>();
        (await filter.MatchesAsync(where, r.Line, Via(r, item.Id), default)).Should().BeTrue();
        (await Send(new DeleteRecordRequest(item.Id, item.RowVersion))).IsSuccess.Should().BeTrue();

        // 同一請求的下一列指向同一品項：用快取（重查會因為已刪除而變 false）；新的請求重查
        (await filter.MatchesAsync(where, r.Line, Via(r, item.Id), default)).Should().BeTrue();
        (await Matches(r, where, Via(r, item.Id))).Should().BeFalse();
    }

    /// <summary>分組值的快取不跨讀取範圍（vg1 U4 修正輪必修 7 的同類）：同一個 scope 先後兩種範圍，看得到與看不到各照自己的。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task U4R2_Group_value_is_not_shared_across_scopes(bool visibleFirst)
    {
        var r = await Build();
        var item = await Item(r, r.Goods);
        var owner = (await Svc<IModuleRepository>().GetByKeyAsync("wf-item", includeChildren: true, default))!;
        var type = owner.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == r.ItemType);
        var via = r.Line.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == r.Via);
        using var request = NewScope();
        var grouper = request.ServiceProvider.GetRequiredService<ConversionGrouper>();
        foreach (var visible in new[] { visibleFirst, !visibleFirst, visibleFirst })
        {
            var perms = new EffectivePermissions(new HashSet<PermissionAction> { PermissionAction.Read }, DataScope.All, visible ? RecordScope.All : RecordScope.None,
                new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), "");
            var access = new ConversionGrouper.Access(false, [new ConversionGrouper.Part(new ConversionGroupKey(r.Via, r.ItemType), via, type, owner, perms)]);
            (await grouper.ValueAsync(access, 1, Via(r, item.Id), default)).Hidden.Should().Be(!visible);
        }
    }

    /// <summary>同一個 scope 先讀分組、改了參照到的記錄再讀：要拿到新值，刪掉之後當空白，不沿用寫入前記下的。</summary>
    [Fact]
    public async Task U4R3_Group_value_is_read_again_after_a_write_in_the_same_scope()
    {
        var r = await Build();
        var item = await Item(r, r.Goods);
        var owner = (await Svc<IModuleRepository>().GetByKeyAsync("wf-item", includeChildren: true, default))!;
        var type = owner.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == r.ItemType);
        var via = r.Line.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == r.Via);
        var perms = new EffectivePermissions(new HashSet<PermissionAction> { PermissionAction.Read }, DataScope.All, RecordScope.All,
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), "");
        var access = new ConversionGrouper.Access(false, [new ConversionGrouper.Part(new ConversionGroupKey(r.Via, r.ItemType), via, type, owner, perms)]);
        using var request = NewScope();
        var (grouper, sender) = (request.ServiceProvider.GetRequiredService<ConversionGrouper>(), request.ServiceProvider.GetRequiredService<MediatR.ISender>());
        async Task<string?> ReadAsync() => (await grouper.ValueAsync(access, 1, Via(r, item.Id), default)).Values.Single()?.GetString();

        (await ReadAsync()).Should().Be($"opt_{r.Goods}");
        var updated = await sender.Send(new DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord.UpdateRecordRequest(
            item.Id, new Dictionary<string, JsonElement?> { [$"f_{r.ItemType}"] = J($"\"opt_{r.Service}\"") }, item.RowVersion));
        updated.IsSuccess.Should().BeTrue(updated.Message);
        (await ReadAsync()).Should().Be($"opt_{r.Service}");
        (await sender.Send(new DeleteRecordRequest(item.Id, ((DynamicRecordResponse)updated.Data!).RowVersion))).IsSuccess.Should().BeTrue();
        (await ReadAsync()).Should().BeNull("已刪除的當空白");
    }

    [Fact]
    public async Task Where_NoVia_UsesLineField()
    {
        var r = await Build();
        var where = new ConversionLineWhere(null, r.LineKind, [r.KindA]);
        (await Matches(r, where, new() { [$"f_{r.LineKind}"] = J($"\"opt_{r.KindA}\"") })).Should().BeTrue();
        (await Matches(r, where, new() { [$"f_{r.LineKind}"] = J($"\"opt_{r.KindB}\"") })).Should().BeFalse();
        (await Matches(r, where, new())).Should().BeFalse();
    }

    /// <summary>#638：同一個 scope 的下一個請求要重新看讀者對 via 模組的讀取權，不沿用撤權前的。</summary>
    [Fact]
    public async Task V638_Via_access_is_judged_again_for_the_next_request_in_the_same_scope()
    {
        var r = await Build();
        var conditions = new[] { new ConversionLineWhere(r.Via, r.ItemType, [r.Goods]) };
        var code = (await Svc<IModuleRepository>().GetByKeyAsync("wf-item", includeChildren: false, default))!.ProgramCode;
        var group = Db.Context.Set<UserGroupMapping>().First(m => m.UserId == "sales01").GroupId;
        async Task AllowAsync(bool read)
        {
            await Db.Context.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code).ExecuteDeleteAsync();
            if (read)
            {
                Db.Context.Add(new GroupProgramPrivilege { GroupId = group, ProgramCode = code, CanRead = true });
                await Db.Context.SaveForTestsAsync();
            }
            Db.Context.ChangeTracker.Clear();
        }
        await AllowAsync(true);
        As("sales01");
        using var scope = NewScope();
        var (filter, sender) = (scope.ServiceProvider.GetRequiredService<ConversionLineFilter>(), scope.ServiceProvider.GetRequiredService<MediatR.ISender>());
        async Task<bool> SeesAsync()
        {
            await sender.Send(new DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord.GetRecordRequest(0));
            return await filter.ReaderAccessAsync(conditions, r.Line, _ => true, default) is not null;
        }

        (await SeesAsync()).Should().BeTrue();
        await AllowAsync(false);
        (await SeesAsync()).Should().BeFalse();
        await AllowAsync(true);
        (await SeesAsync()).Should().BeTrue();
        As("admin");
    }
}
