using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.OpsService.Health;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.OpsService.Alerts;

/// <summary>
/// 告警信與事件標題的四語字串（維運設計 §17.2.2、§17.2.6、O2-U14；形式同 ReportText：鍵、四語、string.Format 參數）。
/// 繁中的事件標題必須與 o2b 的站內通知快照逐字相同。泰文與越南文待母語者校對。
/// 是 <see cref="IMessageCatalog"/> 的內建層之一（語系包 i4c 計畫判斷 3、Q1）：主表的鍵是 <c>alert.&lt;常數名&gt;</c>、
/// 代碼名稱 <c>alert.label.&lt;代碼&gt;</c>、健康檢查名稱 <c>alert.check.&lt;代碼&gt;</c>，鍵是語系包契約；信件每一句沿退回鏈取。
/// </summary>
public static class AlertMailText
{
    private const string P = "alert.";
    private const string LabelPrefix = "alert.label.", CheckPrefix = "alert.check.";

    public const string
        Subject = P + nameof(Subject), SubjectDirect = P + nameof(SubjectDirect), DigestSubject = P + nameof(DigestSubject),
        DigestIntro = P + nameof(DigestIntro), DigestMore = P + nameof(DigestMore), DigestLine = P + nameof(DigestLine),
        TestSubject = P + nameof(TestSubject), TestBody = P + nameof(TestBody), MailTestSubject = P + nameof(MailTestSubject), MailTestBody = P + nameof(MailTestBody),
        DirectNote = P + nameof(DirectNote), TooLong = P + nameof(TooLong),
        Category = P + nameof(Category), Handler = P + nameof(Handler), Transition = P + nameof(Transition), Count = P + nameof(Count),
        FirstSeen = P + nameof(FirstSeen), LastSeen = P + nameof(LastSeen), CheckedAt = P + nameof(CheckedAt), Version = P + nameof(Version), Link = P + nameof(Link),
        // 事件標題（§17.2.2 標題表；組字只在 IncidentTitles）
        TitleServer = P + nameof(TitleServer), TitleClient = P + nameof(TitleClient), TitleRouteSuffix = P + nameof(TitleRouteSuffix),
        TitleAdminGranted = P + nameof(TitleAdminGranted), TitleAdminRevoked = P + nameof(TitleAdminRevoked), TitleHealth = P + nameof(TitleHealth),
        TitleChannel = P + nameof(TitleChannel), TitleChannelCode = P + nameof(TitleChannelCode),
        TitleConfig = P + nameof(TitleConfig), TitleRulePaused = P + nameof(TitleRulePaused),
        TitlePrivilegeGranted = P + nameof(TitlePrivilegeGranted), TitlePrivilegeRevoked = P + nameof(TitlePrivilegeRevoked),
        TitleMcpWriteLoop = P + nameof(TitleMcpWriteLoop), TitleMcpDesignWriteLoop = P + nameof(TitleMcpDesignWriteLoop),
        // 帳號安全（帳號安全設計 §6.2、§8.10）
        TitleAccountMail = P + nameof(TitleAccountMail), TitleAdminEmailChanged = P + nameof(TitleAdminEmailChanged),
        TitleAdminPasswordReset = P + nameof(TitleAdminPasswordReset),
        // 雙因素與金鑰（§8.7、§8.10、§8.11）
        TitleAdminTwoFactorReset = P + nameof(TitleAdminTwoFactorReset), TitleOrganizationGranted = P + nameof(TitleOrganizationGranted), TitleTwoFactorFailures = P + nameof(TitleTwoFactorFailures), TitleRescueConfigLeft = P + nameof(TitleRescueConfigLeft),
        TitleKeysNotPersisted = P + nameof(TitleKeysNotPersisted), TitleKeysMayBeLost = P + nameof(TitleKeysMayBeLost),
        TitleGraceStartWriteFailed = P + nameof(TitleGraceStartWriteFailed),
        // 廠商維運中心（O3 設計 §12.8、§8.3、§7.1）：匿名回報被拒收、新版本、回報等待期說明
        TitleTelemetryRejected = P + nameof(TitleTelemetryRejected), TitleTelemetryInvalid = P + nameof(TitleTelemetryInvalid),
        // 雲端事件推送被拒收或本機組出的快照不合格式（o3c，§12.8）
        TitleCenterPushRejected = P + nameof(TitleCenterPushRejected), TitleCenterPushInvalid = P + nameof(TitleCenterPushInvalid),
        TitleUpdateAvailable = P + nameof(TitleUpdateAvailable), TitleUpdateAvailableSecurity = P + nameof(TitleUpdateAvailableSecurity),
        TitleTelemetryNotice = P + nameof(TitleTelemetryNotice);

