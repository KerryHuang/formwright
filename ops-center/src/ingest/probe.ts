// 外部探測（設計 §6.1–§6.2）：每分鐘的 cron 挑這一輪要探的目標，失敗的同一輪等 probe.retrySeconds 再試一次；
// 只在狀態改變時寫 probe_target，延遲樣本最密每 5 分鐘一列。不寫「上次探測時間」（省寫入，§9）。

import type { Db, Stmt } from "../shared/db";
import { channelsFor, enqueueStmts, type Guard, type Message } from "../shared/outbox";
import type { ChannelEnv, Runtime } from "../shared/runtime";
import type { Settings } from "../shared/settings";
import { durationText, hash32, iso, MINUTE, taipeiTime } from "../shared/util";

/** 單輪上限（§6.2，Workers 免費每次呼叫 50 個 subrequest）。 */
export const PROBES_PER_ROUND = 20;
export const RETRIES_PER_ROUND = 10;
/** 延遲樣本的最密間隔（分鐘）。 */
export const SAMPLE_EVERY_MINUTES = 5;

export interface Target {
  id: string;
  name: string;
  url: string;
  interval_minutes: number | null;
  enabled: number;
  state: "unknown" | "up" | "down";
  state_since_utc: string | null;
  last_error: string | null;
}

export interface ProbeResult {
  ok: boolean;
  latencyMs: number;
  error: string | null;
}

export function effectiveInterval(t: Pick<Target, "interval_minutes">, settings: Settings): number {
  return t.interval_minutes ?? settings.int("probe.defaultIntervalMinutes");
}

/** 這一分鐘要不要探：(分鐘數 + hash(id)) % 間隔 == 0，用雜湊錯開同間隔的目標。 */
export function isDue(t: Target, minute: number, settings: Settings): boolean {
  const interval = effectiveInterval(t, settings);
  return (minute + (hash32(t.id) % interval)) % interval === 0;
}

/** 排程游標在 ops_state 的鍵（§6.2）：超過單輪上限時，記下這一輪最後探到的目標 id。 */
export const PROBE_CURSOR_KEY = "probe.cursor";

/**
 * 這一輪要探的目標（§6.2）：只取這一分鐘到期的，依 id 排序後從游標之後開始輪，繞回開頭，最多 PROBES_PER_ROUND 個。
 * 超過上限時回新的游標（這一輪最後一個 id），下一次超量時從它之後接著輪，所有到期目標都會輪到；
 * 沒探到的不遞延（不會越積越多），等它下一次到期再輪。沒超過上限時游標不變、不寫入。
 */
export function pickDue(
  targets: Target[],
  minute: number,
  settings: Settings,
  cursor: string | null,
): { due: Target[]; overflow: number; cursor: string | null } {
  const dueNow = targets
    .filter((t) => t.enabled === 1 && isDue(t, minute, settings))
    .sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
  if (dueNow.length <= PROBES_PER_ROUND) return { due: dueNow, overflow: 0, cursor };
  const start = cursor === null ? 0 : dueNow.findIndex((t) => t.id > cursor);
  const from = start < 0 ? 0 : start;
  const due = [...dueNow.slice(from), ...dueNow.slice(0, from)].slice(0, PROBES_PER_ROUND);
  return { due, overflow: dueNow.length - PROBES_PER_ROUND, cursor: due[due.length - 1]!.id };
}

/** 判定成功：HTTP 200 且 JSON status 為 ready；不跟隨轉址（§6.1）。 */
export async function probeOnce(rt: Runtime, url: string, timeoutMs: number): Promise<ProbeResult> {
  const started = rt.now();
  const done = (ok: boolean, error: string | null): ProbeResult => ({ ok, error, latencyMs: Math.max(0, rt.now() - started) });
  try {
    const res = await rt.fetch(url, {
      method: "GET",
      redirect: "manual",
      headers: { accept: "application/json", "user-agent": "Formwright-OpsCenter-Probe" },
      signal: AbortSignal.timeout(timeoutMs),
    });
    if (res.status >= 300 && res.status < 400) return done(false, "redirect");
    if (res.status !== 200) return done(false, `http${res.status}`);
    const json = (await res.json().catch(() => null)) as { status?: unknown } | null;
    return json?.status === "ready" ? done(true, null) : done(false, "badBody");
  } catch (e) {
    return done(false, classifyError(e));
  }
}

function classifyError(e: unknown): string {
  const name = e instanceof Error ? e.name : "";
  const msg = e instanceof Error ? e.message.toLowerCase() : "";
  if (name === "TimeoutError" || name === "AbortError") return "timeout";
  if (msg.includes("tls") || msg.includes("ssl") || msg.includes("certificate")) return "tls";
  if (msg.includes("dns") || msg.includes("resolve") || msg.includes("name not")) return "dns";
  return "network";
}

export interface ProbeContext {
  db: Db;
  rt: Runtime;
  env: ChannelEnv;
  settings: Settings;
}

export interface ProbeRoundResult {
  probed: number;
  overflow: number;
}

