import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { runMinute } from "../src/ingest/index";
import { isDue, pickDue, PROBES_PER_ROUND, type Target } from "../src/ingest/probe";
import { Settings } from "../src/shared/settings";
import { MINUTE } from "../src/shared/util";
import { addTarget, CHANNEL_ENV, Clock, countingDb, FakeNet, ready, resendOk, rows, runtime, telegramOk } from "./helpers";

const T0 = Date.UTC(2026, 11, 8, 2, 1, 0); // 分鐘數不是 5 的倍數
const DEMO = "https://demo.example.com/api/health/ready";

function setup(start = T0) {
  const clock = new Clock(start);
  const net = resendOk(telegramOk(new FakeNet()));
  const rt = runtime(clock, net);
  const { db, writes, log } = countingDb();
  const ingestEnv = { DB: env.DB, ...CHANNEL_ENV };
  const tick = () => runMinute(ingestEnv, { rt, db });
  return { clock, net, rt, db, writes, log, tick };
}

describe("探測（O3-AC03、O3-AC04、§6.2）", () => {
  it("O3-AC03 偶發失敗不推播：第一次 503、20 秒後 200，狀態維持 up、沒有推播列、probe_target 沒有寫入", async () => {
    const s = setup();
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up", since: "2026-12-01T00:00:00.000Z" });
    let n = 0;
    s.net.on(DEMO, () => (++n === 1 ? new Response("", { status: 503 }) : ready()));
    const before = s.writes();
    const logStart = s.log.length;
    await s.tick();
    expect(s.rt.sleeps).toEqual([20_000]);
    expect(n).toBe(2);
    const [t] = await rows<{ state: string; state_since_utc: string }>(`SELECT state, state_since_utc FROM probe_target`);
    expect(t).toEqual({ state: "up", state_since_utc: "2026-12-01T00:00:00.000Z" });
    expect(await rows(`SELECT * FROM notify_outbox`)).toHaveLength(0);
    expect(s.log.slice(logStart).filter((l) => l.includes("probe_target"))).toEqual([]);
    expect(s.writes() - before).toBe(0); // 這一分鐘不是樣本時點
    expect(s.net.telegram()).toHaveLength(0);
  });

  it("O3-AC04 連續成功 60 分鐘：樣本 12 列、狀態 0 次更新、寫入不超過 24 列", async () => {
    const s = setup(Date.UTC(2026, 11, 8, 3, 0, 0));
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up", since: "2026-12-01T00:00:00.000Z" });
    s.net.on(DEMO, ready);
    const before = s.writes();
    const logStart = s.log.length;
    for (let i = 0; i < 60; i++) {
      await s.tick();
      s.clock.t = Date.UTC(2026, 11, 8, 3, i + 1, 0);
    }
    expect(await rows(`SELECT * FROM probe_sample`)).toHaveLength(12);
    expect(s.log.slice(logStart).filter((l) => l.includes("probe_target"))).toEqual([]);
    expect(s.writes() - before).toBeLessThanOrEqual(24);
    expect(s.net.calls.filter((c) => c.url === DEMO)).toHaveLength(60);
  });

  it("掛掉：重試仍失敗 → 狀態 down、Telegram 與 Email 各一則（§6.5 出廠規則）；之後每輪失敗不再推", async () => {
    const s = setup();
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up" });
    s.net.on(DEMO, () => new Response("", { status: 503 }));
    await s.tick();
    const [t] = await rows<{ state: string; last_error: string }>(`SELECT state, last_error FROM probe_target`);
    expect(t).toEqual({ state: "down", last_error: "http503" });
    expect(s.net.telegram()).toHaveLength(1);
    expect(s.net.emails()).toHaveLength(1);
    const tg = s.net.telegram()[0]!.body as { text: string; chat_id: string; disable_notification: boolean };
    expect(tg.chat_id).toBe("4242");
    expect(tg.disable_notification).toBe(false);
    expect(tg.text).toContain("🔴 [Demo] 探測失敗");
    expect(tg.text).toContain("錯誤：http503");
    expect(tg.text).toContain("（台北）");
    expect(tg.text).toContain("https://console.example.workers.dev/probes/demo");

    for (let i = 0; i < 5; i++) {
      s.clock.advance(MINUTE);
      await s.tick();
    }
    expect(s.net.telegram()).toHaveLength(1);
    // down 的目標失敗不再重試確認
    expect(s.rt.sleeps).toEqual([20_000]);
  });

  it("恢復：推一則「恢復」，寫出掛了多久，回覆原推播", async () => {
    const s = setup();
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up" });
    let up = false;
    s.net.on(DEMO, () => (up ? ready() : new Response("", { status: 502 })));
    await s.tick();
    const downMsg = s.net.telegram()[0]!;
    s.clock.advance(65 * MINUTE);
    up = true;
    await s.tick();
    const tg = s.net.telegram();
    expect(tg).toHaveLength(2);
    const body = tg[1]!.body as { text: string; reply_parameters?: { message_id: number } };
    expect(body.text).toContain("🟢 [Demo] 探測恢復");
    expect(body.text).toContain("掛了 1 小時 5 分");
    expect(body.reply_parameters?.message_id).toBe(101);
    expect(downMsg).toBeTruthy();
    const [t] = await rows<{ state: string }>(`SELECT state FROM probe_target`);
    expect(t!.state).toBe("up");
  });

  it("新目標第一次成功只把 unknown 改成 up，不推播", async () => {
    const s = setup();
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "unknown" });
    s.net.on(DEMO, ready);
    await s.tick();
    expect((await rows<{ state: string }>(`SELECT state FROM probe_target`))[0]!.state).toBe("up");
    expect(s.net.telegram()).toHaveLength(0);
  });

  it("錯誤代碼：轉址算失敗（redirect）、200 但不是 ready（badBody）、逾時（timeout）、網路錯誤（network）", async () => {
    const cases: [string, () => Response | Promise<Response>][] = [
      ["redirect", () => new Response(null, { status: 302, headers: { location: "https://elsewhere.example.com/" } })],
      ["badBody", () => Response.json({ status: "notReady" })],
      ["timeout", () => Promise.reject(new DOMException("timed out", "TimeoutError"))],
      ["network", () => Promise.reject(new TypeError("connection refused"))],
    ];
    for (const [code, handler] of cases) {
      const s = setup();
      await s.db.run(`DELETE FROM probe_target`);
      await addTarget(s.db, { id: `t-${code}`, url: DEMO, interval: 1, state: "up" });
      s.net.on(DEMO, handler);
      await s.tick();
      const [t] = await rows<{ last_error: string }>(`SELECT last_error FROM probe_target WHERE id = ?`, `t-${code}`);
      expect(t!.last_error).toBe(code);
      // 不跟隨轉址
      expect(s.net.calls.filter((c) => c.url === DEMO)).toHaveLength(2);
    }
  });

  it("間隔 60 分鐘：一小時只探一次；改成 1 分鐘後下一輪就探（O3-AC01 的前提）", async () => {
    const s = setup(Date.UTC(2026, 11, 8, 4, 0, 0));
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 60, state: "up" });
    s.net.on(DEMO, ready);
    for (let i = 0; i < 60; i++) {
      await s.tick();
      s.clock.advance(MINUTE);
    }
    expect(s.net.calls.filter((c) => c.url === DEMO)).toHaveLength(1);
    // 間隔 ≥ 5 分鐘時每次探測都留樣本
    expect(await rows(`SELECT * FROM probe_sample`)).toHaveLength(1);
    await s.db.run(`UPDATE probe_target SET interval_minutes = 1`);
    await s.tick();
    expect(s.net.calls.filter((c) => c.url === DEMO)).toHaveLength(2);
  });

  it("單輪上限：超過 20 個到期目標時多出的排到下一分鐘", () => {
    const settings = new Settings(new Map());
    const targets: Target[] = Array.from({ length: 25 }, (_, i) => ({
      id: `t${i}`, name: `t${i}`, url: "https://x.example.com", interval_minutes: 1, enabled: 1,
      state: "up", state_since_utc: null, last_error: null,
    }));
    const m = 1000;
    expect(targets.every((t) => isDue(t, m, settings))).toBe(true);
    const first = pickDue(targets, m, settings);
    expect(first.due).toHaveLength(PROBES_PER_ROUND);
    expect(first.overflow).toBe(5);
    const second = pickDue(targets, m + 1, settings);
    expect(second.due.slice(0, 5).map((t) => t.id)).toEqual(first.due.length ? targets.slice(20).map((t) => t.id) : []);
  });

  it("推播規則關掉探測時不排推播（§16.3 notify.*Rules）", async () => {
    const s = setup();
    await s.db.run(`INSERT INTO setting (key, value, updated_utc) VALUES ('notify.telegramRules', '{"probe":false,"heartbeat":true}', 'x'), ('notify.emailRules', '{"probe":false}', 'x')`);
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up" });
    s.net.on(DEMO, () => new Response("", { status: 500 }));
    await s.tick();
    expect((await rows<{ state: string }>(`SELECT state FROM probe_target`))[0]!.state).toBe("down");
    expect(await rows(`SELECT * FROM notify_outbox`)).toHaveLength(0);
  });
});
