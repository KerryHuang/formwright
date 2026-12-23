// 每日 cron（UTC 00:05，設計 §6.6、§9.4）：彙總昨天的探測、送靜音心跳、分批清理超過保留天數的列。

import type { Db, Stmt } from "../shared/db";
import { channelsFor, enqueueStmts } from "../shared/outbox";
import type { ChannelEnv, Runtime } from "../shared/runtime";
import { anonWrites, D1_FREE_DAILY_WRITES, estimateWrites } from "../shared/estimate";
import { findSetting, type IntSetting, type Settings } from "../shared/settings";
import { DAY, dayStart, HOUR, iso, MINUTE } from "../shared/util";

/**
 * 清理：每批 500 列、每輪最多 10 批，沒清完明天繼續（§9.4，技術限制）。
 * 各表輪流（round-robin）各取一批，不讓排前面的大表吃光額度（審查 M5）；刪 0 列的那一批不耗額度、該表本輪退出。
 */
export const CLEANUP_BATCH = 500;
export const CLEANUP_MAX_BATCHES = 10;
/** 登入碼紀錄保留 24 小時（§17 技術限制）。 */
export const LOGIN_ROW_KEEP_MS = 24 * HOUR;

/** 這一批要清的 occurrence（?1＝截止時間、?2＝批量）：照主鍵排序，重算與刪除用同一個定義。 */
const OCC_BATCH = `(SELECT fingerprint, installation_id FROM anon_occurrence WHERE updated_utc < ?1 ORDER BY fingerprint, installation_id LIMIT ?2)`;
const OCC_DOOMED = `(o.updated_utc < ?1 AND (o.fingerprint, o.installation_id) IN ${OCC_BATCH})`;

export interface DailyContext {
  db: Db;
  /** ops_anon（o3b）：心跳的匿名回報份數、匿名資料清理。 */
  anon: Db;
  rt: Runtime;
  env: ChannelEnv;
  settings: Settings;
}

export async function runDaily(c: DailyContext): Promise<{ deleted: number; batches: number }> {
  const now = c.rt.now();
  const yStart = dayStart(now) - DAY;
  const yEnd = yStart + DAY;
  await summarizeProbes(c.db, yStart, yEnd);
  await expireRetiringKeys(c.db, now);
  await enqueueHeartbeat(c, yStart, yEnd, now);
  return cleanup(c.db, c.settings, now, c.anon);
}

interface SampleRow {
  target_id: string;
  sampled_utc: string;
  ok: number;
  latency_ms: number;
}

/**
 * 每個目標昨天的次數、失敗數、最大與中位延遲、掛掉分鐘數。
 * 掛掉分鐘數＝失敗樣本到下一筆樣本（或日終）的時間，區間裁切到當日；日界前最後一筆樣本若是失敗、
 * 且離日界不超過最長探測間隔（probe.defaultIntervalMinutes 的上限，目標間隔也受它限制），
 * 從零點起延續到當日第一筆樣本（審查 M7）。更舊的不延續（例如停用過，那段時間沒有在探）。
 */
export async function summarizeProbes(db: Db, from: number, to: number): Promise<void> {
  const rows = await db.all<SampleRow>(
    `SELECT target_id, sampled_utc, ok, latency_ms FROM probe_sample WHERE sampled_utc >= ? AND sampled_utc < ? ORDER BY target_id, sampled_utc`,
    iso(from), iso(to),
  );
  const intervalDef = findSetting("probe.defaultIntervalMinutes") as IntSetting;
  const carryFrom = iso(from - intervalDef.max * MINUTE);
  // 各目標日界前（最長間隔內）的最後一筆樣本
  const before = await db.all<{ target_id: string; ok: number }>(
    `SELECT s.target_id, s.ok FROM probe_sample s
      WHERE s.sampled_utc = (SELECT MAX(sampled_utc) FROM probe_sample WHERE target_id = s.target_id AND sampled_utc >= ? AND sampled_utc < ?)`,
    carryFrom, iso(from),
  );
  const downAtStart = new Set(before.filter((b) => !b.ok).map((b) => b.target_id));
  const byTarget = new Map<string, SampleRow[]>();
  for (const r of rows) byTarget.set(r.target_id, [...(byTarget.get(r.target_id) ?? []), r]);
  const day = iso(from).slice(0, 10);
  const stmts: Stmt[] = [];
  for (const [id, list] of byTarget) {
    const lat = list.map((x) => x.latency_ms).sort((a, b) => a - b);
    const median = lat[Math.floor((lat.length - 1) / 2)] ?? 0;
    let downMs = downAtStart.has(id) ? Date.parse(list[0]!.sampled_utc) - from : 0;
    list.forEach((s, i) => {
      if (s.ok) return;
      const next = list[i + 1] ? Date.parse(list[i + 1]!.sampled_utc) : to;
      downMs += next - Date.parse(s.sampled_utc);
    });
    stmts.push(db.stmt(
      `INSERT OR REPLACE INTO probe_daily (target_id, day, probes, failures, max_latency_ms, median_latency_ms, down_minutes)
       VALUES (?, ?, ?, ?, ?, ?, ?)`,
      id, day, list.length, list.filter((x) => !x.ok).length, lat[lat.length - 1] ?? 0, median, Math.round(downMs / MINUTE),
    ));
  }
  await db.batch(stmts);
}

