import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import ingest, { handleIngest, runDailyCron } from "../src/ingest/index";
import { CLEANUP_BATCH, summarizeProbes } from "../src/ingest/daily";
import { Db } from "../src/shared/db";
import { DAY, iso, MINUTE } from "../src/shared/util";
import { addTarget, CHANNEL_ENV, Clock, countingDb, FakeNet, resendOk, rows, runtime, telegramOk, anonDb } from "./helpers";

const NOW = Date.UTC(2026, 11, 8, 0, 5, 0);
const YESTERDAY = NOW - 5 * MINUTE - DAY;

async function seedSamples(db: Db, target: string, startMs: number, count: number, stepMs: number, ok = 1) {
  const stmts = [];
  for (let i = 0; i < count; i++) {
    stmts.push(db.stmt(
      `INSERT INTO probe_sample (target_id, sampled_utc, ok, latency_ms, error) VALUES (?, ?, ?, ?, ?)`,
      target, iso(startMs + i * stepMs), ok, 100 + i, ok ? null : "http503",
    ));
  }
  for (let i = 0; i < stmts.length; i += 100) await db.batch(stmts.slice(i, i + 100));
}

describe("每日 cron（O3-AC07、§9.4）", () => {
  it("O3-AC07 送一則靜音心跳（目標數、昨天推播數、D1 寫入估計），同一輪分批清掉過期資料", async () => {
    const clock = new Clock(NOW);
    const net = resendOk(telegramOk(new FakeNet()));
    const rt = runtime(clock, net);
    const { db } = countingDb();
    await addTarget(db, { id: "demo", interval: 60, state: "up" });
    await addTarget(db, { id: "b", interval: 60, state: "down" });
    // 昨天：24 筆樣本（其中 2 筆失敗）、3 則已送推播
    await seedSamples(db, "demo", YESTERDAY, 22, 60 * MINUTE);
    await seedSamples(db, "demo", YESTERDAY + 22 * 60 * MINUTE, 2, 60 * MINUTE, 0);
    for (let i = 0; i < 3; i++) {
      await db.run(
        `INSERT INTO notify_outbox (dedupe_key, channel, kind, subject, body, state, next_attempt_utc, created_utc, sent_utc) VALUES (?, 'telegram', 'probe', 's', 'b', 'sent', ?, ?, ?)`,
        `y${i}`, iso(YESTERDAY), iso(YESTERDAY), iso(YESTERDAY + MINUTE),
      );
    }
    // 過期：8 天前的樣本 1,200 筆（超過一批 500）、31 天前的已送推播、366 天前的稽核、25 小時前的登入碼
    await seedSamples(db, "old", NOW - 8 * DAY - 2000 * 1000, 1200, 1000);
    await db.run(
      `INSERT INTO notify_outbox (dedupe_key, channel, kind, subject, body, state, next_attempt_utc, created_utc) VALUES ('old', 'telegram', 'probe', 's', 'b', 'sent', ?, ?)`,
      iso(NOW - 31 * DAY), iso(NOW - 31 * DAY),
    );
    await db.run(`INSERT INTO console_audit (created_utc, actor, action) VALUES (?, 'vendor', 'x')`, iso(NOW - 366 * DAY));
    await db.run(`INSERT INTO console_audit (created_utc, actor, action) VALUES (?, 'vendor', 'keep')`, iso(NOW - 364 * DAY));
    await db.run(
      `INSERT INTO console_login (challenge_hash, code_mac, created_utc, attempts, state) VALUES ('c', 'm', ?, 0, 'used')`,
      iso(NOW - 25 * 60 * MINUTE),
    );

    await runDailyCron({ DB: env.DB, ANON: env.ANON, ...CHANNEL_ENV }, { rt, db, anon: anonDb() });

    const tg = net.telegram();
    expect(tg).toHaveLength(1);
    const body = tg[0]!.body as { text: string; disable_notification: boolean };
    expect(body.disable_notification).toBe(true);
    expect(body.text).toContain("維運中心正常");
    expect(body.text).toContain("監控 2 個目標（正常 1、掛掉 1）");
    expect(body.text).toContain("昨天推播 3 則");
    expect(body.text).toMatch(/昨天 D1 寫入估計 \d+ 列（額度 100,000/);
    expect(net.emails()).toHaveLength(0); // 心跳只走 Telegram

    expect(await rows(`SELECT * FROM probe_sample WHERE target_id = 'old'`)).toHaveLength(0);
    expect(await rows(`SELECT * FROM probe_sample WHERE target_id = 'demo'`)).toHaveLength(24);
    expect(await rows(`SELECT * FROM notify_outbox WHERE dedupe_key = 'old'`)).toHaveLength(0);
    expect((await rows<{ action: string }>(`SELECT action FROM console_audit`)).map((r) => r.action)).toEqual(["keep"]);
    expect(await rows(`SELECT * FROM console_login`)).toHaveLength(0);

    const [d] = await rows<{ probes: number; failures: number; max_latency_ms: number; down_minutes: number; day: string }>(
      `SELECT probes, failures, max_latency_ms, down_minutes, day FROM probe_daily WHERE target_id = 'demo'`,
    );
    expect(d).toEqual({ probes: 24, failures: 2, max_latency_ms: 121, down_minutes: 120, day: "2026-12-07" });
  });

  it("o3b 心跳帶昨天的匿名回報份數；匿名資料照 retention.anonDays（出廠 90 天）從最後出現起算清掉", async () => {
    const clock = new Clock(NOW);
    const net = telegramOk(new FakeNet());
    const { db } = countingDb();
    const anon = anonDb();
    await anon.run(`INSERT INTO anon_daily (day, accepted) VALUES ('2026-12-07', 42), (?, 7)`, iso(NOW - 91 * DAY).slice(0, 10));
    const old = iso(NOW - 91 * DAY);
    const keep = iso(NOW - 89 * DAY);
    for (const [id, at] of [["0f8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a94", old], ["1a8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a95", keep]] as const) {
      await anon.run(
        `INSERT INTO installation (id, label, first_seen_utc, last_seen_utc, last_version, database, os, container, report_day, report_count)
         VALUES (?, NULL, ?, ?, '1.2.0', 'sqlite', 'linux', 1, '2026-01-01', 1)`, id, at, at,
      );
    }
    // occurrence 跟著自己的安裝（同一份回報一起更新）：過期的指紋掛過期的安裝、保留的掛保留的
    for (const [fp, at, inst] of [["aaaaaaaaaaaaaaaa", old, "0f8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a94"], ["bbbbbbbbbbbbbbbb", keep, "1a8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a95"]] as const) {
      await anon.run(
        `INSERT INTO anon_fingerprint (fingerprint, fingerprint_version, source, exception_type, title_key, route, frames, total_count, installs,
           first_seen_hour, last_seen_hour, first_version, last_version, created_utc, updated_utc, notify_pending)
         VALUES (?, 1, 'server', 'X', 'ops.title.serverError', NULL, '[]', 1, 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '1.2.0', '1.2.0', ?, ?, 0)`,
        fp, at, at,
      );
      await anon.run(
        `INSERT INTO anon_occurrence (fingerprint, installation_id, count, first_seen_hour, last_seen_hour, last_version, updated_utc)
         VALUES (?, ?, 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '1.2.0', ?)`, fp, inst, at,
      );
    }

    await runDailyCron({ DB: env.DB, ANON: env.ANON, ...CHANNEL_ENV }, { rt: runtime(clock, net), db, anon });

    expect((net.telegram()[0]!.body as { text: string }).text).toContain("匿名回報 42 份");
    expect((await anon.all<{ id: string }>(`SELECT id FROM installation`)).map((r) => r.id)).toEqual(["1a8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a95"]);
    expect((await anon.all<{ fingerprint: string }>(`SELECT fingerprint FROM anon_fingerprint`)).map((r) => r.fingerprint)).toEqual(["bbbbbbbbbbbbbbbb"]);
    expect((await anon.all<{ fingerprint: string }>(`SELECT fingerprint FROM anon_occurrence`)).map((r) => r.fingerprint)).toEqual(["bbbbbbbbbbbbbbbb"]);
    expect((await anon.all<{ day: string }>(`SELECT day FROM anon_daily`)).map((r) => r.day)).toEqual(["2026-12-07"]);
  });

  it("M7 掛掉分鐘數延續日界前的狀態：60 分鐘間隔、前一天起持續故障 → 當日 1,440 分鐘", async () => {
    const { db } = countingDb();
    const dayStartMs = Date.UTC(2026, 11, 7);
    // 前一天 22:30、23:30 與當日 00:30……23:30 全部失敗
    await seedSamples(db, "late", dayStartMs - 90 * MINUTE, 26, 60 * MINUTE, 0);
    // 對照：日界前最後一筆成功，當日 00:30 起才失敗 → 只算 00:30 之後的 1,410 分鐘
    await seedSamples(db, "fresh", dayStartMs - 30 * MINUTE, 1, 60 * MINUTE, 1);
    await seedSamples(db, "fresh", dayStartMs + 30 * MINUTE, 24, 60 * MINUTE, 0);
    // 對照：日界前的失敗樣本比最長間隔（60 分鐘）還舊（例如停用過），不延續
    await seedSamples(db, "stale", dayStartMs - 3 * 60 * MINUTE, 1, 60 * MINUTE, 0);
    await seedSamples(db, "stale", dayStartMs + 30 * MINUTE, 24, 60 * MINUTE, 0);
    await summarizeProbes(db, dayStartMs, dayStartMs + DAY);
    const daily = await rows<{ target_id: string; probes: number; failures: number; down_minutes: number }>(
      `SELECT target_id, probes, failures, down_minutes FROM probe_daily WHERE day = '2026-12-07' ORDER BY target_id`,
    );
    expect(daily).toEqual([
      { target_id: "fresh", probes: 24, failures: 24, down_minutes: 1410 },
      { target_id: "late", probes: 24, failures: 24, down_minutes: 1440 },
      { target_id: "stale", probes: 24, failures: 24, down_minutes: 1410 },
    ]);
  });

  it("清理每批 500 列、每輪最多 10 批，沒清完明天繼續", async () => {
    const { db, log } = countingDb();
    await seedSamples(db, "old", NOW - 30 * DAY, 6000, 1000);
    const start = log.length;
    const clock = new Clock(NOW);
    await runDailyCron({ DB: env.DB, ANON: env.ANON }, { rt: runtime(clock, new FakeNet()), db, anon: anonDb() });
    const deletes = log.slice(start).filter((l) => l.includes("DELETE FROM probe_sample"));
    expect(deletes.every((l) => Number(l.split(" ")[0]) <= CLEANUP_BATCH)).toBe(true);
    expect(deletes).toHaveLength(10);
    expect(await rows(`SELECT * FROM probe_sample`)).toHaveLength(1000);
  });

  it("審查 M5：probe_sample 每天吃滿額度時，installation 與 anon_daily 的過期列連跑幾天最後都被清掉", async () => {
    const { db } = countingDb();
    const anon = anonDb();
    await seedSamples(db, "old", NOW - 30 * DAY, 16000, 1000);
    const old = iso(NOW - 120 * DAY);
    await anon.run(
      `INSERT INTO installation (id, label, first_seen_utc, last_seen_utc, last_version, database, os, container, report_day, report_count)
       VALUES ('0f8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a94', NULL, ?, ?, '1.2.0', 'sqlite', 'linux', 1, '2026-01-01', 1)`, old, old,
    );
    await anon.run(`INSERT INTO anon_daily (day, accepted) VALUES (?, 3)`, old.slice(0, 10));
    const clock = new Clock(NOW);
    const left = async () => (await rows<{ n: number }>(`SELECT COUNT(*) AS n FROM probe_sample`))[0]!.n;
    for (let d = 0; d < 3; d++) {
      await runDailyCron({ DB: env.DB, ANON: env.ANON }, { rt: runtime(clock, new FakeNet()), db, anon });
      clock.advance(DAY);
      // 每天額度不變：最多 10 批 × 500 列
      expect(16000 - (await left())).toBeLessThanOrEqual((d + 1) * 10 * CLEANUP_BATCH);
    }
    expect(await anon.all(`SELECT id FROM installation`)).toHaveLength(0);
    expect(await anon.all(`SELECT day FROM anon_daily WHERE day < '2026-09-01'`)).toHaveLength(0);
    expect(await left()).toBeGreaterThan(0);
  });

  it("ingest 其他路徑一律 404", async () => {
    const res = await ingest.fetch(new Request("https://ingest.example/nope"), { DB: env.DB, ANON: env.ANON });
    expect(res.status).toBe(404);
  });
});

