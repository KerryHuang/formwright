using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// fl1 審查 N5：套件退役欄位的守衛，事件的寫入目的（表頭 set.to、明細樣板 set.to）和讀取一樣算引用——
/// 寫進停用欄位的值存檔時被忽略，事件回成功卻漏寫。同一次升版先退役、再把事件換成不寫它，最終檢查放行。
/// 事件直接寫進資料庫（守衛只看最終生效的定義，不經事件驗證）；全程不開應用程式。
/// </summary>
public class RetiredFieldGuardTests : EffectsTestBase
{
    private sealed record Rig(long SourceId, string Source, string Target, long TargetField, string TargetLine, long LineField);

    private async Task<Rig> BuildAsync(string p)
    {
        await NewModule($"{p}-src");
        await MustAdd($"{p}-src", FieldType.Decimal, label: "數量");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-src"))).IsSuccess.Should().BeTrue();
        await NewModule($"{p}-dst");
        var memo = await MustAdd($"{p}-dst", FieldType.Text, label: "備註");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-dst"))).IsSuccess.Should().BeTrue();
        await NewModule($"{p}-dst-line");
        await MustAdd($"{p}-dst-line", FieldType.Reference, RefTo($"{p}-dst", ReferenceRelation.Detail), "表頭");
        var lineQty = await MustAdd($"{p}-dst-line", FieldType.Decimal, label: "數量");
        (await Send(new Application.Dynamic.ModuleService.Commands.ActivateModule.ActivateModuleRequest($"{p}-dst-line"))).IsSuccess.Should().BeTrue();
        var srcId = Db.Context.Set<Module>().AsNoTracking().Single(m => m.Key == $"{p}-src").Id;
        return new Rig(srcId, $"{p}-src", $"{p}-dst", memo.Id, $"{p}-dst-line", lineQty.Id);
    }

    private async Task<ModuleEvent> AddEventAsync(Rig r, string key, EventEffect effect)
    {
        var e = new ModuleEvent
        {
            Key = key, NameI18n = Text(key), SourceModuleId = r.SourceId, Active = true,
            Definition = new EventDefinition(new EventTrigger("create", null, null, null), null, [effect]),
        };
        Db.Context.Set<ModuleEvent>().Add(e);
        await Db.Context.SaveChangesAsync();
        return e;
    }

    private async Task<Application.Common.ServiceResult?> RejectAsync(params long[] retired)
    {
        using var scope = NewScope();
        var guard = scope.ServiceProvider.GetRequiredService<RetiredFieldGuard>();
        foreach (var id in retired) guard.Retired(id);
        return await guard.RejectAsync(default);
    }

    [Fact]
    public async Task N5_header_set_target_counts_as_a_reference()
    {
        var r = await BuildAsync("rg1");
        await AddEventAsync(r, "rg1-write", Create("w", r.Target, null, Const(r.TargetField, "\"寫入\"")));

        var res = await RejectAsync(r.TargetField);

        res.Should().NotBeNull("事件仍寫進這個欄位");
        res!.IsInvalid.Should().BeTrue();
        Err(res, "package").Should().Be("套件停用了欄位「備註」，但「rg1-write」仍讀取或寫入它；請一併更新引用它的事件、檢查或分錄設定");
    }

    [Fact]
    public async Task N5_line_template_set_target_counts_as_a_reference()
    {
        var r = await BuildAsync("rg2");
        await AddEventAsync(r, "rg2-lines", Create("w", r.Target, null) with
        {
            Lines = [new EventLineTemplate(r.TargetLine, null, [Const(r.LineField, "1")])]
        });

        var res = await RejectAsync(r.LineField);

        res.Should().NotBeNull("明細樣板仍寫進這個欄位");
        Err(res!, "package").Should().Contain("rg2-lines");
    }

    [Fact]
    public async Task N5_retire_then_replace_the_event_in_the_same_request_passes()
    {
        var r = await BuildAsync("rg3");
        var e = await AddEventAsync(r, "rg3-write", Create("w", r.Target, null, Const(r.TargetField, "\"寫入\"")));
        using var scope = NewScope();
        var guard = scope.ServiceProvider.GetRequiredService<RetiredFieldGuard>();
        guard.Retired(r.TargetField);

        // 同一次升版：退役之後才把事件換成不寫那個欄位（守衛在最後才判）
        e.Definition = new EventDefinition(e.Definition.Trigger, null, [Create("w", r.Target, null)]);
        await Db.Context.SaveChangesAsync();

        (await guard.RejectAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task N5_inactive_events_are_not_references()
    {
        var r = await BuildAsync("rg4");
        var e = await AddEventAsync(r, "rg4-write", Create("w", r.Target, null, Const(r.TargetField, "\"寫入\"")));
        e.Active = false;
        await Db.Context.SaveChangesAsync();

        (await RejectAsync(r.TargetField)).Should().BeNull();
    }
}
