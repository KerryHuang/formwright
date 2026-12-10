using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Seed;

/// <summary>示範人員（使用者、群組、成員）；Demo 產生器與測試共用同一份清單。</summary>
public static class DemoPeople
{
    public static readonly (string Id, string Name)[] Users =
    [
        ("sales01", "業務一"), ("sales02", "業務二"), ("sales03", "業務三"),
        ("manager01", "業務主管"), ("floor01", "現場人員"),
        ("floor02", "現場人員二"), ("maint01", "保養人員"), ("qa01", "品保人員"),
        ("planner01", "生管人員"), ("buyer01", "採購人員"), ("keeper01", "倉管人員"), ("ops01", "庫存主管"),
        ("designer01", "設計人員")
    ];

    private static I18nText Name(string zh, string en, string th, string vi) =>
        new([KeyValuePair.Create("zh-TW", zh), KeyValuePair.Create("en-US", en), KeyValuePair.Create("th", th), KeyValuePair.Create("vi", vi)]);

    /// <summary>
    /// 示範群組。譯名見名稱多語設計 §11.1；和內建套件同義的群組沿用套件的譯名，th、vi 為機器翻譯，待母語者校對（功能清單 #30）。
    /// 「已存在的不覆寫」：既有資料庫不會自動補譯，刪資料庫重建或重新產生 Demo 才有。
    /// </summary>
    public static readonly (string Key, I18nText Name, string[] Members)[] Groups =
    [
        ("mis", Name("MIS", "MIS", "MIS", "MIS"), ["admin"]),
        ("sales", Name("業務", "Sales", "ฝ่ายขาย", "Kinh doanh"), ["sales01", "sales02", "sales03"]),
        ("sales-manager", Name("業務主管", "Sales manager", "ผู้จัดการฝ่ายขาย", "Trưởng phòng kinh doanh"), ["manager01"]),
        ("floor", Name("現場人員", "Shop floor", "พนักงานหน้างาน", "Nhân viên hiện trường"), ["floor01", "floor02"]),
        ("maint", Name("保養", "Maintenance", "ซ่อมบำรุง", "Bảo trì"), ["maint01"]),
        ("qa", Name("品保", "Quality assurance", "ประกันคุณภาพ", "Đảm bảo chất lượng"), ["qa01"]),
        ("planner", Name("生管組", "Production planning", "วางแผนการผลิต", "Kế hoạch sản xuất"), ["planner01"]),
        ("purchasing", Name("採購組", "Purchasing", "ฝ่ายจัดซื้อ", "Mua hàng"), ["buyer01"]),
        ("warehouse", Name("倉管組", "Warehouse", "คลังสินค้า", "Kho"), ["keeper01"]),
        ("ops-manager", Name("營運管理組", "Operations manager", "ผู้จัดการฝ่ายปฏิบัติการ", "Quản lý vận hành"), ["ops01"]),
        // 庫存查詢（對到庫存的 viewer）：只讀倉庫、品項與款式與出貨單（不看價），給生管與業務查資料、看出貨進度；成員沿用 pb3 前的設定
        ("inv-viewer", Name("庫存查詢組", "Inventory viewer", "ผู้ดูข้อมูลคลังสินค้า", "Người xem tồn kho"), ["planner01", "sales01", "sales02"]),
        // 產品設計人員（Demo 開客戶開發時對應其 designer 群組）
        ("design", Name("產品設計", "Product design", "ฝ่ายออกแบบผลิตภัณฑ์", "Thiết kế sản phẩm"), ["designer01"])
    ];

    /// <summary>
    /// 示範組織（簽核計畫 a1 Task 5、主控裁決 6），上級排在下級之前。只由 Demo 產生器建立，不放進 <see cref="EnsureAsync"/>：
    /// 測試基底會呼叫 EnsureAsync，簽核測試自己建組織。
    /// </summary>
    public static readonly (string Code, I18nText Name, string? Parent, string? Manager, string[] Members)[] Departments =
    [
        ("exec", Name("總經理室", "General Manager's Office", "สำนักงานผู้จัดการทั่วไป", "Văn phòng Tổng giám đốc"), null, "manager01", ["manager01"]),
        ("sales", Name("業務部", "Sales", "ฝ่ายขาย", "Phòng Kinh doanh"), "exec", "manager01", ["sales01", "sales02", "sales03"]),
        ("design", Name("產品設計部", "Product Design", "ฝ่ายออกแบบผลิตภัณฑ์", "Phòng Thiết kế sản phẩm"), "exec", "designer01", ["designer01"]),
        ("ops", Name("營運部", "Operations", "ฝ่ายปฏิบัติการ", "Phòng Vận hành"), "exec", "ops01", ["ops01", "keeper01"]),
        ("purchasing", Name("採購部", "Purchasing", "ฝ่ายจัดซื้อ", "Phòng Mua hàng"), "ops", null, ["buyer01"]),
        ("production", Name("生產部", "Production", "ฝ่ายผลิต", "Phòng Sản xuất"), "ops", "planner01", ["planner01", "floor01", "floor02", "maint01", "qa01"])
    ];

