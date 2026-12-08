import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { runMinute } from "../src/ingest/index";
import { enqueueStmts, processOutbox } from "../src/shared/outbox";
import { Settings } from "../src/shared/settings";
import { HOUR, MINUTE } from "../src/shared/util";
import { addTarget, CHANNEL_ENV, Clock, countingDb, FakeNet, resendOk, rows, runtime, telegramFail, telegramOk } from "./helpers";

const T0 = Date.UTC(2026, 11, 8, 5, 1, 0);
const DEMO = "https://demo.example.com/api/health/ready";

describe("推播佇列（§6.5）", () => {
  it("O3-AC05 Telegram 失敗：依 1、5、15、60 分鐘重試，第 5 次失敗標失敗並改寄 Email；成功一次就清零", async () => {
    const clock = new Clock(T0);
    const net = resendOk(telegramFail(new FakeNet()));
    const rt = runtime(clock, net);
    const { db } = countingDb();
    const tick = () => runMinute({ DB: env.DB, ...CHANNEL_ENV }, { rt, db });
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
