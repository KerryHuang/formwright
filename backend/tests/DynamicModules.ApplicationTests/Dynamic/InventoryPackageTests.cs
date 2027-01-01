using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Domain.Localization;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 內建應用程式「庫存」（apps/inventory.app.json）與「採購」（apps/purchase.app.json，pb3 從原本的進銷存拆出）的載入驗證：
/// AppCatalog 啟動載入通過（含 V3、V4 引用層、套件內事件圖無環、allowHiddenSource、列印範本欄位引用），以及權限與四語系這些設計上的約定。
/// </summary>
public class InventoryPackageTests
{
    /// <summary>角色守衛：refGuard 可能是單一物件（格式 22 以下）或陣列（格式 23，角色加啟用條件）；回角色那一條。</summary>
    private static System.Text.Json.JsonElement RoleGuard(System.Text.Json.JsonElement config)
    {
        var guard = config.GetProperty("refGuard");
        return guard.ValueKind == System.Text.Json.JsonValueKind.Array ? guard.EnumerateArray().Single(g => g.GetProperty("field").GetString() == "partner/partner.role") : guard;
    }

    private static readonly Lazy<AppPackageData> Package = new(() =>
        AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.Single(p => p.Manifest.Id == "inventory"));

    private static readonly Lazy<AppPackageData> Purchase = new(() =>
        AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.Single(p => p.Manifest.Id == "purchase"));

    [Fact]
    public void Catalog_LoadsInventory_AndTheValidatorReportsNoErrors()
    {
        var p = Package.Value;
        p.FormatVersion.Should().Be(42, "挑選清單的數字條件與已無可轉量不列出要格式 42（ac2r）；工令用料的領料追溯、預留不鎖來源 locksSource、轉換 limit 與整合彙總欄位要格式 40（s4p3）；出貨單的簽收單已回收、簽收日期標入帳後仍可補要格式 39（fl1）；頂層 traceTotals（出貨明細已退回量）與 linePick 的 multiple、match、defaults（銷貨退回多選挑出貨明細）要格式 32（s3c3）；期間鎖定 periodLocks 要格式 25（s3b1，庫存月結 s3b2）；稅別與幣別、refGuard 陣列要格式 23（txh）；取消類狀態、明細追溯與明細條件要格式 13（pb1）；履約來源 traceTotals 要格式 15（s2e-a）、適用條件 where 要格式 16（s2e-b1）；退回轉換的 header.same 與手選追溯要格式 20（s2g2）；餘額與佔用、預留與釋放要格式 21（s2g4）；批號分配子表、依鍵比對與依序建議要格式 22（s2g5）");
        p.Manifest.Requires.Apps.Should().BeEmpty("庫存不依賴其他應用程式，採購轉進貨是整合");
        p.Manifest.Requires.Entities.Should().BeEmpty();
        AppPackageValidator.Validate(p).Errors.Should().BeEmpty();
        p.Modules.Should().HaveCount(29, "供應商、客戶、品項改用共用主檔；採購單搬到採購（pb3）；銷退、採退各兩個模組（s2g2）；調撥、雜項、領退料各兩個與領料帳（s2g3）；預留帳（s2g4）；批號主檔與進貨、出貨、調撥、雜項、領退料、盤點調整、銷退、採退的批號分配（s2g5）");
        p.Modules.Should().OnlyContain(m => m.Key.StartsWith("inv-"));

        var purchase = Purchase.Value;
        (purchase.FormatVersion, purchase.Manifest.Version).Should().Be((43, "3.5.0"));   // s4p5 接收需求計畫的外購建議；41 是 s4p4 安全庫存補貨；38 是 gr1 請購單狀態的可修改群組（格式 38）；3.2.0 是 s4p1 請購單、依供應商拆單（格式 36）
        purchase.Manifest.Requires.Apps.Should().BeEmpty("採購不依賴庫存（鐵則 4）");
        AppPackageValidator.Validate(purchase).Errors.Should().BeEmpty();
        purchase.Modules.Select(m => m.Key).Should().Equal("pur-pr", "pur-pr-line", "pur-po", "pur-po-line", "pur-reorder-run", "pur-reorder-line");   // s4p1 加請購單、s4p4 加補貨檢查
        purchase.Modules.Single(m => m.Code == "po").Blocks.SelectMany(b => b.Fields).Select(f => f.Code).Should().NotContain("warehouse", "D-04");
    }

