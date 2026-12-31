using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using E = DynamicModules.WebAPITests.Dynamic.AppTestPackagesEvents;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesConversion;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #100：驅動調和器實際產生整合原因的每一個分支（弄壞已安裝的項目後呼叫），斷言預覽的翻譯命中那個分支的訊息鍵、不退回通用句。
/// </summary>
internal static class IntegrationReasons
{
    private static readonly LocaleContext En = new("en-US", ["zh-TW"]);

    public static void ShouldHit(string? reason, string key, string code)
    {
        reason.Should().NotBeNull(key);
        UpgradeDetailText.Integration(BuiltinMessageCatalog.Instance, En, reason!)
            .Should().Be(BuiltinMessageCatalog.Instance.Get(En, key, code), reason);
    }

    /// <summary>弄壞資料、呼叫調和器的某個入口取原因；整段在交易裡做完回滾，各分支互不影響。</summary>
    public static async Task<string?> ProduceAsync(
        IServiceProvider services, string ownerKey, string code, Action<DynamicDbContext, AppIntegration, IntegrationItems> tamper,
        Entry entry)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var ownerId = db.Set<App>().Single(a => a.Key == ownerKey).Id;
        var stored = db.Set<AppIntegration>().Single(x => x.AppId == ownerId && x.Code == code);
        var items = IntegrationItems.TryParse(stored.ItemsJson)!;
        tamper(db, stored, items);
        db.SaveForTests();
        db.ChangeTracker.Clear();

        var apps = scope.ServiceProvider.GetRequiredService<IAppRepository>();
        var list = await apps.ListAsync(default);
        var owner = list.Single(a => a.Id == ownerId);
        var row = (await apps.ListIntegrationsAsync(default)).Single(r => r.AppId == ownerId && r.Code == code);
        var decl = IntegrationRegistry.Declaration(owner, code)!;
        var reconciler = scope.ServiceProvider.GetRequiredService<IntegrationReconciler>();
        string? reason;
        switch (entry)
        {
            case Entry.Reconcile:
                await reconciler.ReconcileAsync(default, (ownerKey, code));
                reason = (await apps.ListIntegrationsAsync(default)).Single(r => r.AppId == ownerId && r.Code == code).Reason;
                break;
            case Entry.Integrity: reason = await reconciler.CheckIntegrityAsync(owner, row, decl, list, default); break;
            case Entry.Conflict: reason = await reconciler.ConflictAsync(owner, row, decl, list, default); break;
            case Entry.UpgradeDryRun: reason = await reconciler.UpgradeInstalledAsync(owner, row, decl, list, default, dryRun: true); break;
            default:
                await reconciler.ActivateHeldAsync(row, IntegrationItems.TryParse(row.ItemsJson)!, decl, default);
                reason = row.Reason;
                break;
        }
        await transaction.RollbackAsync();
        return reason;
    }

    /// <summary>夥伴不在時升級、新版多了一個項目：恢復之前登記裡沒有它。運作中的整合少了登記是損壞，不是這個情境（#578）。</summary>
    public static void NotBuiltYet(AppIntegration row, IntegrationItems items) => (row.ItemsJson, row.Status, row.Reason) = (items.ToJson(), IntegrationStatus.Suspended, null);

    /// <summary>調和器產生原因的入口。</summary>
    public enum Entry { Reconcile, Integrity, Conflict, UpgradeDryRun, ActivateHeld }
}

