// 控制台的雲端實例與事件 API（o3c，設計 §5.3 金鑰、§5.4 事件、§13.2 實例與事件分頁）。全部要 session；寫入都記稽核。
// 金鑰原值只在「新增金鑰」的回應出現一次；D1 只存以 KEY_SEALING_KEY 密封後的值（§5.3，O3-T5）。

import { keyAad } from "../ingest/push";
import { importSealingKey, seal } from "../shared/sealing";
import { loadSettings } from "../shared/settings";
import { CATEGORY_TEXT, SEVERITY_TEXT, titleText } from "../shared/titles";
import { base64url, DAY, iso, randomBytes, toHex } from "../shared/util";
import type { ConsoleCtx, SessionInfo } from "./context";
import { auditStmtIf, error, json } from "./http";

export const INSTANCE_ID_RE = /^[a-z0-9][a-z0-9-]{0,39}$/;
export const FINGERPRINT_RE = /^[0-9a-f]{16}$/;
const NAME_MAX = 60;
const INCIDENT_LIST_LIMIT = 200;
const HISTORY_LIMIT = 200;

class InputError extends Error {}

async function readBody(req: Request): Promise<Record<string, unknown>> {
  const body = await req.json().catch(() => null);
  if (typeof body !== "object" || body === null || Array.isArray(body)) throw new InputError("body");
  return body as Record<string, unknown>;
}

function strictKeys(body: Record<string, unknown>, allowed: string[]): void {
  for (const k of Object.keys(body)) if (!allowed.includes(k)) throw new InputError(k);
}

function validName(v: unknown): string {
  if (typeof v !== "string" || !v.trim() || v.trim().length > NAME_MAX) throw new InputError("name");
  return v.trim();
}

async function withInput(fn: () => Promise<Response>): Promise<Response> {
  try {
    return await fn();
  } catch (e) {
    if (e instanceof InputError) return error("invalidInput", 400, { field: e.message });
    throw e;
  }
}

interface InstanceRow {
  id: string;
  name: string;
  muted: number;
  version: string | null;
  commit_sha: string | null;
  database: string | null;
  last_push_utc: string | null;
  push_state: string;
  push_state_since_utc: string | null;
  created_utc: string;
}

/** 探測狀態：關聯的啟用中目標有一個掛掉就算掛掉；沒有關聯目標回 null。 */
function probeState(states: string[]): string | null {
  if (states.length === 0) return null;
  if (states.includes("down")) return "down";
  return states.every((s) => s === "up") ? "up" : "unknown";
}

function instanceDto(r: InstanceRow, openCount: number, probes: string[]) {
  return {
    id: r.id,
    name: r.name,
    muted: r.muted === 1,
    version: r.version,
    commit: r.commit_sha,
    database: r.database,
    lastPushUtc: r.last_push_utc,
    pushState: r.push_state,
    pushStateSinceUtc: r.push_state_since_utc,
    probeState: probeState(probes),
    openIncidents: openCount,
    createdUtc: r.created_utc,
  };
}

const INSTANCE_COLS = `id, name, muted, version, commit_sha, database, last_push_utc, push_state, push_state_since_utc, created_utc`;

export async function listInstances(c: ConsoleCtx): Promise<Response> {
  const rows = await c.db.all<InstanceRow>(`SELECT ${INSTANCE_COLS} FROM instance ORDER BY name, id`);
  const open = await c.db.all<{ instance_id: string; n: number }>(
    `SELECT instance_id, COUNT(*) AS n FROM incident WHERE status != 'resolved' GROUP BY instance_id`,
  );
  const probes = await c.db.all<{ instance_id: string; state: string }>(
    `SELECT instance_id, state FROM probe_target WHERE instance_id IS NOT NULL AND enabled = 1`,
  );
  return json(rows.map((r) => instanceDto(
    r, open.find((o) => o.instance_id === r.id)?.n ?? 0, probes.filter((p) => p.instance_id === r.id).map((p) => p.state),
  )));
}

