// 控制台的資料 API（o3a：總覽、探測、設定、推播測試）。全部要 session；寫入都記稽核（§13.2）。

import { emailConfigured, type Channel } from "../shared/channels";
import { anonWrites, D1_FREE_DAILY_WRITES, estimateWrites } from "../shared/estimate";
import { enqueueStmts, processOutbox } from "../shared/outbox";
import { findSetting, loadSettings, SettingError, SETTINGS, type Settings, validateSetting } from "../shared/settings";
import { DAY, dayStart, iso, MINUTE } from "../shared/util";
import { effectiveInterval, isDue, PROBES_PER_ROUND, type Target } from "../ingest/probe";
import type { ConsoleCtx, SessionInfo } from "./context";
import { auditStmt, auditStmtIf, error, json } from "./http";
import { anonNewIn24h } from "./anon";
import { cloudOverview, INSTANCE_ID_RE } from "./cloud";
import { isPublicHost } from "./public-host";

const ID_RE = /^[a-z0-9][a-z0-9-]{0,39}$/;
const NAME_MAX = 60;
const URL_MAX = 500;

export async function overview(c: ConsoleCtx): Promise<Response> {
  const settings = await loadSettings(c.db);
  const now = c.rt.now();
  const targets = await c.db.all<Target>(
    `SELECT id, name, url, interval_minutes, enabled, state, state_since_utc, last_error FROM probe_target`,
  );
  const enabled = targets.filter((t) => t.enabled === 1);
  const channels = await c.db.all<{
    channel: Channel; consecutive_failures: number; last_success_utc: string | null; last_failure_utc: string | null;
  }>(`SELECT channel, consecutive_failures, last_success_utc, last_failure_utc FROM channel_state`);
  const warnings: string[] = [];
  // 探測排程已滿：未來 60 分鐘內有哪一分鐘到期的目標超過單輪上限（§6.2）
  const minute = Math.floor(now / MINUTE);
  for (let m = minute; m < minute + 60; m++) {
    if (enabled.filter((t) => isDue(t, m, settings)).length > PROBES_PER_ROUND) {
      warnings.push("probeScheduleFull");
      break;
    }
  }
  if (c.env.CONSOLE_LOGIN_EMAIL_FALLBACK === "on" && !emailConfigured(c.env)) warnings.push("emailFallbackNotConfigured");
  return json({
    probes: {
      total: enabled.length,
      up: enabled.filter((t) => t.state === "up").length,
      down: enabled.filter((t) => t.state === "down").length,
      unknown: enabled.filter((t) => t.state === "unknown").length,
      disabled: targets.length - enabled.length,
    },
    channels: (["telegram", "email"] as const).map((ch) => {
      const r = channels.find((x) => x.channel === ch);
      return {
        channel: ch,
        lastSuccessUtc: r?.last_success_utc ?? null,
        lastFailureUtc: r?.last_failure_utc ?? null,
        consecutiveFailures: r?.consecutive_failures ?? 0,
      };
    }),
    anonNew24h: await anonNewIn24h(c),
    ...(await cloudOverview(c)),
    writesTodayEstimate: (await estimateWrites(c.db, dayStart(now), now + 1)) +
      anonWrites((await c.anon.first<{ accepted: number }>(`SELECT accepted FROM anon_daily WHERE day = ?`, iso(now).slice(0, 10)))?.accepted ?? 0),
    writesDailyQuota: D1_FREE_DAILY_WRITES,
    warnings,
  });
}

