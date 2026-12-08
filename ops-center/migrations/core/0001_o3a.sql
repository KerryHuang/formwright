-- ops_core 0001（o3a）：設定覆寫、探測、推播佇列、通道狀態、控制台登入、session、稽核。
-- 雲端實例與事件留給 0002（o3c）。設計：docs/superpowers/specs/2026-12-05-o3-vendor-ops-center-design.md §6、§13.2、§16.3。
-- 寫入額度考量（§9.1）：只建查詢真的要用的索引；主鍵即表的用 WITHOUT ROWID。

-- 廠商設定的覆寫值；出廠值與範圍只在 src/shared/settings.ts。
CREATE TABLE setting (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL,
  updated_utc TEXT NOT NULL
) WITHOUT ROWID;

-- 平台執行狀態（不是廠商設定，不出現在控制台設定頁）：目前只有探測排程游標 probe.cursor（§6.2，超過單輪上限時才寫）。
CREATE TABLE ops_state (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL,
  updated_utc TEXT NOT NULL
) WITHOUT ROWID;

-- 探測目標：狀態放在同一列，只在狀態改變時寫（§6.2）。
CREATE TABLE probe_target (
  id TEXT PRIMARY KEY,
  name TEXT NOT NULL,
  url TEXT NOT NULL,
  interval_minutes INTEGER,            -- NULL＝沿用 probe.defaultIntervalMinutes
  enabled INTEGER NOT NULL DEFAULT 1,
  state TEXT NOT NULL DEFAULT 'unknown', -- unknown、up、down
  state_since_utc TEXT,
  last_error TEXT,
  created_utc TEXT NOT NULL
) WITHOUT ROWID;

-- 延遲樣本：每個目標最密每 5 分鐘一列，保留 retention.probeSampleDays。
CREATE TABLE probe_sample (
  target_id TEXT NOT NULL,
  sampled_utc TEXT NOT NULL,
  ok INTEGER NOT NULL,
  latency_ms INTEGER NOT NULL,
  error TEXT,
  PRIMARY KEY (target_id, sampled_utc)
) WITHOUT ROWID;

-- 每日彙總（UTC 日），保留 retention.probeDailyDays。
CREATE TABLE probe_daily (
  target_id TEXT NOT NULL,
  day TEXT NOT NULL,
  probes INTEGER NOT NULL,
  failures INTEGER NOT NULL,
  max_latency_ms INTEGER NOT NULL,
  median_latency_ms INTEGER NOT NULL,
  down_minutes INTEGER NOT NULL,
  PRIMARY KEY (target_id, day)
) WITHOUT ROWID;

-- 推播佇列：一則訊息、一個通道一列（§6.5）。
CREATE TABLE notify_outbox (
  id INTEGER PRIMARY KEY,
  dedupe_key TEXT NOT NULL,
  channel TEXT NOT NULL,                 -- telegram、email
  kind TEXT NOT NULL,                    -- probe、heartbeat、login、failover、digest、test
  subject TEXT NOT NULL,
  body TEXT NOT NULL,
  silent INTEGER NOT NULL DEFAULT 0,
  reply_to_key TEXT,                     -- 回覆哪一則（同通道的 dedupe_key）
  state TEXT NOT NULL DEFAULT 'pending', -- pending、sending、sent、failed、suppressed
  attempts INTEGER NOT NULL DEFAULT 0,
  next_attempt_utc TEXT NOT NULL,
  created_utc TEXT NOT NULL,
  sent_utc TEXT,
  message_ref TEXT,                      -- Telegram message_id，供回覆
  last_error TEXT,
  UNIQUE (dedupe_key, channel)
);
CREATE INDEX notify_outbox_due ON notify_outbox (state, next_attempt_utc);

-- 通道狀態：連續失敗、最近成功與失敗、每小時計數（§6.5 每小時上限與摘要）。
CREATE TABLE channel_state (
  channel TEXT PRIMARY KEY,
  consecutive_failures INTEGER NOT NULL DEFAULT 0,
  last_success_utc TEXT,
  last_failure_utc TEXT,
  hour_start_utc TEXT,
  hour_sent INTEGER NOT NULL DEFAULT 0,
  hour_suppressed INTEGER NOT NULL DEFAULT 0
) WITHOUT ROWID;

-- 控制台登入碼（§13.2.2）：只存 HMAC，不存明文碼與挑戰權杖。
CREATE TABLE console_login (
  challenge_hash TEXT PRIMARY KEY,
  code_mac TEXT NOT NULL,
  created_utc TEXT NOT NULL,
  attempts INTEGER NOT NULL DEFAULT 0,
  state TEXT NOT NULL,                   -- pending、used、voided、superseded、sendFailed
  channel TEXT                           -- telegram、email；送不出去時 NULL
);
CREATE INDEX console_login_created ON console_login (created_utc);

-- 控制台 session（§13.2.4）：只存權杖的 HMAC。
CREATE TABLE console_session (
  id_hash TEXT PRIMARY KEY,
  created_utc TEXT NOT NULL,
  last_seen_utc TEXT NOT NULL
) WITHOUT ROWID;

-- 控制台稽核（§13.2.7）。
CREATE TABLE console_audit (
  id INTEGER PRIMARY KEY,
  created_utc TEXT NOT NULL,
  actor TEXT NOT NULL,
  session_ref TEXT,
  action TEXT NOT NULL,
  target TEXT,
  summary TEXT
);
CREATE INDEX console_audit_created ON console_audit (created_utc);
