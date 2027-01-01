using DynamicModules.Application.Dynamic.DemoService.Scenarios;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>Demo 資料用到的內建應用程式與情境（固定順序）。</summary>
public static class DemoCatalog
{
    public const string ProductionAppId = "production";
    public const string CrmAppId = "crm";
    public const string SalesAppId = "sales";
    public const string PurchaseAppId = "purchase";
    public const string InventoryAppId = "inventory";
    public const string MaintenanceAppId = "maintenance";
    public const string QualityAppId = "quality";
    public const string DesignCaseAppId = "design-case";
    public const string EventRegistrationAppId = "event-registration";
    public const string AccountingAppId = "accounting";

    /// <summary>共用主檔「送貨地址」（pb3 D-09）：隨銷售或庫存自動開啟。</summary>
    public const string AddressMasterId = "address";

    /// <summary>共用主檔「設備」（pb4 D-03）：隨設備保養自動開啟。</summary>
    public const string EquipmentMasterId = "equipment";

    /// <summary>Demo 開啟的內建應用程式（固定順序）。</summary>
    public static IReadOnlyList<string> AppIds { get; } = [CrmAppId, SalesAppId, ProductionAppId, PurchaseAppId, InventoryAppId, MaintenanceAppId, QualityAppId, DesignCaseAppId, EventRegistrationAppId, AccountingAppId];

    /// <summary>
    /// 情境的規劃順序（也是同一時刻步驟的執行順序）。共用主檔排第一：其他情境引用它建的往來對象與聯絡人；
    /// 設備保養排在報修之前：報修參照它建的設備記錄；品質異常排在生產之後：部分異常參照生產建的工令；生產排在客戶開發之後：工令另外參照客戶開發劇本由報價轉出的銷售訂單；採購緊接在庫存之前：庫存的到貨由採購單轉出；出貨排在採購、庫存、生產之後：訂單轉出貨用庫存備好的成品；調撥、雜項、領退料排在出貨之後：用剩下的庫存與進行中的工令。<paramref name="openApps"/> 是這次實際開啟的應用程式，主檔情境照它決定建哪些公司與角色。
    /// </summary>
    public static IReadOnlyList<IDemoScenario> ScenariosFor(IReadOnlyCollection<string> openApps) =>
        [new MasterScenario(openApps), new OrderScenario(), new EquipmentCareScenario(), new RepairScenario(), new CrmScenario(), new DesignCaseScenario(),
         new PurchaseScenario(), new InventoryScenario(), new QualityInspectionScenario(), new EventRegistrationScenario(), new MesProductionScenario(),
         new QualityScenario(), new ShipmentScenario(), new StockDocScenario(), new ReorderScenario(), new TaskBoardScenario(), new TaskHistoryScenario(), new TaxCurrencyScenario(openApps), new AccountingScenario(), new MrpScenario()];
}
