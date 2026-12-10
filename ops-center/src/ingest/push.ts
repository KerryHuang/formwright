// 雲端事件推送收件（設計 §5.3、§5.4、§6.3、§6.5；o3c）：POST /v1/push。
// 驗簽（金鑰密封存 D1）→ 驗契約 → 防重放 → 快照沒變只合併寫心跳；變了就逐件比對，轉換、歷程與推播列放在同一個 db.batch()。
// 每分鐘的 cron 另跑推送中斷偵測（runPushStale）與嚴重事件的重複提醒（runRenotify）。

import type { Channel } from "../shared/channels";
import type { Db, Stmt } from "../shared/db";
import { CLOCK_SKEW_SECONDS, verifySigned } from "../shared/hmac";
import { enqueueStmts, type Guard, type Message } from "../shared/outbox";
import type { ChannelEnv, Runtime } from "../shared/runtime";
import limits from "../../../shared/ops-center/limits.json";
import { parsePushBody, validatePush } from "../shared/push-contract";
import { importSealingKey, unseal } from "../shared/sealing";
import { loadSettings, type Settings } from "../shared/settings";
import { CATEGORY_TEXT, SEVERITY_ICON, SEVERITY_TEXT, titleText } from "../shared/titles";
import { durationText, HOUR, iso, MINUTE, taipeiTime } from "../shared/util";

/** 推送 body 上限（§5.3 第 1 步，技術限制）：單一來源 shared/ops-center/limits.json，產品組快照時按同一個值截斷。 */
export const PUSH_MAX_BYTES: number = limits.pushMaxBytes;
/** 每輪最多處理幾件重複提醒（§6.2 單輪上限：推播每輪最多送 10 則）。 */
export const RENOTIFY_PER_ROUND = 10;

export interface PushEnv {
  /** 推送金鑰的密封金鑰（AES-256，base64url 32 位元組；§5.3、§11 第 11 項）。沒設時一律當成找不到金鑰（fail closed）。 */
  KEY_SEALING_KEY?: string;
}

/** 金鑰密文的 AAD：綁定金鑰編號，密文搬到別列就解不開。控制台產生金鑰時用同一個。 */
export const keyAad = (keyId: string) => `push-key:${keyId}`;

export interface OpenItem {
  id: number;
  fingerprint: string;
  fingerprintVersion: number;
  source: string;
  category: string;
  severity: Severity;
  status: string;
  code: string;
  titleKey: string;
  titleParams: Record<string, string | number>;
  moduleKey: string | null;
  ruleKind: string | null;
  ruleId: number | null;
  route: string | null;
  count: number;
  firstSeenUtc: string;
  lastSeenUtc: string;
  firstVersion: string;
  lastVersion: string;
  lastRequestId: string | null;
  regression: boolean;
  reopenCount: number;
}

export interface Snapshot {
  /** body 格式版本（o3d §3.1）：v1 沒有缺席證明；v2 必有。路由都是 /v1/push。 */
  schema: "fw.push.v1" | "fw.push.v2";
  generatedUtc: string;
  instance: { version: string; commit: string; database: string; pushIntervalMinutes: number };
  health: { overall: string; checks: { code: string; status: string }[] };
  open: OpenItem[];
  openTruncated: number;
  resolved: { fingerprint: string; resolvedUtc: string; reason: string }[];
  /** 產品還沒送的結案數（緩衝內或下一頁）：大於 0 時不判定消失（複審 r2 M1）。 */
  resolvedPending: number;
  snapshotHash: string;
  /**
   * v2 的缺席證明（o3d §3.1、§4.3）：complete 時兩個陣列是「不在明細裡、但仍須保護」的完整清單，清單之外的未結事件可以逐件判定消失；
   * 非完整狀態兩個陣列一定是空的，改用 v1 的全域守衛。
   */
  absenceProof?: { status: "complete" | "fingerprintLimitExceeded" | "byteBudgetExceeded"; omittedOpenFingerprints: string[]; pendingResolvedFingerprints: string[] };
}

export type Severity = "info" | "warning" | "critical";
const RANK: Record<Severity, number> = { info: 0, warning: 1, critical: 2 };
export const raise = (s: Severity): Severity => (s === "info" ? "warning" : "critical");

