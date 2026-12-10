-- ops_core 0003（o3c）：雲端實例、推送金鑰、雲端事件與歷程；探測目標關聯實例。
-- 設計：docs/superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md §5、§6.1、§6.3、§9.1、§13.2（實例、事件分頁）。
-- 寫入額度考量（§9.1）：心跳合併寫入（push.heartbeatWriteMinutes）、只在狀態改變時寫；主鍵即表的用 WITHOUT ROWID。

-- 雲端實例：id 是全維運中心唯一的實例鍵（例 c-001，O4 沿用，§10）。推送狀態放在同一列。
CREATE TABLE instance (
  id TEXT PRIMARY KEY,
  name TEXT NOT NULL,
  muted INTEGER NOT NULL DEFAULT 0,          -- 靜音：照常收件與記錄，不推播
  version TEXT,
  commit_sha TEXT,
  database TEXT,
  push_interval_minutes INTEGER,            -- 產品自己的推送間隔（快照帶來，§5.2）：中斷門檻依它放寬（§6.3，o3c r2）
  last_snapshot_hash TEXT,
  last_generated_utc TEXT,                   -- 防重放：較舊的快照回 409（§5.3 第 6 步）
  last_batch TEXT,                           -- 最近一次套用快照的批次識別（UUID）：同一批的事件寫入以它為條件，並行的兩份快照只有一份成立
  last_push_utc TEXT,                        -- 心跳：合併寫入，最多晚 push.heartbeatWriteMinutes
  push_state TEXT NOT NULL DEFAULT 'unknown', -- unknown（沒推過）、ok、stale（推送中斷，§6.3）
  push_state_since_utc TEXT,
  stale_notified INTEGER NOT NULL DEFAULT 0, -- 推送中斷有沒有推播（探測掛掉時抑制，恢復時只對推過的推「恢復」）
  created_utc TEXT NOT NULL
) WITHOUT ROWID;

-- 推送金鑰（§5.3）：只存以 KEY_SEALING_KEY（AES-256-GCM）密封後的金鑰；輪替時舊的轉 retiring，到期或手動撤銷轉 revoked。
CREATE TABLE push_key (
  key_id TEXT PRIMARY KEY,
  instance_id TEXT NOT NULL,
  sealed TEXT NOT NULL,
  state TEXT NOT NULL,                       -- active、retiring、revoked
  created_utc TEXT NOT NULL,
  retire_after_utc TEXT,                     -- retiring 的到期時間（push.keyRetireDays）
  revoked_utc TEXT,
  last_used_utc TEXT                         -- 隨心跳合併寫入
) WITHOUT ROWID;
CREATE INDEX push_key_instance ON push_key (instance_id);

-- 雲端事件：一個實例的一個指紋一列（和產品端同規則，§5.4）。severity 是維運中心的嚴重度（回歸可能提高一級），
-- reported_severity 是產品回報的。vendor_ack_utc 是廠商在控制台的「確認」，停止重複提醒，不回寫產品。
CREATE TABLE incident (
  instance_id TEXT NOT NULL,
  fingerprint TEXT NOT NULL,
  product_id INTEGER NOT NULL,
  fingerprint_version INTEGER NOT NULL,
  source TEXT NOT NULL,
  category TEXT NOT NULL,
  severity TEXT NOT NULL,
  reported_severity TEXT NOT NULL,
  raised INTEGER NOT NULL DEFAULT 0,         -- 回歸時提高過一級（notify.regressionRaise）
  status TEXT NOT NULL,                      -- open、acknowledged（產品端狀態）、resolved
  code TEXT NOT NULL,
  title_key TEXT NOT NULL,
  title_params TEXT NOT NULL,                -- JSON（已過契約白名單）
  module_key TEXT,
  rule_kind TEXT,
  rule_id INTEGER,
  route TEXT,
  count INTEGER NOT NULL,
  first_seen_utc TEXT NOT NULL,
  last_seen_utc TEXT NOT NULL,
  first_version TEXT NOT NULL,
  last_version TEXT NOT NULL,
  last_request_id TEXT,
  regression INTEGER NOT NULL DEFAULT 0,
  reopen_count INTEGER NOT NULL DEFAULT 0,
  opened_utc TEXT NOT NULL,                  -- 維運中心第一次看到（或回歸重開）的時間
  resolved_utc TEXT,
  resolved_reason TEXT,                      -- 產品的結案原因，或 missingFromSnapshot（§5.4 vanished）
  vendor_ack_utc TEXT,
  notified_key TEXT,                         -- 最近一則事件推播的 dedupe_key（結案時回覆原推播）
  last_notified_utc TEXT,                    -- 重複提醒（notify.renotifyHours）的起算點
  updated_utc TEXT NOT NULL,
  PRIMARY KEY (instance_id, fingerprint)
) WITHOUT ROWID;

-- 事件歷程：只記轉換（opened、regressed、escalated、deescalated、resolved、vanished、vendorAck），次數或時間的更新不記（§9.1 省寫入）。
CREATE TABLE incident_history (
  id INTEGER PRIMARY KEY,
  instance_id TEXT NOT NULL,
  fingerprint TEXT NOT NULL,
  transition TEXT NOT NULL,
  severity TEXT NOT NULL,
  created_utc TEXT NOT NULL,
  detail TEXT
);
CREATE INDEX incident_history_incident ON incident_history (instance_id, fingerprint, id);

-- 探測目標可關聯一個雲端實例（§6.1）：同一實例的探測掛掉時不推「推送中斷」（§6.3）。
ALTER TABLE probe_target ADD COLUMN instance_id TEXT;