export async function runProbeRound(c: ProbeContext): Promise<ProbeRoundResult> {
  const now = c.rt.now();
  const minute = Math.floor(now / MINUTE);
  const targets = await c.db.all<Target>(
    `SELECT id, name, url, interval_minutes, enabled, state, state_since_utc, last_error FROM probe_target WHERE enabled = 1`,
  );
  const cursorRow = await c.db.first<{ value: string }>(`SELECT value FROM ops_state WHERE key = ?`, PROBE_CURSOR_KEY);
  const previousCursor = cursorRow?.value ?? null;
  const { due, overflow, cursor } = pickDue(targets, minute, c.settings, previousCursor);
  if (due.length === 0) return { probed: 0, overflow };

  const timeoutMs = c.settings.int("probe.timeoutMs");
  const results = new Map<string, ProbeResult>();
  await Promise.all(due.map(async (t) => results.set(t.id, await probeOnce(c.rt, t.url, timeoutMs))));

  // 重試：只對原本不是 down 的目標（down 的再失敗不改狀態，不必確認）；超過上限的這一輪不下判定
  const needRetry = due.filter((t) => !results.get(t.id)!.ok && t.state !== "down");
  const retried = needRetry.slice(0, RETRIES_PER_ROUND);
  const undecided = new Set(needRetry.slice(RETRIES_PER_ROUND).map((t) => t.id));
  if (retried.length) {
    await c.rt.sleep(c.settings.int("probe.retrySeconds") * 1000);
    await Promise.all(retried.map(async (t) => results.set(t.id, await probeOnce(c.rt, t.url, timeoutMs))));
  }

  const decidedAt = c.rt.now();
  const stmts: Stmt[] = [];
  // 只有超過上限時游標才會變，平常不多一筆寫入（§9）
  if (cursor !== null && cursor !== previousCursor) {
    stmts.push(c.db.stmt(
      `INSERT INTO ops_state (key, value, updated_utc) VALUES (?, ?, ?) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_utc = excluded.updated_utc`,
      PROBE_CURSOR_KEY, cursor, iso(decidedAt),
    ));
  }
  for (const t of due) {
    if (undecided.has(t.id)) continue;
    const r = results.get(t.id)!;
    // 條件寫入（§6.2）：目標的網址與狀態仍是這一輪開始時讀到的，才寫樣本、排推播、改狀態。
    // 同一批是一個交易、依序執行：樣本與推播排在狀態更新之前，cron 重疊時只有先提交的那一輪成立；
    // 重試期間網址被改掉（API 會重設狀態）時，舊網址的結果整個不寫。
    const guard: Guard = { sql: `EXISTS (SELECT 1 FROM probe_target WHERE id = ? AND url = ? AND state = ?)`, params: [t.id, t.url, t.state] };
    if (effectiveInterval(t, c.settings) >= SAMPLE_EVERY_MINUTES || minute % SAMPLE_EVERY_MINUTES === 0) {
      stmts.push(c.db.stmt(
        `INSERT OR IGNORE INTO probe_sample (target_id, sampled_utc, ok, latency_ms, error) SELECT ?, ?, ?, ?, ? WHERE ${guard.sql}`,
        t.id, iso(minute * MINUTE), r.ok ? 1 : 0, r.latencyMs, r.error, ...guard.params,
      ));
    }
    stmts.push(...transition(c, t, r, decidedAt, guard));
  }
  await c.db.batch(stmts);
  return { probed: due.length, overflow };
}

/** 狀態轉換：推播列在前、狀態更新在最後，全部帶同一個條件（取得轉換權才成立）。 */
function transition(c: ProbeContext, t: Target, r: ProbeResult, now: number, guard: Guard): Stmt[] {
  if (!r.ok && t.state === "down") return [];
  if (r.ok && t.state === "up") return [];
  const newState = r.ok ? "up" : "down";
  const since = iso(now);
  const update = c.db.stmt(
    `UPDATE probe_target SET state = ?, state_since_utc = ?, last_error = ? WHERE id = ? AND url = ? AND state = ?`,
    newState, since, r.error, t.id, t.url, t.state,
  );
  // unknown → up 只是第一次成功，不推播
  if (r.ok && t.state === "unknown") return [update];
  const channels = channelsFor(c.settings, "probe");
  if (channels.length === 0) return [update];
  const link = c.env.CONSOLE_URL ? `\n${c.env.CONSOLE_URL.replace(/\/$/, "")}/probes/${encodeURIComponent(t.id)}` : "";
  let msg: Message;
  if (!r.ok) {
    msg = {
      dedupeKey: `probe:${t.id}:down:${since}`,
      kind: "probe",
      subject: `🔴 [${t.name}] 探測失敗`,
      body: `🔴 [${t.name}] 探測失敗\n錯誤：${r.error}　時間：${taipeiTime(now)}${link}`,
    };
  } else {
    const downSince = t.state_since_utc ? Date.parse(t.state_since_utc) : now;
    msg = {
      dedupeKey: `probe:${t.id}:up:${since}`,
      kind: "probe",
      subject: `🟢 [${t.name}] 探測恢復`,
      body: `🟢 [${t.name}] 探測恢復\n掛了 ${durationText(now - downSince)}　時間：${taipeiTime(now)}${link}`,
      replyToKey: t.state_since_utc ? `probe:${t.id}:down:${t.state_since_utc}` : undefined,
    };
  }
  return [...enqueueStmts(c.db, msg, channels, now, guard), update];
}