export async function instanceDetail(c: ConsoleCtx, id: string): Promise<Response> {
  const r = await c.db.first<InstanceRow>(`SELECT ${INSTANCE_COLS} FROM instance WHERE id = ?`, id);
  if (!r) return error("notFound", 404);
  const open = await c.db.first<{ n: number }>(`SELECT COUNT(*) AS n FROM incident WHERE instance_id = ? AND status != 'resolved'`, id);
  const probes = await c.db.all<{ id: string; name: string; state: string; enabled: number }>(
    `SELECT id, name, state, enabled FROM probe_target WHERE instance_id = ? ORDER BY name`, id,
  );
  const keys = await c.db.all<{
    key_id: string; state: string; created_utc: string; retire_after_utc: string | null; revoked_utc: string | null; last_used_utc: string | null;
  }>(`SELECT key_id, state, created_utc, retire_after_utc, revoked_utc, last_used_utc FROM push_key WHERE instance_id = ? ORDER BY created_utc DESC, key_id`, id);
  return json({
    instance: instanceDto(r, open?.n ?? 0, probes.filter((p) => p.enabled === 1).map((p) => p.state)),
    probes: probes.map((p) => ({ id: p.id, name: p.name, state: p.state, enabled: p.enabled === 1 })),
    // 不回密封值（§5.3：金鑰只在新增時顯示一次）
    keys: keys.map((k) => ({
      keyId: k.key_id, state: k.state, createdUtc: k.created_utc, retireAfterUtc: k.retire_after_utc,
      revokedUtc: k.revoked_utc, lastUsedUtc: k.last_used_utc,
    })),
  });
}

export function createInstance(c: ConsoleCtx, s: SessionInfo, req: Request): Promise<Response> {
  return withInput(async () => {
    const b = await readBody(req);
    strictKeys(b, ["id", "name"]);
    if (typeof b.id !== "string" || !INSTANCE_ID_RE.test(b.id)) throw new InputError("id");
    const name = validName(b.name);
    const now = c.rt.now();
    const [, inserted] = await c.db.batch([
      auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "instance.create", target: b.id, summary: name },
        `NOT EXISTS (SELECT 1 FROM instance WHERE id = ?)`, [b.id]),
      c.db.stmt(`INSERT OR IGNORE INTO instance (id, name, created_utc) VALUES (?, ?, ?)`, b.id, name, iso(now)),
    ]);
    if (inserted !== 1) return error("duplicate", 409);
    return json({ id: b.id }, 201);
  });
}

/** 改名、靜音（靜音照常收件與記錄，只是不推播，§6.5）。 */
export function updateInstance(c: ConsoleCtx, s: SessionInfo, id: string, req: Request): Promise<Response> {
  return withInput(async () => {
    const b = await readBody(req);
    strictKeys(b, ["name", "muted"]);
    const sets: string[] = [];
    const params: (string | number)[] = [];
    if ("name" in b) { sets.push("name = ?"); params.push(validName(b.name)); }
    if ("muted" in b) {
      if (typeof b.muted !== "boolean") throw new InputError("muted");
      sets.push("muted = ?"); params.push(b.muted ? 1 : 0);
    }
    if (sets.length === 0) throw new InputError("body");
    const now = c.rt.now();
    const [, updated] = await c.db.batch([
      auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "instance.update", target: id, summary: JSON.stringify(b) },
        `EXISTS (SELECT 1 FROM instance WHERE id = ?)`, [id]),
      c.db.stmt(`UPDATE instance SET ${sets.join(", ")} WHERE id = ?`, ...params, id),
    ]);
    if (updated !== 1) return error("notFound", 404);
    return json({ id });
  });
}

/**
 * 新增金鑰（輪替，§5.3）：產生 32 位元組隨機值、以 KEY_SEALING_KEY 密封後存；這個實例原本 active 的金鑰轉 retiring，
 * push.keyRetireDays 天後到期。原值只在這個回應出現一次。密封金鑰沒設或格式不對時拒絕（fail closed）。
 */
export async function createKey(c: ConsoleCtx, s: SessionInfo, instanceId: string): Promise<Response> {
  const sealingKey = await importSealingKey(c.env.KEY_SEALING_KEY);
  if (!sealingKey) return error("sealingNotConfigured", 503);
  const exists = await c.db.first<{ id: string }>(`SELECT id FROM instance WHERE id = ?`, instanceId);
  if (!exists) return error("notFound", 404);
  const settings = await loadSettings(c.db);
  const now = c.rt.now();
  const raw = randomBytes(32);
  const keyId = `${instanceId}-${toHex(randomBytes(4))}`;
  const sealed = await seal(sealingKey, raw, keyAad(keyId));
  const retireAfter = iso(now + settings.int("push.keyRetireDays") * DAY);
  const [, , inserted] = await c.db.batch([
    auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "pushKey.create", target: keyId },
      `EXISTS (SELECT 1 FROM instance WHERE id = ?)`, [instanceId]),
    c.db.stmt(
      `UPDATE push_key SET state = 'retiring', retire_after_utc = ? WHERE instance_id = ? AND state = 'active'`, retireAfter, instanceId,
    ),
    c.db.stmt(
      `INSERT INTO push_key (key_id, instance_id, sealed, state, created_utc) SELECT ?, ?, ?, 'active', ? WHERE EXISTS (SELECT 1 FROM instance WHERE id = ?)`,
      keyId, instanceId, sealed, iso(now), instanceId,
    ),
  ]);
  if (inserted !== 1) return error("notFound", 404);
  return json({ keyId, key: base64url(raw) }, 201);
}

