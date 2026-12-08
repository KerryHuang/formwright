// fw-ops-public（設計 §4.2、§7.4、§8.2）：地端匿名回報收件與公開版本清單。
// 不儲存、不記錄來源 IP（§14）：IP 只當限流鍵交給 Rate Limiting binding；wrangler 設定關掉 Workers Logs。
// 限流（O3-T11）：IP 與安裝識別碼每分鐘用 binding（不寫 D1）；binding 在執行環境不存在（例如免費方案不提供）時
// 這兩道直接略過，只靠每安裝每日與全帳號每日的 D1 計數（§7.4 末段的退路）。

import { Db, type Stmt } from "../shared/db";
import { realRuntime, type Runtime } from "../shared/runtime";
import { RELEASES_SCHEMA, TELEMETRY_SCHEMA, validate } from "../shared/schema";
import { loadSettings, type Settings } from "../shared/settings";
import { DAY, dayStart, iso } from "../shared/util";

export interface PublicEnv {
  /** ops_core：只讀廠商設定（anon.* 上限）。 */
  DB: D1Database;
  /** ops_anon：安裝、指紋、版本清單。 */
  ANON: D1Database;
  /** 每 IP 每 60 秒 10 次（wrangler 設定）；沒有這個 binding 時不做 IP 限流。 */
  IP_LIMITER?: RateLimit;
  /** 每安裝識別碼每 60 秒 2 次（wrangler 設定）；沒有時不做每分鐘的安裝限流。 */
  INSTALL_LIMITER?: RateLimit;
}

export interface PublicDeps {
  rt: Runtime;
  core: Db;
  anon: Db;
}

/** 匿名回報 body 上限（§17 技術限制）。 */
export const TELEMETRY_MAX_BYTES = 16 * 1024;
/** 版本清單回幾個版本（§8.2）。 */
export const RELEASES_LIMIT = 20;
/** binding 擋下時的 Retry-After（binding 的期間固定 60 秒）。 */
const LIMITER_RETRY_SECONDS = 60;

function json(body: unknown, status: number, headers: Record<string, string> = {}): Response {
  return Response.json(body, { status, headers: { "cache-control": "no-store", ...headers } });
}

const untilMidnight = (now: number) => Math.max(1, Math.ceil((dayStart(now) + DAY - now) / 1000));

async function limited(limiter: RateLimit | undefined, key: string): Promise<boolean> {
  if (!limiter) return false;
  const { success } = await limiter.limit({ key });
  return !success;
}

export async function handlePublic(req: Request, env: PublicEnv, d: PublicDeps): Promise<Response> {
  const path = new URL(req.url).pathname;
  if (path === "/v1/telemetry") {
    if (req.method !== "POST") return json({ code: "methodNotAllowed" }, 405);
    return telemetry(req, env, d);
  }
  if (path === "/v1/releases") {
    if (req.method !== "GET") return json({ code: "methodNotAllowed" }, 405);
    return releases(req, env, d);
  }
  return json({ code: "notFound" }, 404);
}

// 來源 IP：Cloudflare 放在 CF-Connecting-IP；只當限流鍵，不寫 D1、不寫 log
const ipOf = (req: Request) => req.headers.get("cf-connecting-ip") ?? "unknown";

interface Item {
  fingerprint: string;
  fingerprintVersion: number;
  source: string;
  exceptionType: string;
  titleKey: string;
  route: string | null;
  frames: string[];
  count: number;
  firstSeenHour: string;
  lastSeenHour: string;
  firstVersion: string;
  lastVersion: string;
}

interface Report {
  installationId: string;
  label: string | null;
  product: { version: string; commit: string };
  runtime: { database: string; os: string; container: boolean };
  items: Item[];
}

