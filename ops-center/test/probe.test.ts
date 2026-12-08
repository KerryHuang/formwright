import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { runMinute } from "../src/ingest/index";
import { isDue, pickDue, PROBES_PER_ROUND, runProbeRound, type Target } from "../src/ingest/probe";
import { loadSettings, Settings } from "../src/shared/settings";
import { hash32, MINUTE } from "../src/shared/util";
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

  const many = (n: number, interval: number): Target[] => Array.from({ length: n }, (_, i) => ({
    id: `t${String(i).padStart(2, "0")}`, name: `t${i}`, url: "https://x.example.com", interval_minutes: interval, enabled: 1,
    state: "up", state_since_utc: null, last_error: null,
  }));

  it("M2 單輪上限的公平排程：25 個每分鐘目標、上限 20，連續兩輪內每個目標至少探一次，且每輪不超過上限、不積壓", () => {
    const settings = new Settings(new Map());
    const targets = many(25, 1);
    let cursor: string | null = null;
    const seen = new Map<string, number>();
    for (let m = 1000; m < 1100; m++) {
      const r = pickDue(targets, m, settings, cursor);
      expect(r.due.length).toBeLessThanOrEqual(PROBES_PER_ROUND);
      expect(r.overflow).toBe(5); // 不會越積越多
      expect(r.due.every((t) => isDue(t, m, settings))).toBe(true); // 只探這一分鐘到期的，沒有遞延佇列
      for (const t of r.due) seen.set(t.id, (seen.get(t.id) ?? 0) + 1);
      if (m === 1001) expect(seen.size).toBe(25);
      cursor = r.cursor;
    }
    // 100 輪 × 20 個 ＝ 2000 次，平均分給 25 個目標（每個 80 次）
    expect([...seen.values()].every((n) => n === 80)).toBe(true);
  });

  it("M2 同一分鐘到期的 25 個每小時目標：連續兩個到期時點內每個目標都探到（不會每小時都輪空同一批）", () => {
    const settings = new Settings(new Map());
    const ids: string[] = [];
    for (let i = 0; ids.length < 25; i++) if (hash32(`h${i}`) % 60 === 0) ids.push(`h${i}`);
    const targets: Target[] = ids.map((id) => ({ ...many(1, 60)[0]!, id }));
    let cursor: string | null = null;
    const seen = new Set<string>();
    for (const m of [60_000, 60_060]) {
      const r = pickDue(targets, m, settings, cursor);
      expect(r.due).toHaveLength(PROBES_PER_ROUND);
      r.due.forEach((t) => seen.add(t.id));
      cursor = r.cursor;
    }
    expect(seen.size).toBe(25);
  });

  it("M2 排程游標存在 D1：連續兩分鐘的 cron 合起來探到全部 25 個目標；沒超過上限時不寫游標", async () => {
    const s = setup();
    for (let i = 0; i < 25; i++) await addTarget(s.db, { id: `t${String(i).padStart(2, "0")}`, interval: 1, state: "up" });
    s.net.on(/\.example\.com\//, () => ready());
    await s.tick();
    s.clock.t = T0 + MINUTE;
    await s.tick();
    const hit = new Set(s.net.calls.filter((c) => c.url.includes(".example.com/")).map((c) => c.url));
    expect(hit.size).toBe(25);
    expect(await rows(`SELECT key FROM ops_state WHERE key = 'probe.cursor'`)).toHaveLength(1);

    await s.db.run(`DELETE FROM probe_target WHERE id >= 't10'`);
    await s.db.run(`DELETE FROM ops_state`);
    s.clock.t = T0 + 2 * MINUTE;
    await s.tick();
    expect(await rows(`SELECT key FROM ops_state`)).toHaveLength(0);
  });

  it("M4 重試期間目標改了網址：舊網址的結果不覆寫新目標、不寫樣本、不推播", async () => {
    const s = setup(Date.UTC(2026, 11, 8, 2, 5, 0)); // 樣本時點，確認樣本也被擋下
    const NEW = "https://new.example.com/api/health/ready";
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up", since: "2026-12-01T00:00:00.000Z" });
    let n = 0;
    s.net.on(DEMO, async () => {
      if (++n === 2) {
        // 等重試的 20 秒內，廠商在控制台把網址改成新的（API 會把狀態重設成 unknown）
        await s.db.run(`UPDATE probe_target SET url = ?, state = 'unknown', state_since_utc = NULL, last_error = NULL WHERE id = 'demo'`, NEW);
      }
      return new Response("", { status: 503 });
    });
    await s.tick();
    expect(n).toBe(2);
    const [t] = await rows<{ url: string; state: string; state_since_utc: string | null }>(`SELECT url, state, state_since_utc FROM probe_target`);
    expect(t).toEqual({ url: NEW, state: "unknown", state_since_utc: null });
    expect(await rows(`SELECT * FROM probe_sample`)).toHaveLength(0);
    expect(await rows(`SELECT * FROM notify_outbox`)).toHaveLength(0);
  });

  it("M4 兩輪 cron 重疊、都讀到 up 且都失敗：只有取得轉換權的那一輪改狀態並排出「掛掉」", async () => {
    const s = setup();
    await addTarget(s.db, { id: "demo", url: DEMO, interval: 1, state: "up", since: "2026-12-01T00:00:00.000Z" });
    s.net.on(DEMO, () => new Response("", { status: 503 }));
    const settings = await loadSettings(s.db);
    const c = { db: s.db, rt: s.rt, env: CHANNEL_ENV, settings };
    await Promise.all([runProbeRound(c), runProbeRound(c)]);
    const downs = await rows<{ dedupe_key: string; channel: string }>(`SELECT dedupe_key, channel FROM notify_outbox WHERE kind = 'probe'`);
    expect(downs.filter((r) => r.channel === "telegram")).toHaveLength(1);
    expect(downs.filter((r) => r.channel === "email")).toHaveLength(1);
    const [t] = await rows<{ state: string; state_since_utc: string }>(`SELECT state, state_since_utc FROM probe_target`);
    expect(t!.state).toBe("down");
    expect(downs[0]!.dedupe_key).toBe(`probe:demo:down:${t!.state_since_utc}`);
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