interface InstanceRow {
  id: string;
  name: string;
  muted: number;
  last_snapshot_hash: string | null;
  last_generated_utc: string | null;
  last_batch: string | null;
  last_push_utc: string | null;
  push_interval_minutes: number | null;
  push_state: "unknown" | "ok" | "stale";
  push_state_since_utc: string | null;
  stale_notified: number;
}

export interface IncidentRow {
  instance_id: string;
  fingerprint: string;
  product_id: number;
  fingerprint_version: number;
  source: string;
  category: string;
  severity: Severity;
  reported_severity: Severity;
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
  notified_key: string | null;
  last_notified_utc: string | null;
}

export interface PushDeps {
  db: Db;
  rt: Runtime;
  /** 推播在回應之後送（ctx.waitUntil），不拖慢回給產品的回應（§6.5）。 */
  waitUntil(p: Promise<unknown>): void;
  /** 回應後送出佇列；正式環境是 processOutbox。 */
  flush(settings: Settings): Promise<void>;
}

const reply = (status: number, body: Record<string, unknown>, headers?: Record<string, string>) =>
  Response.json(body, { status, headers });

export async function handlePush(req: Request, env: PushEnv & ChannelEnv, d: PushDeps): Promise<Response> {
  const now = d.rt.now();
  const sealing = await importSealingKey(env.KEY_SEALING_KEY);
  let instanceId = "";
  // 驗證順序（§5.3）：標頭與大小 → 時間窗 → 金鑰（不存在 unknownKey、撤銷或過期 keyRevoked）→ 簽章
  const v = await verifySigned(req, PUSH_MAX_BYTES, now, async (keyId) => {
    const k = await d.db.first<{ instance_id: string; sealed: string; state: string; retire_after_utc: string | null }>(
      `SELECT instance_id, sealed, state, retire_after_utc FROM push_key WHERE key_id = ?`, keyId,
    );
    if (!k) return "unknown";
    if (k.state === "revoked" || (k.state === "retiring" && k.retire_after_utc !== null && k.retire_after_utc <= iso(now))) return "revoked";
    if (!sealing) {
      console.error("KEY_SEALING_KEY 沒設定或格式不對，推送一律拒收");
      return "unknown";
    }
    const raw = await unseal(sealing, k.sealed, keyAad(keyId));
    if (!raw) return "unknown";
    instanceId = k.instance_id;
    return { key: raw };
  });
  if (!v.ok) return reply(v.status, { code: v.code }, v.headers);

  let body: unknown;
  try {
    // 數字照原文判斷（O3D-I14）：不能用一般 JSON.parse，小數原文會先捨入成整數
    body = parsePushBody(new TextDecoder("utf-8", { fatal: true, ignoreBOM: false }).decode(v.body));
  } catch {
    return reply(400, { code: "invalidPayload", path: "" });
  }
  // 依 body 的 schema 選 v1／v2 契約，再驗 JSON schema 表達不了的跨欄位限制（指紋不重複、v2 缺席證明，o3d §3.3、§7）。
  // 一律在任何寫入與心跳捷徑之前：雜湊和上一輪相同也不能掩蓋壞證明（O3D-AC9）。
  // open[] 重複會走兩次 INSERT 撞主鍵、每輪 503（審查 S7）；resolved[] 重複會重記結案歷程、後一筆的原因蓋掉前一筆（複審 r5 M2）
  const verdict = validatePush(body);
  if (!verdict.ok) return reply(400, { code: "invalidPayload", path: verdict.path });
  const snap = body as Snapshot;
  // 快照時間比維運中心快超過時間窗就拒收（審查 S6）：防重放只擋「較舊」的，一份 generatedUtc 很遠的快照會讓之後所有正常快照都回 409、
  // 產品又把 409 當成功，維運中心從此不更新。和標頭時間戳同一個回應，產品端照時鐘差處理
  if (Date.parse(snap.generatedUtc) > now + CLOCK_SKEW_SECONDS * 1000) {
    return reply(401, { code: "clockSkew" }, { "x-fw-server-time": String(Math.floor(now / 1000)) });
  }
  return applySnapshot(d, env, instanceId, v.keyId, snap, now);
}

