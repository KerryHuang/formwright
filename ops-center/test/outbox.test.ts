import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { runMinute } from "../src/ingest/index";
import { Db } from "../src/shared/db";
import { enqueueStmts, processOutbox } from "../src/shared/outbox";
import { Settings } from "../src/shared/settings";
import { HOUR, MINUTE } from "../src/shared/util";
import { addTarget, CHANNEL_ENV, Clock, countingDb, FakeNet, resendOk, rows, runtime, telegramFail, telegramOk, anonDb } from "./helpers";

const T0 = Date.UTC(2026, 11, 8, 5, 1, 0);
const DEMO = "https://demo.example.com/api/health/ready";

describe("推播佇列（§6.5）", () => {
  it("O3-AC05 Telegram 失敗：依 1、5、15、60 分鐘重試，第 5 次失敗標失敗並改寄 Email；成功一次就清零", async () => {
    const clock = new Clock(T0);
    const net = resendOk(telegramFail(new FakeNet()));
    const rt = runtime(clock, net);
    const { db } = countingDb();
    const tick = () => runMinute({ DB: env.DB, ANON: env.ANON, ...CHANNEL_ENV }, { rt, db, anon: anonDb() });
    await addTarget(db, { id: "demo", url: DEMO, interval: 1, state: "up" });
    net.on(DEMO, () => new Response("", { status: 503 }));

    await tick(); // 掛掉：Telegram 第 1 次失敗、Email 送出
    const tgRow = async () =>
      (await rows<{ state: string; attempts: number; next_attempt_utc: string }>(
        `SELECT state, attempts, next_attempt_utc FROM notify_outbox WHERE channel = 'telegram' AND kind = 'probe'`,
      ))[0]!;
    expect(net.emails()).toHaveLength(1);
    const gaps: number[] = [];
    for (let attempt = 1; attempt <= 4; attempt++) {
      const r = await tgRow();
      expect(r).toMatchObject({ state: "pending", attempts: attempt });
      const next = Date.parse(r.next_attempt_utc);
      gaps.push((next - clock.t) / MINUTE);
      clock.t = next - 1000; // 還沒到期：不重試
      await tick();
      expect((await tgRow()).attempts).toBe(attempt);
      clock.t = next;
      await tick();
    }
    expect(gaps).toEqual([1, 5, 15, 60]);
    expect(await tgRow()).toMatchObject({ state: "failed", attempts: 5 });
    const [cs] = await rows<{ consecutive_failures: number }>(`SELECT consecutive_failures FROM channel_state WHERE channel = 'telegram'`);
    expect(cs!.consecutive_failures).toBe(5);

    clock.advance(MINUTE);
    await tick(); // 送出備援信
    const mails = net.emails();
    expect(mails).toHaveLength(2);
    expect((mails[1]!.body as { subject: string }).subject).toContain("Telegram 推播失敗");
    expect((mails[1]!.body as { to: string[] }).to).toEqual(["vendor@example.com"]);

    // Telegram 恢復後成功一次就清零
    telegramOk(net);
    const settings = new Settings(new Map());
    await db.batch(enqueueStmts(db, { dedupeKey: "test:1", kind: "test", subject: "t", body: "t" }, ["telegram"], clock.t));
    await processOutbox({ db, rt, env: CHANNEL_ENV, settings });
    const [cs2] = await rows<{ consecutive_failures: number; last_success_utc: string }>(
      `SELECT consecutive_failures, last_success_utc FROM channel_state WHERE channel = 'telegram'`,
    );
    expect(cs2!.consecutive_failures).toBe(0);
    expect(cs2!.last_success_utc).not.toBeNull();
  });

  it("Email 失敗 5 次改推 Telegram；備援訊息本身失敗不再轉", async () => {
    const clock = new Clock(T0);
    const net = telegramOk(new FakeNet()).on("https://api.resend.com/", () => new Response("", { status: 500 }));
    const rt = runtime(clock, net);
    const { db } = countingDb();
    const c = { db, rt, env: CHANNEL_ENV, settings: new Settings(new Map()) };
    await db.batch(enqueueStmts(db, { dedupeKey: "x", kind: "probe", subject: "主旨", body: "內文" }, ["email"], clock.t));
    for (let i = 0; i < 6; i++) {
      await processOutbox(c);
      clock.advance(61 * MINUTE);
    }
    const tg = net.telegram();
    expect(tg).toHaveLength(1);
    expect((tg[0]!.body as { text: string }).text).toContain("Email 推播連續 5 次送不出去");
  });

  it("O3-AC06 一小時 40 則 Telegram（上限 30）：送 30 則，其餘 10 則併入下一個整點的摘要", async () => {
    const clock = new Clock(Date.UTC(2026, 11, 8, 6, 0, 0));
    const net = telegramOk(new FakeNet());
    const rt = runtime(clock, net);
    const { db } = countingDb();
    const c = { db, rt, env: CHANNEL_ENV, settings: new Settings(new Map()) };
    for (let i = 0; i < 40; i++) {
      await db.batch(enqueueStmts(db, { dedupeKey: `m${i}`, kind: "probe", subject: `m${i}`, body: `m${i}` }, ["telegram"], clock.t));
    }
    for (let i = 0; i < 10; i++) {
      await processOutbox(c);
      clock.advance(MINUTE);
    }
    expect(net.telegram()).toHaveLength(30);
    expect(await rows(`SELECT * FROM notify_outbox WHERE state = 'suppressed'`)).toHaveLength(10);

    clock.t = Date.UTC(2026, 11, 8, 7, 0, 0);
    await processOutbox(c);
    const tg = net.telegram();
    expect(tg).toHaveLength(31);
    expect((tg[30]!.body as { text: string }).text).toContain("過去一小時另有 10 則");
    // 摘要只發一次
    clock.advance(MINUTE);
    await processOutbox(c);
    expect(net.telegram()).toHaveLength(31);
  });

  it("M5 每小時上限原子預留：已送 29／上限 30，兩路並行送出 → 只送出 1 則，另一則被上限擋下", async () => {
    const clock = new Clock(Date.UTC(2026, 11, 8, 6, 10, 0));
    const net = telegramOk(new FakeNet());
    const { db } = countingDb();
    const c = { db, rt: runtime(clock, net), env: CHANNEL_ENV, settings: new Settings(new Map()) };
    await db.run(
      `INSERT INTO channel_state (channel, consecutive_failures, hour_start_utc, hour_sent, hour_suppressed) VALUES ('telegram', 0, ?, 29, 0)`,
      new Date(Date.UTC(2026, 11, 8, 6, 0, 0)).toISOString(),
    );
    for (const k of ["a", "b"]) {
      await db.batch(enqueueStmts(db, { dedupeKey: k, kind: "probe", subject: k, body: k }, ["telegram"], clock.t));
    }
    await Promise.all([processOutbox(c), processOutbox(c)]);
    expect(net.telegram()).toHaveLength(1);
    expect(await rows(`SELECT * FROM notify_outbox WHERE state = 'suppressed'`)).toHaveLength(1);
    const [st] = await rows<{ hour_sent: number; hour_suppressed: number }>(`SELECT hour_sent, hour_suppressed FROM channel_state WHERE channel = 'telegram'`);
    expect(st).toEqual({ hour_sent: 30, hour_suppressed: 1 });
  });

  it("M5 送不出去時退回預留的額度；登入通知不受上限、不佔預留", async () => {
    const clock = new Clock(Date.UTC(2026, 11, 8, 6, 10, 0));
    const net = telegramFail(new FakeNet());
    const { db } = countingDb();
    const c = { db, rt: runtime(clock, net), env: CHANNEL_ENV, settings: new Settings(new Map()) };
    const hour = new Date(Date.UTC(2026, 11, 8, 6, 0, 0)).toISOString();
    await db.run(`INSERT INTO channel_state (channel, consecutive_failures, hour_start_utc, hour_sent, hour_suppressed) VALUES ('telegram', 0, ?, 30, 0)`, hour);
    await db.batch(enqueueStmts(db, { dedupeKey: "login", kind: "login", subject: "碼", body: "碼" }, ["telegram"], clock.t));
    await processOutbox(c);
    expect(net.telegram()).toHaveLength(1); // 已達上限，登入通知照送（失敗）
    await db.run(`UPDATE channel_state SET hour_sent = 29`);
    await db.batch(enqueueStmts(db, { dedupeKey: "p", kind: "probe", subject: "p", body: "p" }, ["telegram"], clock.t));
    await processOutbox(c);
    const [st] = await rows<{ hour_sent: number }>(`SELECT hour_sent FROM channel_state WHERE channel = 'telegram'`);
    expect(st!.hour_sent).toBe(29);
  });

  it("M5 整點重設用條件更新：讀到舊小時之後另一路已換到新小時並送了 2 則，不會被這一路的重設清掉、也不重排摘要", async () => {
    const clock = new Clock(Date.UTC(2026, 11, 8, 7, 0, 0));
    const net = telegramOk(new FakeNet());
    const oldHour = new Date(Date.UTC(2026, 11, 8, 6, 0, 0)).toISOString();
    const newHour = new Date(Date.UTC(2026, 11, 8, 7, 0, 0)).toISOString();
    let injected = false;
    // 這一路讀完 channel_state 之後、寫回之前，另一路搶先換小時並送出 2 則
    class RacingDb extends Db {
      override async all<T>(sql: string, ...params: (string | number | null)[]): Promise<T[]> {
        const r = await super.all<T>(sql, ...params);
        if (!injected && /FROM channel_state/.test(sql)) {
          injected = true;
          await super.run(`UPDATE channel_state SET hour_start_utc = ?, hour_sent = 2, hour_suppressed = 0 WHERE channel = 'telegram'`, newHour);
        }
        return r;
      }
    }
    const db = new RacingDb(env.DB);
    const c = { db, rt: runtime(clock, net), env: CHANNEL_ENV, settings: new Settings(new Map()) };
    await db.run(`INSERT INTO channel_state (channel, consecutive_failures, hour_start_utc, hour_sent, hour_suppressed) VALUES ('telegram', 0, ?, 30, 4)`, oldHour);
    for (const k of ["a", "b", "c"]) {
      await db.batch(enqueueStmts(db, { dedupeKey: k, kind: "probe", subject: k, body: k }, ["telegram"], clock.t));
    }
    await processOutbox(c);
    expect(net.telegram()).toHaveLength(3);
    expect(await rows(`SELECT * FROM notify_outbox WHERE kind = 'digest'`)).toHaveLength(0); // 摘要由先換小時的那一路負責
    const [st] = await rows<{ hour_start_utc: string; hour_sent: number }>(`SELECT hour_start_utc, hour_sent FROM channel_state WHERE channel = 'telegram'`);
    expect(st).toEqual({ hour_start_utc: newHour, hour_sent: 5 });
  });

  it("M5 跨整點交錯：A 在 06:59:59 認領後暫停、B 在 07:00 換小時並送出 1 則，A 恢復後不誤抑制、不把 07:00 的計數清掉", async () => {
    const net = telegramOk(new FakeNet());
    const settings = new Settings(new Map());
    const hour6 = new Date(Date.UTC(2026, 11, 8, 6, 0, 0)).toISOString();
    const hour7 = new Date(Date.UTC(2026, 11, 8, 7, 0, 0)).toISOString();
    const clockA = new Clock(Date.UTC(2026, 11, 8, 6, 59, 59));
    const clockB = new Clock(Date.UTC(2026, 11, 8, 7, 0, 0));
    const dbB = new Db(env.DB);
    const b = { db: dbB, rt: runtime(clockB, net), env: CHANNEL_ENV, settings };
    let paused = false;
    // A 認領第一則之後暫停，讓 B 整輪跑完
    class PausingDb extends Db {
      override async all<T>(sql: string, ...params: (string | number | null)[]): Promise<T[]> {
        const r = await super.all<T>(sql, ...params);
        if (!paused && r.length === 1 && /SET state = 'sending'/.test(sql)) {
          paused = true;
          await processOutbox(b);
        }
        return r;
      }
    }
    const a = { db: new PausingDb(env.DB), rt: runtime(clockA, net), env: CHANNEL_ENV, settings };
    await dbB.run(`INSERT INTO channel_state (channel, consecutive_failures, hour_start_utc, hour_sent, hour_suppressed) VALUES ('telegram', 0, ?, 10, 0)`, hour6);
    for (const k of ["m1", "m2"]) {
      await dbB.batch(enqueueStmts(dbB, { dedupeKey: k, kind: "probe", subject: k, body: k }, ["telegram"], clockA.t));
    }
    await processOutbox(a);
    expect(paused).toBe(true);
    const states = await rows<{ dedupe_key: string; state: string }>(`SELECT dedupe_key, state FROM notify_outbox ORDER BY id`);
    expect(states.find((x) => x.dedupe_key === "m1")!.state).not.toBe("suppressed");
    expect(await rows(`SELECT * FROM notify_outbox WHERE state = 'suppressed'`)).toHaveLength(0);
    const [st] = await rows<{ hour_start_utc: string; hour_sent: number }>(`SELECT hour_start_utc, hour_sent FROM channel_state WHERE channel = 'telegram'`);
    expect(st!.hour_start_utc).toBe(hour7); // 不倒退回 06:00
    expect(st!.hour_sent).toBe(net.telegram().length); // 07:00 的計數等於實際送出數，沒被清零
  });

  it("M5 過期小時的呼叫以資料庫目前的小時重新判定：07:00 已送 29／上限 30，06:59:59 的呼叫與 07:00 的呼叫合計只送 1 則", async () => {
    const net = telegramOk(new FakeNet());
    const settings = new Settings(new Map());
    const hour7 = new Date(Date.UTC(2026, 11, 8, 7, 0, 0)).toISOString();
    const db = new Db(env.DB);
    await db.run(`INSERT INTO channel_state (channel, consecutive_failures, hour_start_utc, hour_sent, hour_suppressed) VALUES ('telegram', 0, ?, 29, 0)`, hour7);
    const late = new Clock(Date.UTC(2026, 11, 8, 6, 59, 59));
    await db.batch(enqueueStmts(db, { dedupeKey: "m1", kind: "probe", subject: "m1", body: "m1" }, ["telegram"], late.t));
    await processOutbox({ db, rt: runtime(late, net), env: CHANNEL_ENV, settings });
    const now = new Clock(Date.UTC(2026, 11, 8, 7, 0, 30));
    for (const k of ["m2", "m3"]) {
      await db.batch(enqueueStmts(db, { dedupeKey: k, kind: "probe", subject: k, body: k }, ["telegram"], now.t));
    }
    await processOutbox({ db, rt: runtime(now, net), env: CHANNEL_ENV, settings });
    expect(net.telegram()).toHaveLength(1);
    const [st] = await rows<{ hour_start_utc: string; hour_sent: number; hour_suppressed: number }>(
      `SELECT hour_start_utc, hour_sent, hour_suppressed FROM channel_state WHERE channel = 'telegram'`,
    );
    expect(st).toEqual({ hour_start_utc: hour7, hour_sent: 30, hour_suppressed: 2 });
  });

  it("沒有待送的列時不寫 D1（閒置的每分鐘 cron 不吃寫入額度）", async () => {
    const clock = new Clock(T0);
    const net = telegramOk(new FakeNet());
    const { db, writes } = countingDb();
    const c = { db, rt: runtime(clock, net), env: CHANNEL_ENV, settings: new Settings(new Map()) };
    await db.batch(enqueueStmts(db, { dedupeKey: "a", kind: "probe", subject: "a", body: "a" }, ["telegram"], clock.t));
    await processOutbox(c);
    const after = writes();
    clock.advance(2 * HOUR);
    await processOutbox(c); // 換小時：上一小時沒有被擋的，只重設計數
    const rolled = writes();
    clock.advance(MINUTE);
    await processOutbox(c);
    expect(writes()).toBe(rolled);
    expect(rolled - after).toBeLessThanOrEqual(1);
  });

  it("Telegram 沒設定時當成失敗（notConfigured），不靜默丟掉", async () => {
    const clock = new Clock(T0);
    const net = new FakeNet();
    const { db } = countingDb();
    const c = { db, rt: runtime(clock, net), env: {}, settings: new Settings(new Map()) };
    await db.batch(enqueueStmts(db, { dedupeKey: "a", kind: "probe", subject: "a", body: "a" }, ["telegram"], clock.t));
    await processOutbox(c);
    const [r] = await rows<{ state: string; last_error: string }>(`SELECT state, last_error FROM notify_outbox`);
    expect(r).toEqual({ state: "pending", last_error: "notConfigured" });
    expect(net.calls).toHaveLength(0);
  });
});
