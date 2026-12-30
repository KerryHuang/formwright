using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.DemoService.DemoText;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 「已刪除的記錄」的示範（階段 5 設計 §8.7），走一般指令、權限檢查照常，示範內容見 <c>docs/demo.md</c>：
/// 可以還原的報價單（三列明細）；還原被擋的三種：聯絡人的客戶也刪了、統一編號已有別的客戶使用、出貨單的來源訂單已取消。
/// 除了那張取消的訂單，全部留在已刪除狀態，不影響其他示範的筆數。
/// </summary>
public static class DemoDeletedRecords
{
    private const string Admin = "admin", Manager = "manager01", Keeper = "keeper01", StockManager = "ops01";

    public const string Remark = "已刪除記錄示範";
    public const string Customer = "澄光實業", Contact = "周品妍", DuplicateCustomer = "晨曦機械（重複建檔）";
    public const string TaxIdCheck = "partner-taxid-unique";
    private const string ExistingCustomer = "晨曦機械";

    public static async Task<ServiceResult?> ApplyAsync(DemoContext demo, CancellationToken ct)
    {
        if (demo is not { Masters: { } masters, Sales: { } sales, Inventory: { } inventory }) return null;
        var run = new Runner(demo, ct);
        try
        {
            var customer = await run.FindAsync(masters, MasterScenario.PartnerSymbol, "name", ExistingCustomer);
            await CustomersAsync(run, masters, customer);
            await QuoteAsync(run, masters, sales, customer);
            await ShipmentAsync(run, masters, sales, inventory, customer);
            return null;
        }
        catch (StepFailed e)
        {
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["demo"] = [$"已刪除記錄示範：{e.Message}"] });
        }
    }

    /// <summary>聯絡人先刪、客戶後刪，所以要先還原客戶；重複建檔的客戶刪掉之後才加統一編號不重複的檢查，還原就撞到現有的客戶。</summary>
    private static async Task CustomersAsync(Runner run, DemoContext m, DynamicRecordResponse existing)
    {
        const string partner = MasterScenario.PartnerSymbol, person = MasterScenario.ContactSymbol;
        var gone = await run.SendAsync(Admin, "建立客戶", new CreateRecordRequest(m.Ids.ModuleKeys[partner], m.Values(partner,
            ("name", Customer), ("role", m.Opt(partner, "customer")), ("taxId", "95550001"), ("active", true))));
        var contact = await run.SendAsync(Admin, "建立聯絡人", new CreateRecordRequest(m.Ids.ModuleKeys[person], m.Values(person,
            ("name", Contact), ("partner", gone.Id), ("title", "採購專員"), ("email", "contact95@example.com"))));
        await run.DeleteAsync(Admin, contact.Id);
        await run.DeleteAsync(Admin, gone.Id);

        var duplicate = await run.SendAsync(Admin, "建立重複的客戶", new CreateRecordRequest(m.Ids.ModuleKeys[partner], m.Values(partner,
            ("name", DuplicateCustomer), ("role", m.Opt(partner, "customer")), ("taxId", existing.Values[m.Key($"{partner}.taxId")]), ("active", true))));
        await run.DeleteAsync(Admin, duplicate.Id);
        await run.SendRawAsync(Admin, "統一編號不重複的檢查", new CreateCheckRequest(new CheckInput(TaxIdCheck,
            Of("統一編號不重複", "Unique tax ID", "เลขประจำตัวผู้เสียภาษีไม่ซ้ำ", "Mã số thuế không trùng"), m.Ids.ModuleKeys[partner], true,
            new CheckDefinition
            {
                GroupBy = [m.Ids.FieldIds[$"{partner}.taxId"]], Function = "count", Assert = new CheckAssert("lte", new CheckLimit(1, null, null)),
                Message = Of("統一編號已有另一筆資料使用", "The tax ID is already used by another record", "เลขประจำตัวผู้เสียภาษีถูกใช้โดยระเบียนอื่นแล้ว", "Mã số thuế đã được bản ghi khác sử dụng")
            })));
    }

    private static async Task QuoteAsync(Runner run, DemoContext masters, DemoContext s, DynamicRecordResponse customer)
    {
        var rep = OwnerOf(masters, customer);
        var lines = new List<DetailRowInput>();
        foreach (var (no, qty) in new[] { ("FG-101", 20m), ("P-2004", 5m), ("P-2007", 30m) })
            lines.Add(new DetailRowInput(null, s.Values("quote-line", ("item", (await run.ItemAsync(masters, no)).Id), ("qty", qty)), null));
        var quote = await run.SendAsync(rep, "建立報價單", new CreateRecordRequest(s.Ids.ModuleKeys["quote"], s.Values("quote",
                ("customer", customer.Id), ("quoteDate", Iso(run.Today)), ("validUntil", Iso(run.Today.AddDays(30))), ("owner", rep), ("remark", Remark)),
            Details: new() { [s.Ids.ModuleKeys["quote-line"]] = lines }));
        await run.DeleteAsync(Manager, quote.Id);
    }

    /// <summary>訂單轉出貨單草稿 → 刪出貨單 → 取消訂單：還原出貨單時來源已取消。</summary>
    private static async Task ShipmentAsync(Runner run, DemoContext masters, DemoContext s, DemoContext stock, DynamicRecordResponse customer)
    {
        var rep = OwnerOf(masters, customer);
        var item = await run.ItemAsync(masters, MasterScenario.ShowcaseItemNo);
        var order = await run.SendAsync(rep, "建立訂單", new CreateRecordRequest(s.Ids.ModuleKeys["order"], s.Values("order",
                ("customer", customer.Id), ("orderDate", Iso(run.Today)), ("dueDate", Iso(run.Today.AddDays(14))), ("status", s.Opt("order", "draft")),
                ("owner", rep), ("remark", Remark)),
            Details: new() { [s.Ids.ModuleKeys["order-line"]] = [new DetailRowInput(null, s.Values("order-line", ("item", item.Id), ("qty", 2m)), null)] }));
        order = await run.SendAsync(rep, "確認訂單", new UpdateRecordRequest(order.Id, s.Values("order", ("status", s.Opt("order", "confirmed"))), order.RowVersion));

        var warehouse = (await run.RowsAsync(stock.Ids.ModuleKeys["warehouse"]))[0];
        var line = order.Details![s.Ids.ModuleKeys["order-line"]][0];
        var shipment = await run.SendAsync(Keeper, "轉出貨單", new ConvertRecordRequest(order.Id, "inv-order-to-shipment", null,
            stock.Values("shipment", ("warehouse", warehouse.Id), ("shipDate", Iso(run.Today)), ("remark", Remark)), [new ConvertLineInput(line.Id, 2m)]));
        await run.DeleteAsync(StockManager, shipment.Id);

        order = await run.GetAsync(Manager, order.Id);
        await run.SendAsync(Manager, "取消訂單", new UpdateRecordRequest(order.Id, s.Values("order",
            ("status", s.Opt("order", "cancelled")), ("cancelReason", "客戶暫停專案")), order.RowVersion));
    }

    private static string OwnerOf(DemoContext masters, DynamicRecordResponse customer) =>
        customer.Values[masters.Key($"{MasterScenario.PartnerSymbol}.owner")]!.Value.GetString()!;

    private sealed class StepFailed(string message) : Exception(message);

    private sealed class Runner(DemoContext demo, CancellationToken ct)
    {
        public DateOnly Today => demo.Today;

        public async Task<object?> SendRawAsync(string user, string step, MediatR.IRequest<ServiceResult> request)
        {
            using var _ = ActingScope.Begin(user, demo.Today.ToDateTime(new TimeOnly(9, 0)));
            var r = await demo.Sender.Send(request, ct);
            return r.IsSuccess ? r.Data
                : throw new StepFailed($"{step}：{r.Message ?? string.Join("；", r.Errors.SelectMany(e => e.Value.Select(v => $"{e.Key}: {v}")))}");
        }

        public async Task<DynamicRecordResponse> SendAsync(string user, string step, MediatR.IRequest<ServiceResult> request) =>
            (DynamicRecordResponse)(await SendRawAsync(user, step, request))!;

        public Task<DynamicRecordResponse> GetAsync(string user, long id) => SendAsync(user, "讀取記錄", new GetRecordRequest(id));

        public async Task DeleteAsync(string user, long id) =>
            await SendRawAsync(user, "刪除", new DeleteRecordRequest(id, (await GetAsync(user, id)).RowVersion));

        public async Task<IReadOnlyList<DynamicRecordResponse>> RowsAsync(string moduleKey) =>
            ((PagedResponse<DynamicRecordResponse>)(await SendRawAsync(Admin, "讀取清單", new GetPagedRecordsRequest(moduleKey, 1, 200, null, [], [], null)))!).Items;

        public Task<DynamicRecordResponse> ItemAsync(DemoContext masters, string no) => FindAsync(masters, MasterScenario.ItemSymbol, "no", no);

        public async Task<DynamicRecordResponse> FindAsync(DemoContext app, string module, string field, string text)
        {
            var key = app.Key($"{module}.{field}");
            return (await RowsAsync(app.Ids.ModuleKeys[module])).FirstOrDefault(r =>
                    r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.String } v && v.GetString() == text)
                ?? throw new StepFailed($"找不到「{text}」");
        }
    }
}
