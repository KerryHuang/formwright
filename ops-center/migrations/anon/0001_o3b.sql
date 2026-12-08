-- ops_anon 0001（o3b）：地端匿名回報與版本清單。設計：docs/superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md §7、§8、§9。
-- 寫入額度考量（§9.1）：只建查詢真的要用的索引；主鍵即表的用 WITHOUT ROWID。清理（每日一次）直接掃表，不另建時間索引。
-- 不存來源 IP（§14）。

-- 安裝：一個匿名識別碼一列。report_day／report_count 是每安裝每日份數上限（anon.maxReportsPerInstallPerDay）的計數。
CREATE TABLE installation (
  id TEXT PRIMARY KEY,                 -- 安裝識別碼（UUID v4，產品端隨機產生）
  label TEXT,                          -- demo、dev、test；客戶安裝為 NULL
  first_seen_utc TEXT NOT NULL,
  last_seen_utc TEXT NOT NULL,         -- 保留天數從這裡算（retention.anonDays）
  last_version TEXT NOT NULL,
  database TEXT NOT NULL,
  os TEXT NOT NULL,
  container INTEGER NOT NULL,
  report_day TEXT NOT NULL,            -- UTC 日（YYYY-MM-DD）
  report_count INTEGER NOT NULL        -- 該日已接受的份數
) WITHOUT ROWID;

-- 指紋：跨安裝聚合（§7.5）。total_count、installs 只計客戶安裝（label NULL）；示範與開發的在控制台以 occurrence 另算。
-- notify_pending＝有推播待送（新指紋或擴散），每分鐘 cron 掃這個旗標，送完清掉並記時間（同一指紋各推一次）。
CREATE TABLE anon_fingerprint (
  fingerprint TEXT PRIMARY KEY,
  fingerprint_version INTEGER NOT NULL,
  source TEXT NOT NULL,                -- server、client
  exception_type TEXT NOT NULL,
  title_key TEXT NOT NULL,
  route TEXT,
  frames TEXT NOT NULL,                -- JSON 陣列
  total_count INTEGER NOT NULL DEFAULT 0,
  installs INTEGER NOT NULL DEFAULT 0,
  first_seen_hour TEXT NOT NULL,
  last_seen_hour TEXT NOT NULL,
  first_version TEXT NOT NULL,
  last_version TEXT NOT NULL,
  created_utc TEXT NOT NULL,
  updated_utc TEXT NOT NULL,
  notify_pending INTEGER NOT NULL DEFAULT 0,
  new_notified_utc TEXT,
  spread_notified_utc TEXT
) WITHOUT ROWID;
CREATE INDEX anon_fingerprint_pending ON anon_fingerprint (notify_pending) WHERE notify_pending = 1;

-- 每個安裝回報過的每個指紋：記上次的累計次數，算增量（累計變小時當成資料被清，以這份為準）。
CREATE TABLE anon_occurrence (
  fingerprint TEXT NOT NULL,
  installation_id TEXT NOT NULL,
  count INTEGER NOT NULL,
  first_seen_hour TEXT NOT NULL,
  last_seen_hour TEXT NOT NULL,
  last_version TEXT NOT NULL,
  updated_utc TEXT NOT NULL,
  PRIMARY KEY (fingerprint, installation_id)
) WITHOUT ROWID;

-- 全帳號每日接受份數（anon.maxReportsPerDay）。
CREATE TABLE anon_daily (
  day TEXT PRIMARY KEY,                -- UTC 日
  accepted INTEGER NOT NULL
) WITHOUT ROWID;

-- 版本清單（§8.1）：發版時 release.yml 以 HMAC 登記；控制台可補登、改安全修正標記、撤回。
CREATE TABLE release (
  version TEXT PRIMARY KEY,            -- x.y.z（只登記正式版）
  published_utc TEXT NOT NULL,
  security INTEGER NOT NULL DEFAULT 0,
  notes_url TEXT,
  withdrawn INTEGER NOT NULL DEFAULT 0,
  created_utc TEXT NOT NULL,
  updated_utc TEXT NOT NULL
) WITHOUT ROWID;

-- 控制台稽核待送（審查 M8）：版本異動與這筆紀錄在同一個 batch（同一個交易）寫入；
-- 之後再寫進 ops_core 的 console_audit（另一個 D1，不能同一批），成功就刪。沒送成的由之後的請求與每分鐘 cron 補送。
-- event_id 是建立時產生的 UUID、不會重用：core 去重與刪待送都以它核對（審查 M8 r2：可重用的整數編號會讓並行補送誤刪新紀錄）。
-- seq 只用來照建立順序補送（AUTOINCREMENT 不重用；同一毫秒建立的多筆仍照寫入順序，不靠 UUID 排序）。
CREATE TABLE audit_pending (
  seq INTEGER PRIMARY KEY AUTOINCREMENT,
  event_id TEXT NOT NULL UNIQUE,
  created_utc TEXT NOT NULL,
  actor TEXT NOT NULL,
  session_ref TEXT,
  action TEXT NOT NULL,
  target TEXT,
  summary TEXT
);
