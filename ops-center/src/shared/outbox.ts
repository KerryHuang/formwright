// 推播佇列（設計 §6.5）：先寫 notify_outbox，再送；失敗照 1、5、15、60 分鐘重試，最多 5 次；
// 第 5 次失敗改走另一個通道（互為備援）；每小時上限超過的併進下一個整點的摘要。

import type { Db, Stmt } from "./db";
import { type Channel, CHANNELS, sendEmail, sendTelegram, type SendResult } from "./channels";
import type { ChannelEnv, Runtime } from "./runtime";
import type { Settings } from "./settings";
import { hourStart, iso, MINUTE } from "./util";

/** 重試節奏（沿用產品 AlertLimits）：第 n 次失敗後等 RETRY_MINUTES[n-1] 分鐘；第 5 次失敗就標失敗。 */
export const RETRY_MINUTES = [1, 5, 15, 60] as const;
export const MAX_ATTEMPTS = RETRY_MINUTES.length + 1;
/** 每輪最多送幾則（§6.2 單輪上限，留 subrequest 給 D1）。 */
export const SEND_PER_ROUND = 10;
/** 送到一半當掉的列，多久後當成待送。 */
const STALE_SENDING_MS = 5 * MINUTE;

export type Kind = "probe" | "heartbeat" | "login" | "failover" | "digest" | "test";

export interface Message {
  dedupeKey: string;
  kind: Kind;
  subject: string;
  body: string;
  silent?: boolean;
  /** 回覆哪一則（同通道的 dedupe_key；只有 Telegram 會用）。 */
  replyToKey?: string;
}

/** 依推播規則決定通道（§6.5、O3-U9）；規則鍵不在設定裡的視為不推。 */
export function channelsFor(settings: Settings, ruleKey: string): Channel[] {
  const out: Channel[] = [];
  if (settings.rules("notify.telegramRules")[ruleKey] === true) out.push("telegram");
  if (settings.rules("notify.emailRules")[ruleKey] === true) out.push("email");
  return out;
}

/** 條件：只有 sql（含 ? 參數）成立時才寫入；用在同一批交易裡「取得轉換權才排推播」。 */
export interface Guard {
  sql: string;
  params: (string | number | null)[];
}

/** 新增推播列；同一個 dedupe_key＋通道只會有一列（INSERT OR IGNORE）。給 guard 時只在條件成立時寫。 */
export function enqueueStmts(db: Db, msg: Message, channels: readonly Channel[], now: number, guard?: Guard): Stmt[] {
  return channels.map((ch) =>
    db.stmt(
      `INSERT OR IGNORE INTO notify_outbox
         (dedupe_key, channel, kind, subject, body, silent, reply_to_key, state, attempts, next_attempt_utc, created_utc)
       SELECT ?, ?, ?, ?, ?, ?, ?, 'pending', 0, ?, ?${guard ? ` WHERE ${guard.sql}` : ""}`,
      msg.dedupeKey, ch, msg.kind, msg.subject, msg.body, msg.silent ? 1 : 0, msg.replyToKey ?? null, iso(now), iso(now),
      ...(guard?.params ?? []),
    ),
  );
}

interface OutboxRow {
  id: number;
  dedupe_key: string;
  channel: Channel;
  kind: Kind;
  subject: string;
  body: string;
  silent: number;
  reply_to_key: string | null;
  state: string;
  attempts: number;
  next_attempt_utc: string;
}

interface ChannelRow {
  channel: Channel;
  hour_start_utc: string | null;
  hour_sent: number;
  hour_suppressed: number;
}

export interface OutboxContext {
  db: Db;
  rt: Runtime;
  env: ChannelEnv;
  settings: Settings;
}

