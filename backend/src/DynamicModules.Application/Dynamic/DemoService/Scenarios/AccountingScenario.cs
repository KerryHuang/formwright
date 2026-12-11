using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService.Scenarios;

/// <summary>
/// 會計積木包 1.0 的虛構帳務（s3c 會計設計 §15 的 s3c2 部分）：上上個月 1 日的期初開帳傳票（兩個銀行帳戶、零用金、存貨、資本），
/// 上上個月與上個月各有現銷、租金、薪資、兩個銀行帳戶之間的轉帳、月底調整存貨與成本的手動傳票，昨天一筆現銷；
/// 出納勾一筆上上個月的租金支出為已對帳；會計主管停用一個舊科目（挑選時看不到）；昨天留一張借貸不平衡的草稿（過帳被擋的示範）。
/// 會計期間由 <see cref="DemoPeriodLocks"/> 在最後鎖到上上個月底。金額、銀行名稱全是虛構。
/// </summary>
public sealed class AccountingScenario : IDemoScenario
{
    public string Key => "accounting";
    public int Seed => 20261210;

    /// <summary>會計人員、會計主管（兼出納）；對應見 <see cref="DemoStructure"/>。</summary>
    public const string Clerk = "buyer01", Manager = "ops01";

    /// <summary>主要銀行帳戶的名稱（測試以名稱認出它）。</summary>
    public const string MainBank = "示範商業銀行 活期存款";

    /// <summary>借貸不平衡草稿的摘要。</summary>
    public const string UnbalancedSummary = "文具採購（借貸不平衡，過帳被擋）";

    /// <summary>已對帳那筆銀行收支的摘要。</summary>
    public const string ReconciledSummary = "上上月店面租金";

    private const string Admin = "admin";

    private sealed record Row(DemoRecord Account, decimal Debit, decimal Credit, DemoRecord? Bank = null);

    public void Plan(DemoPlan plan)
    {
        var today = plan.Today;
        var m2 = new DateOnly(today.Year, today.Month, 1).AddMonths(-2);
        var m1 = m2.AddMonths(1);

        // ---- 接手出廠科目 ----
        var adoptAt = plan.At(m2.AddDays(-3));
        DemoRecord Account(string code) =>
            plan.Adopt("acc-account", adoptAt, Admin, $"科目 {code} 接手", (ctx, ct) => FindAsync(ctx.Accounting!, "account", "code", code, ct));
        var cashBank = Account("1113");
        var petty = Account("1112");
        var inventory = Account("1211");
        var capital = Account("3111");
        var sales = Account("4111");
        var cogs = Account("5111");
        var salaries = Account("6111");
        var rent = Account("6112");
        var stationery = Account("6113");
        var twd = plan.Adopt("acc-currency", adoptAt, Admin, "本位幣接手", (ctx, ct) => FindAsync(ctx.Masters!, "currency/currency", "code", "TWD", ct));

        // ---- 會計主管：第二個銀行科目、停用的舊科目、三個銀行帳戶 ----
        var setupAt = plan.At(m2.AddDays(-2));
        var reserveAccount = plan.Create("acc-account", setupAt, Manager, "科目 1114 建立", ctx => new CreateRecordRequest(ctx.Accounting!.Ids.ModuleKeys["account"],
            ctx.Accounting.Values("account", ("code", "1114"), ("name", "銀行存款－備用戶"), ("category", ctx.Accounting.Opt("account", "asset")),
                ("postable", true), ("isBank", true), ("active", true))));
        setupAt = plan.At(m2.AddDays(-2), setupAt);
        plan.Create("acc-account", setupAt, Manager, "科目 6189 建立（停用）", ctx => new CreateRecordRequest(ctx.Accounting!.Ids.ModuleKeys["account"],
            ctx.Accounting.Values("account", ("code", "6189"), ("name", "雜項購置（舊，已停用）"), ("category", ctx.Accounting.Opt("account", "opex")),
                ("postable", true), ("active", false))));
        DemoRecord Bank(string name, string kind, DemoRecord account, string bankName)
        {
            setupAt = plan.At(m2.AddDays(-1), setupAt);
            return plan.Create("acc-bank", setupAt, Manager, $"銀行帳戶 {name} 建立", ctx => new CreateRecordRequest(ctx.Accounting!.Ids.ModuleKeys["bank"],
                ctx.Accounting.Values("bank", ("name", name), ("kind", ctx.Accounting.Opt("bank", kind)), ("bankName", bankName),
                    ("currency", twd.Id), ("account", account.Id), ("active", true))));
        }
        var main = Bank(MainBank, "bank", cashBank, "示範商業銀行");
        var reserve = Bank("示範合作銀行 備用戶", "bank", reserveAccount, "示範合作銀行");
        var pettyBox = Bank("公司零用金", "cash", petty, "");

        // ---- 期初開帳 ----
        Journal(plan, m2, "opening", "期初開帳", true,
            new Row(cashBank, 800_000, 0, main), new Row(reserveAccount, 200_000, 0, reserve), new Row(petty, 10_000, 0, pettyBox),
            new Row(inventory, 300_000, 0), new Row(capital, 0, 1_310_000));

        // ---- 上上個月、上個月：現銷、租金、薪資、轉帳、月底調整 ----
        foreach (var (month, sale, label) in new[] { (m2, 120_000m, "上上月"), (m1, 135_000m, "上月") })
        {
            Journal(plan, month.AddDays(4), "receipt", $"{label}門市現銷", true, new Row(cashBank, sale, 0, main), new Row(sales, 0, sale));
            Journal(plan, month.AddDays(9), "payment", $"{label}店面租金", true, new Row(rent, 30_000, 0), new Row(cashBank, 0, 30_000, main));
            Journal(plan, month.AddDays(14), "payment", $"{label}薪資", true, new Row(salaries, 60_000, 0), new Row(cashBank, 0, 60_000, main));
            Journal(plan, month.AddDays(19), "transfer", $"{label}撥款至備用戶", true, new Row(reserveAccount, 50_000, 0, reserve), new Row(cashBank, 0, 50_000, main));
            Journal(plan, month.AddMonths(1).AddDays(-1), "adjust", $"{label}期末調整存貨與成本", true, new Row(cogs, 45_000, 0), new Row(inventory, 0, 45_000));
        }

        // ---- 本月：現銷一筆；借貸不平衡的草稿（過帳會被擋） ----
        // 今天的步驟不執行（DemoPlan 只排今天以前），本月的單據放昨天（今天是 1 日時會落在上個月，帳仍平衡）
        var recent = today.AddDays(-1);
        Journal(plan, recent, "receipt", "本月門市現銷", true, new Row(cashBank, 80_000, 0, main), new Row(sales, 0, 80_000));
        Journal(plan, recent, "payment", UnbalancedSummary, false, new Row(stationery, 1_200, 0), new Row(petty, 0, 1_000, pettyBox));

        // ---- 出納勾對上上個月的租金支出 ----
        var reconcileAt = plan.At(m2.AddDays(11));
        var entry = plan.Adopt("acc-bank-entry", reconcileAt, Manager, "銀行收支 上上月租金 接手",
            (ctx, ct) => FindAsync(ctx.Accounting!, "bank-entry", "summary", ReconciledSummary, ct));
        plan.Update(entry, plan.At(m2.AddDays(11), reconcileAt), Manager, "銀行收支 上上月租金 勾對", (ctx, r) => new UpdateRecordRequest(r.Id,
            ctx.Accounting!.Values("bank-entry", ("reconciled", true), ("reconciledDate", Iso(m2.AddDays(11))), ("statementRef", "對帳單第 1 頁")), r.RowVersion));
    }