    private static readonly Dictionary<string, (string Zh, string En, string Th, string Vi)> Table = new()
    {
        [Subject] = ("[Formwright][{0}] {1}（#{2}）", "[Formwright][{0}] {1} (#{2})", "[Formwright][{0}] {1} (#{2})", "[Formwright][{0}] {1} (#{2})"),
        [SubjectDirect] = ("[Formwright][{0}] {1}", "[Formwright][{0}] {1}", "[Formwright][{0}] {1}", "[Formwright][{0}] {1}"),
        [DigestSubject] = ("[Formwright] 過去一小時另有 {0} 則告警", "[Formwright] {0} more alerts in the past hour",
            "[Formwright] ชั่วโมงที่ผ่านมามีการแจ้งเตือนอีก {0} รายการ", "[Formwright] Một giờ qua còn {0} cảnh báo khác"),
        [DigestIntro] = ("過去一小時另有 {0} 則告警超過每小時寄信上限，沒有逐封寄出：", "{0} more alerts in the past hour exceeded the hourly email limit and were not sent one by one:",
            "ชั่วโมงที่ผ่านมามีการแจ้งเตือนอีก {0} รายการที่เกินขีดจำกัดอีเมลต่อชั่วโมงและไม่ได้ส่งทีละฉบับ:",
            "Một giờ qua còn {0} cảnh báo khác vượt giới hạn email mỗi giờ và không được gửi từng email:"),
        [DigestMore] = ("另有 {0} 則，請看監控頁。", "{0} more; see the monitoring page.", "มีอีก {0} รายการ โปรดดูหน้าติดตามระบบ", "Còn {0} cảnh báo khác, vui lòng xem trang giám sát."),
        [DigestLine] = ("#{0} [{1}] {2}：{3}", "#{0} [{1}] {2}: {3}", "#{0} [{1}] {2}: {3}", "#{0} [{1}] {2}: {3}"),
        [TestSubject] = ("[Formwright] 告警通道測試信", "[Formwright] Alert channel test email", "[Formwright] อีเมลทดสอบช่องทางแจ้งเตือน",
            "[Formwright] Email thử kênh cảnh báo"),
        [TestBody] = ("這是 Formwright 告警通道的測試信。收到這封信表示 SMTP 設定可以寄信，之後的告警信會寄到這組信箱。",
            "This is a test email from the Formwright alert channel. Receiving it means the SMTP settings work; future alert emails will be sent to these addresses.",
            "นี่คืออีเมลทดสอบจากช่องทางแจ้งเตือนของ Formwright เมื่อได้รับอีเมลนี้แสดงว่าการตั้งค่า SMTP ใช้ส่งอีเมลได้ อีเมลแจ้งเตือนต่อไปจะส่งมายังที่อยู่ชุดนี้",
            "Đây là email thử từ kênh cảnh báo Formwright. Nhận được email này nghĩa là cài đặt SMTP gửi được thư; các email cảnh báo sau sẽ gửi đến những địa chỉ này."),
        [MailTestSubject] = ("[Formwright] 寄信設定測試信", "[Formwright] Email settings test email", "[Formwright] อีเมลทดสอบการตั้งค่าอีเมล",
            "[Formwright] Email thử cài đặt email"),
        [MailTestBody] = ("這是 Formwright 寄信設定的測試信。收到這封信表示 SMTP 連線與寄件地址可以寄信；帳號信與告警信都用這組設定寄出。",
            "This is a test email for the Formwright email settings. Receiving it means the SMTP connection and sender address work; account and alert emails are sent with these settings.",
            "นี่คืออีเมลทดสอบการตั้งค่าอีเมลของ Formwright เมื่อได้รับอีเมลนี้แสดงว่าการเชื่อมต่อ SMTP และที่อยู่ผู้ส่งใช้ส่งอีเมลได้ อีเมลบัญชีและอีเมลแจ้งเตือนจะส่งด้วยการตั้งค่านี้",
            "Đây là email thử cho cài đặt email Formwright. Nhận được email này nghĩa là kết nối SMTP và địa chỉ người gửi gửi được thư; email tài khoản và email cảnh báo đều gửi bằng cài đặt này."),
        [DirectNote] = ("資料庫目前寫不進去，這封信由看門狗直接寄出；事件編號要等資料庫恢復、補寫事件後才會產生。",
            "The database cannot be written to right now, so this email was sent directly by the watchdog. The incident number will exist only after the database recovers and the incident is written.",
            "ขณะนี้ไม่สามารถเขียนฐานข้อมูลได้ อีเมลนี้จึงส่งโดยตรงจากตัวเฝ้าระบบ หมายเลขเหตุการณ์จะมีหลังจากฐานข้อมูลกลับมาและบันทึกเหตุการณ์แล้ว",
            "Hiện không thể ghi vào cơ sở dữ liệu nên email này được bộ giám sát gửi trực tiếp; số sự cố chỉ có sau khi cơ sở dữ liệu phục hồi và sự cố được ghi lại."),
        [TooLong] = ("…（內容過長，請看監控頁）", "… (too long; see the monitoring page)", "… (ยาวเกินไป โปรดดูหน้าติดตามระบบ)", "… (quá dài, vui lòng xem trang giám sát)"),
        [Category] = ("類別：{0}", "Category: {0}", "ประเภท: {0}", "Loại: {0}"),
        [Handler] = ("處理者：{0}", "Who handles it: {0}", "ผู้ดำเนินการ: {0}", "Người xử lý: {0}"),
        [Transition] = ("狀況：{0}", "What happened: {0}", "สถานการณ์: {0}", "Tình huống: {0}"),
        [Count] = ("次數：{0}", "Occurrences: {0}", "จำนวนครั้ง: {0}", "Số lần: {0}"),
        [FirstSeen] = ("首次：{0}", "First seen: {0}", "ครั้งแรก: {0}", "Lần đầu: {0}"),
        [LastSeen] = ("最近：{0}", "Last seen: {0}", "ล่าสุด: {0}", "Gần nhất: {0}"),
        [CheckedAt] = ("檢查時間：{0}", "Checked at: {0}", "เวลาที่ตรวจ: {0}", "Thời gian kiểm tra: {0}"),
        [Version] = ("版本：{0}", "Version: {0}", "เวอร์ชัน: {0}", "Phiên bản: {0}"),
        [Link] = ("事件連結：{0}", "Incident link: {0}", "ลิงก์เหตุการณ์: {0}", "Liên kết sự cố: {0}"),
        [TitleServer] = ("伺服器錯誤：{0}", "Server error: {0}", "ข้อผิดพลาดของเซิร์ฟเวอร์: {0}", "Lỗi máy chủ: {0}"),
        [TitleClient] = ("前端錯誤：{0}", "Browser error: {0}", "ข้อผิดพลาดฝั่งเบราว์เซอร์: {0}", "Lỗi phía trình duyệt: {0}"),
        [TitleRouteSuffix] = ("（{0}）", " ({0})", " ({0})", " ({0})"),
        [TitleAdminGranted] = ("系統管理員權限異動：授予", "System administrator rights changed: granted", "สิทธิ์ผู้ดูแลระบบเปลี่ยน: ให้สิทธิ์",
            "Thay đổi quyền quản trị hệ thống: cấp quyền"),
        [TitleAdminRevoked] = ("系統管理員權限異動：拿掉", "System administrator rights changed: revoked", "สิทธิ์ผู้ดูแลระบบเปลี่ยน: ถอนสิทธิ์",
            "Thay đổi quyền quản trị hệ thống: thu hồi quyền"),
        [TitlePrivilegeGranted] = ("有人取得動態模組設計或權限設定權限", "Someone gained Dynamic Module Designer or permission settings rights",
            "มีผู้ได้รับสิทธิ์ออกแบบโมดูลไดนามิกหรือการตั้งค่าสิทธิ์", "Có người được cấp quyền Thiết kế module động hoặc cài đặt quyền"),
        [TitlePrivilegeRevoked] = ("有人的動態模組設計或權限設定權限被收回", "Someone's Dynamic Module Designer or permission settings rights were revoked",
            "มีผู้ถูกถอนสิทธิ์ออกแบบโมดูลไดนามิกหรือการตั้งค่าสิทธิ์", "Quyền Thiết kế module động hoặc cài đặt quyền của một người đã bị thu hồi"),
        [TitleHealth] = ("健康檢查「{0}」{1}", "Health check \"{0}\": {1}", "การตรวจสุขภาพ \"{0}\": {1}", "Kiểm tra sức khỏe \"{0}\": {1}"),
        [TitleAccountMail] = ("帳號信寄不出去（{0}）", "Account emails cannot be sent ({0})", "ส่งอีเมลบัญชีไม่ได้ ({0})", "Không gửi được email tài khoản ({0})"),
        [TitleAdminEmailChanged] = ("系統管理員的帳號 Email 被另一位系統管理員變更", "A system administrator's account email was changed by another administrator",
            "อีเมลบัญชีของผู้ดูแลระบบถูกเปลี่ยนโดยผู้ดูแลระบบอีกคน", "Email tài khoản của một quản trị viên đã bị quản trị viên khác thay đổi"),
        [TitleAdminPasswordReset] = ("系統管理員帳號用寄信連結重設了密碼", "A system administrator account reset its password with an emailed link",
            "บัญชีผู้ดูแลระบบรีเซ็ตรหัสผ่านด้วยลิงก์ทางอีเมล", "Một tài khoản quản trị viên đã đặt lại mật khẩu bằng liên kết qua email"),
        [TitleAdminTwoFactorReset] = ("另一位系統管理員的雙因素驗證被重設", "Another system administrator's two-factor authentication was reset",
            "การยืนยันตัวตนสองขั้นตอนของผู้ดูแลระบบอีกคนถูกรีเซ็ต", "Xác thực hai lớp của một quản trị viên khác đã bị đặt lại"),
        [TitleOrganizationGranted] = ("有人取得組織管理權限", "Someone gained organization management rights",
            "มีผู้ได้รับสิทธิ์การจัดการองค์กร", "Có người vừa được cấp quyền quản lý tổ chức"),
        [TitleTwoFactorFailures] = ("有帳號的驗證碼連續錯誤，已暫停輸入", "An account had too many wrong verification codes and code entry was paused",
            "มีบัญชีที่กรอกรหัสยืนยันผิดติดต่อกันหลายครั้ง จึงหยุดรับรหัสชั่วคราว", "Một tài khoản nhập sai mã xác minh nhiều lần liên tiếp và đã bị tạm dừng nhập mã"),
        [TitleRescueConfigLeft] = ("緊急救援設定（Auth:ResetAdminPassword）還沒移除", "The emergency rescue setting (Auth:ResetAdminPassword) has not been removed",
            "ยังไม่ได้ลบการตั้งค่ากู้คืนฉุกเฉิน (Auth:ResetAdminPassword)", "Cài đặt cứu hộ khẩn cấp (Auth:ResetAdminPassword) vẫn chưa được gỡ bỏ"),
        [TitleKeysNotPersisted] = ("伺服器沒有保存加密金鑰，雙因素驗證無法啟用", "The server does not keep its encryption keys, so two-factor authentication cannot be turned on",
            "เซิร์ฟเวอร์ไม่ได้เก็บคีย์เข้ารหัสไว้ จึงเปิดใช้การยืนยันตัวตนสองขั้นตอนไม่ได้", "Máy chủ không lưu khóa mã hóa nên không thể bật xác thực hai lớp"),
        [TitleKeysMayBeLost] = ("金鑰可能遺失：已綁定的雙因素與寄信密碼可能解不開", "Encryption keys may be lost: existing two-factor setups and the email password may no longer be readable",
            "คีย์อาจสูญหาย: การยืนยันตัวตนสองขั้นตอนที่ตั้งไว้และรหัสผ่านอีเมลอาจถอดรหัสไม่ได้", "Khóa có thể đã mất: xác thực hai lớp đã thiết lập và mật khẩu email có thể không giải mã được"),
        [TitleGraceStartWriteFailed] = ("雙因素寬限起點連續寫入失敗：寬限期可能一直重新起算", "Saving the two-factor grace start keeps failing: grace periods may keep restarting",
            "บันทึกวันเริ่มช่วงผ่อนผันการยืนยันสองขั้นตอนล้มเหลวต่อเนื่อง ช่วงผ่อนผันอาจเริ่มนับใหม่เรื่อย ๆ", "Liên tục không lưu được mốc bắt đầu ân hạn xác thực hai lớp: thời gian ân hạn có thể bị tính lại mãi"),
        [TitleTelemetryRejected] = ("匿名回報被廠商維運中心拒收（HTTP {0}，欄位 {1}）", "The vendor operations center rejected the anonymous report (HTTP {0}, field {1})",
            "ศูนย์ปฏิบัติการของผู้ขายปฏิเสธรายงานแบบไม่ระบุตัวตน (HTTP {0}, ฟิลด์ {1})", "Trung tâm vận hành của nhà cung cấp từ chối báo cáo ẩn danh (HTTP {0}, trường {1})"),
        [TitleTelemetryInvalid] = ("匿名回報不合格式，沒有送出（欄位 {0}）", "The anonymous report did not match the format and was not sent (field {0})",
            "รายงานแบบไม่ระบุตัวตนไม่ตรงรูปแบบ จึงไม่ได้ส่ง (ฟิลด์ {0})", "Báo cáo ẩn danh không đúng định dạng nên không được gửi (trường {0})"),
        [TitleCenterPushRejected] = ("事件推送被廠商維運中心拒收（HTTP {0}，欄位 {1}）", "The vendor operations center rejected the event push (HTTP {0}, field {1})",
            "ศูนย์ปฏิบัติการของผู้ขายปฏิเสธการส่งเหตุการณ์ (HTTP {0}, ฟิลด์ {1})", "Trung tâm vận hành của nhà cung cấp từ chối bản đẩy sự cố (HTTP {0}, trường {1})"),
        [TitleCenterPushInvalid] = ("事件推送不合格式，沒有送出（欄位 {0}）", "The event push did not match the format and was not sent (field {0})",
            "การส่งเหตุการณ์ไม่ตรงรูปแบบ จึงไม่ได้ส่ง (ฟิลด์ {0})", "Bản đẩy sự cố không đúng định dạng nên không được gửi (trường {0})"),
        [TitleUpdateAvailable] = ("有新版本 {0}", "New version {0} is available", "มีเวอร์ชันใหม่ {0}", "Đã có phiên bản mới {0}"),
        [TitleUpdateAvailableSecurity] = ("有新版本 {0}（含安全修正）", "New version {0} is available (includes security fixes)",
            "มีเวอร์ชันใหม่ {0} (มีการแก้ไขด้านความปลอดภัย)", "Đã có phiên bản mới {0} (có bản sửa bảo mật)"),
        [TitleTelemetryNotice] = ("本系統會送出匿名錯誤回報（只含錯誤代碼與版本），{0} 小時後開始；可在 維運監控 → 維運中心 關閉",
            "This system will send anonymous error reports (error codes and versions only) starting in {0} hours. You can turn this off under Operations monitoring → Operations center",
            "ระบบนี้จะส่งรายงานข้อผิดพลาดแบบไม่ระบุตัวตน (มีเพียงรหัสข้อผิดพลาดและเวอร์ชัน) โดยเริ่มในอีก {0} ชั่วโมง ปิดได้ที่ การตรวจสอบระบบ → ศูนย์ปฏิบัติการ",
            "Hệ thống sẽ gửi báo lỗi ẩn danh (chỉ gồm mã lỗi và phiên bản) sau {0} giờ nữa. Có thể tắt tại Giám sát vận hành → Trung tâm vận hành"),
        [TitleChannel] = ("告警信寄不出去（{0}）", "Alert emails cannot be sent ({0})", "ส่งอีเมลแจ้งเตือนไม่ได้ ({0})", "Không gửi được email cảnh báo ({0})"),
        [TitleChannelCode] = ("，伺服器回應 {0}", ", server replied {0}", ", เซิร์ฟเวอร์ตอบ {0}", ", máy chủ trả lời {0}"),
        [TitleConfig] = ("規則「{0}」設定有問題：{1}", "Rule \"{0}\" has a setup problem: {1}", "กฎ \"{0}\" มีปัญหาการตั้งค่า: {1}",
            "Quy tắc \"{0}\" có vấn đề cấu hình: {1}"),
        [TitleRulePaused] = ("任務規則「{0}」連續失敗 {1} 次，已自動暫停", "Task rule \"{0}\" failed {1} times in a row and was paused automatically",
            "กฎงาน \"{0}\" ล้มเหลวติดกัน {1} ครั้ง และถูกหยุดอัตโนมัติ", "Quy tắc công việc \"{0}\" lỗi liên tiếp {1} lần và đã tự động tạm dừng"),
        [TitleMcpWriteLoop] = ("AI 權杖 #{0} 在 {3} 分鐘內修改記錄 #{1} 達 {2} 次，已暫停它對這筆的寫入",
            "AI token #{0} modified record #{1} {2} times within {3} minutes; its writes to this record are paused",
            "โทเค็น AI #{0} แก้ไขระเบียน #{1} ครบ {2} ครั้งภายใน {3} นาที จึงหยุดการเขียนระเบียนนี้ของโทเค็นไว้ชั่วคราว",
            "Token AI #{0} đã sửa bản ghi #{1} {2} lần trong {3} phút; việc ghi vào bản ghi này của token đã bị tạm dừng"),
        [TitleMcpDesignWriteLoop] = ("AI 權杖 #{0} 在 {4} 分鐘內修改設計物件（{1} {2}）達 {3} 次，已暫停它對這個物件的寫入",
            "AI token #{0} modified design item ({1} {2}) {3} times within {4} minutes; its writes to this item are paused",
            "โทเค็น AI #{0} แก้ไขรายการออกแบบ ({1} {2}) ครบ {3} ครั้งภายใน {4} นาที จึงหยุดการเขียนรายการนี้ของโทเค็นไว้ชั่วคราว",
            "Token AI #{0} đã sửa mục thiết kế ({1} {2}) {3} lần trong {4} phút; việc ghi vào mục này của token đã bị tạm dừng"),
    };

