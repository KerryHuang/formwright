// 推播佇列（設計 §6.5）：先寫 notify_outbox，再送；失敗照 1、5、15、60 分鐘重試，最多 5 次；
// 第 5 次失敗改走另一個通道（互為備援）；每小時上限超過的併進下一個整點的摘要。
// 雲端事件的推播送出前重查事件狀態，過時的標 canceled 不送（#283）。

import type { Db, Param, Stmt } from "./db";
import { type Channel, sendEmail, sendTelegram, type SendResult } from "./channels";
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

export type Kind = "probe" | "heartbeat" | "login" | "failover" | "digest" | "test" | "anon" | "incident" | "push";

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

/**
 * 雲端事件推播的 dedupe_key（§6.5：實例:指紋:轉換:重開次數:這次開啟的時間；升級另帶嚴重度，同一次開啟可以升兩級）。
 * 重開次數由產品給，事件從快照消失後再出現時不一定會加；少了開啟時間，新提醒會撞到上一次開啟留下的列而寫不進去。
 */
export const incidentKey = (inst: string, fp: string, transition: string, reopen: number, openedUtc: string, extra?: string) =>
  `inc:${inst}:${fp}:${transition}:${reopen}:${openedUtc}${extra ? `:${extra}` : ""}`;

/** 和 incidentKey 成對：實例編號不含冒號、指紋是 16 位十六進位；最後一組是升級後的嚴重度。 */
const INCIDENT_KEY_RE = /^inc:([^:]+):([0-9a-f]{16}):([a-z]+):.*?(?::(warning|critical))?$/;
const SEVERITIES = ["info", "warning", "critical"];

/**
 * 雲端事件的推播現在還該不該送（§6.5「送出前重查」）；null＝不是雲端事件的推播，照送。
 * 以排入時間對照事件現況：排入之後結案、消失、被廠商確認，或結案後又重開（opened_utc 重算）的提醒都過時。
 * 「已結案」則要事件現在仍是結案。
 * 升級另看確認當下的嚴重度：排入時間是推送請求開始的時間，處理途中廠商確認的可能還是升級前的嚴重度，
 * 那樣的確認不算看過這次升級，照送（事件之後又降級的除外）。
 * 不比對重開次數：產品在兩次推送之間結案又重開時，維運中心只更新次數、不另推，比對次數會讓這件事件一則都沒送到。
 */
