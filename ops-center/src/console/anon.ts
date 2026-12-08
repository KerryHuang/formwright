// 控制台的「匿名回報」與「版本」分頁 API（設計 §13.2 分頁表 o3b、§7.5、§8.1）。全部要 session；寫入記稽核。
// 匿名資料的字串都可能是攻擊者塞的（公開端點），畫面一律以文字顯示（§14）。

import type { Param } from "../shared/db";
import { RELEASE_ADMIN_SCHEMA, validate } from "../shared/schema";
import { DAY, iso } from "../shared/util";
import type { ConsoleCtx, SessionInfo } from "./context";
import { flushPendingAuditsQuietly, pendingAuditStmtIf } from "../shared/audit-pending";
import { error, json } from "./http";

/** 清單最多回幾個指紋（技術限制）。 */
export const ANON_LIST_LIMIT = 200;
const LABELS = ["customer", "demo", "dev", "test", "all"] as const;
type LabelFilter = (typeof LABELS)[number];
const VERSION_RE = /^[A-Za-z0-9][A-Za-z0-9.+-]{0,49}$/;
const FP_RE = /^[0-9a-f]{16}$/;

function labelWhere(label: LabelFilter): { sql: string; params: Param[] } {
  if (label === "all") return { sql: "1 = 1", params: [] };
  if (label === "customer") return { sql: "i.label IS NULL", params: [] };
  return { sql: "i.label = ?", params: [label] };
}

/** GET /api/anon?label=&source=&version=：依標籤（出廠只看客戶安裝）、來源、版本篩選，依最近出現排序。 */
export async function listAnon(c: ConsoleCtx, url: URL): Promise<Response> {
  const label = (url.searchParams.get("label") ?? "customer") as LabelFilter;
  if (!LABELS.includes(label)) return error("invalidInput", 400, { field: "label" });
  const source = url.searchParams.get("source");
  if (source !== null && source !== "server" && source !== "client") return error("invalidInput", 400, { field: "source" });
  const version = url.searchParams.get("version");
  if (version !== null && !VERSION_RE.test(version)) return error("invalidInput", 400, { field: "version" });
  const lw = labelWhere(label);
  const where = [lw.sql];
  const params: Param[] = [...lw.params];
  if (source) { where.push("f.source = ?"); params.push(source); }
  if (version) { where.push("o.last_version = ?"); params.push(version); }
  const rows = await c.anon.all<{
    fingerprint: string; source: string; exception_type: string; title_key: string; route: string | null;
    first_version: string; last_version: string; first_seen_hour: string; last_seen_hour: string;
    installs: number; total: number; last_seen: string;
  }>(
    `SELECT f.fingerprint, f.source, f.exception_type, f.title_key, f.route, f.first_version, f.last_version,
            MIN(o.first_seen_hour) AS first_seen_hour, MAX(o.last_seen_hour) AS last_seen_hour,
            COUNT(o.installation_id) AS installs, SUM(o.count) AS total, MAX(o.last_seen_hour) AS last_seen
       FROM anon_fingerprint f
       JOIN anon_occurrence o ON o.fingerprint = f.fingerprint
       JOIN installation i ON i.id = o.installation_id
      WHERE ${where.join(" AND ")}
      GROUP BY f.fingerprint
      ORDER BY last_seen DESC, f.fingerprint
      LIMIT ?`,
    ...params, ANON_LIST_LIMIT,
  );
  return json(rows.map((r) => ({
    fingerprint: r.fingerprint, source: r.source, exceptionType: r.exception_type, titleKey: r.title_key, route: r.route,
    installs: r.installs, totalCount: r.total, firstVersion: r.first_version, lastVersion: r.last_version,
    firstSeenHour: r.first_seen_hour, lastSeenHour: r.last_seen_hour,
  })));
}

/** GET /api/anon/:fp：呼叫框、各版本與各標籤的分布。 */
export async function anonDetail(c: ConsoleCtx, fp: string): Promise<Response> {
  if (!FP_RE.test(fp)) return error("notFound", 404);
  const f = await c.anon.first<Record<string, unknown> & { frames: string }>(
    `SELECT fingerprint, fingerprint_version, source, exception_type, title_key, route, frames, total_count, installs,
            first_seen_hour, last_seen_hour, first_version, last_version, created_utc, new_notified_utc, spread_notified_utc
       FROM anon_fingerprint WHERE fingerprint = ?`, fp,
  );
  if (!f) return error("notFound", 404);
  const versions = await c.anon.all<{ version: string; installs: number; total: number }>(
    `SELECT o.last_version AS version, COUNT(*) AS installs, SUM(o.count) AS total
       FROM anon_occurrence o JOIN installation i ON i.id = o.installation_id
      WHERE o.fingerprint = ? AND i.label IS NULL GROUP BY o.last_version ORDER BY o.last_version DESC`, fp,
  );
  const labels = await c.anon.all<{ label: string | null; installs: number; total: number }>(
    `SELECT i.label AS label, COUNT(*) AS installs, SUM(o.count) AS total
       FROM anon_occurrence o JOIN installation i ON i.id = o.installation_id
      WHERE o.fingerprint = ? GROUP BY i.label ORDER BY i.label`, fp,
  );
  let frames: unknown = [];
  try {
    frames = JSON.parse(f.frames);
  } catch {
    frames = [];
  }
  return json({
    fingerprint: f.fingerprint, fingerprintVersion: f.fingerprint_version, source: f.source, exceptionType: f.exception_type,
    titleKey: f.title_key, route: f.route, frames: Array.isArray(frames) ? frames : [], totalCount: f.total_count, installs: f.installs,
    firstSeenHour: f.first_seen_hour, lastSeenHour: f.last_seen_hour, firstVersion: f.first_version, lastVersion: f.last_version,
    createdUtc: f.created_utc, newNotifiedUtc: f.new_notified_utc, spreadNotifiedUtc: f.spread_notified_utc,
    versions, labels: labels.map((l) => ({ label: l.label ?? "customer", installs: l.installs, totalCount: l.total })),
  });
}