export async function listProbes(c: ConsoleCtx): Promise<Response> {
  const settings = await loadSettings(c.db);
  const since = iso(c.rt.now() - DAY);
  const targets = await c.db.all<Target & { created_utc: string }>(
    `SELECT id, name, url, interval_minutes, enabled, state, state_since_utc, last_error, instance_id, created_utc FROM probe_target ORDER BY name`,
  );
  const stats = await c.db.all<{ target_id: string; total: number; ok: number }>(
    `SELECT target_id, COUNT(*) AS total, SUM(ok) AS ok FROM probe_sample WHERE sampled_utc >= ? GROUP BY target_id`, since,
  );
  const latest = await c.db.all<{ target_id: string; latency_ms: number; sampled_utc: string }>(
    `SELECT s.target_id, s.latency_ms, s.sampled_utc FROM probe_sample s
      WHERE s.sampled_utc = (SELECT MAX(x.sampled_utc) FROM probe_sample x WHERE x.target_id = s.target_id)`,
  );
  return json(targets.map((t) => {
    const st = stats.find((x) => x.target_id === t.id);
    const last = latest.find((x) => x.target_id === t.id);
    return {
      ...targetDto(t, settings),
      availability24h: st && st.total > 0 ? st.ok / st.total : null,
      lastLatencyMs: last?.latency_ms ?? null,
      lastSampleUtc: last?.sampled_utc ?? null,
    };
  }));
}

function targetDto(t: Target, settings: Settings) {
  return {
    id: t.id,
    name: t.name,
    url: t.url,
    intervalMinutes: t.interval_minutes,
    effectiveIntervalMinutes: effectiveInterval(t, settings),
    enabled: t.enabled === 1,
    state: t.state,
    stateSinceUtc: t.state_since_utc,
    lastError: t.last_error,
    instanceId: t.instance_id ?? null,
  };
}

export async function probeDetail(c: ConsoleCtx, id: string): Promise<Response> {
  const settings = await loadSettings(c.db);
  const t = await c.db.first<Target>(
    `SELECT id, name, url, interval_minutes, enabled, state, state_since_utc, last_error, instance_id FROM probe_target WHERE id = ?`, id,
  );
  if (!t) return error("notFound", 404);
  const now = c.rt.now();
  const samples = await c.db.all<{ sampled_utc: string; ok: number; latency_ms: number; error: string | null }>(
    `SELECT sampled_utc, ok, latency_ms, error FROM probe_sample WHERE target_id = ? AND sampled_utc >= ? ORDER BY sampled_utc DESC`,
    id, iso(now - 7 * DAY),
  );
  const daily = await c.db.all<Record<string, unknown>>(
    `SELECT day, probes, failures, max_latency_ms, median_latency_ms, down_minutes FROM probe_daily WHERE target_id = ? AND day >= ? ORDER BY day DESC`,
    id, iso(now - 90 * DAY).slice(0, 10),
  );
  return json({
    target: targetDto(t, settings),
    samples: samples.map((s) => ({ sampledUtc: s.sampled_utc, ok: s.ok === 1, latencyMs: s.latency_ms, error: s.error })),
    daily: daily.map((d) => ({
      day: d.day, probes: d.probes, failures: d.failures, maxLatencyMs: d.max_latency_ms,
      medianLatencyMs: d.median_latency_ms, downMinutes: d.down_minutes,
    })),
  });
}

class InputError extends Error {}

function validUrl(v: unknown): string {
  if (typeof v !== "string" || v.length > URL_MAX) throw new InputError("url");
  let u: URL;
  try {
    u = new URL(v);
  } catch {
    throw new InputError("url");
  }
  // 只收 https、不帶帳密、公開主機（§6.1、§14：不探 localhost、loopback、內網與 link-local）
  if (u.protocol !== "https:" || u.username || u.password || !isPublicHost(u.hostname)) throw new InputError("url");
  return u.toString();
}

function validName(v: unknown): string {
  if (typeof v !== "string" || !v.trim() || v.trim().length > NAME_MAX) throw new InputError("name");
  return v.trim();
}

/** 間隔：null＝沿用出廠設定；範圍與 probe.defaultIntervalMinutes 同一個登記值。 */
function validInterval(v: unknown): number | null {
  if (v === null) return null;
  const def = findSetting("probe.defaultIntervalMinutes")!;
  try {
    return validateSetting(def, v) as number;
  } catch {
    throw new InputError("intervalMinutes");
  }
}