    /// <summary>代碼值的四語名稱：嚴重度、類別、處理者、轉換、健康狀態、寄送階段。</summary>
    private static readonly Dictionary<string, (string Zh, string En, string Th, string Vi)> Labels = new(StringComparer.Ordinal)
    {
        ["severity.info"] = ("資訊", "Info", "ข้อมูล", "Thông tin"),
        ["severity.warning"] = ("警告", "Warning", "เตือน", "Cảnh báo"),
        ["severity.critical"] = ("嚴重", "Critical", "ร้ายแรง", "Nghiêm trọng"),
        ["category.infra"] = ("基礎設施", "Infrastructure", "โครงสร้างพื้นฐาน", "Hạ tầng"),
        ["category.security"] = ("安全", "Security", "ความปลอดภัย", "Bảo mật"),
        ["category.defect"] = ("產品缺陷", "Product defect", "ข้อบกพร่องของผลิตภัณฑ์", "Lỗi sản phẩm"),
        ["category.config"] = ("客戶設定", "Customer configuration", "การตั้งค่าของลูกค้า", "Cấu hình của khách hàng"),
        ["handler.designer"] = ("需要設計者處理", "Needs the designer", "ต้องให้ผู้ออกแบบจัดการ", "Cần người thiết kế xử lý"),
        ["handler.it"] = ("需要 IT 處理", "Needs IT", "ต้องให้ฝ่าย IT จัดการ", "Cần bộ phận IT xử lý"),
        ["handler.vendor"] = ("廠商處理", "Handled by the vendor", "ผู้ให้บริการจัดการ", "Nhà cung cấp xử lý"),
        ["handler.admin"] = ("需要管理員確認", "Needs an administrator to confirm", "ต้องให้ผู้ดูแลระบบยืนยัน", "Cần quản trị viên xác nhận"),
        ["handler.contactVendor"] = ("產品問題：請附事件編號與錯誤代碼聯絡廠商", "Product problem: contact the vendor with the incident number and error code",
            "ปัญหาของผลิตภัณฑ์: โปรดติดต่อผู้ให้บริการพร้อมหมายเลขเหตุการณ์และรหัสข้อผิดพลาด", "Lỗi sản phẩm: vui lòng liên hệ nhà cung cấp kèm số sự cố và mã lỗi"),
        ["transition.opened"] = ("新發生", "New", "เกิดขึ้นใหม่", "Mới xảy ra"),
        ["transition.regressed"] = ("結案後再次發生", "Happened again after being resolved", "เกิดขึ้นอีกหลังปิดแล้ว", "Xảy ra lại sau khi đã đóng"),
        ["transition.escalated"] = ("嚴重度升高", "Severity increased", "ความรุนแรงเพิ่มขึ้น", "Mức nghiêm trọng tăng"),
        ["transition.renotify"] = ("仍未處理，再提醒一次", "Still not handled; reminder", "ยังไม่ได้จัดการ แจ้งเตือนอีกครั้ง", "Vẫn chưa xử lý, nhắc lại"),
        ["transition.occurred"] = ("再次異動", "Changed again", "เปลี่ยนแปลงอีกครั้ง", "Thay đổi lần nữa"),
        ["status.ok"] = ("正常", "OK", "ปกติ", "Bình thường"),
        ["status.warning"] = ("警告", "warning", "เตือน", "cảnh báo"),
        ["status.critical"] = ("嚴重", "critical", "ร้ายแรง", "nghiêm trọng"),
        ["status.error"] = ("檢查本身失敗", "the check itself failed", "การตรวจเองล้มเหลว", "bản thân kiểm tra bị lỗi"),
        ["stage.connect"] = ("連線", "connection", "การเชื่อมต่อ", "kết nối"),
        ["stage.tls"] = ("TLS", "TLS", "TLS", "TLS"),
        ["stage.auth"] = ("認證", "authentication", "การยืนยันตัวตน", "xác thực"),
        ["stage.send"] = ("寄送", "sending", "การส่ง", "gửi"),
        ["stage.compose"] = ("組信", "composing", "การจัดเตรียมอีเมล", "soạn thư"),
        ["ruleError.event.tooDeep"] = ("自動動作串聯過深", "chained automations go too deep", "การทำงานอัตโนมัติต่อเนื่องซ้อนลึกเกินไป", "chuỗi hành động tự động quá sâu"),
        ["ruleError.event.loop"] = ("自動動作形成循環", "chained automations form a loop", "การทำงานอัตโนมัติต่อเนื่องวนเป็นลูป", "chuỗi hành động tự động tạo thành vòng lặp"),
        ["ruleError.check.conditionInvalid"] = ("檢查條件已不可用", "the check condition is no longer valid", "เงื่อนไขการตรวจสอบใช้ไม่ได้แล้ว",
            "điều kiện kiểm tra không còn dùng được"),
        ["ruleError.effect.targetUnavailable"] = ("效果的目標模組未啟用或已關閉", "the effect's target module is not active or is closed",
            "โมดูลเป้าหมายของผลลัพธ์ไม่ได้เปิดใช้หรือถูกปิด", "mô-đun đích của hiệu ứng chưa bật hoặc đã đóng"),
        ["ruleError.effect.missingDetail"] = ("找不到明細模組", "the detail module cannot be found", "ไม่พบโมดูลรายละเอียด", "không tìm thấy mô-đun chi tiết"),
        ["ruleError.effect.tooManyRows"] = ("明細列超過上限", "too many detail rows", "แถวรายละเอียดเกินขีดจำกัด", "số dòng chi tiết vượt giới hạn"),
        ["ruleError.effect.handlerMissing"] = ("找不到外掛處理器", "the plug-in handler cannot be found", "ไม่พบตัวจัดการปลั๊กอิน", "không tìm thấy trình xử lý plug-in"),
        ["ruleError.effect.unknownKind"] = ("未知的效果種類", "unknown effect kind", "ประเภทผลลัพธ์ที่ไม่รู้จัก", "loại hiệu ứng không xác định"),
        ["stage.config"] = ("設定不完整，請重填密碼", "settings incomplete; re-enter the password", "การตั้งค่าไม่ครบ โปรดกรอกรหัสผ่านใหม่",
            "cài đặt chưa đầy đủ, vui lòng nhập lại mật khẩu"),
    };