    /// <summary>s3b2（s3b 設計 §4.10、§9.2）：庫存月結一個鎖定組，單據模組各依單據日期、未完成狀態是草稿，庫存異動依 moveDate（沒有狀態流程）；主管鎖與解鎖。</summary>
    [Fact]
    public void PeriodLocks_StockClose_MembersDateFieldsAndOpenStates()
    {
        var p = Package.Value;
        var group = p.PeriodLocks.Should().ContainSingle().Subject;
        (group.Code, group.Name.Resolve("zh-TW"), group.AllowOpenRecords).Should().Be(("stockClose", "庫存月結", false));
        group.LockGroups.Should().Equal("manager");
        group.UnlockGroups.Should().Equal("manager");
        group.Members.Select(m => $"{m.Module}.{m.DateField}:{string.Join(',', m.OpenStates)}").Should().Equal(
            "receipt.receiptDate:draft", "shipment.shipDate:draft", "sreturn.returnDate:draft", "preturn.returnDate:draft",
            "adjust.adjustDate:draft", "transfer.transferDate:draft", "misc.entryDate:draft", "issue.issueDate:draft", "move.moveDate:");
        // 成員只能是非明細模組：明細、批號分配子表與帳（領料帳、預留帳）不在鎖定組
        group.Members.Select(m => m.Module).Should().NotContain(m => m.EndsWith("-line") || m.EndsWith("-lot") || m == "issue-use" || m == "reserve");
    }

