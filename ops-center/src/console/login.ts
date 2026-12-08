// 控制台登入（§13.2.1–§13.2.8）：Telegram 一次性登入碼換 session。
// 登入碼只送 TELEGRAM_CHAT_ID（備援只寄 VENDOR_ALERT_EMAIL），請求 body 一律忽略；回應、log、稽核都不含碼。

import { emailConfigured, sendEmail, sendTelegram } from "../shared/channels";
import type { Db } from "../shared/db";
import { enqueueStmts, type Message, processOutbox } from "../shared/outbox";
import { loadSettings, type Settings } from "../shared/settings";
import { HOUR, iso, MINUTE, base64url, randomBytes } from "../shared/util";
import type { ConsoleCtx, SessionInfo } from "./context";
import { challengeHash, codeMac, displayCode, generateCode, normalizeCode, sameHash, sessionHash } from "./crypto";
import { auditStmt, auditStmtIf, clearCookie, error, json, LOGIN_COOKIE, readCookie, SESSION_COOKIE, setCookie } from "./http";

/** 登入相關推播只走 Telegram（§13.2.8 的表），不受 notify.telegramRules 影響。 */
function notifyLogin(c: ConsoleCtx, msg: Omit<Message, "kind">, now: number): Promise<number[]> {
  return c.db.batch(enqueueStmts(c.db, { ...msg, kind: "login" }, ["telegram"], now));
}

async function flush(c: ConsoleCtx, settings: Settings): Promise<void> {
  c.waitUntil(processOutbox({ db: c.db, rt: c.rt, env: c.env, settings }));
}

async function settingsOr503(c: ConsoleCtx): Promise<Settings | Response> {
  try {
    return await loadSettings(c.db);
  } catch {
    // 讀廠商設定失敗不用出廠值硬跑（§13.2.6）
    return error("unavailable", 503);
  }
}

interface Window {
  last: number | null;
  earliest: number | null;
  count: number;
}

async function loginWindow(db: Db, now: number): Promise<Window> {
  const rows = await db.all<{ created_utc: string }>(
    `SELECT created_utc FROM console_login WHERE created_utc > ? ORDER BY created_utc`, iso(now - HOUR),
  );
  return {
    count: rows.length,
    earliest: rows.length ? Date.parse(rows[0]!.created_utc) : null,
    last: rows.length ? Date.parse(rows[rows.length - 1]!.created_utc) : null,
  };
}

/** 429：太快（不寫 D1）或撞到每小時上限（同一小時第一次撞到時稽核＋一般推播）。 */
async function rateLimited(c: ConsoleCtx, s: Settings, w: Window, now: number): Promise<Response | null> {
  const minMs = s.int("console.loginCodeMinIntervalSeconds") * 1000;
  if (w.last != null && now - w.last < minMs) {
    const retry = Math.max(1, Math.ceil((w.last + minMs - now) / 1000));
    return error("codeTooSoon", 429, {}, { "retry-after": String(retry) });
  }
  if (w.count >= s.int("console.loginCodesPerHour") && w.earliest != null) {
    const retry = Math.max(1, Math.ceil((w.earliest + HOUR - now) / 1000));
    const [inserted] = await notifyLogin(c, {
      dedupeKey: `login:rateLimited:${iso(w.earliest)}`,
      subject: "控制台登入碼達每小時上限",
      body: `⚠️ 控制台登入碼已達每小時上限（${w.count} 組）。不是你按的：有人在打登入頁。已登入的 session 不受影響。`,
    }, now);
    if (inserted === 1) {
      await c.db.batch([auditStmt(c.db, now, { actor: "anonymous", sessionRef: null, action: "login.rateLimited", summary: `count=${w.count}` })]);
      await flush(c, s);
    }
    return error("codeHourlyLimit", 429, {}, { "retry-after": String(retry) });
  }
  return null;
}

