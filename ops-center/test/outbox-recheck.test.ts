// 提醒佇列送出前重查事件狀態（設計 §6.5「送出前重查」，#283）。
import { env } from "cloudflare:workers";
import { beforeEach, describe, expect, it } from "vitest";
import { ackIncident } from "../src/console/cloud";
import { runDaily } from "../src/ingest/daily";
import { runRenotify } from "../src/ingest/push";
import { Db } from "../src/shared/db";
import { processOutbox } from "../src/shared/outbox";
import { loadSettings } from "../src/shared/settings";
import { DAY, HOUR, iso, MINUTE } from "../src/shared/util";
import { anonDb, CHANNEL_ENV, FakeNet, resendOk, rows, telegramFail, telegramOk } from "./helpers";
import { addInstance, addKey, item, outbox, PUSH_KEY, pushHarness, snapshot } from "./push-helpers";

const db = () => new Db(env.DB);
const T0 = Date.UTC(2026, 11, 8, 10, 0, 0);
const FP = "1a2b3c4d5e6f7a8b";

beforeEach(async () => {
  await addInstance(db());
  await addKey(db(), "c-001-k1", "c-001", PUSH_KEY);
});

type Harness = ReturnType<typeof pushHarness>;

/** Telegram 掛掉時開一件事件：提醒留在佇列等重試。 */
async function openWhileDown(o: Parameters<typeof item>[0] = {}): Promise<Harness> {
  const h = pushHarness({ net: resendOk(telegramFail(new FakeNet())) });
  await h.push(snapshot(T0, [item(o)]));
  expect(await stateOf("opened:0")).toBe("pending");
  h.clock.advance(MINUTE);
  return h;
}

const ctx = async (h: Harness, d: Db = db()) => ({ db: d, rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) });
/** 讓所有等重試的列都到期再掃一次佇列。 */
async function flush(h: Harness, d?: Db): Promise<void> {
  h.clock.advance(61 * MINUTE);
  await processOutbox(await ctx(h, d));
}
const stateOf = async (suffix: string, channel = "telegram") =>
  (await outbox()).find((o) => o.dedupe_key === `inc:c-001:${FP}:${suffix}` && o.channel === channel)?.state;
/** 替身恢復之後才算數：掛掉期間的嘗試也會留在 calls 裡。 */
function recover(h: Harness): () => string[] {
  const from = h.net.telegram().length;
  telegramOk(h.net);
  return () => h.net.telegram().slice(from).map((c) => (c.body as { text: string }).text);
}
const resolvedSnap = (t: number) => snapshot(t, [], { resolved: [{ fingerprint: FP, resolvedUtc: iso(t - 1000), reason: "manual" }] });
/** 走控制台真正的確認路徑（會記確認當下的嚴重度）。 */
async function ack(at: number): Promise<void> {
  const r = await ackIncident({ db: db(), rt: { now: () => at } } as never, { ref: "t" } as never, "c-001", FP);
  expect(r.status).toBe(200);
}
const statesOf = async (suffix: string) =>
  (await outbox()).filter((o) => o.dedupe_key === `inc:c-001:${FP}:${suffix}` && o.channel === "telegram").map((o) => o.state);
const reopened = (o: Parameters<typeof item>[0] = {}) => item({ regression: true, ...o });