    [Fact]
    public void SuppliersAndCustomers_AreThePartnerMaster_AndContactsTheContactMaster()
    {
        // s2d-1f（共用主檔設計 §11.3）：供應商、客戶改為往來對象（角色供應商或客戶），聯絡人改用共用主檔聯絡人（pb3 起只有採購依賴聯絡人）
        var p = Package.Value;
        p.Manifest.Requires.Masters.Select(r => $"{r.Id}:{string.Join(',', r.Modules)}").Should().Equal("partner:partner", "address:address", "item:item,style,unit,item-uom", "currency:currency,rate-type,rate");
        Purchase.Value.Manifest.Requires.Masters.Select(r => $"{r.Id}:{string.Join(',', r.Modules)}")
            .Should().Equal("partner:partner", "contact:contact", "item:item,style,unit,item-uom", "tax:tax", "currency:currency,rate-type,rate");
        p.Modules.Select(m => m.Code).Should().NotContain(["supplier", "customer", "item"], "品項改用共用主檔（pb0）");
        foreach (var (pkg, module, field, roles) in new[]
                 {
                     (Purchase.Value, "po", "supplier", new[] { "supplier", "both" }), (p, "receipt", "supplier", new[] { "supplier", "both" }),
                     (p, "shipment", "customer", new[] { "customer", "both" })
                 })
        {
            var config = pkg.Modules.Single(m => m.Code == module).Blocks.SelectMany(b => b.Fields).Single(f => f.Code == field).Config;
            var target = config.GetProperty("refTarget");
            (target.GetProperty("kind").GetString(), target.GetProperty("key").GetString(), target.GetProperty("app").GetString())
                .Should().Be(("module", "partner", "partner"), $"{module}.{field}");
            RoleGuard(config).GetProperty("field").GetString().Should().Be("partner/partner.role");
            RoleGuard(config).GetProperty("in").EnumerateArray().Select(x => x.GetString()).Should().Equal(roles, $"{module}.{field}");
        }

        p.Contributions.Select(c => $"{c.Master}/{c.Module}:{c.Block.Code}")
            .Should().Equal("partner/partner:inventory", "item/item:inventory", "item/style:inventory", "item/unit:inventory",
                "address/address:inventory", "currency/currency:inventory", "currency/rate-type:inventory", "currency/rate:inventory");
        p.Contributions.Should().OnlyContain(c => c.Block.Name.Resolve("zh-TW") == "庫存");
        p.Contributions[0].Fields.Should().BeEmpty("pb3 D-09：出貨地址改由送貨地址主檔管，往來對象沒有庫存區塊");
        p.Contributions.Single(c => c.Master == "address").Fields.Should().BeEmpty();
        p.Contributions.Single(c => c.Master == "address").Permissions.Select(x => $"{x.Group}:{x.Privileges.Read}/{x.Privileges.Add}/{x.Privileges.Edit}")
            .Should().Equal("buyer:True/False/False", "keeper:True/True/True", "manager:True/True/True", "viewer:True/False/False");
        foreach (var c in p.Contributions.Where(c => c.Master == "partner"))
        {
            c.Permissions.Select(x => x.Group).Should().Equal("buyer", "keeper", "manager");
            c.Permissions.Should().OnlyContain(x => x.Privileges.Read && x.Privileges.Pricing && !x.Privileges.Delete && !x.Privileges.Approve,
                "主檔的刪除與核准留給 steward");
            c.Permissions.Single(x => x.Group == "keeper").Privileges.Should().Match<PrivilegesDto>(x => !x.Add && !x.Edit, "倉管原本只讀供應商與客戶");
        }
        p.Contributions.Should().OnlyContain(c => c.Permissions.All(x => !x.Privileges.Delete && !x.Privileges.Approve),
            "主檔（含品項、款式）的刪除與核准留給 steward（pb0 主控裁決 2026-11-29）");

        var purchase = Purchase.Value;
        purchase.Contributions.Select(c => $"{c.Master}/{c.Module}:{c.Block.Code}")
            .Should().Equal("partner/partner:purchase", "contact/contact:purchase", "item/item:purchase", "item/style:purchase", "item/unit:purchase", "tax/tax:purchase", "currency/currency:purchase", "currency/rate-type:purchase", "currency/rate:purchase");
        purchase.Contributions.Should().OnlyContain(c => c.Block.Name.Resolve("zh-TW") == "採購");
        // 超收容許 %（s2f §8.1）：往來對象與品項各加一個百分比欄位，其餘不加欄位
        purchase.Contributions.Select(c => $"{c.Module}:{string.Join(",", c.Fields.Select(f => f.Code))}")
            .Should().Equal("partner:overReceiptPercent,purchaseTax,purchaseCurrency", "contact:", "item:overReceiptPercent,mainSupplier,reorderMin,reorderQty", "style:", "unit:", "tax:", "currency:", "rate-type:", "rate:");
        // 請購人員（s4p1 §13、U-13）：往來對象、品項、單位唯讀、不看價，才選得到品項與供應商；其他主檔不給
        purchase.Contributions.Should().OnlyContain(c => c.Permissions.Select(x => x.Group)
                .SequenceEqual(c.Module == "partner" || c.Module == "item" || c.Module == "unit"
                    ? new[] { "buyer", "manager", "viewer", "requester" } : new[] { "buyer", "manager", "viewer" })
            && c.Permissions.All(x => !x.Privileges.Delete && !x.Privileges.Approve));
        purchase.Contributions.SelectMany(c => c.Permissions.Where(x => x.Group == "requester")).Should().HaveCount(3)
            .And.OnlyContain(x => x.Scope == DynamicModules.Domain.Entities.Dynamic.DataScope.All && x.Privileges.Read && !x.Privileges.Add && !x.Privileges.Edit && !x.Privileges.Pricing);
        foreach (var c in purchase.Contributions)
            c.Permissions.Single(x => x.Group == "viewer").Privileges.Should().Match<PrivilegesDto>(
                x => x.Read && !x.Add && !x.Edit && x.Pricing == (c.Master == "item"), "採購查詢：品項唯讀含看價，往來對象、聯絡人唯讀（D-12）");
    }