    /// <summary>補齊示範資料，已存在的不覆寫；會自行 SaveChanges。</summary>
    public static async Task EnsureAsync(DynamicDbContext db, CancellationToken ct = default)
    {
        var users = await db.Set<AppUser>().Select(u => u.UserId).ToListAsync(ct);
        foreach (var (id, name) in Users.Where(u => !users.Contains(u.Id)))
            db.Set<AppUser>().Add(new AppUser { UserId = id, DisplayName = name, IsDemoAccount = true });

        await db.SaveChangesAsync(ct);

        var groups = await db.Set<PermissionGroup>().ToListAsync(ct);
        foreach (var (key, name, _) in Groups.Where(g => groups.All(x => x.Key != g.Key)))
        {
            var group = new PermissionGroup { Key = key, NameI18n = new I18nText(name.Values) };
            db.Set<PermissionGroup>().Add(group);
            groups.Add(group);
        }
        await db.SaveChangesAsync(ct);

        var mappings = await db.Set<UserGroupMapping>().ToListAsync(ct);
        foreach (var (key, _, members) in Groups)
        {
            var groupId = groups.Single(g => g.Key == key).Id;
            foreach (var userId in members.Where(u => !mappings.Any(m => m.GroupId == groupId && m.UserId == u)))
                db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = groupId, UserId = userId });
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>沒驗證 Email 的示範帳號（示範路徑：管理員改它的 Email、在寄送紀錄看信、開連結，帳號安全設計 §13.5）。</summary>
    public const string UnverifiedEmailUser = "floor02";

    /// <summary>「雙因素示範」帳號（帳號安全設計 §13.1）：只由 <see cref="EnsureAccountSecurityAsync"/> 建立，不在 <see cref="Users"/>（不進群組與組織）。</summary>
    public static readonly (string Id, string Name) MfaUser = (Application.Dynamic.DemoService.DemoAccounts.MfaUser, "雙因素示範");

    /// <summary>Demo 站的站台名稱（虛構，帳號安全設計 §13.1）。</summary>
    public const string DemoSiteName = "示範科技";