/** 掃佇列送出到期的列。cron 每分鐘呼叫；新增推播後也立即呼叫一次。 */
export async function processOutbox(c: OutboxContext): Promise<void> {
  const now = c.rt.now();
  const hour = iso(hourStart(now));
  const counters = await rollHour(c, now);

  const due = await c.db.all<OutboxRow>(
    `SELECT id, dedupe_key, channel, kind, subject, body, silent, reply_to_key, state, attempts, next_attempt_utc
       FROM notify_outbox
      WHERE (state = 'pending' AND next_attempt_utc <= ?) OR (state = 'sending' AND next_attempt_utc <= ?)
      ORDER BY id LIMIT ?`,
    iso(now), iso(now - STALE_SENDING_MS), SEND_PER_ROUND,
  );

  for (const row of due) {
    // 認領：條件更新，影響 1 列才送（cron 重疊或並行呼叫時不重送）
    const claimed = await c.db.run(
      `UPDATE notify_outbox SET state = 'sending', next_attempt_utc = ?
        WHERE id = ? AND state = ? AND next_attempt_utc = ?`,
      iso(now), row.id, row.state, row.next_attempt_utc,
    );
    if (claimed !== 1) continue;

    const limit = c.settings.int(row.channel === "telegram" ? "notify.telegramMaxPerHour" : "notify.emailMaxPerHour");
    const counter = counters.get(row.channel)!;
    // 登入安全通知與摘要本身不受上限（§13.2.8 不能關；摘要就是上限的出口）
    if (row.kind !== "login" && row.kind !== "digest" && counter.sent >= limit) {
      counter.suppressed++;
      await c.db.batch([
        c.db.stmt(`UPDATE notify_outbox SET state = 'suppressed' WHERE id = ?`, row.id),
        channelStmt(c.db, row.channel, hour, { suppressed: true }),
      ]);
      continue;
    }

    const result = await send(c, row);
    if (result.ok) {
      counter.sent++;
      await c.db.batch([
        c.db.stmt(
          `UPDATE notify_outbox SET state = 'sent', attempts = attempts + 1, sent_utc = ?, message_ref = ?, last_error = NULL WHERE id = ?`,
          iso(now), result.ref ?? null, row.id,
        ),
        channelStmt(c.db, row.channel, hour, { success: now }),
      ]);
      continue;
    }

    const attempts = row.attempts + 1;
    const stmts: Stmt[] = [channelStmt(c.db, row.channel, hour, { failure: now })];
    if (attempts >= MAX_ATTEMPTS) {
      stmts.push(c.db.stmt(
        `UPDATE notify_outbox SET state = 'failed', attempts = ?, last_error = ? WHERE id = ?`,
        attempts, result.error, row.id,
      ));
      // 互為備援：改走另一個通道告知（備援訊息本身失敗不再轉，避免來回）
      if (row.kind !== "failover") stmts.push(...enqueueStmts(c.db, failoverMessage(row), [other(row.channel)], now));
    } else {
      stmts.push(c.db.stmt(
        `UPDATE notify_outbox SET state = 'pending', attempts = ?, next_attempt_utc = ?, last_error = ? WHERE id = ?`,
        attempts, iso(now + RETRY_MINUTES[attempts - 1]! * MINUTE), result.error, row.id,
      ));
    }
    await c.db.batch(stmts);
  }
}

function other(ch: Channel): Channel {
  return ch === "telegram" ? "email" : "telegram";
}

function failoverMessage(row: OutboxRow): Message {
  const name = row.channel === "telegram" ? "Telegram" : "Email";
  return {
    dedupeKey: `failover:${row.id}`,
    kind: "failover",
    subject: `${name} 推播失敗：${row.subject}`,
    body: `${name} 推播連續 ${MAX_ATTEMPTS} 次送不出去，改由這個通道通知。原訊息：\n\n${row.body}`,
  };
}