    /// <summary>健康檢查名稱的其他三語（繁中用 <see cref="HealthCheckCatalog"/> 的名稱，維持單一來源）。</summary>
    private static readonly Dictionary<string, (string En, string Th, string Vi)> CheckNames = new(StringComparer.Ordinal)
    {
        [HealthCheckCatalog.DatabaseWritable] = ("Database writable", "ฐานข้อมูลเขียนได้", "Cơ sở dữ liệu ghi được"),
        [HealthCheckCatalog.StorageDiskFree] = ("Free disk space", "พื้นที่ดิสก์คงเหลือ", "Dung lượng đĩa còn trống"),
        [HealthCheckCatalog.SchedulerJobs] = ("Scheduler", "ตัวจัดตารางงาน", "Bộ lập lịch"),
        [HealthCheckCatalog.DatabaseWalSize] = ("Database WAL file size", "ขนาดไฟล์ WAL ของฐานข้อมูล", "Kích thước tệp WAL của cơ sở dữ liệu"),
        [HealthCheckCatalog.DatabaseIntegrity] = ("Data integrity", "ความถูกต้องของข้อมูล", "Tính toàn vẹn dữ liệu"),
        [HealthCheckCatalog.BackupFreshness] = ("Backup freshness", "ความใหม่ของการสำรองข้อมูล", "Độ mới của bản sao lưu"),
        [HealthCheckCatalog.SecurityLoginFailures] = ("Failed sign-ins", "การเข้าสู่ระบบล้มเหลว", "Số lần đăng nhập thất bại"),
    };