    /// <summary>會計人員建手動傳票（分錄摘要同表頭）；post 為 true 時同日稍晚過帳。</summary>
    private static void Journal(DemoPlan plan, DateOnly date, string kind, string summary, bool post, params Row[] rows)
    {
        var at = plan.At(date);
        var journal = plan.Create("acc-journal", at, Clerk, $"手動傳票 {summary} 建立", ctx =>
        {
            var a = ctx.Accounting!;
            var lines = rows.Select(r =>
            {
                var values = a.Values("journal-line", ("account", r.Account.Id), ("debit", r.Debit), ("credit", r.Credit));
                if (r.Bank is { } bank) values[a.Key("journal-line.bankAccount")] = System.Text.Json.JsonSerializer.SerializeToElement(bank.Id);
                return new DetailRowInput(null, values, null);
            }).ToList();
            return new CreateRecordRequest(a.Ids.ModuleKeys["journal"],
                a.Values("journal", ("journalDate", Iso(date)), ("kind", a.Opt("journal", kind)), ("summary", summary)),
                Details: new Dictionary<string, List<DetailRowInput>> { [a.Ids.ModuleKeys["journal-line"]] = lines });
        });
        if (!post) return;
        plan.Update(journal, plan.At(date, at), Clerk, $"手動傳票 {summary} 過帳",
            (ctx, r) => new UpdateRecordRequest(r.Id, ctx.Accounting!.Values("journal", ("status", ctx.Accounting.Opt("journal", "posted"))), r.RowVersion));
    }

    private static async Task<ServiceResult> FindAsync(DemoContext app, string module, string field, string value, CancellationToken ct)
    {
        var page = await app.Sender.Send(new GetPagedRecordsRequest(app.Ids.ModuleKeys[module], 1, PagedRequest.MaxPagesSize, null, [], [], null), ct);
        if (!page.IsSuccess) return page;
        var key = app.Key($"{module}.{field}");
        var found = ((PagedResponse<DynamicRecordResponse>)page.Data!).Items
            .FirstOrDefault(r => r.Values.TryGetValue(key, out var v) && v?.GetString() == value);
        return found is null ? ServiceResult.NotFound(MessageRef.Literal($"找不到 {module} {value}")) : ServiceResult.Success(found);
    }
}