function stillDue(key: string, createdUtc: string): Guard | null {
  const m = INCIDENT_KEY_RE.exec(key);
  if (!m) return null;
  const [, inst, fp, transition, raisedTo] = m as unknown as [string, string, string, string, string | undefined];
  const base = `SELECT 1 FROM incident i WHERE i.instance_id = ? AND i.fingerprint = ? AND i.opened_utc <= ?`;
  if (transition === "resolved") return { sql: `EXISTS (${base} AND i.status = 'resolved')`, params: [inst, fp, createdUtc] };
  const params: Param[] = [inst, fp, createdUtc, createdUtc];
  let ackedLower = "";
  if (transition === "escalated" && raisedTo) {
    const levels = JSON.stringify(SEVERITIES.slice(SEVERITIES.indexOf(raisedTo)));
    ackedLower = ` OR (i.severity IN (SELECT value FROM json_each(?)) AND NOT EXISTS (
      SELECT 1 FROM incident_history h WHERE h.instance_id = i.instance_id AND h.fingerprint = i.fingerprint AND h.transition = 'vendorAck'
         AND h.created_utc = i.vendor_ack_utc AND h.severity IN (SELECT value FROM json_each(?))))`;
    params.push(levels, levels);
  }
  return { sql: `EXISTS (${base} AND i.status != 'resolved' AND (i.vendor_ack_utc IS NULL OR i.vendor_ack_utc <= ?${ackedLower}))`, params };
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
  /** 判斷過時用的 dedupe_key 與排入時間：備援訊息取原訊息的，其他取自己的。 */
  origin_key: string;
  origin_created_utc: string;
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
  await rollHour(c, now);

  const due = await c.db.all<OutboxRow>(
    `SELECT o.id, o.dedupe_key, o.channel, o.kind, o.subject, o.body, o.silent, o.reply_to_key, o.state, o.attempts, o.next_attempt_utc,
            COALESCE(src.dedupe_key, o.dedupe_key) AS origin_key, COALESCE(src.created_utc, o.created_utc) AS origin_created_utc
       FROM notify_outbox o
       LEFT JOIN notify_outbox src ON o.kind = 'failover' AND src.id = CAST(substr(o.dedupe_key, ${FAILOVER_PREFIX.length + 1}) AS INTEGER)
      WHERE (o.state = 'pending' AND o.next_attempt_utc <= ?) OR (o.state = 'sending' AND o.next_attempt_utc <= ?)
      ORDER BY o.id LIMIT ?`,
    iso(now), iso(now - STALE_SENDING_MS), SEND_PER_ROUND,
  );

  for (const row of due) {
    // 認領：條件更新，回傳 1 列才送（cron 重疊或並行呼叫時不重送）。過時的提醒在同一個陳述式改成 canceled：
    // 重查與認領之間沒有空隙，也不多一次 D1 查詢（每次呼叫上限 50 次，§6.2）
    const valid = stillDue(row.origin_key, row.origin_created_utc);
    const params: Param[] = [...(valid?.params ?? []), iso(now), row.id, row.state, row.next_attempt_utc];
    const claimed = await c.db.all<{ state: string }>(
      `UPDATE notify_outbox SET state = ${valid ? `CASE WHEN ${valid.sql} THEN 'sending' ELSE 'canceled' END` : "'sending'"}, next_attempt_utc = ?
        WHERE id = ? AND state = ? AND next_attempt_utc = ? RETURNING state`,
      ...params,
    );
    if (claimed[0]?.state !== "sending") continue;

    // 登入安全通知與摘要本身不受上限（§13.2.8 不能關；摘要就是上限的出口），送出後才計數
    const exempt = row.kind === "login" || row.kind === "digest";
    let countedHour = hour; // 預留實際記在哪一個小時（資料庫較新時是資料庫的小時）
    if (!exempt) {
      const limit = c.settings.int(row.channel === "telegram" ? "notify.telegramMaxPerHour" : "notify.emailMaxPerHour");
      // 原子預留額度：在 D1 以條件更新把計數 +1，回傳列才送；並行的另一路看得到這次預留。
      // 資料庫的小時比這次呼叫新（呼叫跨過整點）時，以資料庫的小時重新判定，不當成額度用盡。
      const reserved = await c.db.all<{ hour_start_utc: string }>(reserveSql, row.channel, hour, limit);
      if (reserved.length !== 1) {
        await c.db.batch([
          c.db.stmt(`UPDATE notify_outbox SET state = 'suppressed' WHERE id = ?`, row.id),
          channelStmt(c.db, row.channel, hour, { suppressed: true }),
        ]);
        continue;
      }
      countedHour = reserved[0]!.hour_start_utc;
    }

    const result = await send(c, row);
    if (result.ok) {
      await c.db.batch([
        c.db.stmt(
          `UPDATE notify_outbox SET state = 'sent', attempts = attempts + 1, sent_utc = ?, message_ref = ?, last_error = NULL WHERE id = ?`,
          iso(now), result.ref ?? null, row.id,
        ),
        channelStmt(c.db, row.channel, hour, { success: now, count: exempt }),
      ]);
      continue;
    }

    const attempts = row.attempts + 1;
    const stmts: Stmt[] = [channelStmt(c.db, row.channel, hour, { failure: now })];
    // 沒送出去：退回預留的額度（只退同一小時的）
    if (!exempt) {
      stmts.push(c.db.stmt(
        `UPDATE channel_state SET hour_sent = hour_sent - 1 WHERE channel = ? AND hour_start_utc = ? AND hour_sent > 0`, row.channel, countedHour,
      ));
    }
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

/**
 * 小時計數只能往前換（所有寫 hour_start_utc／hour_sent／hour_suppressed 的路徑共用）：
 * 資料庫的小時比參數新或相同 → 計在資料庫的小時；比參數舊或沒有 → 換成參數的小時、計數從頭算。
 * 跨過整點的舊呼叫因此不會把新小時的計數清掉或倒退回舊小時（審查 M5）。
 */
const SAME_OR_NEWER = (p: string) => `hour_start_utc >= ${p}`;
const ADVANCE_HOUR = (p: string) => `hour_start_utc = CASE WHEN ${SAME_OR_NEWER(p)} THEN hour_start_utc ELSE ${p} END`;

/**
 * 預留一則額度（?1 通道、?2 這次呼叫的整點、?3 上限）：計在「資料庫的小時與 ?2 較新的那個」，
 * 該小時未達上限才 +1，回傳實際計數的小時；達上限時不回傳列。沒有列就新增。
 */
const reserveSql = `INSERT INTO channel_state (channel, consecutive_failures, hour_start_utc, hour_sent, hour_suppressed)
  VALUES (?1, 0, ?2, 1, 0)
  ON CONFLICT(channel) DO UPDATE SET
    hour_sent = CASE WHEN ${SAME_OR_NEWER("?2")} THEN hour_sent + 1 ELSE 1 END,
    hour_suppressed = CASE WHEN ${SAME_OR_NEWER("?2")} THEN hour_suppressed ELSE 0 END,
    ${ADVANCE_HOUR("?2")}
  WHERE hour_start_utc IS NULL OR hour_start_utc < ?2 OR hour_sent < ?3
  RETURNING hour_start_utc`;

function other(ch: Channel): Channel {
  return ch === "telegram" ? "email" : "telegram";
}

/** 備援訊息的 dedupe_key 是前綴＋原訊息的 id。 */
const FAILOVER_PREFIX = "failover:";

function failoverMessage(row: OutboxRow): Message {
  const name = row.channel === "telegram" ? "Telegram" : "Email";
  return {
    dedupeKey: `${FAILOVER_PREFIX}${row.id}`,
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
 * 閒置的通道不寫（計數過期就當 0，預留時從 1 開始）。重設與摘要都以「整點仍是讀到的舊值」為條件，
 * 並行的另一路已換過小時並開始計數時，這一路不會把計數清掉、也不重排摘要。
 */
async function rollHour(c: OutboxContext, now: number): Promise<void> {
  const hour = iso(hourStart(now));
  const rows = await c.db.all<ChannelRow>(
    `SELECT channel, hour_start_utc, hour_sent, hour_suppressed FROM channel_state`,
  );
  const stmts: Stmt[] = [];
  for (const r of rows) {
    // 只往前換：資料庫已是這個小時或更新（另一路的時鐘較新）就不動
    if (r.hour_start_utc !== null && r.hour_start_utc >= hour) continue;
    if (r.hour_sent === 0 && r.hour_suppressed === 0) continue;
    const stillOld: Guard = {
      sql: `EXISTS (SELECT 1 FROM channel_state WHERE channel = ? AND hour_start_utc IS ?)`,
      params: [r.channel, r.hour_start_utc],
    };
    if (r.hour_suppressed > 0) {
      stmts.push(...enqueueStmts(c.db, {
        dedupeKey: `digest:${r.channel}:${r.hour_start_utc}`,
        kind: "digest",
        subject: `過去一小時另有 ${r.hour_suppressed} 則推播`,
        body: `過去一小時另有 ${r.hour_suppressed} 則推播因每小時上限沒有送出，請到控制台查看。`,
        silent: true,
      }, [r.channel], now, stillOld));
    }
    stmts.push(c.db.stmt(
      `UPDATE channel_state SET hour_start_utc = ?1, hour_sent = 0, hour_suppressed = 0
        WHERE channel = ?2 AND hour_start_utc IS ?3 AND (hour_start_utc IS NULL OR hour_start_utc < ?1)`,
      hour, r.channel, r.hour_start_utc,
    ));
  }
  await c.db.batch(stmts);
}

function channelStmt(
  db: Db,
  ch: Channel,
  hour: string,
  e: { success?: number; failure?: number; suppressed?: boolean; count?: boolean },
): Stmt {
  if (e.success != null && !e.count) {
    // 一般推播的計數已在預留時加過，這裡只記通道健康
    return db.stmt(
      `INSERT INTO channel_state (channel, consecutive_failures, last_success_utc) VALUES (?1, 0, ?2)
       ON CONFLICT(channel) DO UPDATE SET consecutive_failures = 0, last_success_utc = ?2`,
      ch, iso(e.success),
    );
  }
  if (e.success != null) {
    return db.stmt(
      `INSERT INTO channel_state (channel, consecutive_failures, last_success_utc, hour_start_utc, hour_sent, hour_suppressed)
       VALUES (?1, 0, ?2, ?3, 1, 0)
       ON CONFLICT(channel) DO UPDATE SET
         consecutive_failures = 0,
         last_success_utc = ?2,
         hour_sent = CASE WHEN ${SAME_OR_NEWER("?3")} THEN hour_sent + 1 ELSE 1 END,
         hour_suppressed = CASE WHEN ${SAME_OR_NEWER("?3")} THEN hour_suppressed ELSE 0 END,
         ${ADVANCE_HOUR("?3")}`,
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
       hour_suppressed = CASE WHEN ${SAME_OR_NEWER("?2")} THEN hour_suppressed + 1 ELSE 1 END,
       hour_sent = CASE WHEN ${SAME_OR_NEWER("?2")} THEN hour_sent ELSE 0 END,
       ${ADVANCE_HOUR("?2")}`,
    ch, hour,
  );
}
