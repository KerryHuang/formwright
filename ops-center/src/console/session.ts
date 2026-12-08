// session 驗證（§13.2.4）：D1 只存權杖的 HMAC；逾時用目前的設定值即時算；最後使用時間最多每 5 分鐘寫一次。

import { loadSettings } from "../shared/settings";
import { HOUR, iso, MINUTE } from "../shared/util";
import type { ConsoleCtx, SessionInfo } from "./context";
import { sessionHash } from "./crypto";
import { clearCookie, error, readCookie, SESSION_COOKIE } from "./http";

/** 最後使用時間的合併寫入間隔（§17 技術限制）。 */
export const LAST_SEEN_WRITE_MS = 5 * MINUTE;

export async function authenticate(c: ConsoleCtx, req: Request): Promise<SessionInfo | Response> {
  const token = readCookie(req, SESSION_COOKIE);
  if (!token) return error("unauthorized", 401);
  const clear = { "set-cookie": clearCookie(SESSION_COOKIE) };
  // 設定不全：既有 cookie 也一律拒絕（算不出雜湊，§13.2.6）
  if (!c.key) return error("unauthorized", 401, {}, clear);
  const idHash = await sessionHash(c.key, token);
  const row = await c.db.first<{ created_utc: string; last_seen_utc: string }>(
    `SELECT created_utc, last_seen_utc FROM console_session WHERE id_hash = ?`, idHash,
  );
  if (!row) return error("unauthorized", 401, {}, clear);
  const settings = await loadSettings(c.db);
  const maxMs = settings.int("console.sessionMaxHours") * HOUR;
  const idleMs = Math.min(settings.int("console.sessionIdleMinutes") * MINUTE, maxMs);
  const now = c.rt.now();
  const lastSeen = Date.parse(row.last_seen_utc);
  // 逾時不刪列（每日 cron 清），401 不帶 D1 讀取以外的副作用（O3-AC09）
  if (now - Date.parse(row.created_utc) > maxMs || now - lastSeen > idleMs) {
    return error("sessionExpired", 401, {}, clear);
  }
  if (now - lastSeen > LAST_SEEN_WRITE_MS) {
    await c.db.run(`UPDATE console_session SET last_seen_utc = ? WHERE id_hash = ?`, iso(now), idHash);
  }
  return { idHash, ref: idHash.slice(0, 8) };
}
