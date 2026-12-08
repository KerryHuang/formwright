// 控制台的回應、cookie、稽核小工具。錯誤回應只有代碼（§13.2.1 第 4 點）。

import type { Db, Param, Stmt } from "../shared/db";
import { iso } from "../shared/util";

export const SESSION_COOKIE = "__Host-fw_console";
export const LOGIN_COOKIE = "__Host-fw_login";

export function json(body: unknown, status = 200, headers: HeadersInit = {}): Response {
  const h = new Headers(headers);
  h.set("content-type", "application/json; charset=utf-8");
  h.set("cache-control", "no-store");
  return new Response(body === null ? null : JSON.stringify(body), { status, headers: h });
}

export function error(code: string, status: number, extra: Record<string, unknown> = {}, headers: HeadersInit = {}): Response {
  return json({ code, ...extra }, status, headers);
}

/** `__Host-` 前綴：瀏覽器只收 Secure、Path=/、沒有 Domain 的同名 cookie（§13.2.4，O3-T24）。 */
export function setCookie(name: string, value: string, maxAgeSeconds: number): string {
  return `${name}=${value}; HttpOnly; Secure; SameSite=Strict; Path=/; Max-Age=${maxAgeSeconds}`;
}

export function clearCookie(name: string): string {
  return setCookie(name, "", 0);
}

export function readCookie(req: Request, name: string): string | null {
  const header = req.headers.get("cookie");
  if (!header) return null;
  for (const part of header.split(";")) {
    const i = part.indexOf("=");
    if (i < 0) continue;
    if (part.slice(0, i).trim() === name) return part.slice(i + 1).trim() || null;
  }
  return null;
}

export interface AuditEntry {
  actor: "vendor" | "anonymous";
  sessionRef: string | null;
  action: string;
  target?: string | null;
  summary?: string | null;
}

export function auditStmt(db: Db, now: number, e: AuditEntry): Stmt {
  return db.stmt(
    `INSERT INTO console_audit (created_utc, actor, session_ref, action, target, summary) VALUES (?, ?, ?, ?, ?, ?)`,
    iso(now), e.actor, e.sessionRef, e.action, e.target ?? null, e.summary ?? null,
  );
}

/**
 * 條件稽核：只有 whereSql 成立時才寫（INSERT … SELECT … WHERE）。和資料變更放同一批、排在變更之前，
 * 條件用變更前的狀態判斷（例如「目標還不存在」「目標存在」），重複新增或不存在的目標就不留稽核。
 * summarySql 給的話以 SQL 運算式算摘要（例如變更前的列數），取代 e.summary。
 */
export function auditStmtIf(
  db: Db,
  now: number,
  e: AuditEntry,
  whereSql: string,
  whereParams: Param[],
  summarySql?: string,
): Stmt {
  return db.stmt(
    `INSERT INTO console_audit (created_utc, actor, session_ref, action, target, summary)
     SELECT ?, ?, ?, ?, ?, ${summarySql ?? "?"} WHERE ${whereSql}`,
    iso(now), e.actor, e.sessionRef, e.action, e.target ?? null, ...(summarySql ? [] : [e.summary ?? null]), ...whereParams,
  );
}