/** 撤銷：立即生效（該金鑰的推送回 401 keyRevoked）。已撤銷的再按一次回 404，不留稽核。 */
export async function revokeKey(c: ConsoleCtx, s: SessionInfo, instanceId: string, keyId: string): Promise<Response> {
  const now = c.rt.now();
  const cond = `EXISTS (SELECT 1 FROM push_key WHERE key_id = ? AND instance_id = ? AND state != 'revoked')`;
  const [, revoked] = await c.db.batch([
    auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "pushKey.revoke", target: keyId }, cond, [keyId, instanceId]),
    c.db.stmt(
      `UPDATE push_key SET state = 'revoked', revoked_utc = ? WHERE key_id = ? AND instance_id = ? AND state != 'revoked'`,
      iso(now), keyId, instanceId,
    ),
  ]);
  if (revoked !== 1) return error("notFound", 404);
  return json({ keyId, state: "revoked" });
}

const CATEGORIES = ["defect", "infra", "security", "config"];
const SEVERITIES = ["info", "warning", "critical"];
/** unresolved＝open 加 acknowledged（出廠篩選）；all＝不篩。 */
const STATUSES = ["unresolved", "open", "acknowledged", "resolved", "all"];

interface IncidentRow {
  instance_id: string;
  instance_name: string;
  fingerprint: string;
  source: string;
  category: string;
  severity: string;
  reported_severity: string;
  raised: number;
  status: string;
  code: string;
  title_key: string;
  title_params: string;
  module_key: string | null;
  rule_kind: string | null;
  rule_id: number | null;
  route: string | null;
  count: number;
  first_seen_utc: string;
  last_seen_utc: string;
  first_version: string;
  last_version: string;
  last_request_id: string | null;
  regression: number;
  reopen_count: number;
  opened_utc: string;
  resolved_utc: string | null;
  resolved_reason: string | null;
  vendor_ack_utc: string | null;
  last_notified_utc: string | null;
}

function incidentDto(r: IncidentRow) {
  let params: Record<string, unknown> = {};
  try {
    params = JSON.parse(r.title_params) as Record<string, unknown>;
  } catch {
    // 收件時已驗過格式；讀不回來就顯示代碼（titleText 對缺參數有後備）
  }
  return {
    instanceId: r.instance_id,
    instanceName: r.instance_name,
    fingerprint: r.fingerprint,
    source: r.source,
    category: r.category,
    categoryText: CATEGORY_TEXT[r.category] ?? r.category,
    severity: r.severity,
    severityText: SEVERITY_TEXT[r.severity] ?? r.severity,
    reportedSeverity: r.reported_severity,
    raised: r.raised === 1,
    status: r.status,
    code: r.code,
    title: titleText(r.title_key, params),
    moduleKey: r.module_key,
    ruleKind: r.rule_kind,
    ruleId: r.rule_id,
    route: r.route,
    count: r.count,
    firstSeenUtc: r.first_seen_utc,
    lastSeenUtc: r.last_seen_utc,
    firstVersion: r.first_version,
    lastVersion: r.last_version,
    lastRequestId: r.last_request_id,
    regression: r.regression === 1,
    reopenCount: r.reopen_count,
    openedUtc: r.opened_utc,
    resolvedUtc: r.resolved_utc,
    resolvedReason: r.resolved_reason,
    vendorAckUtc: r.vendor_ack_utc,
    lastNotifiedUtc: r.last_notified_utc,
  };
}

const INCIDENT_SELECT = `SELECT i.*, n.name AS instance_name FROM incident i JOIN instance n ON n.id = i.instance_id`;

/** 篩選值不認得就 400（不靜默略過）。依嚴重度、最近發生排序，最多 200 件（回 truncated）。 */
export async function listIncidents(c: ConsoleCtx, url: URL): Promise<Response> {
  const q = url.searchParams;
  for (const k of q.keys()) if (!["instance", "category", "severity", "status"].includes(k)) return error("invalidInput", 400, { field: k });
  const where: string[] = [];
  const params: string[] = [];
  const instance = q.get("instance");
  if (instance !== null) {
    if (!INSTANCE_ID_RE.test(instance)) return error("invalidInput", 400, { field: "instance" });
    where.push("i.instance_id = ?"); params.push(instance);
  }
  const category = q.get("category");
  if (category !== null) {
    if (!CATEGORIES.includes(category)) return error("invalidInput", 400, { field: "category" });
    where.push("i.category = ?"); params.push(category);
  }
  const severity = q.get("severity");
  if (severity !== null) {
    if (!SEVERITIES.includes(severity)) return error("invalidInput", 400, { field: "severity" });
    where.push("i.severity = ?"); params.push(severity);
  }
  const status = q.get("status") ?? "unresolved";
  if (!STATUSES.includes(status)) return error("invalidInput", 400, { field: "status" });
  if (status === "unresolved") where.push("i.status != 'resolved'");
  else if (status !== "all") { where.push("i.status = ?"); params.push(status); }
  const rows = await c.db.all<IncidentRow>(
    `${INCIDENT_SELECT}${where.length ? ` WHERE ${where.join(" AND ")}` : ""}
      ORDER BY CASE i.severity WHEN 'critical' THEN 0 WHEN 'warning' THEN 1 ELSE 2 END, i.last_seen_utc DESC, i.instance_id, i.fingerprint
      LIMIT ?`,
    ...params, INCIDENT_LIST_LIMIT + 1,
  );
  return json({ items: rows.slice(0, INCIDENT_LIST_LIMIT).map(incidentDto), truncated: rows.length > INCIDENT_LIST_LIMIT });
}