/** 依規則決定雲端事件的推播通道（§6.5）；靜音的實例一律不推。 */
export function incidentChannels(settings: Settings, category: string, severity: Severity, muted: boolean): Channel[] {
  if (muted) return [];
  const out: Channel[] = [];
  for (const ch of ["telegram", "email"] as const) {
    const r = settings.rules(ch === "telegram" ? "notify.telegramRules" : "notify.emailRules");
    let on = false;
    if (category === "security") on = r.cloudSecurity === true;
    else if (category === "config") on = r.cloudConfig === true;
    else {
      const cap = category === "defect" ? "cloudDefect" : "cloudInfra";
      on = (severity === "critical" && (r[`${cap}Critical`] === true || r[`${cap}Warning`] === true))
        || (severity === "warning" && r[`${cap}Warning`] === true);
    }
    if (on) out.push(ch);
  }
  return out;
}

function pushStaleChannels(settings: Settings): Channel[] {
  const out: Channel[] = [];
  if (settings.rules("notify.telegramRules").pushStale === true) out.push("telegram");
  if (settings.rules("notify.emailRules").pushStale === true) out.push("email");
  return out;
}

const TRANSITION_TEXT: Record<string, string> = { opened: "新", regressed: "回歸", escalated: "升級", renotify: "仍未處理" };

function link(env: ChannelEnv, instanceId: string, fp: string): string {
  return env.CONSOLE_URL ? `\n${env.CONSOLE_URL.replace(/\/$/, "")}/incidents/${encodeURIComponent(instanceId)}/${fp}` : "";
}

export function incidentMessage(
  env: ChannelEnv, inst: { id: string; name: string }, row: Pick<IncidentRow, "fingerprint" | "category" | "severity" | "title_key" | "title_params" | "count" | "last_version">,
  transition: string, dedupeKey: string, replyToKey?: string,
): Message {
  const params = JSON.parse(row.title_params) as Record<string, unknown>;
  const head = `${SEVERITY_ICON[row.severity] ?? "⚪"} [${inst.name}] ${CATEGORY_TEXT[row.category] ?? row.category}（${TRANSITION_TEXT[transition] ?? transition}）`;
  return {
    dedupeKey,
    kind: "incident",
    subject: head,
    body: `${head}\n${titleText(row.title_key, params)}\n嚴重度 ${SEVERITY_TEXT[row.severity] ?? row.severity}　次數 ${row.count}　版本 ${row.last_version}${link(env, inst.id, row.fingerprint)}`,
    replyToKey,
  };
}

/** 一個轉換的推播 dedupe_key（§6.5：實例:指紋:轉換:重開次數；升級另帶嚴重度，同一次重開可以升兩級）。 */
export const incidentKey = (inst: string, fp: string, transition: string, reopen: number, extra?: string) =>
  `inc:${inst}:${fp}:${transition}:${reopen}${extra ? `:${extra}` : ""}`;