    /// <summary>
    /// 示範帳號的虛構 Email（<c>&lt;帳號&gt;@example.com</c>，RFC 2606 保留網域）、<see cref="MfaUser"/> 與站台名稱（帳號安全設計 §13.1）：
    /// <see cref="UnverifiedEmailUser"/> 以外都算已驗證。只由 Demo 產生器呼叫，不放進 <see cref="EnsureAsync"/>（測試基底不受影響）。
    /// 已有 Email 的帳號與已設的站台名稱不覆寫；會自行 SaveChanges。
    /// </summary>
    public static async Task EnsureAccountSecurityAsync(DynamicDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        // 「雙因素示範」帳號（§13.1）：不加入任何群組（不改動既有群組成員數與提及候選）；已驗證 Email（忘記密碼在 Demo 站的成功路徑只限
        // 這個帳號，§13.2）、已啟用雙因素與 10 組固定復原碼的雜湊。**不寫** TotpSecretProtected：建置 Demo 映像後金鑰會被刪掉，
        // Demo 站每次啟動用當下的金鑰加密寫回（§13.3，EnsureDemoMfaSecretRequest）
        var mfa = await db.Set<AppUser>().FirstOrDefaultAsync(u => u.UserId == MfaUser.Id, ct);
        if (mfa is null)
            db.Set<AppUser>().Add(mfa = new AppUser
            {
                UserId = MfaUser.Id, DisplayName = MfaUser.Name, IsDemoAccount = true, Email = $"{MfaUser.Id}@example.com", EmailVerifiedUtc = nowUtc,
            });
        if (mfa.TotpEnabledUtc is null)
        {
            mfa.TotpEnabledUtc = nowUtc;
            if (!await db.Set<UserRecoveryCode>().AnyAsync(c => c.UserId == MfaUser.Id, ct))
                db.Set<UserRecoveryCode>().AddRange(Application.Dynamic.DemoService.DemoAccounts.MfaRecoveryCodes.Select(c =>
                    new UserRecoveryCode { UserId = MfaUser.Id, CodeHash = Domain.Accounts.RecoveryCodes.Hash(c)!, CreatedUtc = nowUtc }));
        }
        var ids = Users.Select(u => u.Id).Append(HrUser.Id).ToList();
        foreach (var user in await db.Set<AppUser>().Where(u => ids.Contains(u.UserId) && u.Email == null).ToListAsync(ct))
        {
            user.Email = $"{user.UserId}@example.com";
            user.EmailVerifiedUtc = user.UserId == UnverifiedEmailUser ? null : nowUtc;
        }
        if (!await db.Set<SystemSetting>().AnyAsync(s => s.Key == Application.Dynamic.MailService.SiteName.Key, ct))
            db.Set<SystemSetting>().Add(new SystemSetting { Key = Application.Dynamic.MailService.SiteName.Key, Value = DemoSiteName });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 「人資人員」帳號（HRM 設計 §21 hr1a）：屬總經理室、在「人資」群組，群組授予「組織管理」系統權限（SYS00002）。
    /// 只由 <see cref="EnsureHrAsync"/> 建立，不在 <see cref="Users"/>：測試基底呼叫 <see cref="EnsureAsync"/>，不改既有群組、成員與提及候選的筆數。
    /// </summary>
    public static readonly (string Id, string Name) HrUser = ("hr01", "人資人員");

    /// <summary><see cref="HrUser"/> 所在的群組。</summary>
    public static readonly (string Key, I18nText Name) HrGroup = ("hr", Name("人資", "Human resources", "ฝ่ายบุคคล", "Nhân sự"));

    /// <summary><see cref="HrUser"/> 隸屬的部門代碼（總經理室）。</summary>
    private const string HrDepartment = "exec";

    /// <summary>
    /// 補齊 <see cref="HrUser"/>、<see cref="HrGroup"/> 與群組的組織管理權限，並把帳號放進總經理室（先要有示範組織）；
    /// 已存在的帳號、群組、權限列與已有部門的帳號不覆寫；會自行 SaveChanges。只由 Demo 產生器呼叫。
    /// </summary>
    public static async Task EnsureHrAsync(DynamicDbContext db, CancellationToken ct = default)
    {
        if (!await db.Set<AppUser>().AnyAsync(u => u.UserId == HrUser.Id, ct))
            db.Set<AppUser>().Add(new AppUser { UserId = HrUser.Id, DisplayName = HrUser.Name, IsDemoAccount = true });
        var group = await db.Set<PermissionGroup>().FirstOrDefaultAsync(g => g.Key == HrGroup.Key, ct);
        if (group is null) db.Set<PermissionGroup>().Add(group = new PermissionGroup { Key = HrGroup.Key, NameI18n = new I18nText(HrGroup.Name.Values) });
        await db.SaveChangesAsync(ct);

        if (!await db.Set<UserGroupMapping>().AnyAsync(m => m.GroupId == group.Id && m.UserId == HrUser.Id, ct))
            db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = group.Id, UserId = HrUser.Id });
        if (!await db.Set<GroupProgramPrivilege>().AnyAsync(p => p.GroupId == group.Id && p.ProgramCode == SystemProgramCodes.OrganizationAdmin, ct))
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = SystemProgramCodes.OrganizationAdmin, CanRead = true, CanEdit = true,
            });
        var department = await db.Set<Department>().FirstOrDefaultAsync(d => d.Code == HrDepartment, ct);
        if (department is not null && !await db.Set<UserDepartment>().AnyAsync(m => m.UserId == HrUser.Id, ct))
            db.Set<UserDepartment>().Add(new UserDepartment { UserId = HrUser.Id, DepartmentId = department.Id });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>補齊示範組織（先要有 <see cref="Users"/>；createdTime 是營運時間）；已存在的部門與已有部門的使用者不覆寫；會自行 SaveChanges。</summary>
    public static async Task EnsureOrganizationAsync(DynamicDbContext db, DateTime createdTime, CancellationToken ct = default)
    {
        var departments = await db.Set<Department>().ToDictionaryAsync(d => d.Code, ct);
        foreach (var (code, name, parent, manager, _) in Departments.Where(d => !departments.ContainsKey(d.Code)))
        {
            var department = new Department
            {
                Code = code, NameI18n = new I18nText(name.Values),
                ParentId = parent is null ? null : departments[parent].Id, ManagerUserId = manager, CreatedUserId = "admin",
                CreatedTime = createdTime
            };
            db.Set<Department>().Add(department);
            await db.SaveChangesAsync(ct);   // 下級要用上級的 Id
            departments[code] = department;
        }

        var assigned = await db.Set<UserDepartment>().Select(m => m.UserId).ToListAsync(ct);
        foreach (var (code, _, _, _, members) in Departments)
        foreach (var userId in members.Where(u => !assigned.Contains(u)))
            db.Set<UserDepartment>().Add(new UserDepartment { UserId = userId, DepartmentId = departments[code].Id });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>清單中已存在的項目，每項一則訊息。</summary>
    public static async Task<IReadOnlyList<string>> ConflictsAsync(DynamicDbContext db, CancellationToken ct = default)
    {
        var conflicts = new List<string>();
        var users = await db.Set<AppUser>().Select(u => u.UserId).ToListAsync(ct);
        conflicts.AddRange(Users.Append(HrUser).Where(u => users.Contains(u.Id)).Select(u => $"使用者 {u.Id} 已存在"));
        var groups = await db.Set<PermissionGroup>().Select(g => g.Key).ToListAsync(ct);
        conflicts.AddRange(Groups.Select(g => g.Key).Append(HrGroup.Key).Where(groups.Contains).Select(k => $"群組 {k} 已存在"));
        var departments = await db.Set<Department>().Select(d => d.Code).ToListAsync(ct);
        conflicts.AddRange(Departments.Where(d => departments.Contains(d.Code)).Select(d => $"部門 {d.Code} 已存在"));
        return conflicts;
    }
}