export async function incidentDetail(c: ConsoleCtx, instanceId: string, fp: string): Promise<Response> {
  const r = await c.db.first<IncidentRow>(`${INCIDENT_SELECT} WHERE i.instance_id = ? AND i.fingerprint = ?`, instanceId, fp);
  if (!r) return error("notFound", 404);
  const history = await c.db.all<{ transition: string; severity: string; created_utc: string; detail: string | null }>(
    `SELECT transition, severity, created_utc, detail FROM incident_history WHERE instance_id = ? AND fingerprint = ? ORDER BY id DESC LIMIT ?`,
    instanceId, fp, HISTORY_LIMIT,
  );
  return json({
    incident: incidentDto(r),
    history: history.map((h) => ({ transition: h.transition, severity: h.severity, createdUtc: h.created_utc, detail: h.detail })),
  });
}

/**
 * 廠商確認（§5.4、§6.5）：停止維運中心對這件事件的重複提醒，不回寫產品；記歷程 vendorAck。
 * 已結案或已確認的再按回 409，不重複記。事件回歸時確認會被清掉（收件端處理）。
 */
export async function ackIncident(c: ConsoleCtx, s: SessionInfo, instanceId: string, fp: string): Promise<Response> {
  const r = await c.db.first<{ status: string; severity: string; vendor_ack_utc: string | null }>(
    `SELECT status, severity, vendor_ack_utc FROM incident WHERE instance_id = ? AND fingerprint = ?`, instanceId, fp,
  );
  if (!r) return error("notFound", 404);
  if (r.status === "resolved" || r.vendor_ack_utc) return error("notAckable", 409);
  const now = c.rt.now();
  const nowIso = iso(now);
  const cond = `EXISTS (SELECT 1 FROM incident WHERE instance_id = ? AND fingerprint = ? AND status != 'resolved' AND vendor_ack_utc IS NULL)`;
  const [, , updated] = await c.db.batch([
    auditStmtIf(c.db, now, { actor: "vendor", sessionRef: s.ref, action: "incident.ack", target: `${instanceId}/${fp}` }, cond, [instanceId, fp]),
    c.db.stmt(
      `INSERT INTO incident_history (instance_id, fingerprint, transition, severity, created_utc, detail)
       SELECT instance_id, fingerprint, 'vendorAck', severity, ?, NULL FROM incident
        WHERE instance_id = ? AND fingerprint = ? AND status != 'resolved' AND vendor_ack_utc IS NULL`,
      nowIso, instanceId, fp,
    ),
    c.db.stmt(
      `UPDATE incident SET vendor_ack_utc = ?, updated_utc = ? WHERE instance_id = ? AND fingerprint = ? AND status != 'resolved' AND vendor_ack_utc IS NULL`,
      nowIso, nowIso, instanceId, fp,
    ),
  ]);
  if (updated !== 1) return error("notAckable", 409);
  return json({ instanceId, fingerprint: fp, vendorAckUtc: nowIso });
}

/** 總覽用：各實例推送狀態計數與未結事件依嚴重度（§13.2 總覽）。 */
export async function cloudOverview(c: ConsoleCtx) {
  const states = await c.db.all<{ k: string; n: number }>(`SELECT push_state AS k, COUNT(*) AS n FROM instance GROUP BY push_state`);
  const sev = await c.db.all<{ k: string; n: number }>(
    `SELECT severity AS k, COUNT(*) AS n FROM incident WHERE status != 'resolved' GROUP BY severity`,
  );
  const n = (rows: { k: string; n: number }[], k: string) => rows.find((r) => r.k === k)?.n ?? 0;
  return {
    instances: { total: states.reduce((a, r) => a + r.n, 0), ok: n(states, "ok"), stale: n(states, "stale"), unknown: n(states, "unknown") },
    openIncidents: { critical: n(sev, "critical"), warning: n(sev, "warning"), info: n(sev, "info") },
  };
}