async function applySnapshot(d: PushDeps, env: ChannelEnv, instanceId: string, keyId: string, snap: Snapshot, now: number): Promise<Response> {
  const db = d.db;
  const settings = await loadSettings(db);
  const nowIso = iso(now);
  const inst = await db.first<InstanceRow>(
    `SELECT id, name, muted, last_snapshot_hash, last_generated_utc, last_batch, last_push_utc, push_interval_minutes, push_state,
            push_state_since_utc, stale_notified
       FROM instance WHERE id = ?`, instanceId,
  );
  if (!inst) return reply(401, { code: "unknownKey" });
  // 防重放（§5.3 第 6 步）：比這個實例記下的還舊的快照不改狀態
  if (inst.last_generated_utc !== null && snap.generatedUtc < inst.last_generated_utc) return reply(409, { code: "staleSnapshot" });

  const heartbeatMs = settings.int("push.heartbeatWriteMinutes") * MINUTE;
  const recovering = inst.push_state !== "ok";
  const stmts: Stmt[] = [];
  let enqueued = false;
  const muted = inst.muted === 1;

  // 推送恢復（§6.3）：只有推過「推送中斷」的才推「恢復」，回覆原推播
  const recoveryStmts = (guard: Guard): Stmt[] => {
    if (inst.push_state !== "stale" || inst.stale_notified !== 1 || muted) return [];
    const channels = pushStaleChannels(settings);
    if (channels.length === 0) return [];
    const since = inst.push_state_since_utc ?? nowIso;
    enqueued = true;
    return enqueueStmts(db, {
      dedupeKey: `push:${inst.id}:ok:${nowIso}`,
      kind: "push",
      subject: `✅ [${inst.name}] 推送恢復`,
      body: `✅ [${inst.name}] 推送恢復\n中斷了約 ${durationText(now - Date.parse(since))}　時間：${taipeiTime(now)}`,
      replyToKey: `push:${inst.id}:stale:${since}`,
    }, channels, now, guard);
  };

  // 雜湊不含 resolved[]：雜湊相同但帶了結案清單（緩衝或分頁送出的結案）時不能走心跳捷徑，要照完整比對處理完才回成功，
  // 否則產品把回應當成功、水位越過這些結案，維運中心卻沒記（審查 r2 M2）。結案處理是冪等的，重送不會重複記歷程或推播
  if (snap.snapshotHash === inst.last_snapshot_hash && snap.resolved.length === 0) {
    // 快照沒變：只合併寫心跳（§5.4 第 1 步、O3-AC16）；從中斷或未知狀態回來、或產品的推送間隔改了時一定寫
    const due = inst.last_push_utc === null || Date.parse(inst.last_push_utc) <= now - heartbeatMs;
    const intervalChanged = inst.push_interval_minutes !== snap.instance.pushIntervalMinutes;
    if (due || recovering || intervalChanged) {
      stmts.push(db.stmt(
        `UPDATE instance SET last_push_utc = ?1, push_state = 'ok',
           push_state_since_utc = CASE WHEN push_state = 'ok' THEN push_state_since_utc ELSE ?1 END, stale_notified = 0,
           push_interval_minutes = ?4
         WHERE id = ?2 AND push_state = ?3`,
        nowIso, inst.id, inst.push_state, snap.instance.pushIntervalMinutes,
      ));
      stmts.push(...recoveryStmts({ sql: `EXISTS (SELECT 1 FROM instance WHERE id = ? AND push_state = 'ok' AND last_push_utc = ?)`, params: [inst.id, nowIso] }));
      stmts.push(db.stmt(`UPDATE push_key SET last_used_utc = ? WHERE key_id = ?`, nowIso, keyId));
      await db.batch(stmts);
      if (enqueued) d.waitUntil(d.flush(settings));
    }
    return reply(200, { code: "unchanged" });
  }

  // 快照變了（或帶了結案清單）：讀這個實例未結的事件，加上快照裡提到的指紋（已結案的要判斷回歸）
  const mentioned = [...snap.open.map((i) => i.fingerprint), ...snap.resolved.map((r) => r.fingerprint)];
  const existingRows = await db.all<IncidentRow>(
    `SELECT * FROM incident WHERE instance_id = ? AND (status != 'resolved' OR fingerprint IN (SELECT value FROM json_each(?)))`,
    inst.id, JSON.stringify(mentioned),
  );
  const existing = new Map(existingRows.map((r) => [r.fingerprint, r]));
  const batchId = crypto.randomUUID();
  // 先以讀到的狀態為條件更新實例並記下批次識別；之後每一列都以「實例的批次識別是這一批」為條件（並行時只有一批成立）
  stmts.push(db.stmt(
    `UPDATE instance SET last_snapshot_hash = ?1, last_generated_utc = ?2, last_batch = ?3, version = ?4, commit_sha = ?5, database = ?6,
       last_push_utc = ?7, push_state = 'ok', push_state_since_utc = CASE WHEN push_state = 'ok' THEN push_state_since_utc ELSE ?7 END,
       stale_notified = 0, push_interval_minutes = ?11
     WHERE id = ?8 AND last_batch IS ?9 AND last_generated_utc IS ?10`,
    snap.snapshotHash, snap.generatedUtc, batchId, snap.instance.version, snap.instance.commit, snap.instance.database, nowIso,
    inst.id, inst.last_batch, inst.last_generated_utc, snap.instance.pushIntervalMinutes,
  ));
  const guard: Guard = { sql: `EXISTS (SELECT 1 FROM instance WHERE id = ? AND last_batch = ?)`, params: [inst.id, batchId] };
  const g = ` AND ${guard.sql}`;
  stmts.push(...recoveryStmts(guard));
  stmts.push(db.stmt(`UPDATE push_key SET last_used_utc = ? WHERE key_id = ?${g}`, nowIso, keyId, ...guard.params));

  const regressionRaise = settings.bool("notify.regressionRaise");
  const history = (fp: string, transition: string, severity: string, detail: string | null = null) =>
    db.stmt(
      `INSERT INTO incident_history (instance_id, fingerprint, transition, severity, created_utc, detail) SELECT ?, ?, ?, ?, ?, ? WHERE ${guard.sql}`,
      inst.id, fp, transition, severity, nowIso, detail, ...guard.params,
    );
  let transitions = 0;
  const openFps = new Set<string>();

  for (const it of snap.open) {
    openFps.add(it.fingerprint);
    const ex = existing.get(it.fingerprint);
    let transition: "opened" | "regressed" | "escalated" | "deescalated" | "updated" | null = null;
    let raised = ex?.raised ?? 0;
    if (!ex) {
      transition = "opened";
      raised = 0;
    } else if (ex.status === "resolved") {
      transition = "regressed";
      raised = regressionRaise ? 1 : 0;
    }
    const severity: Severity = raised ? raise(it.severity) : it.severity;
    if (ex && ex.status !== "resolved") {
      if (RANK[severity] > RANK[ex.severity]) transition = "escalated";
      else if (RANK[severity] < RANK[ex.severity]) transition = "deescalated";
      else if (changed(ex, it)) transition = "updated";
    }
    if (transition === null) continue;
    transitions++;

    const params = JSON.stringify(it.titleParams);
    const row = {
      fingerprint: it.fingerprint, category: it.category, severity, title_key: it.titleKey, title_params: params, count: it.count,
      last_version: it.lastVersion,
    };
    let notifiedKey = ex && transition !== "regressed" ? ex.notified_key : null;
    let lastNotified = ex && transition !== "regressed" ? ex.last_notified_utc : null;
    let enqueue: Stmt[] = [];
    if (transition === "opened" || transition === "regressed" || transition === "escalated") {
      const channels = incidentChannels(settings, it.category, severity, muted);
      if (channels.length > 0) {
        const key = incidentKey(inst.id, it.fingerprint, transition, it.reopenCount, transition === "escalated" ? severity : undefined);
        enqueue = enqueueStmts(db, incidentMessage(env, inst, row, transition, key), channels, now, guard);
        notifiedKey = key;
        lastNotified = nowIso;
        enqueued = true;
      }
    }
    const common = [
      it.id, it.fingerprintVersion, it.source, it.category, severity, it.severity, raised, it.status, it.code, it.titleKey, params,
      it.moduleKey, it.ruleKind, it.ruleId, it.route, it.count, it.firstSeenUtc, it.lastSeenUtc, it.firstVersion, it.lastVersion,
      it.lastRequestId, it.regression ? 1 : 0, it.reopenCount, notifiedKey, lastNotified, nowIso,
    ] as const;
    if (!ex) {
      stmts.push(db.stmt(
        `INSERT INTO incident (product_id, fingerprint_version, source, category, severity, reported_severity, raised, status, code, title_key,
           title_params, module_key, rule_kind, rule_id, route, count, first_seen_utc, last_seen_utc, first_version, last_version,
           last_request_id, regression, reopen_count, notified_key, last_notified_utc, updated_utc, instance_id, fingerprint, opened_utc)
         SELECT ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ? WHERE ${guard.sql}`,
        ...common, inst.id, it.fingerprint, nowIso, ...guard.params,
      ));
    } else {
      // 回歸＝重開：開啟時間重算、結案與廠商確認清掉
      const reopen = transition === "regressed";
      stmts.push(db.stmt(
        `UPDATE incident SET product_id = ?, fingerprint_version = ?, source = ?, category = ?, severity = ?, reported_severity = ?, raised = ?,
           status = ?, code = ?, title_key = ?, title_params = ?, module_key = ?, rule_kind = ?, rule_id = ?, route = ?, count = ?,
           first_seen_utc = ?, last_seen_utc = ?, first_version = ?, last_version = ?, last_request_id = ?, regression = ?, reopen_count = ?,
           notified_key = ?, last_notified_utc = ?, updated_utc = ?
           ${reopen ? ", opened_utc = ?, resolved_utc = NULL, resolved_reason = NULL, vendor_ack_utc = NULL" : ""}
         WHERE instance_id = ? AND fingerprint = ?${g}`,
        ...common, ...(reopen ? [nowIso] : []), inst.id, it.fingerprint, ...guard.params,
      ));
    }
    if (transition !== "updated") stmts.push(history(it.fingerprint, transition, severity, transition === "regressed" && raised ? "raised" : null));
    stmts.push(...enqueue);
  }

  // 結案（§5.4）：只有推播過的事件才推「已結案」，回覆原推播（只走 Telegram，回覆標記只在 Telegram 有意義）。
  // 已被判成消失（missingFromSnapshot）的，後到的正式結案照樣套用：校正結案時間與原因、補一則「已結案」（複審 r2 M1）；
  // 其他已結案的略過（冪等：重送同一份結案清單不重記）
  const resolvedFps = new Set<string>();
  for (const r of snap.resolved) {
    resolvedFps.add(r.fingerprint);
    const ex = existing.get(r.fingerprint);
    if (!ex || openFps.has(r.fingerprint)) continue;
    if (ex.status === "resolved" && ex.resolved_reason !== "missingFromSnapshot") continue;
    transitions++;
    stmts.push(db.stmt(
      `UPDATE incident SET status = 'resolved', resolved_utc = ?, resolved_reason = ?, updated_utc = ? WHERE instance_id = ? AND fingerprint = ?${g}`,
      r.resolvedUtc, r.reason, nowIso, inst.id, r.fingerprint, ...guard.params,
    ));
    stmts.push(history(r.fingerprint, "resolved", ex.severity, r.reason));
    if (ex.notified_key && !muted) {
      const notifiedTelegram: Guard = {
        sql: `${guard.sql} AND EXISTS (SELECT 1 FROM notify_outbox WHERE dedupe_key = ? AND channel = 'telegram')`,
        params: [...guard.params, ex.notified_key],
      };
      const head = `✅ [${inst.name}] ${CATEGORY_TEXT[ex.category] ?? ex.category}（已結案）`;
      stmts.push(...enqueueStmts(db, {
        dedupeKey: incidentKey(inst.id, r.fingerprint, "resolved", ex.reopen_count),
        kind: "incident",
        subject: head,
        body: `${head}\n${titleText(ex.title_key, JSON.parse(ex.title_params) as Record<string, unknown>)}${link(env, inst.id, r.fingerprint)}`,
        silent: true,
        replyToKey: ex.notified_key,
      }, ["telegram"], now, notifiedTelegram));
      enqueued = true;
    }
  }

  // 消失（§5.4 vanished）：維運中心記為未結、快照沒有、結案清單也沒有 → 記為結案，不推。
  // v2 完整證明（o3d §4.3）：產品把「沒放進明細、但仍須保護」的未結與待送結案指紋列全了，不在這兩份清單的才判消失；
  // 其他事件的結案、緩衝與明細截斷不再擋住它。v1 或非完整證明沿用全域守衛：有截斷或還有結案沒送完（緩衝內或下一頁）時先不判定，
  // 那件多半就在裡面，等正式結案送來（複審 r2 M1）。兩個分支都記 missingFromSnapshot、結案時間是這次比對時間
  const proof = snap.schema === "fw.push.v2" && snap.absenceProof?.status === "complete"
    ? new Set([...snap.absenceProof.omittedOpenFingerprints, ...snap.absenceProof.pendingResolvedFingerprints])
    : null;
  if (proof !== null || (snap.openTruncated === 0 && snap.resolvedPending === 0)) {
    for (const ex of existingRows) {
      if (ex.status === "resolved" || openFps.has(ex.fingerprint) || resolvedFps.has(ex.fingerprint)) continue;
      if (proof?.has(ex.fingerprint)) continue;
      transitions++;
      stmts.push(db.stmt(
        `UPDATE incident SET status = 'resolved', resolved_utc = ?, resolved_reason = 'missingFromSnapshot', updated_utc = ?
          WHERE instance_id = ? AND fingerprint = ?${g}`,
        nowIso, nowIso, inst.id, ex.fingerprint, ...guard.params,
      ));
      stmts.push(history(ex.fingerprint, "vanished", ex.severity, "missingFromSnapshot"));
    }
  }

  let results: number[];
  try {
    results = await db.batch(stmts);
  } catch (e) {
    // 寫入失敗回 503，產品下一輪重送同一份快照（§5.4 第 4 步）
    console.error("push apply failed", e instanceof Error ? e.message : String(e));
    return reply(503, { code: "unavailable" });
  }
  // 並行的另一份快照先套用了：回 503 讓產品下一輪重送（審查 S3）。不回 409 staleSnapshot：產品把它當成功、推進結案水位，
  // 被擠掉的若是較新的快照，它的 resolved[] 就再也不會送
  if (results[0] !== 1) return reply(503, { code: "conflict" });
  if (enqueued) d.waitUntil(d.flush(settings));
  return reply(200, { code: "accepted", transitions });
}

