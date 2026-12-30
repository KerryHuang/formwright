using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.AccountingRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c2 會計積木包 1.0（設計 2026-12-05-s3c-accounting-design.md §5～§9、§12、§13；驗收 T-GL1～T-GL8、T-BK1～T-BK5、T-RP1～T-RP4、T-SW2）：
/// 用真正的 apps/accounting.app.json，只開會計（其他積木包都不開）。今天固定為 2026-12-05。
/// </summary>
public sealed class AccountingPackageTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public AccountingPackageTests()
    {
        _app.Clock.Fixed = new DateTime(2026, 12, 5, 10, 0, 0);
        _admin = _app.AsUser();
    }

    public void Dispose() => _app.Dispose();

    private HttpClient As(string user) => _app.AsUser(user);

    private sealed record Book(AccountingRig Rig, long Cash, long Bank, long Ar, long Ap, long Capital, long Sales, long Rent, long Closing,
        long Customer, long BankAccount);

    /// <summary>開會計、建一個銀行帳戶（銀行存款）與一位客戶。</summary>
    private async Task<Book> OpenAsync()
    {
        var rig = await AccountingRig.OpenAsync(_admin);
        var bankAccount = await rig.AccountAsync("1113");
        var bank = await rig.BankAsync("測試銀行 活存", bankAccount);
        return new Book(rig, await rig.AccountAsync("1111"), bankAccount, await rig.AccountAsync("1141"), await rig.AccountAsync("2141"),
            await rig.AccountAsync("3111"), await rig.AccountAsync("4111"), await rig.AccountAsync("6112"), await rig.AccountAsync("3351"),
            await PartnerAsync(_admin, "甲客戶"), bank);
    }

    private static async Task<string> BodyOf(HttpResponseMessage res) => await res.Content.ReadAsStringAsync();

    // ---- 開啟（T-SW2：只開會計） ----

    /// <summary>
    /// 最終審查必修 2（I-56）：401 對照經稅別落到稅別主檔的課稅類別（跨應用程式的選項欄位），開啟時換成選項 Id、匯出時換回代號，
    /// 匯出再匯入不變；同一報表本包的選項（方向）照舊。
    /// </summary>
    [Fact]
    public async Task Form401_ForeignOptionConditions_RoundTripThroughExport()
    {
        await AccountingRig.OpenAsync(_admin);
        var exported = await JsonOf(await _admin.GetAsync($"{Apps}/accounting/export"));
        var lines = exported.GetProperty("reports").EnumerateArray().Single(r => r.GetProperty("code").GetString() == "acc401")
            .GetProperty("definition").GetProperty("layout").GetProperty("lines").EnumerateArray().ToList();
        string[] Values(string id) => [.. lines.Single(l => l.GetProperty("id").GetString() == id).GetProperty("filters").EnumerateArray()
            .Select(f => f.GetProperty("value").ToString())];
        Values("outTaxable").Should().Equal("opt_sales", "opt_taxable");
        Values("outZero").Should().Equal("opt_sales", "opt_zero_rated");
        Values("outExempt").Should().Equal("opt_sales", "opt_exempt");
    }

    [Fact]
    public async Task Open_AccountingOnly_SeedsChartOfAccounts_AndPeriodLockGroup()
    {
        var rig = await AccountingRig.OpenAsync(_admin, assignMembers: false);

        (await rig.ListAsync("account")).Should().HaveCount(41, "出廠科目表（K-12、ac2r 加 1181）");
        (await rig.ListAsync("posting")).Should().HaveCount(24, "出廠過帳設定（§5.2，#509 依科目代號指到出廠科目）");
        var groups = (await JsonOf(await _admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("code").GetString() == "acc-period");
        groups.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("會計期間");
        groups.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("module").GetString()).Should().BeEquivalentTo(["acc-voucher", "acc-journal", "acc-sinv", "acc-sallow", "acc-receipt", "acc-pinv", "acc-pallow", "acc-payment"],
            "s3c4 起發票、折讓也受期間鎖定；s3c5 起收款單也是；s3c6 起進項發票、進貨折讓、付款單也是");
    }

    // ---- 手動傳票與傳票（T-GL1～T-GL5） ----

    [Fact]
    public async Task T_GL1_PostingAJournal_CreatesOneVoucher_TwoLines_OriginIsTheJournal()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var noBank = await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 1000, 0), new(b.Cash, 0, 1000));
        noBank.StatusCode.Should().Be(HttpStatusCode.BadRequest, "現金是銀行或現金科目，沒選銀行帳戶連草稿都不能存");
        var draft = await rig.JournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 1000, 0), new(b.Capital, 0, 1000));
        (await rig.ListAsync("voucher")).Should().BeEmpty("草稿不入帳");
        Str(draft, (await rig.F("journal"))["手動傳票號碼"]).Should().StartWith("MJ-202612-");

        var voucher = await rig.PostedVoucherAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 1000, 0), new(b.Bank, 0, 1000, Bank: b.BankAccount));
        var v = await rig.F("voucher");
        Str(voucher, v["入帳日期"]).Should().Be("2026-12-01");
        Str(voucher, v["傳票類別"]).Should().Be(await rig.Opt("voucher", "傳票類別", "轉帳"));
        Num(voucher, v["借方合計"]).Should().Be(1000);
        Num(voucher, v["貸方合計"]).Should().Be(1000);
        Str(voucher, v["來源單號"]).Should().StartWith("MJ-");
        var lines = rig.VoucherLines(voucher);
        lines.Should().HaveCount(2);
        var l = await rig.F("voucher-line");
        lines.Select(x => Num(x, l["借減貸"])).Should().Equal(1000m, -1000m);
        lines.Select(x => Num(x, l["原幣金額（借正貸負）"])).Should().Equal(new decimal?[] { 1000m, -1000m }, "本位幣分錄的原幣金額等於借減貸");
        var origin = voucher.GetProperty("origin");
        origin.GetProperty("moduleKey").GetString().Should().Be(rig.Key("journal"));
    }

    [Fact]
    public async Task T_GL2_Unbalanced_PostIsRejected_JournalStaysDraft_NoVoucher()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var journal = await rig.JournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 1000, 0), new(b.Capital, 0, 900));

        var posted = await rig.TransitionAsync(As(Clerk), journal, "journal", "已過帳");
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BodyOf(posted)).Should().Contain("借方合計要等於貸方合計");
        Str(await rig.GetAsync(Id(journal)), (await rig.F("journal"))["狀態"]).Should().Be(await rig.Opt("journal", "狀態", "草稿"));
        (await rig.ListAsync("voucher")).Should().BeEmpty();
    }

    [Fact]
    public async Task T_GL3_LineWithBothSides_OrZero_IsRejected_EmptyJournalCannotPost()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var both = await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 100, 100), new(b.Capital, 0, 0));
        both.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BodyOf(both)).Should().Contain("只能填借方或貸方其中一個");
        var negative = await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, -100, 0), new(b.Capital, 0, -100));
        negative.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var empty = await rig.JournalAsync(As(Clerk), "2026-12-01", "轉帳");
        var posted = await rig.TransitionAsync(As(Clerk), empty, "journal", "已過帳");
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest, "空明細借方合計是 0");
        (await rig.ListAsync("voucher")).Should().BeEmpty();
    }

    [Fact]
    public async Task T_GL4_VoucherCannotBeEditedDeletedOrReversedByUsers()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var voucher = await rig.PostedVoucherAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 500, 0), new(b.Capital, 0, 500));
        var v = await rig.F("voucher");
        var rowVersion = voucher.GetProperty("rowVersion").GetString();

        var put = await As(Manager).PutAsJsonAsync($"{Base}/records/{Id(voucher)}", new { values = new Dictionary<string, object> { [v["摘要"]] = "改" }, rowVersion });
        put.StatusCode.Should().Be(HttpStatusCode.Forbidden, "沒有任何群組有傳票的修改權");
        var adminPut = await _admin.PutAsJsonAsync($"{Base}/records/{Id(voucher)}", new { values = new Dictionary<string, object> { [v["摘要"]] = "改" }, rowVersion });
        adminPut.StatusCode.Should().Be(HttpStatusCode.Conflict, "系統管理員繞過權限仍被分錄帳守衛擋下：" + await BodyOf(adminPut));

        (await As(Manager).DeleteAsync($"{Base}/records/{Id(voucher)}?rowVersion={Uri.EscapeDataString(rowVersion!)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _admin.DeleteAsync($"{Base}/records/{Id(voucher)}?rowVersion={Uri.EscapeDataString(rowVersion!)}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await As(Manager).PostAsJsonAsync($"{Base}/records/{Id(voucher)}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "沖銷要新增權，沒有任何群組有；更正一律取消來源單據");
        var create = await As(Manager).PostAsJsonAsync($"{Base}/modules/{rig.Key("voucher")}/records",
            new { values = new Dictionary<string, object> { [v["入帳日期"]] = "2026-12-01" } });
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden, "使用者不能直接新增傳票");
    }

    [Fact]
    public async Task T_GL5_CancellingAPostedJournal_MirrorsTheVoucher_ManagerOnly()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var voucher = await rig.PostedVoucherAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Rent, 800, 0), new(b.Bank, 0, 800, Bank: b.BankAccount));
        var journalId = voucher.GetProperty("origin").GetProperty("recordId").GetInt64();
        var journal = await rig.GetAsync(journalId);

        var byClerk = await rig.TransitionAsync(As(Clerk), journal, "journal", "已取消");
        byClerk.StatusCode.Should().Be(HttpStatusCode.BadRequest, "取消已過帳限會計主管（流程轉移群組）：" + await BodyOf(byClerk));
        (await rig.ListAsync("voucher")).Should().ContainSingle();
        var cancelled = await rig.TransitionAsync(As(Manager), journal, "journal", "已取消");
        cancelled.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(cancelled));

        var vouchers = await rig.ListAsync("voucher");
        vouchers.Should().HaveCount(2);
        var mirror = await rig.GetAsync(Id(vouchers[1]));
        var v = await rig.F("voucher");
        mirror.GetProperty("values").GetProperty(v["沖銷的傳票"]).GetInt64().Should().Be(Id(voucher));
        var l = await rig.F("voucher-line");
        var lines = rig.VoucherLines(mirror);
        lines.Select(x => (Num(x, l["借方"]), Num(x, l["貸方"]))).Should().Equal((0m, 800m), (800m, 0m));
        lines.Select(x => Num(x, l["原幣金額（借正貸負）"])).Should().Equal(-800m, 800m);

        var tb = await rig.RunAsync("試算表");
        tb.GetProperty("total").GetProperty("closing").ValueKind.Should().BeOneOf(JsonValueKind.Number, JsonValueKind.Null);
        foreach (var g in tb.GetProperty("groups").EnumerateArray().Where(g => g.GetProperty("groupKeys").GetArrayLength() == 2))
            (g.GetProperty("values").GetProperty("closing").ValueKind == JsonValueKind.Null ? 0 : g.GetProperty("values").GetProperty("closing").GetDecimal())
                .Should().Be(0, "沖銷後每個科目回到原狀");
    }

    [Fact]
    public async Task T_GL5_LockedPeriod_CancellingTheJournalIsBlocked_PlatformReversalDatesTheMirrorToday()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var voucher = await rig.PostedVoucherAsync(As(Clerk), "2026-10-15", "轉帳", new(b.Rent, 300, 0), new(b.Capital, 0, 300));
        var journal = await rig.GetAsync(voucher.GetProperty("origin").GetProperty("recordId").GetInt64());
        await LockAsync("2026-10-31");

        var cancelled = await rig.TransitionAsync(As(Manager), journal, "journal", "已取消");
        cancelled.StatusCode.Should().Be(HttpStatusCode.Conflict, "手動傳票本身在會計期間鎖定組（§6.7），已結月份不能取消單據");
        (await JsonOf(cancelled)).GetProperty("code").GetString().Should().Be("periodLocked");

        // U-07：沖銷落在鎖定期間的傳票，鏡像日期改填今天（平台沖銷；使用者沒有傳票新增權，只有系統管理員能直接沖銷）
        var reversed = await _admin.PostAsJsonAsync($"{Base}/records/{Id(voucher)}/reverse", new { });
        reversed.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(reversed));
        var mirror = (await rig.ListAsync("voucher"))[1];
        Str(mirror, (await rig.F("voucher"))["入帳日期"]).Should().Be("2026-12-05");
    }

    [Fact]
    public async Task T_GL7_AccountGuards_PostableActivePartnerBank()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var summary = await rig.NewAccountAsync("1100", "流動資產（彙總）", "資產", postable: false);
        var retired = await rig.NewAccountAsync("6199", "舊雜費", "營業費用", active: false);

        (await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(summary, 10, 0), new(b.Capital, 0, 10))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "彙總科目不能入帳");
        (await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(retired, 10, 0), new(b.Capital, 0, 10))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "停用科目不能選");
        var noPartner = await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Ar, 10, 0), new(b.Capital, 0, 10));
        noPartner.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BodyOf(noPartner)).Should().Contain("這個科目要填往來對象");
        var noBank = await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Bank, 10, 0), new(b.Capital, 0, 10));
        noBank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BodyOf(noBank)).Should().Contain("要選銀行帳戶");
        (await rig.PostJournalAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Ar, 10, 0, Partner: b.Customer), new(b.Bank, 0, 10, Bank: b.BankAccount)))
            .StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task T_GL7_PickingABankAccount_FillsItsLedgerAccount()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var l = await rig.F("journal-line");
        var h = await rig.F("journal");
        var res = await As(Clerk).PostAsJsonAsync($"{Base}/modules/{rig.Key("journal")}/records", new
        {
            values = new Dictionary<string, object> { [h["入帳日期"]] = "2026-12-01", [h["摘要"]] = "帶科目" },
            details = new Dictionary<string, object[]>
            {
                [rig.Key("journal-line")] = [new { values = new Dictionary<string, object> { [l["銀行帳戶"]] = b.BankAccount, [l["借方"]] = 50 } },
                                             new { values = new Dictionary<string, object> { [l["科目"]] = b.Capital, [l["貸方"]] = 50 } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(res));
        var line = (await rig.GetAsync(Id(await JsonOf(res)))).GetProperty("details").GetProperty(rig.Key("journal-line")).EnumerateArray().OrderBy(Id).First();
        line.GetProperty("values").GetProperty(l["科目"]).GetInt64().Should().Be(b.Bank);
        line.GetProperty("values").GetProperty(l["幣別"]).GetInt64().Should().Be(await rig.CurrencyAsync());
    }

    private async Task LockAsync(string through)
    {
        var group = (await JsonOf(await _admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("code").GetString() == "acc-period");
        var res = await As(Manager).PutAsJsonAsync($"{Base}/period-locks/acc-period/through",
            new { through, reason = (string?)null, rowVersion = group.GetProperty("rowVersion").GetString() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(res));
    }

    [Fact]
    public async Task T_GL8_LockedMonth_BlocksJournalsDatedInIt_NextMonthWorks()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var october = await rig.JournalAsync(As(Clerk), "2026-10-20", "轉帳", new(b.Rent, 100, 0), new(b.Capital, 0, 100));
        (await rig.TransitionAsync(As(Clerk), october, "journal", "已取消")).StatusCode.Should().Be(HttpStatusCode.OK, "鎖定前先清掉未完成的草稿");
        await LockAsync("2026-10-31");

        var backdated = await rig.PostJournalAsync(As(Clerk), "2026-10-20", "轉帳", new(b.Rent, 100, 0), new(b.Capital, 0, 100));
        backdated.StatusCode.Should().Be(HttpStatusCode.BadRequest, "入帳日期落在鎖定期間：" + await BodyOf(backdated));
        (await JsonOf(backdated)).GetProperty("code").GetString().Should().Be("periodLocked");

        var draft = await rig.JournalAsync(As(Clerk), "2026-11-03", "轉帳", new(b.Rent, 100, 0), new(b.Capital, 0, 100));
        var posted = await rig.TransitionAsync(As(Clerk), draft, "journal", "已過帳");
        posted.StatusCode.Should().Be(HttpStatusCode.OK, "11 月照常：" + await BodyOf(posted));
    }

    [Fact]
    public async Task T_GL8_LockingAMonthWithADraftJournal_IsBlockedUntilItIsDone()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        await rig.JournalAsync(As(Clerk), "2026-10-20", "轉帳", new(b.Rent, 100, 0), new(b.Capital, 0, 100));
        var preview = await JsonOf(await _admin.GetAsync($"{Base}/period-locks/acc-period/preview?through=2026-10-31"));
        preview.GetProperty("blocked").GetBoolean().Should().BeTrue("手動傳票草稿是未完成單據");
    }

    // ---- 過帳設定（T-GL6 會計自有的部分） ----

    [Fact]
    public async Task T_GL6_PostingRoles_Unique_CodeFixed_NoDelete()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var f = await rig.F("posting");
        async Task<HttpResponseMessage> Post(string role) => await As(Manager).PostAsJsonAsync($"{Base}/modules/{rig.Key("posting")}/records", new
        {
            values = new Dictionary<string, object> { [f["角色代碼"]] = role, [f["名稱"]] = "銷項發票的應收帳款", [f["科目"]] = b.Ar }
        });
        var duplicate = await Post("ar");
        duplicate.StatusCode.Should().Be(HttpStatusCode.BadRequest, "出廠已有 ar（#509），過帳設定重複（平台檢查一律 400）");
        (await BodyOf(duplicate)).Should().Contain("這個過帳角色已經設定過了");
        var added = await Post("test-extra");
        added.StatusCode.Should().Be(HttpStatusCode.Created, "會計主管可以自己加角色：" + await BodyOf(added));

        var record = (await rig.ListAsync("posting")).Single(r => Str(r, f["角色代碼"]) == "ar");
        var rowVersion = record.GetProperty("rowVersion").GetString();
        var rename = await As(Manager).PutAsJsonAsync($"{Base}/records/{Id(record)}", new { values = new Dictionary<string, object> { [f["角色代碼"]] = "ar2" }, rowVersion });
        rename.StatusCode.Should().Be(HttpStatusCode.OK, "唯讀規則成立的欄位送了也不寫入");
        Str(await rig.GetAsync(Id(record)), f["角色代碼"]).Should().Be("ar", "角色代碼存檔後不能改");
        rowVersion = (await rig.GetAsync(Id(record))).GetProperty("rowVersion").GetString();
        var remap = await As(Manager).PutAsJsonAsync($"{Base}/records/{Id(record)}", new { values = new Dictionary<string, object> { [f["科目"]] = await rig.AccountAsync("1131") }, rowVersion });
        remap.StatusCode.Should().Be(HttpStatusCode.OK, "會計主管改對應科目：" + await BodyOf(remap));
        (await As(Manager).DeleteAsync($"{Base}/records/{Id(record)}?rowVersion={Uri.EscapeDataString(rowVersion!)}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "過帳角色不能刪（事件依賴檢查前的替代做法）");
        (await As(Clerk).PostAsJsonAsync($"{Base}/modules/{rig.Key("posting")}/records", new { values = new Dictionary<string, object> { [f["角色代碼"]] = "x" } }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "會計人員只能讀過帳設定");
    }

    /// <summary>
    /// #509（I-13 已解）：出廠過帳設定依科目代號指到出廠科目，裝完不必先設定；
    /// T-GL6 的手動傳票半段：用過帳設定 ar、sales-revenue 對應的科目記一張手動傳票，直接過帳成功。發票半段在 s3c4。
    /// </summary>
    [Fact]
    public async Task T_GL6_FactoryPostingRoles_PointToFactoryAccounts_AndPostRightAway()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var f = await rig.F("posting");
        var roles = (await rig.ListAsync("posting")).ToDictionary(r => Str(r, f["角色代碼"])!, r => Num(r, f["科目"]) is { } n ? (long)n : -1);
        roles.Keys.Should().Contain(["ar", "sales-revenue", "output-tax", "ap", "input-tax", "bank-fee", "fx-gain", "opening-balance", "employee-payable"]);
        roles["ar"].Should().Be(b.Ar, "ar → 1141 應收帳款");
        roles["sales-revenue"].Should().Be(b.Sales, "sales-revenue → 4111 銷貨收入");
        roles["ap"].Should().Be(b.Ap, "ap → 2141 應付帳款");
        roles["opening-balance"].Should().Be(await rig.AccountAsync("3999"));
        roles.Values.Should().NotContain(-1, "每個出廠角色都有科目");

        var voucher = await rig.PostedVoucherAsync(As(Clerk), "2026-12-05", "轉帳",
            new Line(roles["ar"], 1050, 0, Partner: b.Customer), new Line(roles["sales-revenue"], 0, 1050));
        rig.VoucherLines(voucher).Should().HaveCount(2);
    }

    // ---- 銀行（T-BK1～T-BK5） ----

    [Fact]
    public async Task T_BK1_OnlyLinesWithABankAccount_BecomeBankTransactions()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-02", "收入", new(b.Bank, 2000, 0, Bank: b.BankAccount, Text: "客戶匯款"), new(b.Ar, 0, 2000, Partner: b.Customer));

        var entries = await rig.ListAsync("bank-entry");
        entries.Should().ContainSingle("沒有銀行帳戶的分錄不建");
        var e = await rig.F("bank-entry");
        var entry = entries[0];
        Num(entry, e["金額（存入為正）"]).Should().Be(2000);
        Num(entry, e["本位幣金額"]).Should().Be(2000);
        Str(entry, e["入帳日期"]).Should().Be("2026-12-02");
        Str(entry, e["摘要"]).Should().Be("客戶匯款");
        Str(entry, e["傳票號碼"]).Should().StartWith("JV-");
        entry.GetProperty("values").GetProperty(e["銀行帳戶"]).GetInt64().Should().Be(b.BankAccount);
    }

    private async Task<HttpResponseMessage> ReconcileAsync(HttpClient c, JsonElement entry, bool reconciled, string? date)
    {
        var e = await _rig!.F("bank-entry");
        var current = await _rig.GetAsync(Id(entry));
        var values = new Dictionary<string, object?> { [e["已對帳"]] = reconciled, [e["對帳日"]] = date };
        return await c.PutAsJsonAsync($"{Base}/records/{Id(entry)}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private AccountingRig? _rig;

    [Fact]
    public async Task T_BK2_ReversingABankVoucher_AddsANegativeEntry_BothReconciled_LeaveReconciledBalance()
    {
        var b = await OpenAsync();
        var rig = _rig = b.Rig;
        var voucher = await rig.PostedVoucherAsync(As(Clerk), "2026-12-02", "支出", new(b.Rent, 600, 0), new(b.Bank, 0, 600, Bank: b.BankAccount));
        var journal = await rig.GetAsync(voucher.GetProperty("origin").GetProperty("recordId").GetInt64());
        (await rig.TransitionAsync(As(Manager), journal, "journal", "已取消")).StatusCode.Should().Be(HttpStatusCode.OK);

        var entries = await rig.ListAsync("bank-entry");
        var e = await rig.F("bank-entry");
        entries.Select(x => Num(x, e["金額（存入為正）"])).Should().Equal(-600m, 600m);
        foreach (var entry in entries)
            (await ReconcileAsync(As(Cashier), entry, true, "2026-12-05")).StatusCode.Should().Be(HttpStatusCode.OK);

        var report = await rig.RunAsync("銀行對帳餘額");
        var row = report.GetProperty("groups").EnumerateArray().Single();
        row.GetProperty("values").GetProperty("book").GetDecimal().Should().Be(0);
        row.GetProperty("values").GetProperty("reconciled").GetDecimal().Should().Be(0, "原收支與沖銷收支一起勾，已對帳餘額不受影響");
    }

    [Fact]
    public async Task T_BK3_ReconcileRules_DateRequired_NotBeforeEntry_OtherFieldsReadOnly()
    {
        var b = await OpenAsync();
        var rig = _rig = b.Rig;
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-02", "收入", new(b.Bank, 900, 0, Bank: b.BankAccount), new(b.Capital, 0, 900));
        var entry = (await rig.ListAsync("bank-entry")).Single();

        var noDate = await ReconcileAsync(As(Cashier), entry, true, null);
        noDate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BodyOf(noDate)).Should().Contain("對帳日必填");
        (await ReconcileAsync(As(Cashier), entry, true, "2026-12-01")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "對帳日早於入帳日");
        (await ReconcileAsync(As(Clerk), entry, true, "2026-12-03")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "會計人員只能讀銀行收支");
        var ok = await ReconcileAsync(As(Cashier), entry, true, "2026-12-03");
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(ok));

        var e = await rig.F("bank-entry");
        var current = await rig.GetAsync(Id(entry));
        var amount = await As(Cashier).PutAsJsonAsync($"{Base}/records/{Id(entry)}",
            new { values = new Dictionary<string, object> { [e["金額（存入為正）"]] = 1 }, rowVersion = current.GetProperty("rowVersion").GetString() });
        amount.StatusCode.Should().Be(HttpStatusCode.OK, "欄位權限唯讀的欄位送了也不寫入");
        Num(await rig.GetAsync(Id(entry)), e["金額（存入為正）"]).Should().Be(900);
        (await As(Cashier).DeleteAsync($"{Base}/records/{Id(entry)}?rowVersion={Uri.EscapeDataString(current.GetProperty("rowVersion").GetString()!)}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "沒有任何群組能刪銀行收支");
        (await As(Cashier).PostAsJsonAsync($"{Base}/modules/{rig.Key("bank-entry")}/records", new { values = new Dictionary<string, object> { [e["摘要"]] = "x" } }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "沒有任何群組能新增銀行收支");
    }

    [Fact]
    public async Task T_BK4_BankBalanceReport_BookEqualsReconciledPlusOpenInMinusOpenOut()
    {
        var b = await OpenAsync();
        var rig = _rig = b.Rig;
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-01", "收入", new(b.Bank, 5000, 0, Bank: b.BankAccount), new(b.Capital, 0, 5000));
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-02", "支出", new(b.Rent, 1200, 0), new(b.Bank, 0, 1200, Bank: b.BankAccount));
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-03", "收入", new(b.Bank, 700, 0, Bank: b.BankAccount), new(b.Capital, 0, 700));
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-04", "支出", new(b.Rent, 300, 0), new(b.Bank, 0, 300, Bank: b.BankAccount));
        var entries = await rig.ListAsync("bank-entry");
        (await ReconcileAsync(As(Cashier), entries[0], true, "2026-12-02")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReconcileAsync(As(Cashier), entries[1], true, "2026-12-03")).StatusCode.Should().Be(HttpStatusCode.OK);

        var values = (await rig.RunAsync("銀行對帳餘額")).GetProperty("groups").EnumerateArray().Single().GetProperty("values");
        var (book, reconciled, openIn, openOut) = (values.GetProperty("book").GetDecimal(), values.GetProperty("reconciled").GetDecimal(),
            values.GetProperty("openIn").GetDecimal(), values.GetProperty("openOut").GetDecimal());
        (book, reconciled, openIn, openOut).Should().Be((4200m, 3800m, 700m, 300m));
        book.Should().Be(reconciled + openIn - openOut);
    }

    [Fact]
    public async Task T_BK5_BankAccountGuards_OneLedgerAccountEach_MustBeBankType()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        var taken = await rig.PostBankAsync("另一個帳戶", b.Bank);
        taken.StatusCode.Should().Be(HttpStatusCode.BadRequest, "科目已被另一個銀行帳戶使用（平台檢查一律 400）");
        (await BodyOf(taken)).Should().Contain("已經對應到另一個銀行帳戶");
        (await rig.PostBankAsync("租金帳戶", b.Rent)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "科目不是銀行或現金科目");
        (await rig.PostBankAsync("零用金", await rig.AccountAsync("1112"), "現金")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    // ---- 報表（T-RP1～T-RP4） ----

    private async Task<Book> BooksWithActivityAsync()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        await rig.PostedVoucherAsync(As(Clerk), "2026-11-01", "期初", new(b.Bank, 100000, 0, Bank: b.BankAccount), new(b.Capital, 0, 100000));
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-01", "轉帳", new(b.Ar, 30000, 0, Partner: b.Customer), new(b.Sales, 0, 30000));
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-02", "支出", new(b.Rent, 12000, 0), new(b.Bank, 0, 12000, Bank: b.BankAccount));
        await rig.PostedVoucherAsync(As(Clerk), "2026-12-03", "收入", new(b.Bank, 20000, 0, Bank: b.BankAccount), new(b.Ar, 0, 20000, Partner: b.Customer));
        // 結帳傳票：損益表要排除
        await rig.PostedVoucherAsync(As(Manager), "2026-12-04", "結帳", new(b.Sales, 30000, 0), new(b.Rent, 0, 12000), new(b.Closing, 0, 18000));
        return b;
    }

    private static decimal? Val(JsonElement values, string id) =>
        values.GetProperty(id).ValueKind == JsonValueKind.Number ? values.GetProperty(id).GetDecimal() : null;

    [Fact]
    public async Task T_RP1_TrialBalance_DebitsEqualCredits_ClosingTotalIsZero()
    {
        var b = await BooksWithActivityAsync();
        var tb = await b.Rig.RunAsync("試算表");
        var total = tb.GetProperty("total");
        Val(total, "debit").Should().Be(Val(total, "credit"));
        Val(total, "debit").Should().Be(30000 + 12000 + 20000 + 30000);
        (Val(total, "closing") ?? 0).Should().Be(0);
        (Val(total, "opening") ?? 0).Should().Be(0, "期初傳票自身借貸平衡");
        var bank = tb.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("groupKeys").GetArrayLength() == 2
            && g.GetProperty("groupLabels")[1].GetString() == "銀行存款").GetProperty("values");
        (Val(bank, "opening"), Val(bank, "debit"), Val(bank, "credit"), Val(bank, "closing")).Should().Be((100000m, 20000m, 12000m, 108000m));
    }

    [Fact]
    public async Task T_RP2_IncomeStatement_ExcludesClosingVouchers_RevenuePositive()
    {
        var b = await BooksWithActivityAsync();
        var lines = (await b.Rig.RunAsync("損益表")).GetProperty("statement").GetProperty("lines").EnumerateArray()
            .ToDictionary(l => l.GetProperty("id").GetString()!, l => l.GetProperty("values"));
        lines["rev"][0].GetDecimal().Should().Be(30000, "營業收入以正數顯示");
        lines["opex"][0].GetDecimal().Should().Be(12000);
        lines["net"][0].GetDecimal().Should().Be(18000, "結帳傳票不影響損益表");
    }

    [Fact]
    public async Task T_RP3_BalanceSheet_AssetsEqualLiabilitiesPlusEquity()
    {
        var b = await BooksWithActivityAsync();
        var lines = (await b.Rig.RunAsync("資產負債表")).GetProperty("statement").GetProperty("lines").EnumerateArray()
            .ToDictionary(l => l.GetProperty("id").GetString()!, l => l.GetProperty("values"));
        lines["assets"][0].GetDecimal().Should().Be(108000 + 10000);
        lines["totalLe"][0].GetDecimal().Should().Be(118000);
        lines["diff"][0].GetDecimal().Should().Be(0);
    }

    [Fact]
    public async Task T_RP4_DrillFromTrialBalance_ToLines_ToVoucher_ToSourceJournal()
    {
        var b = await BooksWithActivityAsync();
        var rig = b.Rig;
        var tb = await rig.RunAsync("試算表");
        var ar = tb.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("groupKeys").GetArrayLength() == 2
            && g.GetProperty("groupLabels")[1].GetString() == "應收帳款");
        var keys = ar.GetProperty("groupKeys").EnumerateArray().Select(k => k.GetString()).ToArray();
        var drill = await _admin.PostAsJsonAsync($"{Base}/reports/{await rig.ReportIdAsync("試算表")}/drill",
            new { groupKeys = keys, range = new { kind = "thisMonth", n = (int?)null }, measureId = "debit" });
        drill.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(drill));
        var rows = (await JsonOf(drill)).GetProperty("detailRows").EnumerateArray().ToList();
        rows.Should().HaveCount(2, "12 月應收帳款的借方與貸方各一列分錄");
        var voucherNo = rows[0][1].GetString();   // 下鑽欄位：入帳日期、傳票號碼、科目、摘要、借方、貸方、往來對象
        var v = await rig.F("voucher");
        var voucher = (await rig.ListAsync("voucher")).Single(x => Str(x, v["傳票號碼"]) == voucherNo);
        (await rig.GetAsync(Id(voucher))).GetProperty("origin").GetProperty("moduleKey").GetString().Should().Be(rig.Key("journal"), "傳票經記錄來源回到原單據");
    }

    // ---- 權限（§12） ----

    [Fact]
    public async Task Permissions_ViewerReadsOnly_CashierCannotWriteJournals_NoGroupIsDenied()
    {
        var b = await OpenAsync();
        var rig = b.Rig;
        (await rig.PostJournalAsync(As(Viewer), "2026-12-01", "轉帳", new(b.Rent, 1, 0), new(b.Capital, 0, 1))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await rig.PostJournalAsync(As(Cashier), "2026-12-01", "轉帳", new(b.Rent, 1, 0), new(b.Capital, 0, 1))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await As(Viewer).GetAsync($"{Base}/modules/{rig.Key("voucher")}/records/paged?currentPage=1&pagesSize=10")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await As("floor01").GetAsync($"{Base}/modules/{rig.Key("journal")}/records/paged?currentPage=1&pagesSize=10")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden, "不在任何會計群組的人沒有權限（fail closed）");
        var bank = await rig.F("bank");
        (await As(Clerk).PostAsJsonAsync($"{Base}/modules/{rig.Key("bank")}/records", new { values = new Dictionary<string, object> { [bank["帳戶名稱"]] = "x" } }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "銀行帳戶只有會計主管能改");
        (await rig.RunAsync("試算表", as_: As(Viewer))).GetProperty("state").GetString().Should().NotBeNull();
    }
}