    /// <summary>內建層的全部列（<see cref="BuiltinServerText"/> 合併）：主表、代碼名稱、健康檢查名稱（繁中取自 <see cref="HealthCheckCatalog"/>，維持單一來源）。</summary>
    internal static IEnumerable<KeyValuePair<string, (string Zh, string En, string Th, string Vi)>> Entries =>
        Table.Concat(Labels.Select(kv => KeyValuePair.Create(LabelPrefix + kv.Key, kv.Value)))
            .Concat(HealthCheckCatalog.All.Select(c => KeyValuePair.Create(CheckPrefix + c.Code,
                CheckNames.TryGetValue(c.Code, out var e) ? (c.ZhName, e.En, e.Th, e.Vi) : (c.ZhName, c.ZhName, c.ZhName, c.ZhName))));

    /// <summary>代碼值的名稱（<c>severity.critical</c>…）；沒登記的回代碼第一個 <c>.</c> 之後那段（代碼值來自事件參數，不丟例外）。</summary>
    public static string Label(IMessageCatalog messages, LocaleContext mail, string code) =>
        BuiltinServerText.Table.ContainsKey(LabelPrefix + code) ? messages.Get(mail, LabelPrefix + code) : code[(code.IndexOf('.') + 1)..];

    /// <summary>健康檢查名稱；不在 <see cref="HealthCheckCatalog"/> 的代碼回代碼本身。</summary>
    public static string CheckName(IMessageCatalog messages, LocaleContext mail, string code) =>
        HealthCheckCatalog.Find(code) is null ? code : messages.Get(mail, CheckPrefix + code);
}