/** 輪替中的舊推送金鑰到期轉撤銷（§5.3 輪替第 3 步）。收件時本來就以到期時間判斷，這裡只是讓控制台顯示正確。 */
export async function expireRetiringKeys(db: Db, now: number): Promise<number> {
  return db.run(
    `UPDATE push_key SET state = 'revoked', revoked_utc = retire_after_utc WHERE state = 'retiring' AND retire_after_utc <= ?`, iso(now),
  );
}

async function enqueueHeartbeat(c: DailyContext, from: number, to: number, now: number): Promise<void> {
  const channels = channelsFor(c.settings, "heartbeat");
  if (channels.length === 0) return;
  const t = await c.db.first<{ total: number; up: number; down: number }>(
    `SELECT COUNT(*) AS total,
            COALESCE(SUM(CASE WHEN state = 'up' THEN 1 ELSE 0 END), 0) AS up,
            COALESCE(SUM(CASE WHEN state = 'down' THEN 1 ELSE 0 END), 0) AS down
       FROM probe_target WHERE enabled = 1`,
  );
  const sent = await c.db.first<{ n: number }>(
    `SELECT COUNT(*) AS n FROM notify_outbox WHERE state = 'sent' AND sent_utc >= ? AND sent_utc < ?`, iso(from), iso(to),
  );
  const anon = await c.anon.first<{ accepted: number }>(`SELECT accepted FROM anon_daily WHERE day = ?`, iso(from).slice(0, 10));
  // 雲端實例數與昨天的新事件（新開與回歸，o3c）
  const cloud = await c.db.first<{ instances: number; incidents: number }>(
    `SELECT (SELECT COUNT(*) FROM instance) AS instances,
            (SELECT COUNT(*) FROM incident_history WHERE transition IN ('opened', 'regressed') AND created_utc >= ? AND created_utc < ?) AS incidents`,
    iso(from), iso(to),
  );
  const writes = (await estimateWrites(c.db, from, to)) + anonWrites(anon?.accepted ?? 0);
  const pct = ((writes / D1_FREE_DAILY_WRITES) * 100).toFixed(1);
  const body =
    `💚 維運中心正常\n` +
    `監控 ${t?.total ?? 0} 個目標（正常 ${t?.up ?? 0}、掛掉 ${t?.down ?? 0}）、${cloud?.instances ?? 0} 個雲端實例\n` +
    `昨天推播 ${sent?.n ?? 0} 則、新事件 ${cloud?.incidents ?? 0} 件、匿名回報 ${anon?.accepted ?? 0} 份\n` +
    `昨天 D1 寫入估計 ${writes} 列（額度 ${D1_FREE_DAILY_WRITES.toLocaleString("en-US")}，約 ${pct}%）`;
  await c.db.batch(enqueueStmts(c.db, {
    dedupeKey: `heartbeat:${iso(from).slice(0, 10)}`,
    kind: "heartbeat",
    subject: "維運中心每日心跳",
    body,
    silent: true,
  }, channels, now));
}

interface CleanupSpec {
  name: string;
  sql: string;
  /** 同一個 batch 裡排在 sql 之前的陳述式（同樣的參數與批量），例如刪除前先重算聚合。 */
  pre?: string;
  params: (string | number)[];
  /** 在哪個 D1 刪（沒給＝ops_core）。 */
  db?: Db;
}