export async function requestCode(c: ConsoleCtx): Promise<Response> {
  const key = c.key!;
  const s = await settingsOr503(c);
  if (s instanceof Response) return s;
  const now = c.rt.now();
  const limited = await rateLimited(c, s, await loginWindow(c.db, now), now);
  if (limited) return limited;

  const ttlMin = s.int("console.loginCodeTtlMinutes");
  const token = base64url(randomBytes(32));
  const code = generateCode();
  const ch = await challengeHash(key, token);
  const cm = await codeMac(key, ch, code);

  // 條件寫入：間隔與每小時上限在同一個交易裡再判斷一次，並行請求繞不過（§13.2.3）
  const guard = `NOT EXISTS (SELECT 1 FROM console_login WHERE created_utc > ?)
                 AND (SELECT COUNT(*) FROM console_login WHERE created_utc > ?) < ?`;
  const gp = [iso(now - s.int("console.loginCodeMinIntervalSeconds") * 1000), iso(now - HOUR), s.int("console.loginCodesPerHour")];
  const [, inserted] = await c.db.batch([
    c.db.stmt(`UPDATE console_login SET state = 'superseded' WHERE state = 'pending' AND ${guard}`, ...gp),
    c.db.stmt(
      `INSERT INTO console_login (challenge_hash, code_mac, created_utc, attempts, state, channel)
       SELECT ?, ?, ?, 0, 'pending', NULL WHERE ${guard}`,
      ch, cm, iso(now), ...gp,
    ),
    c.db.stmt(
      `INSERT INTO console_audit (created_utc, actor, session_ref, action) SELECT ?, 'anonymous', ?, 'login.codeRequested'
        WHERE EXISTS (SELECT 1 FROM console_login WHERE challenge_hash = ? AND created_utc = ?)`,
      iso(now), ch.slice(0, 8), ch, iso(now),
    ),
  ]);
  if (inserted !== 1) {
    return (await rateLimited(c, s, await loginWindow(c.db, now), now)) ?? error("codeTooSoon", 429, {}, { "retry-after": "1" });
  }

  const text =
    `🔐 控制台登入碼 ${displayCode(code)}，${ttlMin} 分鐘內有效、只能用一次。` +
    `不是你按的就不要輸入：有人打開了登入頁。`;
  let channel: "telegram" | "email" | null = null;
  if ((await sendTelegram(c.rt, c.env, { text, silent: false })).ok) {
    channel = "telegram";
  } else if (c.env.CONSOLE_LOGIN_EMAIL_FALLBACK === "on" && emailConfigured(c.env)) {
    if ((await sendEmail(c.rt, c.env, { subject: "Formwright 維運中心控制台登入碼", text })).ok) channel = "email";
  }

  if (!channel) {
    await c.db.batch([
      c.db.stmt(`UPDATE console_login SET state = 'sendFailed' WHERE challenge_hash = ?`, ch),
      auditStmt(c.db, now, { actor: "anonymous", sessionRef: ch.slice(0, 8), action: "login.codeSendFailed" }),
    ]);
    return error("codeNotSent", 502);
  }
  await c.db.run(`UPDATE console_login SET channel = ? WHERE challenge_hash = ?`, channel, ch);
  return json({ sent: channel, expiresUtc: iso(now + ttlMin * MINUTE) }, 202, {
    "set-cookie": setCookie(LOGIN_COOKIE, token, ttlMin * 60),
  });
}

const invalid = () => error("codeInvalid", 401);