/** 總覽用：近 24 小時新出現的客戶指紋數。 */
export async function anonNewIn24h(c: ConsoleCtx): Promise<number> {
  const r = await c.anon.first<{ n: number }>(
    `SELECT COUNT(*) AS n FROM anon_fingerprint WHERE created_utc >= ? AND installs >= 1`, iso(c.rt.now() - DAY),
  );
  return r?.n ?? 0;
}

interface ReleaseRow {
  version: string;
  published_utc: string;
  security: number;
  notes_url: string | null;
  withdrawn: number;
  created_utc: string;
  updated_utc: string;
}

const releaseDto = (r: ReleaseRow) => ({
  version: r.version, publishedUtc: r.published_utc, security: r.security === 1, notesUrl: r.notes_url,
  withdrawn: r.withdrawn === 1, createdUtc: r.created_utc, updatedUtc: r.updated_utc,
});

/** 控制台列出的版本數（含撤回的；技術限制）。 */
export const RELEASE_LIST_LIMIT = 100;

export async function listReleases(c: ConsoleCtx): Promise<Response> {
  const rows = await c.anon.all<ReleaseRow>(
    `SELECT version, published_utc, security, notes_url, withdrawn, created_utc, updated_utc FROM release
      ORDER BY published_utc DESC, version DESC LIMIT ?`, RELEASE_LIST_LIMIT,
  );
  return json(rows.map(releaseDto));
}

async function body(req: Request): Promise<Record<string, unknown> | null> {
  const b = await req.json().catch(() => null);
  return typeof b === "object" && b !== null && !Array.isArray(b) ? (b as Record<string, unknown>) : null;
}

/** POST /api/releases：補登（發版那一步失敗時）。格式與發版登記同一份契約；已存在回 409。 */
export async function createRelease(c: ConsoleCtx, s: SessionInfo, req: Request): Promise<Response> {
  const b = await body(req);
  if (!b) return error("invalidInput", 400, { field: "body" });
  const now = c.rt.now();
  const candidate = {
    schema: "fw.release-admin.v1",
    version: b.version, publishedUtc: b.publishedUtc ?? iso(now), security: b.security ?? false, notesUrl: b.notesUrl ?? null,
  };
  if (Object.keys(b).some((k) => !["version", "publishedUtc", "security", "notesUrl"].includes(k))) {
    return error("invalidInput", 400, { field: Object.keys(b).find((k) => !["version", "publishedUtc", "security", "notesUrl"].includes(k)) });
  }
  const v = validate(RELEASE_ADMIN_SCHEMA, candidate);
  if (!v.ok) return error("invalidInput", 400, { field: v.path.slice(1) });
  const version = candidate.version as string;
  // 版本寫入與稽核待送在同一批（同一個交易）；稽核再補送到 ops_core（另一個 D1），沒送成的之後補（審查 M8）。
  // 待送排在寫入之前，條件是「版本還不存在」：重複新增（409）不留稽核
  const [, inserted] = await c.anon.batch([
    pendingAuditStmtIf(c.anon, now, { actor: "vendor", sessionRef: s.ref, action: "release.create", target: version, summary: JSON.stringify(candidate) },
      `NOT EXISTS (SELECT 1 FROM release WHERE version = ?)`, [version]),
    c.anon.stmt(
      `INSERT OR IGNORE INTO release (version, published_utc, security, notes_url, withdrawn, created_utc, updated_utc)
       VALUES (?, ?, ?, ?, 0, ?, ?)`,
      version, candidate.publishedUtc as string, candidate.security ? 1 : 0, candidate.notesUrl as string | null, iso(now), iso(now),
    ),
  ]);
  if (inserted !== 1) return error("duplicate", 409);
  await flushPendingAuditsQuietly(c.db, c.anon);
  return json({ version }, 201);
}

/** PATCH /api/releases/:version：改「含安全修正」、撤回或取消撤回。 */
export async function updateRelease(c: ConsoleCtx, s: SessionInfo, version: string, req: Request): Promise<Response> {
  const b = await body(req);
  if (!b) return error("invalidInput", 400, { field: "body" });
  for (const k of Object.keys(b)) if (k !== "security" && k !== "withdrawn") return error("invalidInput", 400, { field: k });
  const sets: string[] = [];
  const params: Param[] = [];
  for (const k of ["security", "withdrawn"] as const) {
    if (!(k in b)) continue;
    if (typeof b[k] !== "boolean") return error("invalidInput", 400, { field: k });
    sets.push(`${k} = ?`);
    params.push(b[k] ? 1 : 0);
  }
  if (sets.length === 0) return error("invalidInput", 400, { field: "body" });
  const now = c.rt.now();
  const [, changed] = await c.anon.batch([
    pendingAuditStmtIf(c.anon, now, { actor: "vendor", sessionRef: s.ref, action: "release.update", target: version, summary: JSON.stringify(b) },
      `EXISTS (SELECT 1 FROM release WHERE version = ?)`, [version]),
    c.anon.stmt(`UPDATE release SET ${sets.join(", ")}, updated_utc = ? WHERE version = ?`, ...params, iso(now), version),
  ]);
  if (changed !== 1) return error("notFound", 404);
  await flushPendingAuditsQuietly(c.db, c.anon);
  return json({ version });
}