/** 快照帶來的任何欄位有變（updated：寫入但不記歷程、不推播）。比對的欄位就是 UPDATE 會寫的欄位，漏一個就會漏寫（審查 S9）。 */
function changed(ex: IncidentRow, it: OpenItem): boolean {
  return ex.count !== it.count || ex.last_seen_utc !== it.lastSeenUtc || ex.status !== it.status || ex.last_version !== it.lastVersion
    || ex.last_request_id !== it.lastRequestId || ex.title_params !== JSON.stringify(it.titleParams) || ex.reopen_count !== it.reopenCount
    || ex.regression !== (it.regression ? 1 : 0) || ex.product_id !== it.id || ex.reported_severity !== it.severity || ex.code !== it.code
    || ex.route !== it.route || ex.first_seen_utc !== it.firstSeenUtc
    || ex.category !== it.category || ex.source !== it.source || ex.title_key !== it.titleKey || ex.module_key !== it.moduleKey
    || ex.rule_kind !== it.ruleKind || ex.rule_id !== it.ruleId || ex.fingerprint_version !== it.fingerprintVersion
    || ex.first_version !== it.firstVersion;
}

export interface CronContext {
  db: Db;
  rt: Runtime;
  env: ChannelEnv;
  settings: Settings;
}

/**
 * 推送中斷判定門檻（§6.3，o3c r2）：max(push.staleMinutes, 產品推送間隔 × 2)＋心跳合併間隔。
 * 快照沒變時心跳最多晚一個合併間隔才寫，產品排程器的 tick 與慢工作又會再晚一點；門檻加上整個合併間隔，寧可晚報、不誤報（審查 S1）。
 * 客戶把推送間隔調大時（快照帶來的 pushIntervalMinutes），門檻至少容得下漏一輪，不會每輪交替推「中斷／恢復」（審查 S2）。
 */