/** §7.4 的順序：大小 → IP 限流 → 格式 → 安裝限流（每分鐘、每日）→ 全帳號每日 → 寫入 → 202。被擋的請求都不寫 D1。 */
async function telemetry(req: Request, env: PublicEnv, d: PublicDeps): Promise<Response> {
  if (Number(req.headers.get("content-length") ?? "0") > TELEMETRY_MAX_BYTES) return json({ code: "tooLarge" }, 413);
  const bytes = new Uint8Array(await req.arrayBuffer());
  if (bytes.byteLength > TELEMETRY_MAX_BYTES) return json({ code: "tooLarge" }, 413);
  if (await limited(env.IP_LIMITER, ipOf(req))) {
    return json({ code: "rateLimited" }, 429, { "retry-after": String(LIMITER_RETRY_SECONDS) });
  }
  let body: unknown;
  try {
    body = JSON.parse(new TextDecoder("utf-8", { fatal: true, ignoreBOM: false }).decode(bytes));
  } catch {
    return json({ code: "invalidPayload", path: "" }, 400);
  }
  const verdict = validate(TELEMETRY_SCHEMA, body);
  if (!verdict.ok) return json({ code: "invalidPayload", path: verdict.path }, 400);
  const r = body as Report;
  if (await limited(env.INSTALL_LIMITER, r.installationId)) {
    return json({ code: "rateLimited" }, 429, { "retry-after": String(LIMITER_RETRY_SECONDS) });
  }

  // 讀設定失敗回 503（不用出廠值硬跑）
  let settings: Settings;
  try {
    settings = await loadSettings(d.core);
  } catch {
    return json({ code: "unavailable" }, 503);
  }
  const now = d.rt.now();
  const day = iso(now).slice(0, 10);
  const inst = await d.anon.first<{ report_day: string; report_count: number }>(
    `SELECT report_day, report_count FROM installation WHERE id = ?`, r.installationId,
  );
  // 上限是讀了再寫的近似值：並行的請求可能多收幾份（同一安裝每分鐘還有 binding 擋）
  if (inst && inst.report_day === day && inst.report_count >= settings.int("anon.maxReportsPerInstallPerDay")) {
    return json({ code: "rateLimited" }, 429, { "retry-after": String(untilMidnight(now)) });
  }
  const daily = await d.anon.first<{ accepted: number }>(`SELECT accepted FROM anon_daily WHERE day = ?`, day);
  if ((daily?.accepted ?? 0) >= settings.int("anon.maxReportsPerDay")) {
    return json({ code: "quotaExceeded" }, 503, { "retry-after": String(untilMidnight(now)) });
  }

  await d.anon.batch(await writeReport(d.anon, r, now, settings));
  return json({ accepted: r.items.length }, 202);
}

