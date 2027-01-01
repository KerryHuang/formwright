using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// 同一個步驟的 lambda 內連送「建立」再「過帳」（#257、T-IM06）：整個產生共用一個 scope，寫入日誌若只在步驟開頭清，
/// 兩個請求會被合併成一次「建立」，過帳的 transition 事件靜默不觸發。只建結構、不跑劇本，自己一個類別。
/// </summary>
public class DemoStepSendTests
{
    private static readonly DateTime At = DemoTestHost.Today.AddDays(-3).ToDateTime(new TimeOnly(9, 0));

    [Fact]
    public async Task OneStep_CreateThenPost_StillFiresTheTransitionEvent() => await Run(split: false);

    [Fact]
    public async Task TwoSteps_CreateThenPost_FiresTheTransitionEvent_Control() => await Run(split: true);

    private static async Task Run(bool split)
    {
        await using var host = await DemoTestHost.CreateAsync();
        DemoContext? ctx = null;
        await using var tx = await host.Services.GetRequiredService<ITransactionManager>().BeginAsync(CancellationToken.None);
        var built = await host.Services.GetRequiredService<PermissionAdminGate>().RunAsync(async () =>
        {
            await host.Services.GetRequiredService<IDemoPeople>().AddAsync(CancellationToken.None);
            (ctx, var failed) = await host.Services.GetRequiredService<DemoStructure>().BuildAsync(DemoTestHost.Today, CancellationToken.None);
            return failed ?? ServiceResult.Success();
        }, CancellationToken.None, systemAdminVerified: true);
        built.IsSuccess.Should().BeTrue(built.Message);

        var ids = new Dictionary<string, long>();
        var rowVersion = "";
        DemoStep Step(string label, Func<DemoContext, CancellationToken, Task<ServiceResult>> run) => new(At, "admin", label, run);
        var steps = new List<DemoStep>
        {
            Step("單位", async (c, ct) => Id(ids, "unit", await c.Masters!.Sender.Send(new CreateRecordRequest(c.Masters.Ids.ModuleKeys["item/unit"],
                c.Masters.Values("item/unit", ("code", "TST"), ("name", "測試單位"), ("decimals", 0), ("active", true))), ct))),
            Step("倉庫", async (c, ct) => Id(ids, "warehouse", await c.Inventory!.Sender.Send(new CreateRecordRequest(c.Inventory.Ids.ModuleKeys["warehouse"],
                c.Inventory.Values("warehouse", ("code", "WH-T"), ("name", "測試倉"), ("location", "測試"), ("active", true))), ct))),
            Step("品項", async (c, ct) => Id(ids, "item", await c.Masters!.Sender.Send(new CreateRecordRequest(c.Masters.Ids.ModuleKeys["item/item"],
                c.Masters.Values("item/item", ("no", "T-001"), ("name", "測試品"), ("itemType", c.Masters.Opt("item/item", "goods")),
                    ("category", c.Masters.Opt("item/item", "consumable")), ("supplyType", c.Masters.Opt("item/item", "buy")),
                    ("stockUnit", ids["unit"]), ("price", 10m), ("cost", 5m), ("active", true))), ct))),
            // split=false：同一步內連送，建立草稿再改成已過帳；split=true：各一步（對照，現行種子的寫法）
            Step(split ? "調整單 建立" : "調整單 建立並過帳", async (c, ct) =>
            {
                var inv = c.Inventory!;
                var created = await inv.Sender.Send(new CreateRecordRequest(inv.Ids.ModuleKeys["adjust"],
                    inv.Values("adjust", ("warehouse", ids["warehouse"]), ("adjustDate", At.ToString("yyyy-MM-dd")),
                        ("reason", inv.Opt("adjust", "opening")), ("status", inv.Opt("adjust", "draft"))),
                    Details: new()
                    {
                        [inv.Ids.ModuleKeys["adjust-line"]] = [new DetailRowInput(null, inv.Values("adjust-line", ("item", ids["item"]), ("qty", 5m)), null)]
                    }), ct);
                if (!created.IsSuccess) return created;
                var record = (DynamicRecordResponse)created.Data!;
                ids["adjust"] = record.Id;
                rowVersion = record.RowVersion;
                return split ? created : await Post(inv, ids["adjust"], rowVersion, ct);
            })
        };
        if (split) steps.Add(Step("調整單 過帳", (c, ct) => Post(c.Inventory!, ids["adjust"], rowVersion, ct)));

        var run = await DemoTimeline.RunAsync(ctx!, steps, null, CancellationToken.None);

        run.Should().BeNull(run?.Errors.Select(e => string.Join(",", e.Value)).FirstOrDefault());
        (await host.Db.Context.Set<EventFact>().AsNoTracking().CountAsync(f => f.SourceRecordId == ids["adjust"]))
            .Should().BeGreaterThan(0, "過帳是 transition 事件，同一步內先建立再過帳也要觸發");
    }

    private static Task<ServiceResult> Post(DemoContext inv, long id, string rowVersion, CancellationToken ct) =>
        inv.Sender.Send(new UpdateRecordRequest(id, inv.Values("adjust", ("status", inv.Opt("adjust", "posted"))), rowVersion), ct);

    private static ServiceResult Id(Dictionary<string, long> into, string key, ServiceResult r)
    {
        if (r.IsSuccess) into[key] = ((DynamicRecordResponse)r.Data!).Id;
        return r;
    }
}