export function staleThresholdMinutes(settings: Settings, pushIntervalMinutes: number | null = null): number {
  return Math.max(settings.int("push.staleMinutes"), (pushIntervalMinutes ?? 0) * 2) + settings.int("push.heartbeatWriteMinutes");
}

/**
 * 推送中斷（§6.3）：最後心跳超過門檻的實例記 stale 並推「推送中斷」；同一實例關聯的探測目標是 down 時只記狀態不推
 * （根因是整台掛了，探測已推過），之後探測恢復而推送仍中斷時補推。只在狀態改變時寫。
 */
export async function runPushStale(c: CronContext): Promise<number> {
  const now = c.rt.now();
  // 先用最小門檻（不看產品間隔）撈候選，再逐實例套各自的門檻
  const cutoff = iso(now - staleThresholdMinutes(c.settings) * MINUTE);
  const candidates = await c.db.all<InstanceRow & { probe_down: number }>(
    `SELECT i.id, i.name, i.muted, i.last_push_utc, i.push_interval_minutes, i.push_state, i.push_state_since_utc, i.stale_notified,
            EXISTS (SELECT 1 FROM probe_target t WHERE t.instance_id = i.id AND t.enabled = 1 AND t.state = 'down') AS probe_down
       FROM instance i
      WHERE i.last_push_utc IS NOT NULL AND i.last_push_utc < ? AND (i.push_state != 'stale' OR i.stale_notified = 0)
      ORDER BY i.id`,
    cutoff,
  );
  const rows = candidates.filter((r) => Date.parse(r.last_push_utc!) < now - staleThresholdMinutes(c.settings, r.push_interval_minutes) * MINUTE);
  if (rows.length === 0) return 0;
  const channels = pushStaleChannels(c.settings);
  const nowIso = iso(now);
  const stmts: Stmt[] = [];
  let acted = 0;
  for (const r of rows) {
    const notify = r.muted === 0 && r.probe_down === 0 && channels.length > 0;
    const since = r.push_state === "stale" ? r.push_state_since_utc ?? nowIso : nowIso;
    if (r.push_state !== "stale") {
      stmts.push(c.db.stmt(
        `UPDATE instance SET push_state = 'stale', push_state_since_utc = ?, stale_notified = ? WHERE id = ? AND push_state = ? AND last_push_utc = ?`,
        since, notify ? 1 : 0, r.id, r.push_state, r.last_push_utc,
      ));
    } else if (notify) {
      stmts.push(c.db.stmt(`UPDATE instance SET stale_notified = 1 WHERE id = ? AND push_state = 'stale' AND stale_notified = 0`, r.id));
    } else {
      continue;
    }
    acted++;
    if (!notify) continue;
    const last = Date.parse(r.last_push_utc!);
    stmts.push(...enqueueStmts(c.db, {
      dedupeKey: `push:${r.id}:stale:${since}`,
      kind: "push",
      subject: `⚠️ [${r.name}] 推送中斷`,
      body: `⚠️ [${r.name}] 推送中斷\n最後收到推送：${taipeiTime(last)}（約 ${durationText(now - last)}前）`,
    }, channels, now, {
      sql: `EXISTS (SELECT 1 FROM instance WHERE id = ? AND push_state = 'stale' AND push_state_since_utc = ? AND stale_notified = 1)`,
      params: [r.id, since],
    }));
  }
  if (stmts.length > 0) await c.db.batch(stmts);
  return acted;
}