/** 一份回報的寫入（一個 batch＝一個交易，§7.4 第 6 步）。 */
async function writeReport(db: Db, r: Report, now: number, settings: Settings): Promise<Stmt[]> {
  const nowIso = iso(now);
  const day = nowIso.slice(0, 10);
  // 同一份裡重複的指紋只算最後一件（產品不會這樣送；防呆，不讓同一列在一個 batch 裡加兩次）
  const items = [...new Map(r.items.map((i) => [i.fingerprint, i])).values()];
  const marks = items.map(() => "?").join(", ");
  const prev = await db.all<{ fingerprint: string; count: number }>(
    `SELECT fingerprint, count FROM anon_occurrence WHERE installation_id = ? AND fingerprint IN (${marks})`,
    r.installationId, ...items.map((i) => i.fingerprint),
  );
  const prevCount = new Map(prev.map((p) => [p.fingerprint, p.count]));
  const customer = r.label === null;
  const threshold = settings.int("anon.spreadThreshold");
  const stmts: Stmt[] = [
    db.stmt(
      `INSERT INTO installation (id, label, first_seen_utc, last_seen_utc, last_version, database, os, container, report_day, report_count)
       VALUES (?1, ?2, ?3, ?3, ?4, ?5, ?6, ?7, ?8, 1)
       ON CONFLICT(id) DO UPDATE SET
         label = excluded.label, last_seen_utc = excluded.last_seen_utc, last_version = excluded.last_version,
         database = excluded.database, os = excluded.os, container = excluded.container,
         report_count = CASE WHEN report_day = excluded.report_day THEN report_count + 1 ELSE 1 END,
         report_day = excluded.report_day`,
      r.installationId, r.label, nowIso, r.product.version, r.runtime.database, r.runtime.os, r.runtime.container ? 1 : 0, day,
    ),
    db.stmt(
      `INSERT INTO anon_daily (day, accepted) VALUES (?, 1) ON CONFLICT(day) DO UPDATE SET accepted = accepted + 1`, day,
    ),
  ];
  for (const i of items) {
    const before = prevCount.get(i.fingerprint);
    // 增量：這份的累計－上次記的累計；累計變小（客戶清了資料或還原）時以這份為準
    const delta = before === undefined || i.count < before ? i.count : i.count - before;
    const newInstall = before === undefined ? 1 : 0;
    stmts.push(db.stmt(
      `INSERT INTO anon_occurrence (fingerprint, installation_id, count, first_seen_hour, last_seen_hour, last_version, updated_utc)
       VALUES (?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(fingerprint, installation_id) DO UPDATE SET
         count = excluded.count,
         last_seen_hour = MAX(last_seen_hour, excluded.last_seen_hour),
         last_version = excluded.last_version,
         updated_utc = excluded.updated_utc`,
      i.fingerprint, r.installationId, i.count, i.firstSeenHour, i.lastSeenHour, i.lastVersion, nowIso,
    ));
    // 只計客戶安裝（label NULL）；示範與開發的只留 occurrence，不加總、不推播（§7.5）
    const addCount = customer ? delta : 0;
    const addInstalls = customer ? newInstall : 0;
    stmts.push(db.stmt(
      `INSERT INTO anon_fingerprint (fingerprint, fingerprint_version, source, exception_type, title_key, route, frames,
         total_count, installs, first_seen_hour, last_seen_hour, first_version, last_version, created_utc, updated_utc, notify_pending)
       VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?14, CASE WHEN ?9 >= 1 THEN 1 ELSE 0 END)
       ON CONFLICT(fingerprint) DO UPDATE SET
         total_count = total_count + excluded.total_count,
         installs = installs + excluded.installs,
         route = COALESCE(route, excluded.route),
         frames = CASE WHEN frames = '[]' THEN excluded.frames ELSE frames END,
         first_seen_hour = MIN(first_seen_hour, excluded.first_seen_hour),
         last_version = CASE WHEN excluded.last_seen_hour >= last_seen_hour THEN excluded.last_version ELSE last_version END,
         last_seen_hour = MAX(last_seen_hour, excluded.last_seen_hour),
         updated_utc = excluded.updated_utc,
         notify_pending = CASE
           WHEN installs + excluded.installs >= 1 AND new_notified_utc IS NULL THEN 1
           WHEN installs + excluded.installs >= ?15 AND spread_notified_utc IS NULL THEN 1
           ELSE notify_pending END`,
      i.fingerprint, i.fingerprintVersion, i.source, i.exceptionType, i.titleKey, i.route, JSON.stringify(i.frames),
      addCount, addInstalls, i.firstSeenHour, i.lastSeenHour, i.firstVersion, i.lastVersion, nowIso, threshold,
    ));
  }
  return stmts;
}

/** GET /v1/releases（§8.2）：只讀 D1、不寫；同樣有 IP 限流。不收任何查詢參數（有也忽略）。 */
async function releases(req: Request, env: PublicEnv, d: PublicDeps): Promise<Response> {
  if (await limited(env.IP_LIMITER, ipOf(req))) {
    return json({ code: "rateLimited" }, 429, { "retry-after": String(LIMITER_RETRY_SECONDS) });
  }
  const rows = await d.anon.all<{ version: string; published_utc: string; security: number; notes_url: string | null }>(
    `SELECT version, published_utc, security, notes_url FROM release WHERE withdrawn = 0 ORDER BY published_utc DESC, version DESC LIMIT ?`,
    RELEASES_LIMIT,
  );
  const body = {
    schema: "fw.releases.v1",
    releases: rows.map((r) => ({ version: r.version, publishedUtc: r.published_utc, security: r.security === 1, notesUrl: r.notes_url })),
  };
  // 自己先驗一次：D1 裡的值（控制台補登的）不合契約就是維運中心的錯，回 500 而不是把壞資料交給產品
  if (!validate(RELEASES_SCHEMA, body).ok) return json({ code: "internal" }, 500);
  return json(body, 200);
}

export default {
  async fetch(req: Request, env: PublicEnv): Promise<Response> {
    try {
      return await handlePublic(req, env, { rt: realRuntime, core: new Db(env.DB), anon: new Db(env.ANON) });
    } catch {
      // 不記錄請求內容與來源（§14）；產品端遇到 503 下一輪再送
      return json({ code: "unavailable" }, 503);
    }
  },
} satisfies ExportedHandler<PublicEnv>;