describe("提醒送出前重查事件狀態（#283）", () => {
  it("正式結案：等重試的提醒不再送，只送「已結案」；沒有原訊息可回覆", async () => {
    const h = await openWhileDown();
    const sent = recover(h);
    await h.push(resolvedSnap(h.clock.t));
    await flush(h);
    expect(await stateOf("opened:0")).toBe("canceled");
    expect(sent()).toHaveLength(1);
    expect(sent()[0]).toContain("已結案");
    expect((h.net.telegram().at(-1)!.body as { reply_parameters?: unknown }).reply_parameters).toBeUndefined();
  });

  it("從快照消失：等重試的提醒不再送，也沒有其他訊息", async () => {
    const h = await openWhileDown();
    const sent = recover(h);
    await h.push(snapshot(h.clock.t, []));
    await flush(h);
    expect(await stateOf("opened:0")).toBe("canceled");
    expect(sent()).toEqual([]);
  });

  it("廠商確認：新開與重複提醒都不再送", async () => {
    const h = await openWhileDown({ severity: "critical" });
    h.clock.advance(24 * HOUR);
    expect(await runRenotify(await ctx(h))).toBe(1);
    h.clock.advance(1000);
    await ack(h.clock.t);
    const sent = recover(h);
    const mails = h.net.emails().length;
    await flush(h);
    expect(sent()).toEqual([]);
    expect(h.net.emails()).toHaveLength(mails);
    expect((await outbox()).filter((o) => o.state === "canceled").map((o) => `${o.channel} ${o.dedupe_key.split(":")[3]}`).sort())
      .toEqual(["email renotify", "telegram opened", "telegram renotify"]);
  });

  it("沒結案也沒確認：照常重試送出", async () => {
    const h = await openWhileDown();
    const sent = recover(h);
    await flush(h);
    expect(await stateOf("opened:0")).toBe("sent");
    expect(sent()).toHaveLength(1);
  });

  it("確認之後才升級：升級提醒是新消息，照送；確認之前排的不送", async () => {
    const h = await openWhileDown();
    await ack(h.clock.t);
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [item({ severity: "critical" })]));
    const sent = recover(h);
    await flush(h);
    expect(await stateOf("opened:0")).toBe("canceled");
    expect(await stateOf("escalated:0:critical")).toBe("sent");
    expect(sent()).toHaveLength(1);
    expect(sent()[0]).toContain("升級");
  });

  it("結案後又回歸：上一次開啟的提醒與「已結案」都不送，只送「回歸」", async () => {
    const h = await openWhileDown();
    await h.push(resolvedSnap(h.clock.t));
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [item({ regression: true, reopenCount: 1 })]));
    const sent = recover(h);
    await flush(h);
    expect(await stateOf("opened:0")).toBe("canceled");
    expect(await stateOf("resolved:0")).toBe("canceled");
    expect(sent()).toHaveLength(1);
    expect(sent()[0]).toContain("回歸");
  });

  it("產品在兩次推送之間結案又重開（維運中心沒看到結案、不另推「回歸」）：原提醒仍要送到", async () => {
    const h = await openWhileDown();
    await h.push(snapshot(h.clock.t, [item({ regression: true, reopenCount: 1 })]));
    const sent = recover(h);
    await flush(h);
    expect(await stateOf("opened:0")).toBe("sent");
    expect(sent()).toHaveLength(1);
  });

  it.each([["舊提醒已撤下", true], ["舊提醒還在等重試", false]])(
    "消失後以相同的重開次數再出現：新的「回歸」要送到（%s）", async (_n, drain) => {
      const h = await openWhileDown();
      await h.push(snapshot(h.clock.t, []));
      h.clock.advance(MINUTE);
      await h.push(snapshot(h.clock.t, [reopened()])); // regressed:0 留在佇列
      h.clock.advance(MINUTE);
      await h.push(snapshot(h.clock.t, []));
      if (drain) {
        await flush(h);
        expect(await statesOf("regressed:0")).toEqual(["canceled"]);
      }
      h.clock.advance(MINUTE);
      await h.push(snapshot(h.clock.t, [reopened()]));
      const sent = recover(h);
      await flush(h);
      expect(await statesOf("regressed:0")).toEqual(["canceled", "sent"]);
      expect(sent()).toHaveLength(1);
      expect(sent()[0]).toContain("回歸");
    });

  it("消失後以相同的重開次數再出現又升級：這一次開啟的「升級」要送到", async () => {
    const h = await openWhileDown();
    await h.push(snapshot(h.clock.t, [item({ severity: "critical" })]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, []));
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [reopened({ severity: "info" })]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [reopened({ severity: "critical" })]));
    const sent = recover(h);
    await flush(h);
    expect(await statesOf("escalated:0:critical")).toEqual(["canceled", "sent"]);
    expect(sent().filter((x) => x.includes("升級"))).toHaveLength(1);
  });

  it.each([["重開次數相同", 0], ["重開次數加一", 1]])("結案、回歸、再結案（%s）：只送最後一次的「已結案」", async (_n, reopenCount) => {
    const h = await openWhileDown();
    await h.push(resolvedSnap(h.clock.t));
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [reopened({ reopenCount })]));
    h.clock.advance(MINUTE);
    await h.push(resolvedSnap(h.clock.t));
    const sent = recover(h);
    await flush(h);
    expect((await outbox()).filter((o) => o.dedupe_key.includes(":resolved:")).map((o) => o.state)).toEqual(["canceled", "sent"]);
    expect(sent()).toHaveLength(1);
    expect(sent()[0]).toContain("已結案");
  });

  it("推送處理中廠商確認了較低的嚴重度（確認時間晚於升級的排入時間）：升級照送", async () => {
    const h = await openWhileDown();
    await ack(h.clock.t + 100); // 推送的時間取自請求開始，寫入時確認已經在資料庫裡
    await h.push(snapshot(h.clock.t, [item({ severity: "critical" })]));
    const sent = recover(h);
    await flush(h);
    expect(await stateOf("escalated:0:critical")).toBe("sent");
    expect(sent()).toHaveLength(1);
  });

  it.each([["同一毫秒確認", 0, "sent"], ["之後才確認", 1, "canceled"]])("升級已寫入、還在等重試：%s", async (_n, later, state) => {
    const h = await openWhileDown();
    await h.push(snapshot(h.clock.t, [item({ severity: "critical" })]));
    await ack(h.clock.t + later);
    recover(h);
    await flush(h);
    expect(await stateOf("escalated:0:critical")).toBe(state);
    expect(await stateOf("opened:0")).toBe("canceled");
  });

  it("升級後又降級、再被確認：升級提醒已過時，不送", async () => {
    const h = await openWhileDown();
    await h.push(snapshot(h.clock.t, [item({ severity: "critical" })]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [item()]));
    await ack(h.clock.t + 1);
    const sent = recover(h);
    await flush(h);
    expect(await stateOf("escalated:0:critical")).toBe("canceled");
    expect(sent()).toEqual([]);
  });

  it("dedupe_key 帶這次開啟的時間", async () => {
    const h = await openWhileDown();
    await h.push(snapshot(h.clock.t, [item({ severity: "critical" })]));
    const keys = await rows<{ dedupe_key: string }>(`SELECT dedupe_key FROM notify_outbox WHERE channel = 'telegram' ORDER BY id`);
    expect(keys.map((k) => k.dedupe_key)).toEqual([
      `inc:c-001:${FP}:opened:0:${iso(T0)}`, `inc:c-001:${FP}:escalated:0:${iso(T0)}:critical`,
    ]);
  });

  it.each([["備援信排入之前", 3], ["備援信排入之後", 4]])("原提醒被廠商確認：備援信不寄（%s確認）", async (_n, rounds) => {
    const h = await openWhileDown();
    for (let i = 0; i < rounds; i++) await flush(h);
    await ack(h.clock.t);
    await flush(h);
    await flush(h);
    expect(h.net.emails()).toHaveLength(0);
    expect((await outbox()).map((o) => o.state)).toEqual(rounds === 4 ? ["failed", "canceled"] : ["canceled"]);
  });

  it.each([
    ["結案後備援信不寄", true, 0],
    ["沒結案時備援信照寄", false, 1],
  ])("改走另一個通道的備援訊息以原提醒判斷：%s", async (_name, resolve, mails) => {
    const h = await openWhileDown();
    for (let i = 0; i < 4; i++) await flush(h); // 第 5 次失敗，排進備援信
    expect(await stateOf("opened:0")).toBe("failed");
    expect((await outbox()).filter((o) => o.kind === "failover")).toHaveLength(1);
    if (resolve) await db().run(`UPDATE incident SET status = 'resolved', resolved_utc = ?`, iso(h.clock.t));
    await flush(h);
    expect(h.net.emails()).toHaveLength(mails);
    expect((await outbox()).find((o) => o.kind === "failover")!.state).toBe(resolve ? "canceled" : "sent");
  });

  it("讀完到期清單之後、認領之前才結案：認領時擋下（重查和認領是同一個陳述式）", async () => {
    const h = await openWhileDown();
    const sent = recover(h);
    let injected = false;
    class RacingDb extends Db {
      override async all<T>(sql: string, ...params: (string | number | null)[]): Promise<T[]> {
        const r = await super.all<T>(sql, ...params);
        if (!injected && /^\s*SELECT[\s\S]*FROM notify_outbox/.test(sql)) {
          injected = true;
          await super.run(`UPDATE incident SET status = 'resolved', resolved_utc = ?`, iso(h.clock.t));
        }
        return r;
      }
    }
    await flush(h, new RacingDb(env.DB));
    expect(injected).toBe(true);
    expect(sent()).toEqual([]);
    expect(await stateOf("opened:0")).toBe("canceled");
  });

  it("撤下的提醒不佔每小時額度、不進摘要，逾保留期由每日清理刪掉", async () => {
    const h = await openWhileDown();
    recover(h);
    await ack(h.clock.t);
    await flush(h);
    const [st] = await rows<{ hour_sent: number; hour_suppressed: number }>(`SELECT hour_sent, hour_suppressed FROM channel_state WHERE channel = 'telegram'`);
    expect(st).toEqual({ hour_sent: 0, hour_suppressed: 0 });
    expect(await stateOf("opened:0")).toBe("canceled");
    h.clock.advance(31 * DAY);
    await runDaily({ db: db(), anon: anonDb(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) });
    expect(await stateOf("opened:0")).toBeUndefined();
  });
});