/** 嚴重事件沒被廠商確認時，每 notify.renotifyHours 重推一次（§6.5）；回覆原推播。 */
export async function runRenotify(c: CronContext): Promise<number> {
  const now = c.rt.now();
  const cutoff = iso(now - c.settings.int("notify.renotifyHours") * HOUR);
  const rows = await c.db.all<IncidentRow & { name: string; muted: number }>(
    `SELECT i.*, n.name, n.muted FROM incident i JOIN instance n ON n.id = i.instance_id
      WHERE i.status != 'resolved' AND i.severity = 'critical' AND i.vendor_ack_utc IS NULL
        AND i.last_notified_utc IS NOT NULL AND i.last_notified_utc <= ? AND n.muted = 0
      ORDER BY i.last_notified_utc LIMIT ?`,
    cutoff, RENOTIFY_PER_ROUND,
  );
  const nowIso = iso(now);
  const stmts: Stmt[] = [];
  for (const r of rows) {
    const channels = incidentChannels(c.settings, r.category, r.severity, false);
    stmts.push(c.db.stmt(
      `UPDATE incident SET last_notified_utc = ? WHERE instance_id = ? AND fingerprint = ? AND last_notified_utc = ?`,
      nowIso, r.instance_id, r.fingerprint, r.last_notified_utc,
    ));
    if (channels.length === 0) continue;
    stmts.push(...enqueueStmts(c.db,
      incidentMessage(c.env, { id: r.instance_id, name: r.name }, r, "renotify",
        incidentKey(r.instance_id, r.fingerprint, "renotify", r.reopen_count, r.last_notified_utc!), r.notified_key ?? undefined),
      channels, now,
      { sql: `EXISTS (SELECT 1 FROM incident WHERE instance_id = ? AND fingerprint = ? AND last_notified_utc = ?)`, params: [r.instance_id, r.fingerprint, nowIso] },
    ));
  }
  if (stmts.length > 0) await c.db.batch(stmts);
  return rows.length;
}