/** 關聯的雲端實例（§6.3：推送中斷與探測掛掉的抑制靠它）；null＝不關聯。實例不存在時拒收。 */
async function validInstance(c: ConsoleCtx, v: unknown): Promise<string | null> {
  if (v === null) return null;
  if (typeof v !== "string" || !INSTANCE_ID_RE.test(v)) throw new InputError("instanceId");
  if (!(await c.db.first(`SELECT id FROM instance WHERE id = ?`, v))) throw new InputError("instanceId");
  return v;
}

function strictKeys(body: Record<string, unknown>, allowed: string[]): void {
  for (const k of Object.keys(body)) if (!allowed.includes(k)) throw new InputError(k);
}

async function readBody(req: Request): Promise<Record<string, unknown>> {
  const body = await req.json().catch(() => null);
  if (typeof body !== "object" || body === null || Array.isArray(body)) throw new InputError("body");
  return body as Record<string, unknown>;
}

async function withInput(fn: () => Promise<Response>): Promise<Response> {
  try {
    return await fn();
  } catch (e) {
    if (e instanceof InputError) return error("invalidInput", 400, { field: e.message });
    throw e;
  }
}

export function createProbe(c: ConsoleCtx, s: SessionInfo, req: Request): Promise<Response> {
  return withInput(async () => {
    const b = await readBody(req);
    strictKeys(b, ["id", "name", "url", "intervalMinutes", "instanceId"]);
    if (typeof b.id !== "string" || !ID_RE.test(b.id)) throw new InputError("id");
    const name = validName(b.name);
    const url = validUrl(b.url);
    const interval = validInterval(b.intervalMinutes ?? null);
    const instanceId = await validInstance(c, b.instanceId ?? null);
    const now = c.rt.now();
    // 稽核與新增同一批（§13.2）：稽核排在前面、以「目標還不存在」為條件，重複新增時兩者都不寫
    const [, inserted] = await c.db.batch([
      auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "probe.create", target: b.id, summary: url },
        `NOT EXISTS (SELECT 1 FROM probe_target WHERE id = ?)`, [b.id]),
      c.db.stmt(
        `INSERT OR IGNORE INTO probe_target (id, name, url, interval_minutes, enabled, state, instance_id, created_utc) VALUES (?, ?, ?, ?, 1, 'unknown', ?, ?)`,
        b.id, name, url, interval, instanceId, iso(now),
      ),
    ]);
    if (inserted !== 1) return error("duplicate", 409);
    return json({ id: b.id }, 201);
  });
}

export function updateProbe(c: ConsoleCtx, s: SessionInfo, id: string, req: Request): Promise<Response> {
  return withInput(async () => {
    const b = await readBody(req);
    strictKeys(b, ["name", "url", "intervalMinutes", "enabled", "instanceId"]);
    const t = await c.db.first<{ url: string }>(`SELECT url FROM probe_target WHERE id = ?`, id);
    if (!t) return error("notFound", 404);
    const sets: string[] = [];
    const params: (string | number | null)[] = [];
    const changed: string[] = [];
    if ("name" in b) { sets.push("name = ?"); params.push(validName(b.name)); changed.push("name"); }
    if ("url" in b) {
      const url = validUrl(b.url);
      sets.push("url = ?"); params.push(url); changed.push("url");
      // 換網址＝換目標，狀態重新判定
      if (url !== t.url) sets.push("state = 'unknown', state_since_utc = NULL, last_error = NULL");
    }
    if ("intervalMinutes" in b) { sets.push("interval_minutes = ?"); params.push(validInterval(b.intervalMinutes)); changed.push("intervalMinutes"); }
    if ("enabled" in b) {
      if (typeof b.enabled !== "boolean") throw new InputError("enabled");
      sets.push("enabled = ?"); params.push(b.enabled ? 1 : 0); changed.push("enabled");
    }
    if ("instanceId" in b) { sets.push("instance_id = ?"); params.push(await validInstance(c, b.instanceId)); changed.push("instanceId"); }
    if (sets.length === 0) throw new InputError("body");
    const now = c.rt.now();
    await c.db.batch([
      c.db.stmt(`UPDATE probe_target SET ${sets.join(", ")} WHERE id = ?`, ...params, id),
      auditStmt(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "probe.update", target: id, summary: JSON.stringify(b) }),
    ]);
    return json({ id, changed });
  });
}