    [Fact]
    public void EventsChecksLedgerConversionReportsAndPrint_AreAllThere_WithAppPrefixedCodes()
    {
        var p = Package.Value;
        p.Events.Select(e => e.Code).Should().BeEquivalentTo(
            "inv-receipt-post", "inv-receipt-cancel", "inv-shipment-post", "inv-shipment-cancel", "inv-adjust-post", "inv-adjust-opening-post", "inv-adjust-cancel",
            "inv-sreturn-post", "inv-sreturn-cancel", "inv-preturn-post", "inv-preturn-cancel",
            "inv-transfer-post", "inv-transfer-cancel", "inv-misc-in-post", "inv-misc-out-post", "inv-scrap-post", "inv-misc-cancel",
            "inv-issue-post", "inv-issue-return-post", "inv-issue-cancel");
        p.Checks.Select(c => c.Code).Should().Equal(new[] { "inv-no-negative-stock", "inv-sreturn-within-source", "inv-sreturn-lot-within", "inv-preturn-within-source", "inv-preturn-lot-within", "inv-lot-unique" }
            .Concat(new[] { "receipt", "shipment", "transfer", "misc", "issue", "adjust", "preturn", "sreturn" }.SelectMany(d => new[] { $"inv-{d}-lot-match", $"inv-{d}-lot-none" }))
            .Concat(["inv-lot-expired-ship", "inv-lot-expired-issue", "inv-misc-lot-required", "inv-issue-lot-required", "inv-adjust-lot-required"]));
        p.Ledgers.Select(l => l.Module).Should().Equal("move", "issue-use", "reserve");
        // 採購轉進貨改成庫存對採購的整合轉換（pb3 D-05）；包內只有兩條退回轉換（s2g2 §7.2）
        p.Conversions.Select(c => c.Code).Should().Equal("inv-shipment-to-sreturn", "inv-receipt-to-preturn");
        p.Integrations.Select(i => (i.Code, i.OnPartnerClosed)).Should().Equal(("fromPurchase", "skip"), ("fromSales", "skip"), ("fromProduction", "skip"));
        var fromProduction = p.Integrations.Single(i => i.Code == "fromProduction");
        fromProduction.Fields.Select(f => $"{f.Module}.{f.Code}").Should().Equal("issue.workOrder", "issue-use.workOrder",
            "issue-line.woMaterial", "issue-line.returnMaterial", "issue.materialLines", "issue.returnLines", "reserve.woMaterial");
        fromProduction.Checks.Select(c => c.Code).Should().Equal("inv-issue-return-within-issued", "inv-issue-line-stock-qty", "inv-issue-line-one-trace",
            "inv-issue-no-return-material", "inv-issue-return-no-source-material", "inv-issue-material-needs-order");
        fromProduction.Conversions.Should().ContainSingle().Which.Code.Should().Be("inv-wo-to-issue");
        var fromPurchase = p.Integrations.Single(i => i.Code == "fromPurchase");
        fromPurchase.Conversions.Should().ContainSingle().Which.Code.Should().Be("inv-po-to-receipt");
        fromPurchase.Fields.Select(f => $"{f.Module}.{f.Code}").Should().Equal("receipt.fromPo", "receipt-line.sourceLine", "preturn-line.poLine");
        // 訂單轉出貨也是庫存對銷售的整合轉換（pb3 D-06）
        var fromSales = p.Integrations.Single(i => i.Code == "fromSales");
        fromSales.Conversions.Should().ContainSingle().Which.Code.Should().Be("inv-order-to-shipment");
        fromSales.Fields.Select(f => $"{f.Module}.{f.Code}").Should().Equal("shipment.fromOrder", "shipment-line.sourceLine", "sreturn-line.orderLine", "reserve.orderLine");
        p.Reports.Select(r => r.Code).Should().BeEquivalentTo("invStockBalance", "invFlowMonthly", "invShipByCustomer", "invLotBalance", "invLotTrace", "invStockMovement");
        p.PrintTemplates.Select(t => t.Code).Should().BeEquivalentTo("inv-ship-sheet", "inv-receipt-sheet", "inv-transfer-sheet");
        Purchase.Value.Reports.Select(r => r.Code).Should().BeEquivalentTo("invPoStatus", "invPurchaseBySupplier");
        Purchase.Value.PrintTemplates.Select(t => t.Code).Should().BeEquivalentTo("inv-po-sheet");
        // 效果只寫入庫存異動，而庫存異動沒有任何事件：事件圖無環（validator 也會擋，這裡把設計前提釘住）
        p.Events.SelectMany(e => e.Effects).Should().OnlyContain(x => x.Target == "move" || x.Target == "lot" && x.Match != null, "s2g5：進貨過帳依鍵比對建批號");
        p.Events.Should().NotContain(e => e.Source == "move");
    }

