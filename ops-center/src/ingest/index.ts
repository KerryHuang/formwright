// fw-ops-ingest（設計 §4.2）：o3a 有 cron（每分鐘：探測、推播佇列；每日：彙總、心跳、清理）與 GET /health；
// o3b 加發版登記（POST /v1/admin/releases）與匿名新指紋推播（每分鐘）；o3c 加雲端推送收件（POST /v1/push）、
// 推送中斷偵測與嚴重事件重複提醒（每分鐘）。

import { Db } from "../shared/db";
import { processOutbox } from "../shared/outbox";
import { type ChannelEnv, realRuntime, type Runtime } from "../shared/runtime";
import { loadSettings, type Settings } from "../shared/settings";
import { MINUTE } from "../shared/util";
import { flushPendingAuditsQuietly } from "../shared/audit-pending";
import { processAnonNotifications } from "./anon";
import { runDaily } from "./daily";
import { registerRelease, type ReleaseEnv } from "./releases";
import { effectiveInterval, runProbeRound, SAMPLE_EVERY_MINUTES } from "./probe";
import { handlePush, type PushEnv, runPushStale, runRenotify } from "./push";

export interface IngestEnv extends ChannelEnv, ReleaseEnv, PushEnv {
  DB: D1Database;
  /** ops_anon：匿名回報與版本清單（o3b）。 */
  ANON: D1Database;
}

export const DAILY_CRON = "5 0 * * *";
/** 最後一筆探測樣本比預期晚多久算 cron 停擺（§6.6，技術限制）。 */
export const HEALTH_GRACE_MINUTES = 15;

export interface IngestDeps {
  rt: Runtime;
  db: Db;
  anon: Db;
  /** 回應之後還要做的事（推送收件後送推播，§6.5）；正式環境是 ctx.waitUntil。沒給時就地等完。 */
  waitUntil?(p: Promise<unknown>): void;
}

function deps(env: IngestEnv, ctx?: ExecutionContext): IngestDeps {
  return { rt: realRuntime, db: new Db(env.DB), anon: new Db(env.ANON), waitUntil: ctx ? (p) => ctx.waitUntil(p) : undefined };
}

export async function runMinute(env: IngestEnv, d: IngestDeps): Promise<void> {
  const settings = await loadSettings(d.db);
  const c = { db: d.db, anon: d.anon, rt: d.rt, env, settings };
  try {
    await runProbeRound(c);
  } finally {
    // 控制台版本異動的稽核待送（審查 M8）：補送沒送成的；失敗下一分鐘再試，不影響其他工作
    await flushPendingAuditsQuietly(d.db, d.anon);
    try {
      await processAnonNotifications(c);
    } finally {
      try {
        // 雲端推送中斷與嚴重事件重複提醒（o3c，§6.3、§6.5）；匿名推播出錯時照跑
        await runPushStale(c);
        await runRenotify(c);
      } finally {
        // 探測或匿名推播出錯時，已在佇列裡的推播照樣送
        await processOutbox(c);
      }
    }
  }
}

export async function runDailyCron(env: IngestEnv, d: IngestDeps): Promise<void> {
  const settings = await loadSettings(d.db);
  const c = { db: d.db, anon: d.anon, rt: d.rt, env, settings };
  await runDaily(c);
  await processOutbox(c);
}

/**
 * 看門狗打的健康端點（§6.6）：一次 D1 讀取，看探測樣本是否照間隔出現。
 * 沒有任何啟用中的目標時回 503 noTargets（看不出 cron 有沒有在跑，不當成正常）。
 */
export async function health(d: IngestDeps, settings: Settings): Promise<Response> {
  const rows = await d.db.all<{ interval_minutes: number | null; created_utc: string; last: string | null }>(
    `SELECT t.interval_minutes, t.created_utc,
            (SELECT MAX(s.sampled_utc) FROM probe_sample s WHERE s.target_id = t.id) AS last
       FROM probe_target t WHERE t.enabled = 1`,
  );
  const now = d.rt.now();
  let lastSample: string | null = null;
  let fresh = false;
  for (const r of rows) {
    if (r.last && (!lastSample || r.last > lastSample)) lastSample = r.last;
    const ref = Math.max(Date.parse(r.created_utc), r.last ? Date.parse(r.last) : 0);
    const expected = Math.max(effectiveInterval(r, settings), SAMPLE_EVERY_MINUTES) + HEALTH_GRACE_MINUTES;
    if (now - ref <= expected * MINUTE) fresh = true;
  }
  const status = rows.length === 0 ? "noTargets" : fresh ? "ok" : "stale";
  return Response.json({ status, lastProbeSampleUtc: lastSample }, { status: status === "ok" ? 200 : 503 });
}

export async function handleIngest(req: Request, env: IngestEnv, d: IngestDeps): Promise<Response> {
  const url = new URL(req.url);
  if (url.pathname === "/health" && req.method === "GET") {
    try {
      return await health(d, await loadSettings(d.db));
    } catch {
      return Response.json({ status: "error", lastProbeSampleUtc: null }, { status: 503 });
    }
  }
  if (url.pathname === "/v1/push") {
    if (req.method !== "POST") return Response.json({ code: "methodNotAllowed" }, { status: 405 });
    const pending: Promise<unknown>[] = [];
    const res = await handlePush(req, env, {
      db: d.db, rt: d.rt,
      waitUntil: (p) => (d.waitUntil ? d.waitUntil(p) : pending.push(p)),
      flush: (settings) => processOutbox({ db: d.db, rt: d.rt, env, settings }),
    });
    await Promise.all(pending);
    return res;
  }
  if (url.pathname === "/v1/admin/releases") {
    if (req.method !== "POST") return Response.json({ code: "methodNotAllowed" }, { status: 405 });
    return registerRelease(req, env, d.anon, d.rt);
  }
  return Response.json({ code: "notFound" }, { status: 404 });
}

export default {
  fetch(req: Request, env: IngestEnv, ctx?: ExecutionContext): Promise<Response> {
    return handleIngest(req, env, deps(env, ctx));
  },
  async scheduled(controller: ScheduledController, env: IngestEnv): Promise<void> {
    const d = deps(env);
    await (controller.cron === DAILY_CRON ? runDailyCron(env, d) : runMinute(env, d));
  },
} satisfies ExportedHandler<IngestEnv>;