export async function verifyCode(c: ConsoleCtx, req: Request): Promise<Response> {
  const key = c.key!;
  const s = await settingsOr503(c);
  if (s instanceof Response) return s;
  const body = (await req.json().catch(() => null)) as { code?: unknown } | null;
  const code = normalizeCode(body?.code);
  if (!code) return error("codeFormat", 400); // 不扣次數、不寫 D1
  const now = c.rt.now();

  const fail = async (reason: string, ref: string | null, extra: ReturnType<typeof auditStmt>[] = []) => {
    await c.db.batch([
      auditStmt(c.db, now, { actor: "anonymous", sessionRef: ref, action: "login.failed", summary: reason }),
      ...extra,
    ]);
    return invalid();
  };

  const token = readCookie(req, LOGIN_COOKIE);
  if (!token) return fail("noChallenge", null);
  const ch = await challengeHash(key, token);
  const ref = ch.slice(0, 8);
  const row = await c.db.first<{ code_mac: string; created_utc: string; state: string }>(
    `SELECT code_mac, created_utc, state FROM console_login WHERE challenge_hash = ?`, ch,
  );
  if (!row) return fail("noChallenge", ref);
  if (row.state !== "pending") return fail(row.state, ref);
  if (now - Date.parse(row.created_utc) > s.int("console.loginCodeTtlMinutes") * MINUTE) return fail("expired", ref);

  // 先扣次數再比對：並行猜測也不會超過上限（O3-T23）
  const maxAttempts = s.int("console.loginCodeMaxAttempts");
  const counted = await c.db.all<{ attempts: number }>(
    `UPDATE console_login SET attempts = attempts + 1 WHERE challenge_hash = ? AND state = 'pending' AND attempts < ? RETURNING attempts`,
    ch, maxAttempts,
  );
  if (counted.length === 0) return fail("voided", ref);

  if (!sameHash(await codeMac(key, ch, code), row.code_mac)) {
    const attempts = counted[0]!.attempts;
    if (attempts < maxAttempts) return fail("wrong", ref);
    const voided = await c.db.run(`UPDATE console_login SET state = 'voided' WHERE challenge_hash = ? AND state = 'pending'`, ch);
    if (voided === 1) {
      await notifyLogin(c, {
        dedupeKey: `login:voided:${ch}`,
        subject: "控制台登入碼已作廢",
        body: `⚠️ 一組控制台登入碼錯誤 ${maxAttempts} 次，已作廢（挑戰 ${ref}）。不是你輸入的：有人在猜碼。`,
      }, now);
      await flush(c, s);
      return fail("wrong", ref, [auditStmt(c.db, now, { actor: "anonymous", sessionRef: ref, action: "login.codeVoided" })]);
    }
    return fail("wrong", ref);
  }

  // 用掉：條件更新影響 1 列才算（擋並行重放）
  const used = await c.db.run(`UPDATE console_login SET state = 'used' WHERE challenge_hash = ? AND state = 'pending'`, ch);
  if (used !== 1) return fail("used", ref);

  const sessionToken = base64url(randomBytes(32));
  const idHash = await sessionHash(key, sessionToken);
  const session: SessionInfo = { idHash, ref: idHash.slice(0, 8) };
  await c.db.batch([
    c.db.stmt(`INSERT INTO console_session (id_hash, created_utc, last_seen_utc) VALUES (?, ?, ?)`, idHash, iso(now), iso(now)),
    c.db.stmt(
      `DELETE FROM console_session WHERE id_hash IN
         (SELECT id_hash FROM console_session ORDER BY last_seen_utc DESC, created_utc DESC LIMIT -1 OFFSET ?)`,
      s.int("console.maxSessions"),
    ),
    auditStmt(c.db, now, { actor: "vendor", sessionRef: session.ref, action: "login.success" }),
  ]);
  await notifyLogin(c, {
    dedupeKey: `login:success:${idHash}`,
    subject: "控制台已登入",
    body: `控制台已登入（session ${session.ref}）`,
    silent: true,
  }, now);
  await flush(c, s);

  const headers = new Headers();
  headers.append("set-cookie", setCookie(SESSION_COOKIE, sessionToken, s.int("console.sessionMaxHours") * 3600));
  headers.append("set-cookie", clearCookie(LOGIN_COOKIE));
  return new Response(null, { status: 204, headers });
}

export async function logout(c: ConsoleCtx, session: SessionInfo): Promise<Response> {
  const now = c.rt.now();
  await c.db.batch([
    c.db.stmt(`DELETE FROM console_session WHERE id_hash = ?`, session.idHash),
    auditStmt(c.db, now, { actor: "vendor", sessionRef: session.ref, action: "logout" }),
  ]);
  return new Response(null, { status: 204, headers: { "set-cookie": clearCookie(SESSION_COOKIE) } });
}

export async function logoutAll(c: ConsoleCtx, session: SessionInfo): Promise<Response> {
  const now = c.rt.now();
  // 稽核與撤銷同一批（§13.2）：稽核排在前面，摘要以撤銷前的 session 數計算
  await c.db.batch([
    auditStmtIf(c.db, now, { actor: "vendor", sessionRef: session.ref, action: "logout.all" },
      `1`, [], `'deleted=' || (SELECT COUNT(*) FROM console_session)`),
    c.db.stmt(`DELETE FROM console_session`),
  ]);
  return new Response(null, { status: 204, headers: { "set-cookie": clearCookie(SESSION_COOKIE) } });
}

export async function listSessions(c: ConsoleCtx, session: SessionInfo): Promise<Response> {
  const rows = await c.db.all<{ id_hash: string; created_utc: string; last_seen_utc: string }>(
    `SELECT id_hash, created_utc, last_seen_utc FROM console_session ORDER BY last_seen_utc DESC`,
  );
  return json(rows.map((r) => ({
    ref: r.id_hash.slice(0, 8),
    createdUtc: r.created_utc,
    lastSeenUtc: r.last_seen_utc,
    current: r.id_hash === session.idHash,
  })));
}