export async function deleteProbe(c: ConsoleCtx, s: SessionInfo, id: string): Promise<Response> {
  const now = c.rt.now();
  // 稽核與刪除同一批（§13.2）：稽核排在前面、以「目標存在」為條件，不存在的目標不留稽核
  const [, deleted] = await c.db.batch([
    auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "probe.delete", target: id },
      `EXISTS (SELECT 1 FROM probe_target WHERE id = ?)`, [id]),
    c.db.stmt(`DELETE FROM probe_target WHERE id = ?`, id),
    c.db.stmt(`DELETE FROM probe_sample WHERE target_id = ?`, id),
    c.db.stmt(`DELETE FROM probe_daily WHERE target_id = ?`, id),
    c.db.stmt(`DELETE FROM probe_owed WHERE target_id = ?`, id),
  ]);
  if (deleted !== 1) return error("notFound", 404);
  return new Response(null, { status: 204 });
}

export async function listSettings(c: ConsoleCtx): Promise<Response> {
  const settings = await loadSettings(c.db);
  return json(SETTINGS.map((d) => ({
    key: d.key,
    label: d.label,
    type: d.type,
    default: d.default,
    min: d.type === "int" ? d.min : null,
    max: d.type === "int" ? d.max : null,
    unit: d.type === "int" ? d.unit : null,
    ruleLabels: d.type === "rules" ? d.ruleLabels : null,
    value: settings.override(d.key) ?? null,
  })));
}

/** PUT body `{ "value": … }`；`null`＝回到出廠值。範圍外、型別錯、不認得的規則都拒收（不夾到範圍內）。 */
export async function putSetting(c: ConsoleCtx, s: SessionInfo, key: string, req: Request): Promise<Response> {
  const def = findSetting(key);
  if (!def) return error("notFound", 404);
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body || typeof body !== "object" || Array.isArray(body) || !("value" in body) || Object.keys(body).length !== 1) {
    return error("invalidValue", 400, { message: "body 必須是 { value }" });
  }
  const now = c.rt.now();
  if (body.value === null) {
    await c.db.batch([
      c.db.stmt(`DELETE FROM setting WHERE key = ?`, key),
      auditStmt(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "setting.reset", target: key }),
    ]);
    return json({ key, value: null });
  }
  let value;
  try {
    value = validateSetting(def, body.value);
  } catch (e) {
    if (e instanceof SettingError) return error("invalidValue", 400, { message: e.message });
    throw e;
  }
  const text = JSON.stringify(value);
  await c.db.batch([
    c.db.stmt(
      `INSERT INTO setting (key, value, updated_utc) VALUES (?, ?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_utc = excluded.updated_utc`,
      key, text, iso(now),
    ),
    auditStmt(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "setting.update", target: key, summary: text }),
  ]);
  return json({ key, value });
}

/** 推播測試：排一則 test 推播並立刻送，回這一則的結果。 */
export async function notifyTest(c: ConsoleCtx, s: SessionInfo, req: Request): Promise<Response> {
  const body = (await req.json().catch(() => null)) as { channel?: unknown } | null;
  const channel = body?.channel;
  if (channel !== "telegram" && channel !== "email") return error("invalidInput", 400, { field: "channel" });
  const settings = await loadSettings(c.db);
  const now = c.rt.now();
  const key = `test:${channel}:${iso(now)}`;
  await c.db.batch([
    ...enqueueStmts(c.db, {
      dedupeKey: key, kind: "test", subject: "推播測試", body: "✅ 維運中心推播測試：收到這則代表通道正常。",
    }, [channel], now),
    auditStmt(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "notify.test", target: channel }),
  ]);
  await processOutbox({ db: c.db, rt: c.rt, env: c.env, settings });
  const row = await c.db.first<{ state: string; last_error: string | null }>(
    `SELECT state, last_error FROM notify_outbox WHERE dedupe_key = ? AND channel = ?`, key, channel,
  );
  return json({ channel, state: row?.state ?? "unknown", error: row?.last_error ?? null });
}