    [Fact]
    public void NoGroupCanAddMoves_AndEveryGroupHasPricing()
    {
        var p = Package.Value;
        var move = p.Modules.Single(m => m.Code == "move");
        move.Permissions.Select(x => x.Group).Should().BeEquivalentTo("buyer", "keeper", "manager");
        move.Permissions.Should().OnlyContain(x => !x.Privileges.Add && !x.Privileges.Edit && !x.Privileges.Delete && x.Privileges.Read);
        p.Modules.SelectMany(m => m.Permissions).Where(x => x.Group != "viewer")
            .Should().OnlyContain(x => x.Privileges.Pricing, "會開單的三個群組都有金額權限，帶值才帶得到單價");
        // 查詢群組只讀品項、倉庫（夥伴整合選品項用）與出貨單（業務、生管看出貨進度，pb3 走查 PB3-30 補）、兩種退回單（s2g2 §7.1「查詢唯讀」），不開單，也不看金額
        p.Modules.Where(m => m.Permissions.Any(x => x.Group == "viewer")).Select(m => m.Code).Should().BeEquivalentTo("warehouse", "lot", "shipment", "sreturn", "preturn");
        var items = p.Contributions.Where(c => c.Master == "item").ToList();
        items.Should().HaveCount(3).And.OnlyContain(c => c.Permissions.Any(x => x.Group == "viewer"));
        items.SelectMany(c => c.Permissions).Where(x => x.Group != "viewer").Should().OnlyContain(x => x.Privileges.Pricing);
        p.Modules.SelectMany(m => m.Permissions).Concat(items.SelectMany(c => c.Permissions)).Where(x => x.Group == "viewer")
            .Should().OnlyContain(x => x.Privileges.Read && !x.Privileges.Add && !x.Privileges.Edit && !x.Privileges.Delete && !x.Privileges.Pricing);
        p.FieldAccess.Should().BeEmpty("事件來源欄位沒有被隱藏，不需要 allowHiddenSource");
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("purchase")]
    public void EveryLabel_HasAllFourLocales(string id)
    {
        var p = id == "purchase" ? Purchase.Value : Package.Value;
        var texts = new List<(string Where, I18nText Text)> { ("manifest.name", p.Manifest.Name), ("manifest.description", p.Manifest.Description!) };
        texts.AddRange(p.Groups.Select(g => ($"group {g.Code}", g.Name)));
        foreach (var m in p.Modules)
        {
            texts.Add(($"{m.Code}", m.Name));
            foreach (var b in m.Blocks)
            {
                texts.Add(($"{m.Code}.{b.Code}", b.Label));
                foreach (var f in b.Fields)
                {
                    texts.Add(($"{m.Code}.{f.Code}", f.Label));
                    texts.AddRange(f.Options.Select(o => ($"{m.Code}.{f.Code}.{o.Code}", o.Label)));
                }
            }
            texts.AddRange(m.Rules.Where(r => r.Message is not null).Select(r => ($"{m.Code} rule", r.Message!)));
        }
        texts.AddRange(p.Events.Select(e => ($"event {e.Code}", e.Name)));
        texts.AddRange(p.Checks.SelectMany(c => new[] { ($"check {c.Code}", c.Name), ($"check {c.Code} message", c.Message) }));
        texts.AddRange(p.Conversions.Select(c => ($"conversion {c.Code}", c.Name)));
        texts.AddRange(p.Groups.Select(g => ($"group {g.Code}", g.Name)));
        texts.AddRange(p.Contributions.Select(c => ($"contribution {c.Master}/{c.Module}", c.Block.Name)));
        foreach (var i in p.Integrations)
        {
            texts.Add(($"integration {i.Code}", i.Name));
            texts.AddRange(i.Fields.Select(f => ($"integration {i.Code} field {f.Module}.{f.Code}", f.Label)));
            texts.AddRange((i.Conversions ?? []).Select(c => ($"integration {i.Code} conversion {c.Code}", c.Name)));
        }
        texts.AddRange(p.PrintTemplates.Select(t => ($"print {t.Code}", t.Name)));
        texts.AddRange(p.ApprovalFlows.Select(f => ($"flow {f.Code}", f.Name)));
        texts.AddRange(p.ApprovalFlows.SelectMany(f => f.Nodes!.Where(n => n.Name is not null).Select(n => ($"flow {f.Code} node {n.Id}", n.Name!))));

        foreach (var (where, text) in texts)
            text.Values.Keys.Should().BeEquivalentTo(BuiltinLocales.Codes, where);
    }

    [Fact]
    public void FieldsTheCheckUses_AreFilterableInThePackage()
    {
        var move = Package.Value.Modules.Single(m => m.Code == "move");
        foreach (var code in new[] { "item", "warehouse", "qty" })
        {
            var field = move.Blocks.SelectMany(b => b.Fields).Single(f => f.Code == code);
            field.Config.GetProperty("isFilterable").GetBoolean().Should().BeTrue(code);
        }
    }

