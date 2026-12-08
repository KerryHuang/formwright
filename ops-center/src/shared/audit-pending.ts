// 跨 D1 的稽核待送（審查 M8）：ops_anon 的異動與待送紀錄同一個 batch 寫入，再補送到 ops_core 的 console_audit。
// 識別：每筆待送在建立時產生 UUID（event_id），不會重用；core 以 event_id 的唯一索引去重、刪待送也只比對 event_id，
// 所以「core 寫成功但刪待送失敗」重送只留一筆，並行補送也不會誤刪別筆（審查 M8 r2）。

import type { Db, Param, Stmt } from "./db";
import { iso } from "./util";
import type { AuditEntry } from "../console/http";

/** 條件待送：和異動放同一批、排在異動之前，條件用異動前的狀態判斷（沿用 auditStmtIf 的做法）。 */
export function pendingAuditStmtIf(anon: Db, now: number, e: AuditEntry, whereSql: string, whereParams: Param[]): Stmt {
  return anon.stmt(
    `INSERT INTO audit_pending (event_id, created_utc, actor, session_ref, action, target, summary)
     SELECT ?, ?, ?, ?, ?, ?, ? WHERE ${whereSql}`,
    crypto.randomUUID(), iso(now), e.actor, e.sessionRef, e.action, e.target ?? null, e.summary ?? null, ...whereParams,
  );
}

interface PendingRow {
  event_id: string;
  created_utc: string;
  actor: string;
  session_ref: string | null;
  action: string;
  target: string | null;
  summary: string | null;
}

const FLUSH_LIMIT = 50;

/** 把待送的稽核寫進 core 並刪掉待送；任何一步出錯就停（下次再補），不丟例外給呼叫端以外的人決定。回傳這次送出幾筆。 */
export async function flushPendingAudits(core: Db, anon: Db): Promise<number> {
  const rows = await anon.all<PendingRow>(
    `SELECT event_id, created_utc, actor, session_ref, action, target, summary FROM audit_pending ORDER BY created_utc, event_id LIMIT ?`,
    FLUSH_LIMIT,
  );
  let sent = 0;
  for (const r of rows) {
    await core.run(
      `INSERT INTO console_audit (event_id, created_utc, actor, session_ref, action, target, summary)
       VALUES (?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT (event_id) WHERE event_id IS NOT NULL DO NOTHING`,
      r.event_id, r.created_utc, r.actor, r.session_ref, r.action, r.target, r.summary,
    );
    await anon.run(`DELETE FROM audit_pending WHERE event_id = ?`, r.event_id);
    sent++;
  }
  return sent;
}

/** 請求內的補送：失敗不影響已提交的異動（紀錄還在待送，之後補）。 */
export async function flushPendingAuditsQuietly(core: Db, anon: Db): Promise<void> {
  try {
    await flushPendingAudits(core, anon);
  } catch {
    // 待送紀錄還在 ops_anon，下一次請求或每分鐘 cron 會再送
  }
}
