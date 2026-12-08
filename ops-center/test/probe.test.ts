import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { runMinute } from "../src/ingest/index";
import { isDue, pickDue, PROBES_PER_ROUND, runProbeRound, type Target } from "../src/ingest/probe";
import { loadSettings, Settings } from "../src/shared/settings";
import { hash32, MINUTE } from "../src/shared/util";
import { addTarget, CHANNEL_ENV, Clock, countingDb, FakeNet, ready, resendOk, rows, runtime, telegramOk, anonDb } from "./helpers";

const T0 = Date.UTC(2026, 11, 8, 2, 1, 0); // 分鐘數不是 5 的倍數
const DEMO = "https://demo.example.com/api/health/ready";

function setup(start = T0) {
  const clock = new Clock(start);
  const net = resendOk(telegramOk(new FakeNet()));
  const rt = runtime(clock, net);
  const { db, writes, log } = countingDb();
  const ingestEnv = { DB: env.DB, ANON: env.ANON, ...CHANNEL_ENV };
  const tick = () => runMinute(ingestEnv, { rt, db, anon: anonDb() });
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

  it("M2 單輪上限的公平排程：25 個每分鐘目標、上限 20，連續兩輪內每個目標至少探一次，且每輪不超過上限、欠探不積壓", () => {
    const settings = new Settings(new Map());
    const targets = many(25, 1);
    const owed = new Map<string, string>();
    const seen = new Map<string, number>();
    for (let m = 1000; m < 1100; m++) {
      const r = pickDue(targets, m, settings, owed);
      expect(r.due.length).toBeLessThanOrEqual(PROBES_PER_ROUND);
      expect(r.overflow).toBe(5); // 不會越積越多
      r.drop.forEach((id) => owed.delete(id));
      r.owe.forEach((id) => owed.set(id, String(m)));
      expect(owed.size).toBe(5);
      for (const t of r.due) seen.set(t.id, (seen.get(t.id) ?? 0) + 1);
      if (m === 1001) expect(seen.size).toBe(25);
    }
    // 保證的是等待上限（ceil(25/20)＝2 輪），不是平均分配：100 輪裡每個目標至少探 50 次
    expect([...seen.values()].every((n) => n >= 50)).toBe(true);
    expect([...seen.values()].reduce((a, b) => a + b, 0)).toBe(2000);
  });

  it("M2 同一分鐘到期的 25 個每小時目標：沒輪到的下一分鐘就優先探（不會每小時都輪空同一批）", () => {
    const settings = new Settings(new Map());
    const ids: string[] = [];
    for (let i = 0; ids.length < 25; i++) if (hash32(`h${i}`) % 60 === 0) ids.push(`h${i}`);
    const targets: Target[] = ids.map((id) => ({ ...many(1, 60)[0]!, id }));
    const owed = new Map<string, string>();
    const first = pickDue(targets, 60_000, settings, owed);
    expect(first.due).toHaveLength(PROBES_PER_ROUND);
    first.owe.forEach((id) => owed.set(id, "60000"));
    // 沒輪到的 5 個在下一分鐘（不是下一小時）就優先探
    const next = pickDue(targets, 60_001, settings, owed);
    expect(next.due.map((t) => t.id).sort()).toEqual([...first.owe].sort());
    expect(next.drop.sort()).toEqual([...first.owe].sort());
    expect(new Set([...first.due, ...next.due].map((t) => t.id)).size).toBe(25);
  });

  /** 排程模擬：依序跑多輪 pickDue，把跨輪狀態接上；回每輪探到的 id。 */
  function simulate(targets: Target[], from: number, rounds: number, init: { owed?: [string, string][] } = {}) {
    const settings = new Settings(new Map());
    const owed = new Map<string, string>(init.owed ?? []);
    const probed: { minute: number; ids: string[] }[] = [];
    for (let m = from; m < from + rounds; m++) {
      const r = pickDue(targets, m, settings, owed);
      expect(r.due.length, `minute ${m}`).toBeLessThanOrEqual(PROBES_PER_ROUND);
      expect(owed.size, `minute ${m}`).toBeLessThanOrEqual(targets.length);
      probed.push({ minute: m, ids: r.due.map((t) => t.id) });
      r.drop.forEach((id) => owed.delete(id));
      r.owe.forEach((id) => owed.set(id, new Date(m * MINUTE).toISOString()));
    }
    return probed;
  }

  /** 每個目標每次到期後，最多等 maxWait 輪（含到期那輪）就被探到；回違反的清單。 */
  function lateDue(targets: Target[], probed: { minute: number; ids: string[] }[], maxWait: number): string[] {
    const settings = new Settings(new Map());
    const late: string[] = [];
    const last = probed[probed.length - 1]!.minute;
    for (const { minute } of probed) {
      if (minute + maxWait > last) break;
      for (const t of targets) {
        if (!isDue(t, minute, settings)) continue;
        const ok = probed.some((p) => p.minute >= minute && p.minute <= minute + maxWait && p.ids.includes(t.id));
        if (!ok) late.push(`${t.id}@${minute}`);
      }
    }
    return late;
  }

  const target = (id: string, interval: number): Target => ({
    id, name: id, url: "https://x.example.com", interval_minutes: interval, enabled: 1, state: "up", state_since_utc: null, last_error: null,
  });

  it("M2 審查反例：25 個每分鐘目標＋1 個每 60 分鐘目標，排程狀態與 60 分鐘同步時，每小時那個也一定在 2 輪內探到", () => {
    const settings = new Settings(new Map());
    const targets = [...Array.from({ length: 25 }, (_, i) => target(`a${String(i).padStart(2, "0")}`, 1)), target("a07x", 60)];
    let m0 = 60_000;
    while (!isDue(targets[25]!, m0, settings)) m0++;
    // 審查的到達狀態：a07x 到期那分鐘，前一輪剛跳過 a05–a09（排程位置在 a09 之後）
    const prev = new Date((m0 - 1) * MINUTE).toISOString();
    const probed = simulate(targets, m0, 600, { owed: ["a05", "a06", "a07", "a08", "a09"].map((id) => [id, prev] as [string, string]) });
    expect(lateDue(targets, probed, Math.ceil(26 / PROBES_PER_ROUND))).toEqual([]);
  });

  it("M2 性質：隨機混合間隔（固定 seed）、多輪，每個到期目標最多等 ceil(目標數／上限) 輪就探到，單輪不超過上限", () => {
    let seed = 20261208;
    const rand = () => {
      seed = (seed + 0x6d2b79f5) | 0;
      let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
    const choices = [1, 1, 1, 2, 3, 5, 10, 15, 60];
    for (let trial = 0; trial < 5; trial++) {
      const targets = Array.from({ length: 40 }, (_, i) => target(`r${trial}-${String(i).padStart(2, "0")}`, choices[Math.floor(rand() * choices.length)]!));
      const probed = simulate(targets, 100_000 + trial * 7, 1_000);
      expect(lateDue(targets, probed, Math.ceil(40 / PROBES_PER_ROUND)), `trial ${trial}`).toEqual([]);
    }
  });

  /**
   * cron 重疊模擬（D1）：第 k 輪開始時，第 k−1 輪還卡在網路等待（逾時、重試的 100 秒）；
   * 第 k 輪發出網路呼叫後才放行第 k−1 輪並等它結束。所有探測都回 503。回每輪探到的 id。
   */
  async function overlapRounds(targets: Target[], startMinute: number, rounds: number) {
    const { db } = countingDb();
    for (const t of targets) await addTarget(db, { id: t.id, interval: t.interval_minutes, state: "up" });
    const settings = await loadSettings(db);
    const probed: { minute: number; ids: string[] }[] = [];
    const gates: (() => void)[] = [];
    const running: Promise<unknown>[] = [];
    const startRound = async (k: number) => {
      const minute = startMinute + k;
      let release!: () => void;
      const gate = new Promise<void>((r) => (release = r));
      gates[k] = release;
      const ids: string[] = [];
      probed[k] = { minute, ids };
      const clock = new Clock(minute * MINUTE);
      const rt = {
        now: () => clock.t,
        sleep: async (ms: number) => clock.advance(ms),
        fetch: async (url: string) => {
          const id = new URL(url).hostname.split(".")[0]!;
          if (!ids.includes(id)) ids.push(id);
          await gate;
          return new Response("", { status: 503 });
        },
      };
      running[k] = runProbeRound({ db, rt, env: CHANNEL_ENV, settings });
      // 等這一輪發出網路呼叫（沒有到期目標的輪次就不會發）
      for (let i = 0; i < 200 && ids.length === 0; i++) await new Promise((r) => setTimeout(r, 0));
    };
    await startRound(0);
    for (let k = 1; k < rounds; k++) {
      await startRound(k);
      gates[k - 1]!();
      await running[k - 1];
    }
    gates[rounds - 1]!();
    await running[rounds - 1];
    for (const p of probed) expect(p.ids.length, `minute ${p.minute}`).toBeLessThanOrEqual(PROBES_PER_ROUND);
    return probed;
  }

  it("M2 cron 重疊（審查反例）：41 個每分鐘目標全逾時、上一輪還在等網路時下一輪就開始，每個目標仍在 ceil(41／20) 輪內探到", async () => {
    const targets = Array.from({ length: 41 }, (_, i) => target(`t${String(i).padStart(2, "0")}`, 1));
    const probed = await overlapRounds(targets, Math.floor(T0 / MINUTE), 12);
    expect(probed.findIndex((p) => p.ids.includes("t40"))).toBeLessThanOrEqual(Math.ceil(41 / PROBES_PER_ROUND));
    expect(lateDue(targets, probed, Math.ceil(41 / PROBES_PER_ROUND))).toEqual([]);
  });

  it("M2 性質（cron 重疊）：隨機混合間隔（固定 seed）、每輪都和上一輪重疊，每個到期目標最多等 ceil(目標數／上限) 輪就探到", async () => {
    let seed = 20261209;
    const rand = () => {
      seed = (seed + 0x6d2b79f5) | 0;
      let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
    // 負載要壓過上限（每分鐘目標佔多數），重疊才會讓舊佇列被重讀
    const choices = [1, 1, 1, 1, 1, 2, 3, 60];
    for (let trial = 0; trial < 3; trial++) {
      const targets = Array.from({ length: 45 }, (_, i) => target(`o${trial}-${String(i).padStart(2, "0")}`, choices[Math.floor(rand() * choices.length)]!));
      const probed = await overlapRounds(targets, Math.floor(T0 / MINUTE) + trial * 11, 40);
      expect(lateDue(targets, probed, Math.ceil(45 / PROBES_PER_ROUND)), `trial ${trial}`).toEqual([]);
      await env.DB.exec("DELETE FROM probe_target; DELETE FROM probe_owed; DELETE FROM probe_sample; DELETE FROM notify_outbox;");
    }
  });

  it("M2 欠探佇列存在 D1：連續兩分鐘的 cron 合起來探到全部 25 個目標；沒超過上限且沒有欠探時不寫", async () => {
    const s = setup();
    for (let i = 0; i < 25; i++) await addTarget(s.db, { id: `t${String(i).padStart(2, "0")}`, interval: 1, state: "up" });
    s.net.on(/\.example\.com\//, () => ready());
    await s.tick();
    expect(await rows(`SELECT target_id FROM probe_owed`)).toHaveLength(5);
    s.clock.t = T0 + MINUTE;
    await s.tick();
    const hit = new Set(s.net.calls.filter((c) => c.url.includes(".example.com/")).map((c) => c.url));
    expect(hit.size).toBe(25);

    // 降到 10 個：第一輪把剩下的欠探探完並清空，之後不再寫
    await s.db.run(`DELETE FROM probe_target WHERE id >= 't10'`);
    s.clock.t = T0 + 2 * MINUTE;
    await s.tick();
    expect(await rows(`SELECT target_id FROM probe_owed`)).toHaveLength(0);
    const logStart = s.log.length;
    s.clock.t = T0 + 3 * MINUTE;
    await s.tick();
    expect(s.log.slice(logStart).filter((l) => l.includes("probe_owed"))).toEqual([]);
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