    [Fact]
    public void PoFlows_LargeThenMedium_DirectBelow()
    {
        var p = Purchase.Value;
        var po = p.Workflows.Single(w => w.Module == "po");
        // 草稿確認與變更中再確認（s2f §5）都走同一組金額流程，小額直接確認
        po.Transitions.Where(t => t.Approval is not null).Select(t => (t.From, t.To, t.Approval!.Required, t.Approval.NoMatch))
            .Should().Equal(("draft", "confirmed", true, "direct"), ("changing", "confirmed", true, "direct"));

        p.ApprovalFlows.Select(f => f.Code).Should().Equal("inv-po-large", "inv-po-medium");
        var large = p.ApprovalFlows[0];
        var medium = p.ApprovalFlows[1];
        foreach (var flow in p.ApprovalFlows)
        {
            (flow.Module, flow.To, flow.Shape, flow.Active).Should().Be(("po", "confirmed", "graph", true));
            flow.FallbackApprovers!.Source.Should().Be("group", flow.Code);
            flow.FallbackApprovers.Groups.Should().Equal("manager");
        }
        (large.Priority, medium.Priority).Should().Be((1, 2), "大額優先");
        // 門檻看未稅小計（不含稅），稅率改了不影響簽幾關
        large.When!.Value.GetRawText().Should().Contain("\"po.baseSubtotal\"").And.NotContain("po.total");
        medium.When!.Value.GetRawText().Should().Contain("\"po.baseSubtotal\"").And.NotContain("po.total");
        large.When!.Value.GetRawText().Should().Contain("\"gte\"").And.Contain("100000");
        medium.When!.Value.GetRawText().Should().Contain("\"gte\"").And.Contain("10000").And.NotContain("100000");

        static IEnumerable<AppApprovalNode> Approvals(AppApprovalFlow f) => f.Nodes!.Where(n => n.Kind == "approval");
        Approvals(large).Select(s => $"{s.Id}:{s.Approvers!.Source}:{s.Approvers.Level}:{s.DueHours}").Should().Equal("buyer-lead:manager:1:24", "gm:manager:2:48");
        Approvals(medium).Select(s => $"{s.Id}:{s.Approvers!.Source}:{s.Approvers.Level}:{s.DueHours}").Should().Equal("buyer-lead:manager:1:24");
        large.Edges!.Select(e => $"{e.From}>{e.To}").Should().Equal("start>buyer-lead", "buyer-lead>gm", "gm>end");
        medium.Edges!.Select(e => $"{e.From}>{e.To}").Should().Equal("start>buyer-lead", "buyer-lead>end");
        p.ApprovalFlows.SelectMany(Approvals).Should().OnlyContain(s => s.Mode == "any" && s.OnEmpty == "fallback" && (s.EditableFields == null || s.EditableFields.Count == 0));
        // 手冊與 Demo 劇本照這幾個繁中名稱寫，改名要連手冊一起改
        large.Name.Resolve("zh-TW").Should().Be("採購單（大額）");
        medium.Name.Resolve("zh-TW").Should().Be("採購單（一萬以上）");
        Approvals(large).Select(s => s.Name!.Resolve("zh-TW")).Should().Equal("採購主管", "總經理");
    }

    [Fact]
    public void PoWorkflow_CancelledIsEditable_ClosedStaysReadOnly()
    {
        // 已取消可從草稿直接進入；不標可編輯會被判成「不簽就進鎖定狀態」（簽核設計 §20.4 第 6 條）；唯讀不變
        var po = Purchase.Value.Workflows.Single(w => w.Module == "po");
        var cancelled = po.States.Single(s => s.Option == "cancelled");
        (cancelled.Editable, cancelled.ReadOnly).Should().Be((true, true));
        po.States.Where(s => s.Option is not ("cancelled" or "changing")).Should().OnlyContain(s => s.Editable == null);
        po.States.Single(s => s.Option == "changing").Editable.Should().BeTrue("變更狀態必須可編輯（s2f §4.1）");
        po.States.Single(s => s.Option == "closed").ReadOnly.Should().BeTrue();
        AppPackageValidator.Validate(Purchase.Value).Errors.Should().BeEmpty();
    }
}