async function send(c: OutboxContext, row: OutboxRow): Promise<SendResult> {
  if (row.channel === "email") return sendEmail(c.rt, c.env, { subject: row.subject, text: row.body });
  let replyTo: string | undefined;
  if (row.reply_to_key) {
    const orig = await c.db.first<{ message_ref: string | null }>(
      `SELECT message_ref FROM notify_outbox WHERE dedupe_key = ? AND channel = 'telegram'`, row.reply_to_key,
    );
    replyTo = orig?.message_ref ?? undefined;
  }
  return sendTelegram(c.rt, c.env, { text: row.body, silent: row.silent === 1, replyToMessageId: replyTo });
}

/**
 * 每小時計數換小時：上一個小時有被上限擋下的，排一則摘要「過去一小時另有 N 則」。
 * 閒置的通道不寫（計數過期就當 0）。
 */
async function rollHour(c: OutboxContext, now: number): Promise<Map<Channel, { sent: number; suppressed: number }>> {
  const hour = iso(hourStart(now));
  const rows = await c.db.all<ChannelRow>(
    `SELECT channel, hour_start_utc, hour_sent, hour_suppressed FROM channel_state`,
  );
  const counters = new Map<Channel, { sent: number; suppressed: number }>();
  const stmts: Stmt[] = [];
  for (const ch of CHANNELS) {
    const r = rows.find((x) => x.channel === ch);
    if (r && r.hour_start_utc === hour) {
      counters.set(ch, { sent: r.hour_sent, suppressed: r.hour_suppressed });
      continue;
    }
    counters.set(ch, { sent: 0, suppressed: 0 });
    if (!r || (r.hour_sent === 0 && r.hour_suppressed === 0)) continue;
    if (r.hour_suppressed > 0) {
      stmts.push(...enqueueStmts(c.db, {
        dedupeKey: `digest:${ch}:${r.hour_start_utc}`,
        kind: "digest",
        subject: `過去一小時另有 ${r.hour_suppressed} 則推播`,
        body: `過去一小時另有 ${r.hour_suppressed} 則推播因每小時上限沒有送出，請到控制台查看。`,
        silent: true,
      }, [ch], now));
    }
    stmts.push(c.db.stmt(
      `UPDATE channel_state SET hour_start_utc = ?, hour_sent = 0, hour_suppressed = 0 WHERE channel = ?`, hour, ch,
    ));
  }
  await c.db.batch(stmts);
  return counters;
}

function channelStmt(
  db: Db,
  ch: Channel,
  hour: string,
  e: { success?: number; failure?: number; suppressed?: boolean },
): Stmt {
  if (e.success != null) {
    return db.stmt(
      `INSERT INTO channel_state (channel, consecutive_failures, last_success_utc, hour_start_utc, hour_sent, hour_suppressed)
       VALUES (?1, 0, ?2, ?3, 1, 0)
       ON CONFLICT(channel) DO UPDATE SET
         consecutive_failures = 0,
         last_success_utc = ?2,
         hour_sent = CASE WHEN hour_start_utc = ?3 THEN hour_sent + 1 ELSE 1 END,
         hour_suppressed = CASE WHEN hour_start_utc = ?3 THEN hour_suppressed ELSE 0 END,
         hour_start_utc = ?3`,
      ch, iso(e.success), hour,
    );
  }
  if (e.failure != null) {
    return db.stmt(
      `INSERT INTO channel_state (channel, consecutive_failures, last_failure_utc) VALUES (?1, 1, ?2)
       ON CONFLICT(channel) DO UPDATE SET consecutive_failures = consecutive_failures + 1, last_failure_utc = ?2`,
      ch, iso(e.failure),
    );
  }
  return db.stmt(
    `INSERT INTO channel_state (channel, hour_start_utc, hour_sent, hour_suppressed) VALUES (?1, ?2, 0, 1)
     ON CONFLICT(channel) DO UPDATE SET
       hour_suppressed = CASE WHEN hour_start_utc = ?2 THEN hour_suppressed + 1 ELSE 1 END,
       hour_sent = CASE WHEN hour_start_utc = ?2 THEN hour_sent ELSE 0 END,
       hour_start_utc = ?2`,
    ch, hour,
  );
}
