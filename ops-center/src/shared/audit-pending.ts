// 跨 D1 的稽核待送（審查 M8）：ops_anon 的異動與待送紀錄同一個 batch 寫入，再補送到 ops_core 的 console_audit。
// 去重：補送前先看 core 是否已有同一筆（時間、行為人、session、行為、目標、摘要全相同），所以「core 寫成功但刪待送失敗」重送也只留一筆。

import type { Db, Param, Stmt } from "./db";
import { iso } from "./util";
import type { AuditEntry } from "../console/http";

/** 條件待送：和異動放同一批、排在異動之前，條件用異動前的狀態判斷（沿用 auditStmtIf 的做法）。 */
export function pendingAuditStmtIf(anon: Db, now: number, e: AuditEntry, whereSql: string, whereParams: Param[]): Stmt {
  return anon.stmt(
    `INSERT INTO audit_pending (created_utc, actor, session_ref, action, target, summary)
     SELECT ?, ?, ?, ?, ?, ? WHERE ${whereSql}`,
    iso(now), e.actor, e.sessionRef, e.action, e.target ?? null, e.summary ?? null, ...whereParams,
  );
}

interface PendingRow {
  id: number;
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
    `SELECT id, created_utc, actor, session_ref, action, target, summary FROM audit_pending ORDER BY id LIMIT ?`, FLUSH_LIMIT,
  );
  let sent = 0;
  for (const r of rows) {
    await core.run(
      `INSERT INTO console_audit (created_utc, actor, session_ref, action, target, summary)
       SELECT ?1, ?2, ?3, ?4, ?5, ?6
        WHERE NOT EXISTS (SELECT 1 FROM console_audit WHERE created_utc = ?1 AND actor = ?2 AND session_ref IS ?3
                            AND action = ?4 AND target IS ?5 AND summary IS ?6)`,
      r.created_utc, r.actor, r.session_ref, r.action, r.target, r.summary,
    );
    await anon.run(`DELETE FROM audit_pending WHERE id = ?`, r.id);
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