describe("GET /health（§6.6）", () => {
  const call = (now: number) => {
    const { db } = countingDb();
    return handleIngest(new Request("https://ingest.example/health"), { DB: env.DB, ANON: env.ANON }, { db, anon: anonDb(), rt: runtime(new Clock(now), new FakeNet()) });
  };

  it("沒有啟用中的目標：503 noTargets（看不出 cron 有沒有在跑）", async () => {
    const res = await call(NOW);
    expect(res.status).toBe(503);
    expect(await res.json()).toEqual({ status: "noTargets", lastProbeSampleUtc: null });
  });

  it("樣本照間隔出現：200 ok；超過「間隔＋15 分鐘」沒有新樣本：503 stale", async () => {
    const { db } = countingDb();
    await addTarget(db, { id: "demo", interval: 60, state: "up", created: iso(NOW - 10 * DAY) });
    await seedSamples(db, "demo", NOW - 70 * MINUTE, 1, MINUTE);
    let res = await call(NOW);
    expect(res.status).toBe(200);
    expect(await res.json()).toEqual({ status: "ok", lastProbeSampleUtc: iso(NOW - 70 * MINUTE) });
    res = await call(NOW + 6 * MINUTE);
    expect(res.status).toBe(503);
    expect(((await res.json()) as { status: string }).status).toBe("stale");
  });

  it("剛新增、還沒有樣本的目標以建立時間起算", async () => {
    const { db } = countingDb();
    await addTarget(db, { id: "demo", interval: 1, state: "unknown", created: iso(NOW - 5 * MINUTE) });
    expect((await call(NOW)).status).toBe(200);
    expect((await call(NOW + 30 * MINUTE)).status).toBe(503);
  });

  it("D1 讀取失敗：503，不回 ok", async () => {
    const broken = { prepare: () => { throw new Error("D1 down"); }, batch: () => { throw new Error("D1 down"); } } as unknown as D1Database;
    const res = await handleIngest(new Request("https://ingest.example/health"), { DB: broken, ANON: env.ANON }, {
      db: new Db(broken), anon: anonDb(), rt: runtime(new Clock(NOW), new FakeNet()),
    });
    expect(res.status).toBe(503);
  });
});