export async function cleanup(db: Db, s: Settings, now: number, anon?: Db): Promise<{ deleted: number; batches: number }> {
  const before = (days: number) => iso(now - days * DAY);
  const idleMs = Math.min(s.int("console.sessionIdleMinutes") * MINUTE, s.int("console.sessionMaxHours") * HOUR);
  const specs: CleanupSpec[] = [
    {
      name: "probe_sample",
      sql: `DELETE FROM probe_sample WHERE (target_id, sampled_utc) IN
              (SELECT target_id, sampled_utc FROM probe_sample WHERE sampled_utc < ? LIMIT ?)`,
      params: [before(s.int("retention.probeSampleDays"))],
    },
    {
      name: "probe_daily",
      sql: `DELETE FROM probe_daily WHERE (target_id, day) IN
              (SELECT target_id, day FROM probe_daily WHERE day < ? LIMIT ?)`,
      params: [before(s.int("retention.probeDailyDays")).slice(0, 10)],
    },
    {
      name: "notify_outbox",
      sql: `DELETE FROM notify_outbox WHERE id IN
              (SELECT id FROM notify_outbox WHERE state IN ('sent', 'failed', 'suppressed', 'canceled') AND created_utc < ? LIMIT ?)`,
      params: [before(s.int("retention.notifyOutboxDays"))],
    },
    {
      name: "console_audit",
      sql: `DELETE FROM console_audit WHERE id IN (SELECT id FROM console_audit WHERE created_utc < ? LIMIT ?)`,
      params: [before(s.int("retention.consoleAuditDays"))],
    },
    {
      name: "console_login",
      sql: `DELETE FROM console_login WHERE rowid IN (SELECT rowid FROM console_login WHERE created_utc < ? LIMIT ?)`,
      params: [iso(now - LOGIN_ROW_KEEP_MS)],
    },
    {
      name: "console_session",
      sql: `DELETE FROM console_session WHERE id_hash IN
              (SELECT id_hash FROM console_session WHERE created_utc < ? OR last_seen_utc < ? LIMIT ?)`,
      params: [iso(now - s.int("console.sessionMaxHours") * HOUR), iso(now - idleMs)],
    },
  ];
  // 雲端事件（§9.4）：歷程依建立時間清；已結案的事件要等它的歷程清完才刪（不留孤兒，o3b 審查教訓）
  const incidentCutoff = before(s.int("retention.incidentDays"));
  specs.push(
    {
      name: "incident_history",
      sql: `DELETE FROM incident_history WHERE id IN (SELECT id FROM incident_history WHERE created_utc < ? LIMIT ?)`,
      params: [incidentCutoff],
    },
    {
      name: "incident",
      sql: `DELETE FROM incident WHERE (instance_id, fingerprint) IN
              (SELECT i.instance_id, i.fingerprint FROM incident i WHERE i.status = 'resolved' AND i.resolved_utc < ?
                 AND NOT EXISTS (SELECT 1 FROM incident_history h WHERE h.instance_id = i.instance_id AND h.fingerprint = i.fingerprint) LIMIT ?)`,
      params: [incidentCutoff],
    },
  );
  if (anon) {
    // 匿名資料（§9.4）：指紋、安裝、各安裝的出現紀錄都從最後出現起算；每日計數同天數
    const anonCutoff = before(s.int("retention.anonDays"));
    specs.push(
      {
        // 清 occurrence 時同一個 batch 先重算受影響指紋的 installs／total_count（審查 M6）：
        // 以「保留中的客戶安裝 occurrence」為準；排序固定，重算與刪除看到的是同一批 500 列
        name: "anon_occurrence", db: anon, params: [anonCutoff],
        pre: `UPDATE anon_fingerprint SET
                installs = (SELECT COUNT(*) FROM anon_occurrence o JOIN installation i ON i.id = o.installation_id
                             WHERE o.fingerprint = anon_fingerprint.fingerprint AND i.label IS NULL AND NOT ${OCC_DOOMED}),
                total_count = (SELECT COALESCE(SUM(o.count), 0) FROM anon_occurrence o JOIN installation i ON i.id = o.installation_id
                                WHERE o.fingerprint = anon_fingerprint.fingerprint AND i.label IS NULL AND NOT ${OCC_DOOMED})
              WHERE fingerprint IN (SELECT fingerprint FROM ${OCC_BATCH})`,
        sql: `DELETE FROM anon_occurrence WHERE (fingerprint, installation_id) IN (SELECT fingerprint, installation_id FROM ${OCC_BATCH})`,
      },
      {
        // 仍有 occurrence 的指紋與安裝不刪（審查 M6 r2）：occurrence 一天清不完時，先刪父資料會留下孤兒，
        // 之後重算與增量都會算錯；等它的 occurrence 清完，隔天再刪
        name: "anon_fingerprint", db: anon, params: [anonCutoff],
        sql: `DELETE FROM anon_fingerprint WHERE fingerprint IN (SELECT f.fingerprint FROM anon_fingerprint f WHERE f.updated_utc < ?
                AND NOT EXISTS (SELECT 1 FROM anon_occurrence o WHERE o.fingerprint = f.fingerprint) LIMIT ?)`,
      },
      {
        name: "installation", db: anon, params: [anonCutoff],
        sql: `DELETE FROM installation WHERE id IN (SELECT i.id FROM installation i WHERE i.last_seen_utc < ?
                AND NOT EXISTS (SELECT 1 FROM anon_occurrence o WHERE o.installation_id = i.id) LIMIT ?)`,
      },
      {
        name: "anon_daily", db: anon, params: [anonCutoff.slice(0, 10)],
        sql: `DELETE FROM anon_daily WHERE day IN (SELECT day FROM anon_daily WHERE day < ? LIMIT ?)`,
      },
    );
  }
  let batches = 0;
  let deleted = 0;
  let active = specs;
  while (batches < CLEANUP_MAX_BATCHES && active.length > 0) {
    const next: CleanupSpec[] = [];
    for (const spec of active) {
      if (batches >= CLEANUP_MAX_BATCHES) break;
      const target = spec.db ?? db;
      const args = [...spec.params, CLEANUP_BATCH];
      const stmts = [...(spec.pre ? [target.stmt(spec.pre, ...args)] : []), target.stmt(spec.sql, ...args)];
      const n = (await target.batch(stmts)).at(-1) ?? 0;
      if (n === 0) continue; // 空刪除不耗額度，這張表本輪清完
      batches++;
      deleted += n;
      if (n >= CLEANUP_BATCH) next.push(spec);
    }
    active = next;
  }
  return { deleted, batches };
}