public partial class AppUpgradeIntegrationTests
{
    [Theory]
    [InlineData("disabled", "field", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationFieldDisabled)]
    [InlineData("disabled", "field", IntegrationReasons.Entry.Integrity, MessageText.IntegrationFieldDisabled)]
    [InlineData("changed", "field", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationFieldChanged)]
    [InlineData("changed", "field", IntegrationReasons.Entry.Conflict, MessageText.IntegrationFieldConflict)]
    [InlineData("changed", "field", IntegrationReasons.Entry.UpgradeDryRun, MessageText.IntegrationFieldConflict)]
    [InlineData("missing", "field", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationFieldMissingRetry)]
    [InlineData("missing", "field", IntegrationReasons.Entry.Integrity, MessageText.IntegrationFieldMissing)]
    [InlineData("missing", "event", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationEventMissingRetry)]
    [InlineData("missing", "event", IntegrationReasons.Entry.Integrity, MessageText.IntegrationEventMissing)]
    [InlineData("taken", "event", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationEventCodeTaken)]
    [InlineData("taken", "event", IntegrationReasons.Entry.UpgradeDryRun, MessageText.IntegrationEventCodeTaken)]
    [InlineData("changed", "event", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationEventChanged)]
    [InlineData("changed", "event", IntegrationReasons.Entry.Conflict, MessageText.IntegrationEventConflict)]
    [InlineData("moved", "event", IntegrationReasons.Entry.UpgradeDryRun, MessageText.IntegrationEventSourceChanged)]
    [InlineData("disabled", "event", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationEventDisabled)]
    [InlineData("disabled", "event", IntegrationReasons.Entry.Integrity, MessageText.IntegrationEventDisabled)]
    [InlineData("approval", "event", IntegrationReasons.Entry.ActivateHeld, MessageText.IntegrationEventNeedsApproval)]
    [InlineData("missing", "check", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationCheckMissingRetry)]
    [InlineData("missing", "check", IntegrationReasons.Entry.Integrity, MessageText.IntegrationCheckMissing)]
    [InlineData("taken", "check", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationCheckCodeTaken)]
    [InlineData("taken", "check", IntegrationReasons.Entry.UpgradeDryRun, MessageText.IntegrationCheckCodeTaken)]
    [InlineData("changed", "check", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationCheckChanged)]
    [InlineData("changed", "check", IntegrationReasons.Entry.Conflict, MessageText.IntegrationCheckConflict)]
    [InlineData("disabled", "check", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationCheckDisabled)]
    [InlineData("disabled", "check", IntegrationReasons.Entry.Integrity, MessageText.IntegrationCheckDisabled)]
    internal async Task ProducedReason_HitsItsMessageKey_100(string damage, string kind, IntegrationReasons.Entry entry, string key)
    {
        await SetupAsync();

        var reason = await IntegrationReasons.ProduceAsync(_app.Services, Owner, E.Integration, (db, row, items) =>
        {
            switch (kind, damage)
            {
                case ("field", "missing"): row.ItemsJson = (items with { Fields = [items.Fields.Single() with { FieldId = 999_999_999 }] }).ToJson(); break;
                case ("field", _):
                    var fieldId = items.Fields.Single().FieldId;
                    var field = db.Set<Field>().Single(f => f.Id == fieldId);
                    if (damage == "disabled") field.Status = FieldStatus.Inactive;
                    else field.Config = field.Config with { RefTarget = field.Config.RefTarget! with { Key = E.Move } };
                    break;
                case ("event", "taken"): items.Events.Remove(E.Post); IntegrationReasons.NotBuiltYet(row, items); break;
                case ("event", _):
                    var e = db.Set<ModuleEvent>().Single(x => x.Key == E.Post);
                    if (damage == "missing") e.Key = "gone";
                    else if (damage == "disabled") e.Active = false;
                    else if (damage == "changed") e.Definition = e.Definition with { Trigger = e.Definition.Trigger with { Watch = [-1] } };
                    else if (damage == "moved") e.SourceModuleId = db.Set<Module>().Single(m => m.Key == E.Move).Id;
                    else MakeEventNeedApproval(db, e);
                    break;
                case ("check", "taken"): items.Checks.Remove(Check); IntegrationReasons.NotBuiltYet(row, items); break;
                default:
                    var c = db.Set<ModuleCheck>().Single(x => x.Key == Check);
                    if (damage == "missing") c.Key = "gone";
                    else if (damage == "disabled") c.Active = false;
                    else c.Definition = c.Definition with { Message = new I18nText([KeyValuePair.Create("zh-TW", "改過")]) };
                    break;
            }
        }, entry);

        IntegrationReasons.ShouldHit(reason, key, kind switch { "field" => "t-ship.stockBin", "event" => E.Post, _ => Check });
    }

    /// <summary>讓停用中的事件一啟用就會把單據推進需簽核的狀態（簽核設計 §5.3 的交叉檢查）。</summary>
    private static void MakeEventNeedApproval(DynamicDbContext db, ModuleEvent e)
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == E.Ship).Id;
        var workflow = db.Set<Workflow>().Single(w => w.ModuleId == moduleId);
        var to = workflow.Transitions[0].To;
        workflow.Transitions = [workflow.Transitions[0] with { Approval = new TransitionApproval(true) }, .. workflow.Transitions.Skip(1)];
        var effect = new EventEffect("push", "update", E.Ship, null, null,
            [new EventSet(workflow.StatusFieldId, null, null, JsonSerializer.SerializeToElement($"opt_{to}"), false)], null, null, null, null);
        e.Definition = e.Definition with { Effects = [effect] };
        e.Active = false;
    }
}

public partial class IntegrationConversionTests
{
    [Theory]
    [InlineData("missing", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationConversionMissingRetry)]
    [InlineData("missing", IntegrationReasons.Entry.Integrity, MessageText.IntegrationConversionMissing)]
    [InlineData("taken", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationConversionCodeTaken)]
    [InlineData("taken", IntegrationReasons.Entry.UpgradeDryRun, MessageText.IntegrationConversionCodeTaken)]
    [InlineData("changed", IntegrationReasons.Entry.Reconcile, MessageText.IntegrationConversionChanged)]
    [InlineData("changed", IntegrationReasons.Entry.Conflict, MessageText.IntegrationConversionConflict)]
    internal async Task ProducedConversionReason_HitsItsMessageKey_100(string damage, IntegrationReasons.Entry entry, string key)
    {
        await SetupAsync();

        var reason = await IntegrationReasons.ProduceAsync(_app.Services, P.Owner, P.Integration, (db, row, items) =>
        {
            if (damage == "taken") { items.Conversions.Remove(P.Conversion); items.ConversionIds.Remove(P.Conversion); IntegrationReasons.NotBuiltYet(row, items); return; }
            var c = db.Set<Conversion>().Single(x => x.Key == P.Conversion);
            if (damage == "missing") c.Key = "gone";
            else c.TargetModuleId = c.SourceModuleId;
        }, entry);

        IntegrationReasons.ShouldHit(reason, key, P.Conversion);
    }
}
