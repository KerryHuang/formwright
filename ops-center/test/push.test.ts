// 雲端事件推送收件（設計 §5.3、§5.4、§6.3、§6.5；O3-AC11–AC14、AC16–AC18）。
import { env } from "cloudflare:workers";
import { beforeEach, describe, expect, it } from "vitest";
import { handleIngest, runMinute } from "../src/ingest/index";
import limits from "../../shared/ops-center/limits.json";
import { PUSH_MAX_BYTES, runPushStale, runRenotify } from "../src/ingest/push";
import { runDaily } from "../src/ingest/daily";
import { Db } from "../src/shared/db";
import { loadSettings } from "../src/shared/settings";
import { canonical, sign } from "../src/shared/hmac";
import { base64url, DAY, HOUR, iso, MINUTE } from "../src/shared/util";
import { addTarget, anonDb, CHANNEL_ENV, FakeNet, resendOk, rows, telegramFail, telegramOk } from "./helpers";
import type { OpenItem } from "../src/ingest/push";
import { addInstance, addKey, historyRows, incidents, item, outbox, PUSH_KEY, PUSH_KEY_2, pushHarness, SEALING_KEY, snapshot, snapshotV2 } from "./push-helpers";
import pushV2Cases from "../../shared/ops-center/cases/push.v2.json";

const db = () => new Db(env.DB);
const T0 = Date.UTC(2026, 11, 8, 10, 0, 0);

beforeEach(async () => {
  await addInstance(db());
  await addKey(db(), "c-001-k1", "c-001", PUSH_KEY);
});

describe("O3-AC11 簽章錯誤被拒", () => {
  it("缺簽章 400 badRequest、簽章錯一個字元 401 badSignature、金鑰不存在 401 unknownKey、body 改一個字元 401 badSignature；都沒有寫入", async () => {
    const h = pushHarness();
    const body = JSON.stringify(snapshot(T0, [item()]));
    const missing = await h.send(body, { headers: { "x-fw-signature": null } });
    expect([missing.status, await missing.json()]).toEqual([400, { code: "badRequest" }]);

    // 簽章錯一個字元（正確的簽章換掉最後一個字元）
    const ts = Math.floor(h.clock.t / 1000);
    const right = await sign(PUSH_KEY, await canonical("c-001-k1", String(ts), "POST", "/v1/push", new TextEncoder().encode(body)));
    // 換中間的字元：最後一個字元只有高 4 位元有意義，A 換成 B 解碼後可能是同一串位元組
    const wrong = right.slice(0, 10) + (right[10] === "A" ? "B" : "A") + right.slice(11);
    const bad = await h.send(body, { sig: wrong, ts });
    expect([bad.status, await bad.json()]).toEqual([401, { code: "badSignature" }]);

    const unknown = await h.send(body, { keyId: "c-404-k1" });
    expect([unknown.status, await unknown.json()]).toEqual([401, { code: "unknownKey" }]);

    const tampered = await h.send(body.replace('"count":3', '"count":4'), { sig: right, ts });
    expect([tampered.status, await tampered.json()]).toEqual([401, { code: "badSignature" }]);

    expect(await incidents()).toEqual([]);
    expect(await rows(`SELECT last_snapshot_hash, last_push_utc FROM instance`)).toEqual([{ last_snapshot_hash: null, last_push_utc: null }]);
  });

  it("KEY_SEALING_KEY 沒設或不對時一律 unknownKey（fail closed）", async () => {
    const h = pushHarness({ env: { KEY_SEALING_KEY: undefined } });
    const r = await h.push(snapshot(T0, [item()]));
    expect([r.status, await r.json()]).toEqual([401, { code: "unknownKey" }]);
    const h2 = pushHarness({ env: { KEY_SEALING_KEY: base64url(new Uint8Array(32).fill(9)) } });
    expect(await (await h2.push(snapshot(T0, [item()]))).json()).toEqual({ code: "unknownKey" });
    expect(await incidents()).toEqual([]);
  });

  it("格式不合回 400 invalidPayload 帶第一個不合格的欄位；多一個欄位（正規化訊息）也拒收", async () => {
    const h = pushHarness();
    const s = snapshot(T0, [item()]) as unknown as Record<string, unknown>;
    (s.open as Record<string, unknown>[])[0]!.normalizedMessage = "客戶 王小明 無法出貨";
    const r = await h.send(JSON.stringify(s));
    expect([r.status, await r.json()]).toEqual([400, { code: "invalidPayload", path: "/open/0/normalizedMessage" }]);
    // 審查 S7：open[] 指紋重複也是 400（不讓它撞主鍵變成每輪 503）
    const dup = await h.push(snapshot(T0, [item({ fingerprint: "00000000000000d1" }), item(), item({ fingerprint: "00000000000000d1", count: 9 })]));
    expect([dup.status, await dup.json()]).toEqual([400, { code: "invalidPayload", path: "/open/2/fingerprint" }]);
    const notJson = await h.send("{");
    expect(await notJson.json()).toEqual({ code: "invalidPayload", path: "" });
    expect(await incidents()).toEqual([]);
  });

  it("body 超過 64 KB 回 413 tooLarge；非 POST 回 405", async () => {
    const h = pushHarness();
    const r = await h.send("x".repeat(64 * 1024 + 1));
    expect([r.status, await r.json()]).toEqual([413, { code: "tooLarge" }]);
    const get = await handleIngest(new Request("https://fw-ops-ingest.example.workers.dev/v1/push"), h.env, { rt: h.rt, db: db(), anon: anonDb() });
    expect(get.status).toBe(405);
  });

  it("審查 M1：欄位填長、件數放到接近共用上限的整份快照照常收下；剛好等於上限也收，多 1 位元組才 413", async () => {
    expect(PUSH_MAX_BYTES).toBe(limits.pushMaxBytes);
    const h = pushHarness();
    const long = (n: number) => item({
      fingerprint: n.toString(16).padStart(16, "0"), code: "+".repeat(100), route: "/" + "r".repeat(199), moduleKey: "m".repeat(100),
      ruleKind: "k".repeat(20), ruleId: 9007199254740991, lastRequestId: "q".repeat(100), firstVersion: "1" + "9".repeat(49),
      lastVersion: "1" + "8".repeat(49), titleParams: { exceptionType: "<".repeat(200), route: "/" + "p".repeat(199), recordId: 9007199254740991 },
    });
    // 和產品同一個做法：一件一件加，整份（含 1 KB 餘裕）不超過上限為止
    const open = [];
    for (let n = 1; JSON.stringify(snapshot(T0, [...open, long(n)])).length <= PUSH_MAX_BYTES - 1024; n++) open.push(long(n));
    const s = snapshot(T0, open, { openTruncated: 200 - open.length });
    const body = JSON.stringify(s);
    expect(open.length).toBeGreaterThan(30);
    const padded = body + " ".repeat(PUSH_MAX_BYTES - new TextEncoder().encode(body).length); // JSON 尾端空白合法：剛好等於上限
    const r = await h.send(padded);
    expect([r.status, await r.json()]).toEqual([200, { code: "accepted", transitions: open.length }]);
    expect(await incidents()).toHaveLength(open.length);

    h.clock.advance(MINUTE);
    const over = await h.send(JSON.stringify({ ...s, generatedUtc: iso(T0 + MINUTE) }) + " ".repeat(PUSH_MAX_BYTES));
    expect([over.status, await over.json()]).toEqual([413, { code: "tooLarge" }]);
  });
});

describe("O3-AC12 時鐘差", () => {
  it("時間戳比維運中心早 301 秒回 401 clockSkew 與 X-FW-Server-Time", async () => {
    const h = pushHarness();
    const r = await h.push(snapshot(T0, [item()]), { ts: Math.floor(T0 / 1000) - 301 });
    expect(r.status).toBe(401);
    expect(await r.json()).toEqual({ code: "clockSkew" });
    expect(r.headers.get("x-fw-server-time")).toBe(String(Math.floor(T0 / 1000)));
  });

  it("審查 S6：標頭時間戳正常、但 generatedUtc 比維運中心快 301 秒也回 401 clockSkew，不寫入、不擋之後的正常快照；快 300 秒照收", async () => {
    const h = pushHarness();
    const future = await h.push(snapshot(T0 + 301_000, [item()]));
    expect([future.status, await future.json()]).toEqual([401, { code: "clockSkew" }]);
    expect(future.headers.get("x-fw-server-time")).toBe(String(Math.floor(T0 / 1000)));
    expect(await rows(`SELECT last_generated_utc FROM instance`)).toEqual([{ last_generated_utc: null }]);
    expect((await h.push(snapshot(T0, [item()]))).status).toBe(200);
    h.clock.advance(MINUTE);
    expect((await h.push(snapshot(h.clock.t + 300_000, [item({ count: 4 })]))).status).toBe(200);
  });
});

describe("O3-AC13 舊快照重放", () => {
  it("先送 B（X 已結案）再重送更早的 A（X 未結）：A 回 409 staleSnapshot，X 維持結案、沒有推播", async () => {
    const h = pushHarness();
    const x = item({ severity: "critical" });
    const a = snapshot(T0, [x]);
    expect((await h.push(a)).status).toBe(200);
    h.clock.advance(MINUTE);
    const b = snapshot(T0 + MINUTE, [], { resolved: [{ fingerprint: x.fingerprint, resolvedUtc: iso(T0 + 30_000), reason: "manual" }] });
    expect((await h.push(b)).status).toBe(200);
    const before = (await outbox()).length;
    h.clock.advance(MINUTE);
    const replay = await h.push(a);
    expect([replay.status, await replay.json()]).toEqual([409, { code: "staleSnapshot" }]);
    expect((await incidents())[0]).toMatchObject({ status: "resolved", resolved_reason: "manual" });
    expect((await outbox()).length).toBe(before);
  });
});

describe("O3-AC14 金鑰輪替與撤銷", () => {
  it("輪替期間兩把都收；撤銷後舊金鑰 401 keyRevoked；過了保留期也 keyRevoked；D1 只有密文", async () => {
    const h = pushHarness();
    const sealedNew = await addKey(db(), "c-001-k2", "c-001", PUSH_KEY_2);
    await db().run(`UPDATE push_key SET state = 'retiring', retire_after_utc = ? WHERE key_id = 'c-001-k1'`, iso(T0 + 7 * DAY));
    expect((await h.push(snapshot(T0, [item()]))).status).toBe(200);
    h.clock.advance(MINUTE);
    expect((await h.push(snapshot(T0 + MINUTE, [item({ count: 4 })]), { keyId: "c-001-k2", key: PUSH_KEY_2 })).status).toBe(200);

    await db().run(`UPDATE push_key SET state = 'revoked', revoked_utc = ? WHERE key_id = 'c-001-k1'`, iso(h.clock.t));
    h.clock.advance(MINUTE);
    const revoked = await h.push(snapshot(T0 + 2 * MINUTE, [item({ count: 5 })]));
    expect([revoked.status, await revoked.json()]).toEqual([401, { code: "keyRevoked" }]);

    // 保留期到了（不必等每日 cron 改狀態）也拒收
    await db().run(`UPDATE push_key SET state = 'retiring', revoked_utc = NULL, retire_after_utc = ? WHERE key_id = 'c-001-k1'`, iso(h.clock.t - 1));
    expect(await (await h.push(snapshot(T0 + 3 * MINUTE, [item({ count: 6 })]))).json()).toEqual({ code: "keyRevoked" });

    // D1 匯出不含原金鑰：兩列都是密文，看不到 base64／base64url 的原值
    const all = JSON.stringify(await rows(`SELECT * FROM push_key`));
    for (const raw of [PUSH_KEY, PUSH_KEY_2]) {
      expect(all).not.toContain(base64url(raw));
      expect(all).not.toContain(btoa(String.fromCharCode(...raw)).replace(/=+$/, ""));
    }
    expect(all).toContain(sealedNew);
  });
});

describe("O3-AC16 快照沒變只寫心跳", () => {
  it("同一份快照每分鐘送一次共 20 次：第一次寫事件，之後 incident 0 寫入，instance 心跳只在第 10、20 分鐘各寫一次", async () => {
    const h = pushHarness();
    const s = snapshot(T0, [item()]);
    const instanceWrites: number[] = [];
    for (let n = 0; n <= 20; n++) {
      const before = h.log.length;
      const res = await h.push({ ...s, generatedUtc: iso(h.clock.t) });
      expect(res.status).toBe(200);
      expect(((await res.json()) as { code: string }).code).toBe(n === 0 ? "accepted" : "unchanged");
      const added = h.log.slice(before).filter((l) => !l.startsWith("0 ")); // 只看真的改到資料的陳述式
      if (n > 0) expect(added.filter((l) => /incident/.test(l))).toEqual([]);
      if (added.some((l) => l.includes("UPDATE instance"))) instanceWrites.push(n);
      h.clock.advance(MINUTE);
    }
    expect(instanceWrites).toEqual([0, 10, 20]);
    expect(await historyRows()).toEqual([{ fingerprint: "1a2b3c4d5e6f7a8b", transition: "opened", severity: "warning", detail: null }]);
  });
});

describe("比對與推播（§5.4、§6.5）", () => {
  it("新開：產品缺陷警告只推 Telegram、不寄信；歷程 opened；推播只有代碼、次數、版本與控制台連結", async () => {
    const h = pushHarness();
    expect((await h.push(snapshot(T0, [item()]))).status).toBe(200);
    const tg = h.net.telegram();
    expect(tg).toHaveLength(1);
    const text = (tg[0]!.body as { text: string }).text;
    expect(text).toContain("🟠 [客戶甲雲端] 產品缺陷（新）");
    expect(text).toContain("伺服器錯誤：InvalidOperationException（api/v3/dynamic/modules/{key}/records）");
    expect(text).toContain("次數 3　版本 1.2.0");
    expect(text).toContain(`${CHANNEL_ENV.CONSOLE_URL}/incidents/c-001/1a2b3c4d5e6f7a8b`);
    expect(h.net.emails()).toHaveLength(0);
    expect(await historyRows()).toEqual([{ fingerprint: "1a2b3c4d5e6f7a8b", transition: "opened", severity: "warning", detail: null }]);
  });

  it("嚴重的產品缺陷同時寄信；客戶設定類不推；安全類資訊也推；靜音的實例不推", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [
      item({ fingerprint: "00000000000000a1", severity: "critical" }),
      item({ fingerprint: "00000000000000a2", category: "config", source: "config", severity: "critical" }),
      item({ fingerprint: "00000000000000a3", category: "security", source: "security", severity: "info", titleKey: "ops.title.adminChanged", titleParams: { change: "granted" } }),
      item({ fingerprint: "00000000000000a4", category: "defect", severity: "info" }),
    ]));
    const keys = (await outbox()).map((o) => `${o.channel}:${o.dedupe_key}`).sort();
    expect(keys).toEqual([
      "email:inc:c-001:00000000000000a1:opened:0", "email:inc:c-001:00000000000000a3:opened:0",
      "telegram:inc:c-001:00000000000000a1:opened:0", "telegram:inc:c-001:00000000000000a3:opened:0",
    ]);
    await addInstance(db(), "c-002", "靜音的", { muted: true });
    await addKey(db(), "c-002-k1", "c-002", PUSH_KEY_2);
    const before = (await outbox()).length;
    await h.push(snapshot(T0, [item({ severity: "critical" })]), { keyId: "c-002-k1", key: PUSH_KEY_2 });
    expect((await outbox()).length).toBe(before);
    expect((await incidents()).filter((i) => i.instance_id === "c-002")).toHaveLength(1);
  });

  it("次數與時間變了是 updated：寫入但不記歷程、不推播；嚴重度升高 escalated 推播、降低 deescalated 不推", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [item()]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + MINUTE, [item({ count: 9, lastSeenUtc: "2026-12-08T09:59:00.000Z" })]));
    expect((await incidents())[0]).toMatchObject({ count: 9, last_seen_utc: "2026-12-08T09:59:00.000Z" });
    expect((await historyRows()).map((r) => r.transition)).toEqual(["opened"]);
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + 2 * MINUTE, [item({ count: 9, severity: "critical" })]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + 3 * MINUTE, [item({ count: 9, severity: "warning" })]));
    expect((await historyRows()).map((r) => `${r.transition}:${r.severity}`)).toEqual(["opened:warning", "escalated:critical", "deescalated:warning"]);
    expect((await outbox()).filter((o) => o.channel === "telegram").map((o) => o.dedupe_key)).toEqual([
      "inc:c-001:1a2b3c4d5e6f7a8b:opened:0", "inc:c-001:1a2b3c4d5e6f7a8b:escalated:0:critical",
    ]);
  });

  it("審查 S9：只有分類、來源、標題代碼、模組、規則、指紋版本或首次版本變了也寫入（updated，不記歷程、不推播）", async () => {
    const h = pushHarness();
    const base = item({ severity: "info" });
    await h.push(snapshot(T0, [base]));
    const changes: Partial<OpenItem>[] = [
      { category: "infra" }, { source: "health" }, { titleKey: "ops.title.healthCheck" }, { moduleKey: "sample_items" },
      { ruleKind: "task" }, { ruleId: 42 }, { fingerprintVersion: 2 }, { firstVersion: "1.1.0" },
    ];
    let current = base;
    for (const change of changes) {
      h.clock.advance(MINUTE);
      current = { ...current, ...change };
      const r = await h.push(snapshot(h.clock.t, [current]));
      expect([Object.keys(change)[0], await r.json()]).toEqual([Object.keys(change)[0], { code: "accepted", transitions: 1 }]);
    }
    expect((await incidents())[0]).toMatchObject({
      category: "infra", source: "health", title_key: "ops.title.healthCheck", module_key: "sample_items", rule_kind: "task", rule_id: 42,
      fingerprint_version: 2, first_version: "1.1.0",
    });
    expect((await historyRows()).map((r) => r.transition)).toEqual(["opened"]);
  });

  it("結案：推過的事件推「已結案」並回覆原推播；消失（沒截斷）記 missingFromSnapshot 不推；有截斷時不判定消失", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [item({ fingerprint: "00000000000000b1" }), item({ fingerprint: "00000000000000b2" }), item({ fingerprint: "00000000000000b3" })]));
    h.clock.advance(MINUTE);
    // b3 不在快照裡，但有截斷：不判定消失
    await h.push(snapshot(T0 + MINUTE, [item({ fingerprint: "00000000000000b1" }), item({ fingerprint: "00000000000000b2" })], { openTruncated: 1 }));
    expect((await incidents()).every((i) => i.status === "open")).toBe(true);
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + 2 * MINUTE, [], { resolved: [{ fingerprint: "00000000000000b1", resolvedUtc: iso(T0 + 90_000), reason: "manual" }] }));
    const byFp = Object.fromEntries((await incidents()).map((i) => [i.fingerprint, i]));
    expect(byFp["00000000000000b1"]).toMatchObject({ status: "resolved", resolved_reason: "manual" });
    expect(byFp["00000000000000b2"]).toMatchObject({ status: "resolved", resolved_reason: "missingFromSnapshot" });
    const resolvedMsg = (await outbox()).find((o) => o.dedupe_key === "inc:c-001:00000000000000b1:resolved:0")!;
    expect(resolvedMsg).toMatchObject({ channel: "telegram", reply_to_key: "inc:c-001:00000000000000b1:opened:0", state: "sent" });
    expect((await outbox()).some((o) => o.dedupe_key.includes("00000000000000b2:resolved"))).toBe(false);
    const sentReply = h.net.telegram().at(-1)!.body as { reply_parameters?: { message_id: number }; text: string };
    expect(sentReply.text).toContain("已結案");
    expect(sentReply.reply_parameters?.message_id).toBeGreaterThan(0);
    expect((await historyRows()).filter((r) => r.transition === "vanished").map((r) => r.fingerprint)).toEqual(["00000000000000b2", "00000000000000b3"]);
  });

  it("審查 r2 M2：雜湊相同、只有結案清單不同（分頁送出）時照樣處理結案才回成功；重送同一頁不重複記歷程或推播", async () => {
    const h = pushHarness();
    const fps = ["00000000000000c1", "00000000000000c2", "00000000000000c3"];
    const x = item();
    await h.push(snapshot(T0, [x, ...fps.map((fingerprint) => item({ fingerprint }))]));
    const page = (n: number, fp: string) =>
      snapshot(T0 + n * MINUTE, [x], { openTruncated: 2, resolved: [{ fingerprint: fp, resolvedUtc: iso(T0 + 10_000 * n), reason: "manual" }] });
    const replies: unknown[] = [];
    for (const [n, fp] of fps.entries()) {
      h.clock.advance(MINUTE);
      const s = page(n + 1, fp);
      // 第 2、3 頁的雜湊和第 1 頁一樣（未結清單、健康、截斷數都沒變）
      if (n > 0) expect(s.snapshotHash).toBe(page(1, fps[0]!).snapshotHash);
      replies.push(await (await h.push(s)).json());
    }
    expect(replies).toEqual([1, 1, 1].map((transitions) => ({ code: "accepted", transitions })));
    expect((await incidents()).filter((i) => i.status === "resolved").map((i) => [i.fingerprint, i.resolved_reason]))
      .toEqual(fps.map((fp) => [fp, "manual"]));
    const before = { history: (await historyRows()).length, outbox: (await outbox()).length };
    expect((await outbox()).filter((o) => o.dedupe_key.endsWith(":resolved:0")).map((o) => o.dedupe_key))
      .toEqual(fps.map((fp) => `inc:c-001:${fp}:resolved:0`));
    // 產品沒收到回應、下一輪重送最後一頁（generatedUtc 較新）：冪等，不重複記
    h.clock.advance(MINUTE);
    const again = page(4, fps[2]!);
    expect(await (await h.push(again)).json()).toEqual({ code: "accepted", transitions: 0 });
    expect({ history: (await historyRows()).length, outbox: (await outbox()).length }).toEqual(before);
    // 沒有結案清單時才回到心跳捷徑
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshot(T0 + 5 * MINUTE, [x], { openTruncated: 2 }))).json()).toEqual({ code: "unchanged" });
  });

  it("複審 r2 M1：開啟 → 結案後 30 秒推送（還在緩衝、resolvedPending 1）不判消失 → 61 秒推送帶正式結案：原因 manual、只回覆一次", async () => {
    const h = pushHarness();
    const a = item();
    await h.push(snapshot(T0, [a]));
    const resolvedAt = T0 + MINUTE;
    h.clock.t = resolvedAt + 30_000;
    expect(await (await h.push(snapshot(h.clock.t, [], { resolvedPending: 1 }))).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await incidents())[0]).toMatchObject({ status: "open", resolved_reason: null });
    h.clock.t = resolvedAt + 61_000;
    const done = snapshot(h.clock.t, [], { resolved: [{ fingerprint: a.fingerprint, resolvedUtc: iso(resolvedAt), reason: "manual" }] });
    expect(await (await h.push(done)).json()).toEqual({ code: "accepted", transitions: 1 });
    // 產品沒收到回應、重送
    h.clock.advance(MINUTE);
    expect(await (await h.push({ ...done, generatedUtc: iso(h.clock.t) })).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await incidents())[0]).toMatchObject({ status: "resolved", resolved_reason: "manual", resolved_utc: iso(resolvedAt) });
    expect((await historyRows()).map((r) => r.transition)).toEqual(["opened", "resolved"]);
    expect((await outbox()).filter((o) => o.dedupe_key.includes(":resolved:")).map((o) => o.dedupe_key)).toEqual([`inc:c-001:${a.fingerprint}:resolved:0`]);
  });

  it("複審 r2 M1：已判成消失（missingFromSnapshot）的事件，後到的正式結案校正結案時間與原因並補一則「已結案」；重送不重複", async () => {
    const h = pushHarness();
    const a = item();
    await h.push(snapshot(T0, [a]));
    const resolvedAt = T0 + MINUTE;
    h.clock.t = resolvedAt + 30_000;
    await h.push(snapshot(h.clock.t, []));
    expect((await incidents())[0]).toMatchObject({ status: "resolved", resolved_reason: "missingFromSnapshot" });
    expect((await outbox()).some((o) => o.dedupe_key.includes(":resolved:"))).toBe(false);
    h.clock.t = resolvedAt + 61_000;
    const done = snapshot(h.clock.t, [], { resolved: [{ fingerprint: a.fingerprint, resolvedUtc: iso(resolvedAt), reason: "manual" }] });
    expect(await (await h.push(done)).json()).toEqual({ code: "accepted", transitions: 1 });
    h.clock.advance(MINUTE);
    expect(await (await h.push({ ...done, generatedUtc: iso(h.clock.t) })).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await incidents())[0]).toMatchObject({ status: "resolved", resolved_reason: "manual", resolved_utc: iso(resolvedAt) });
    expect((await historyRows()).map((r) => [r.transition, r.detail])).toEqual([["opened", null], ["vanished", "missingFromSnapshot"], ["resolved", "manual"]]);
    const replies = (await outbox()).filter((o) => o.dedupe_key.includes(":resolved:"));
    expect(replies.map((o) => [o.channel, o.reply_to_key])).toEqual([["telegram", `inc:c-001:${a.fingerprint}:opened:0`]]);
    // 回歸過的（重開後又結案）不受影響：正常的已結案不會被另一份結案清單改寫
    h.clock.advance(MINUTE);
    const other = snapshot(h.clock.t, [], { resolved: [{ fingerprint: a.fingerprint, resolvedUtc: iso(h.clock.t - 90_000), reason: "expired" }] });
    expect(await (await h.push(other)).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await incidents())[0]).toMatchObject({ resolved_reason: "manual", resolved_utc: iso(resolvedAt) });
  });

  it("複審 r4 M2：待送由有轉無（結案清單空、其餘沒變）時雜湊會變，延後的消失判定補做一次；之後同一份快照走心跳捷徑、不再重記", async () => {
    const h = pushHarness();
    const x = item();
    const d = item({ fingerprint: "00000000000000d1" });
    await h.push(snapshot(T0, [x, d]));
    // 產品端 D 被清掉；還有結案沒送完（待送 2 → 1），延後判定，兩輪雜湊相同走心跳捷徑
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshot(h.clock.t, [x], { resolvedPending: 2 }))).json()).toEqual({ code: "accepted", transitions: 0 });
    h.clock.advance(MINUTE);
    const stillPending = snapshot(h.clock.t, [x], { resolvedPending: 1 });
    expect(stillPending.snapshotHash).toBe(snapshot(0, [x], { resolvedPending: 2 }).snapshotHash);
    expect(await (await h.push(stillPending)).json()).toEqual({ code: "unchanged" });
    // 剩下那件在送出前被保留清理刪掉：下一輪待送 0、結案清單空
    h.clock.advance(MINUTE);
    const cleared = snapshot(h.clock.t, [x]);
    expect(cleared.snapshotHash).not.toBe(stillPending.snapshotHash);
    expect(await (await h.push(cleared)).json()).toEqual({ code: "accepted", transitions: 1 });
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshot(h.clock.t, [x]))).json()).toEqual({ code: "unchanged" });
    expect((await incidents()).find((i) => i.fingerprint === d.fingerprint)).toMatchObject({ status: "resolved", resolved_reason: "missingFromSnapshot" });
    expect((await historyRows()).filter((r) => r.transition === "vanished").map((r) => r.fingerprint)).toEqual([d.fingerprint]);
  });

  it.each([
    ["同原因", "manual"],
    ["不同原因", "expired"],
  ])("複審 r5 M2：resolved[] 同一指紋出現兩次（%s）回 400 /resolved/1/fingerprint，什麼都不寫", async (_name, second) => {
    const h = pushHarness();
    const a = item();
    await h.push(snapshot(T0, [a]));
    const state = async () => ({
      incidents: await incidents(),
      history: await historyRows(),
      outbox: await outbox(),
      instance: await rows(`SELECT last_snapshot_hash, last_generated_utc, last_batch, last_push_utc FROM instance`),
    });
    const before = await state();
    h.clock.advance(MINUTE);
    const entry = { fingerprint: a.fingerprint, resolvedUtc: iso(T0 + 30_000), reason: "manual" };
    const r = await h.push(snapshot(h.clock.t, [], { resolved: [entry, { ...entry, reason: second }] }));
    expect([r.status, await r.json()]).toEqual([400, { code: "invalidPayload", path: "/resolved/1/fingerprint" }]);
    expect(await state()).toEqual(before);
  });

  it("沒推過的事件結案不推（客戶設定類）", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [item({ category: "config", source: "config" })]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + MINUTE, [], { resolved: [{ fingerprint: "1a2b3c4d5e6f7a8b", resolvedUtc: iso(T0), reason: "recovered" }] }));
    expect(await outbox()).toEqual([]);
  });

  it("並行：另一份快照先改了實例的批次識別時，這一批整個不成立並回 503 conflict（產品下一輪重送；不和舊快照共用 409，審查 S3）", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [item()]));
    // 模擬讀完實例後、寫入批次之前，另一個請求先套用完成（改掉了 last_batch）
    const original = h.db.batch.bind(h.db);
    h.db.batch = async (stmts) => {
      await db().run(`UPDATE instance SET last_batch = 'other' WHERE id = 'c-001'`);
      h.db.batch = original;
      return original(stmts);
    };
    h.clock.advance(MINUTE);
    const r = await h.push(snapshot(T0 + MINUTE, [item({ fingerprint: "00000000000000c1", severity: "critical" })]));
    expect([r.status, await r.json()]).toEqual([503, { code: "conflict" }]);
    expect((await incidents()).map((i) => i.fingerprint)).toEqual(["1a2b3c4d5e6f7a8b"]);
    expect((await outbox()).some((o) => o.dedupe_key.includes("00000000000000c1"))).toBe(false);
    // 重送同一份就收下（被擠掉的快照不會因為當成功而漏掉結案）
    const again = await h.push(snapshot(T0 + MINUTE, [item({ fingerprint: "00000000000000c1", severity: "critical" })]));
    expect(again.status).toBe(200);
  });
});

describe("O3-AC18 回歸提高一級", () => {
  async function regress(raiseOn: boolean) {
    if (!raiseOn) await db().run(`INSERT INTO setting (key, value, updated_utc) VALUES ('notify.regressionRaise', 'false', 'x')`);
    const h = pushHarness();
    await h.push(snapshot(T0, [item()]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + MINUTE, [], { resolved: [{ fingerprint: "1a2b3c4d5e6f7a8b", resolvedUtc: iso(T0 + 30_000), reason: "manual" }] }));
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + 2 * MINUTE, [item({ regression: true, reopenCount: 1, count: 4 })]));
    return h;
  }

  it("開著：維運中心的事件嚴重度為嚴重、推播標「回歸」（並寄信）", async () => {
    const h = await regress(true);
    expect((await incidents())[0]).toMatchObject({ status: "open", severity: "critical", reported_severity: "warning", raised: 1, resolved_utc: null });
    expect((await historyRows()).at(-1)).toEqual({ fingerprint: "1a2b3c4d5e6f7a8b", transition: "regressed", severity: "critical", detail: "raised" });
    const text = (h.net.telegram().at(-1)!.body as { text: string }).text;
    expect(text).toContain("🔴 [客戶甲雲端] 產品缺陷（回歸）");
    expect(h.net.emails()).toHaveLength(1);
  });

  it("關掉：維持警告", async () => {
    await regress(false);
    expect((await incidents())[0]).toMatchObject({ severity: "warning", raised: 0 });
    expect((await historyRows()).at(-1)).toMatchObject({ transition: "regressed", severity: "warning", detail: null });
  });
});

describe("O3-AC17 推送中斷與探測掛掉的抑制", () => {
  it("A 停 21 分鐘、探測正常 → 推「推送中斷」；B 停 21 分鐘、關聯探測掛掉 → 不推；恢復時各推一次", async () => {
    await addInstance(db(), "c-002", "客戶乙雲端");
    await addKey(db(), "c-002-k1", "c-002", PUSH_KEY_2);
    await addTarget(db(), { id: "probe-a", state: "up" });
    await addTarget(db(), { id: "probe-b", state: "up" });
    await db().run(`UPDATE probe_target SET instance_id = 'c-001' WHERE id = 'probe-a'`);
    await db().run(`UPDATE probe_target SET instance_id = 'c-002' WHERE id = 'probe-b'`);
    const h = pushHarness();
    await h.push(snapshot(T0, [item()]));
    await h.push(snapshot(T0, [item()]), { keyId: "c-002-k1", key: PUSH_KEY_2 });
    await db().run(`UPDATE probe_target SET state = 'down', state_since_utc = ? WHERE id = 'probe-b'`, iso(T0 + 2 * MINUTE));
    const c = { db: db(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) };

    h.clock.advance(20 * MINUTE); // 門檻＝中斷 10＋心跳合併 10＝20 分鐘（審查 S1），剛好 20 分鐘不算
    expect(await runPushStale(c)).toBe(0);
    h.clock.advance(MINUTE);
    expect(await runPushStale(c)).toBe(2);
    expect(await rows(`SELECT id, push_state, stale_notified FROM instance ORDER BY id`)).toEqual([
      { id: "c-001", push_state: "stale", stale_notified: 1 }, { id: "c-002", push_state: "stale", stale_notified: 0 },
    ]);
    expect((await outbox()).filter((o) => o.kind === "push").map((o) => `${o.channel}:${o.dedupe_key}`)).toEqual([
      `telegram:push:c-001:stale:${iso(h.clock.t)}`,
    ]);
    // 下一輪不重複寫、不重複推
    const writes = h.writes();
    expect(await runPushStale({ ...c, db: h.db })).toBe(0);
    expect(h.writes()).toBe(writes);

    // 恢復：A 推「推送恢復」並回覆原推播；B 沒推過中斷，只恢復狀態
    h.clock.advance(MINUTE);
    await h.push(snapshot(h.clock.t, [item()]));
    await h.push(snapshot(h.clock.t, [item()]), { keyId: "c-002-k1", key: PUSH_KEY_2 });
    const pushMsgs = (await outbox()).filter((o) => o.kind === "push");
    expect(pushMsgs.map((o) => o.dedupe_key)).toEqual([`push:c-001:stale:${iso(T0 + 21 * MINUTE)}`, `push:c-001:ok:${iso(h.clock.t)}`]);
    expect(pushMsgs[1]!.reply_to_key).toBe(pushMsgs[0]!.dedupe_key);
    expect(await rows(`SELECT push_state FROM instance ORDER BY id`)).toEqual([{ push_state: "ok" }, { push_state: "ok" }]);
  });

  it("探測先恢復、推送仍中斷時補推「推送中斷」", async () => {
    await addTarget(db(), { id: "probe-a", state: "down" });
    await db().run(`UPDATE probe_target SET instance_id = 'c-001'`);
    const h = pushHarness();
    await h.push(snapshot(T0, [item()]));
    const c = { db: db(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) };
    h.clock.advance(25 * MINUTE);
    await runPushStale(c);
    expect((await outbox()).filter((o) => o.kind === "push")).toEqual([]);
    await db().run(`UPDATE probe_target SET state = 'up'`);
    h.clock.advance(MINUTE);
    await runPushStale(c);
    expect((await outbox()).filter((o) => o.kind === "push").map((o) => o.dedupe_key)).toEqual([`push:c-001:stale:${iso(T0 + 25 * MINUTE)}`]);
  });

  it("審查 S2：產品推送間隔調成 15 分鐘（快照沒變也記下）→ 門檻 max(10, 15×2)＋10＝40 分鐘；照間隔推送不會交替推「中斷／恢復」", async () => {
    const h = pushHarness();
    const s = snapshot(T0, [item()]);
    await h.push(s);
    h.clock.advance(MINUTE);
    const slow = { ...s, generatedUtc: iso(h.clock.t), instance: { ...s.instance, pushIntervalMinutes: 15 } };
    expect(await (await h.push(slow)).json()).toEqual({ code: "unchanged" });
    expect(await rows(`SELECT push_interval_minutes, last_push_utc FROM instance`)).toEqual([
      { push_interval_minutes: 15, last_push_utc: iso(h.clock.t) },
    ]);
    const c = { db: db(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) };
    // 每 15 分鐘推一次、連續 4 輪：每次檢查都不算中斷
    for (let n = 0; n < 4; n++) {
      h.clock.advance(15 * MINUTE);
      expect(await runPushStale(c)).toBe(0);
      await h.push({ ...slow, generatedUtc: iso(h.clock.t) });
    }
    const last = h.clock.t;
    h.clock.advance(40 * MINUTE);
    expect(await runPushStale(c)).toBe(0);
    h.clock.advance(MINUTE);
    expect(await runPushStale(c)).toBe(1);
    expect((await outbox()).filter((o) => o.kind === "push").map((o) => o.dedupe_key)).toEqual([`push:c-001:stale:${iso(last + 41 * MINUTE)}`]);
  });

  it("從沒推過的實例不算中斷", async () => {
    const h = pushHarness();
    h.clock.advance(DAY);
    expect(await runPushStale({ db: db(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) })).toBe(0);
  });
});

describe("重複提醒（§6.5 notify.renotifyHours）與每分鐘 cron", () => {
  it("嚴重事件沒確認時每 24 小時重推一次並回覆原推播；廠商確認後不再推", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [item({ severity: "critical" })]));
    const c = { db: db(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) };
    h.clock.advance(23 * HOUR);
    expect(await runRenotify(c)).toBe(0);
    h.clock.advance(HOUR);
    expect(await runRenotify(c)).toBe(1);
    const re = (await outbox()).filter((o) => o.dedupe_key.includes(":renotify:"));
    expect(re.map((o) => o.channel).sort()).toEqual(["email", "telegram"]);
    expect(re[0]!.reply_to_key).toBe("inc:c-001:1a2b3c4d5e6f7a8b:opened:0");
    expect(re[0]!.body).toContain("（仍未處理）");
    await db().run(`UPDATE incident SET vendor_ack_utc = ?`, iso(h.clock.t));
    h.clock.advance(25 * HOUR);
    expect(await runRenotify(c)).toBe(0);
  });

  it("runMinute 會跑推送中斷偵測並送出推播", async () => {
    const net = resendOk(telegramOk(new FakeNet()));
    const h = pushHarness({ net });
    await h.push(snapshot(T0, [item({ category: "config", source: "config" })]));
    h.clock.advance(25 * MINUTE);
    await runMinute(h.env, { rt: h.rt, db: db(), anon: anonDb() });
    expect(net.telegram().some((c) => (c.body as { text: string }).text.includes("推送中斷"))).toBe(true);
  });

  it("Telegram 掛掉時推播照佇列重試，不影響收件回應", async () => {
    const h = pushHarness({ net: resendOk(telegramFail(new FakeNet())) });
    const r = await h.push(snapshot(T0, [item({ severity: "critical" })]));
    expect(r.status).toBe(200);
    expect((await outbox()).find((o) => o.channel === "telegram")!.state).toBe("pending");
  });
});

describe("每日 cron（§6.6、§9.4）", () => {
  it("心跳帶雲端實例數與昨天的新事件數；過期的已結案事件與歷程分批清掉；到期的輪替金鑰轉撤銷", async () => {
    const h = pushHarness();
    await h.push(snapshot(T0, [item({ category: "config", source: "config" })]));
    h.clock.advance(MINUTE);
    await h.push(snapshot(T0 + MINUTE, [], { resolved: [{ fingerprint: "1a2b3c4d5e6f7a8b", resolvedUtc: iso(T0), reason: "recovered" }] }));
    await db().run(`UPDATE push_key SET state = 'retiring', retire_after_utc = ?`, iso(T0 + HOUR));
    h.clock.t = Date.UTC(2026, 11, 9, 0, 5, 0);
    await runDaily({ db: db(), anon: anonDb(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) });
    const hb = (await outbox()).find((o) => o.kind === "heartbeat")!;
    expect(hb.body).toContain("1 個雲端實例");
    expect(hb.body).toContain("新事件 1 件");
    expect(await rows(`SELECT state FROM push_key`)).toEqual([{ state: "revoked" }]);

    // 90 天後：歷程先清，事件等歷程清完（同一輪輪流各取一批）才刪
    h.clock.t = T0 + 91 * DAY;
    await runDaily({ db: db(), anon: anonDb(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) });
    expect(await historyRows()).toEqual([]);
    h.clock.advance(DAY);
    await runDaily({ db: db(), anon: anonDb(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) });
    expect(await incidents()).toEqual([]);
  });
});

describe("推播規則設定", () => {
  it("規則鍵關掉就不推；SEALING_KEY 只是測試值", async () => {
    expect(SEALING_KEY.length).toBeGreaterThan(40);
    await db().run(`INSERT INTO setting (key, value, updated_utc) VALUES ('notify.telegramRules', '{"cloudDefectWarning":false,"cloudDefectCritical":false}', 'x')`);
    const h = pushHarness();
    await h.push(snapshot(T0, [item({ severity: "critical" })]));
    expect((await outbox()).map((o) => o.channel)).toEqual(["email"]);
  });
});

describe("o3d 雲端事件消失逐件判定（v2 缺席證明，設計 2026-12-10 §4.3）", () => {
  const D = "00000000000000d1";
  const A = "00000000000000a1";
  const vanished = async () => (await historyRows()).filter((r) => r.transition === "vanished").map((r) => r.fingerprint);
  const byFp = async () => Object.fromEntries((await incidents()).map((i) => [i.fingerprint as string, i]));

  it("O3D-AC1 持續待送：每輪都有無關事件正式結案、另有緩衝內待送且不含 D → 第一輪可比對就結案 D；重送與不同快照都只有一列 vanished", async () => {
    const h = pushHarness();
    const x = item();
    const others = ["00000000000000e1", "00000000000000e2", "00000000000000e3"];
    const otherItems = others.map((fingerprint) => item({ fingerprint, severity: "critical" }));
    await h.push(snapshotV2(T0, [x, item({ fingerprint: D }), ...otherItems]));
    const replies: unknown[] = [];
    let last = snapshotV2(T0, []);
    for (const [n, fp] of others.entries()) {
      h.clock.advance(MINUTE);
      last = snapshotV2(h.clock.t, [x, ...otherItems.slice(n + 1)], {
        resolved: [{ fingerprint: fp, resolvedUtc: iso(h.clock.t - 90_000), reason: "manual" }],
        absenceProof: { pendingResolvedFingerprints: [`00000000000000f${n + 1}`] },
      });
      expect(last.resolvedPending).toBe(1);
      replies.push(await (await h.push(last)).json());
    }
    expect(replies).toEqual([{ code: "accepted", transitions: 2 }, { code: "accepted", transitions: 1 }, { code: "accepted", transitions: 1 }]);
    // 產品沒收到回應、重送最後一份（較新的 generatedUtc；帶正式結案所以完整比對，冪等）
    h.clock.advance(MINUTE);
    expect(await (await h.push({ ...last, generatedUtc: iso(h.clock.t) })).json()).toEqual({ code: "accepted", transitions: 0 });
    // 之後不同的快照（待送換人、沒有結案清單）也不再記 D
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshotV2(h.clock.t, [x], { absenceProof: { pendingResolvedFingerprints: ["00000000000000f9"] } }))).json())
      .toEqual({ code: "accepted", transitions: 0 });
    const rowsNow = await byFp();
    expect(rowsNow[D]).toMatchObject({ status: "resolved", resolved_reason: "missingFromSnapshot" });
    for (const fp of others) expect(rowsNow[fp]).toMatchObject({ status: "resolved", resolved_reason: "manual" });
    expect(rowsNow[x.fingerprint]).toMatchObject({ status: "open" });
    expect(await vanished()).toEqual([D]);
    expect((await outbox()).filter((o) => o.dedupe_key.includes(":resolved:")).map((o) => o.dedupe_key))
      .toEqual(others.map((fp) => `inc:c-001:${fp}:resolved:0`));
  });

  it("O3D-AC2 持續截斷：openTruncated 每輪大於 0，省略未結 A 一直在完整清單裡不結案；D 在所有集合缺席只結案一次（與持續待送同時成立也一樣）", async () => {
    const h = pushHarness();
    const x = item();
    await h.push(snapshotV2(T0, [x, item({ fingerprint: A }), item({ fingerprint: D })]));
    for (let n = 1; n <= 3; n++) {
      h.clock.advance(MINUTE);
      const s = snapshotV2(h.clock.t, [x], {
        absenceProof: { omittedOpenFingerprints: [A], pendingResolvedFingerprints: n === 3 ? ["00000000000000f1"] : [] },
      });
      expect(s.openTruncated).toBe(1);
      expect((await h.push(s)).status).toBe(200);
    }
    const rowsNow = await byFp();
    expect(rowsNow[A]).toMatchObject({ status: "open", resolved_reason: null });
    expect(rowsNow[D]).toMatchObject({ status: "resolved", resolved_reason: "missingFromSnapshot" });
    expect(await vanished()).toEqual([D]);
  });

  it("O3D-AC3 待送成員改變、件數不變、resolved[] 空：雜湊不同、完整比對結案 D；同成員重送走捷徑不多寫，成員改變才各寫一次 instance、push_key", async () => {
    const h = pushHarness();
    const x = item();
    const [B, C] = ["00000000000000b1", "00000000000000c1"];
    await h.push(snapshotV2(T0, [x, item({ fingerprint: D })]));
    h.clock.advance(MINUTE);
    const before = snapshotV2(h.clock.t, [x], { absenceProof: { pendingResolvedFingerprints: [B, D] } });
    expect(await (await h.push(before)).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await byFp())[D]).toMatchObject({ status: "open" });
    // 心跳還沒到期：同成員重送（來源順序不同也一樣）走捷徑、沒有任何寫入
    h.clock.advance(MINUTE);
    const same = snapshotV2(h.clock.t, [x], { absenceProof: { pendingResolvedFingerprints: [B, D] } });
    expect(same.snapshotHash).toBe(before.snapshotHash);
    let mark = h.log.length;
    expect(await (await h.push(same)).json()).toEqual({ code: "unchanged" });
    expect(h.log.slice(mark).filter((l) => !l.startsWith("0 ") && /^\d+ (UPDATE|INSERT)/.test(l))).toEqual([]);
    // 成員換成 [B, C]：件數、O、health、兩個全域數字都沒變，雜湊仍不同
    h.clock.advance(MINUTE);
    const after = snapshotV2(h.clock.t, [x], { absenceProof: { pendingResolvedFingerprints: [B, C] } });
    expect([after.resolvedPending, after.openTruncated, after.resolved]).toEqual([before.resolvedPending, before.openTruncated, []]);
    expect(after.snapshotHash).not.toBe(before.snapshotHash);
    mark = h.log.length;
    expect(await (await h.push(after)).json()).toEqual({ code: "accepted", transitions: 1 });
    const writes = h.log.slice(mark).filter((l) => !l.startsWith("0 "));
    expect(writes.filter((l) => l.includes("UPDATE instance"))).toHaveLength(1);
    expect(writes.filter((l) => l.includes("UPDATE push_key"))).toHaveLength(1);
    expect((await byFp())[D]).toMatchObject({ status: "resolved", resolved_reason: "missingFromSnapshot" });

    // 省略未結做同一個案例：[A, D2] → [A, E]
    const D2 = "00000000000000d2";
    const E = "00000000000000e9";
    h.clock.advance(MINUTE);
    await h.push(snapshotV2(h.clock.t, [x, item({ fingerprint: A }), item({ fingerprint: D2 })]));
    h.clock.advance(MINUTE);
    const o1 = snapshotV2(h.clock.t, [x], { absenceProof: { omittedOpenFingerprints: [A, D2] } });
    await h.push(o1);
    h.clock.advance(MINUTE);
    const o2 = snapshotV2(h.clock.t, [x], { absenceProof: { omittedOpenFingerprints: [A, E] } });
    expect(o2.snapshotHash).not.toBe(o1.snapshotHash);
    expect(await (await h.push(o2)).json()).toEqual({ code: "accepted", transitions: 1 });
    expect(await vanished()).toEqual([D, D2]);
  });

  it("O3D-AC4 v1 照舊走全域守衛；v2 缺證明或證明是 null 回 400、不當成 v1、什麼都不寫", async () => {
    const h = pushHarness();
    const x = item();
    await h.push(snapshot(T0, [x, item({ fingerprint: D })]));
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshot(h.clock.t, [x], { resolvedPending: 1 }))).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await byFp())[D]).toMatchObject({ status: "open" });
    const before = { incidents: await incidents(), history: await historyRows(), instance: await rows(`SELECT * FROM instance`) };
    h.clock.advance(MINUTE);
    const v2 = snapshotV2(h.clock.t, [x]) as unknown as Record<string, unknown>;
    for (const proof of [undefined, null]) {
      const body = { ...v2 };
      if (proof === undefined) delete body.absenceProof; else body.absenceProof = proof;
      const r = await h.send(JSON.stringify(body));
      expect([r.status, await r.json()]).toEqual([400, { code: "invalidPayload", path: "/absenceProof" }]);
    }
    expect({ incidents: await incidents(), history: await historyRows(), instance: await rows(`SELECT * FROM instance`) }).toEqual(before);
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshot(h.clock.t, [x]))).json()).toEqual({ code: "accepted", transitions: 1 });
    expect(await vanished()).toEqual([D]);
  });

  it("O3D-AC5 非完整證明（超過政策上限）退回全域守衛：D 不結案、正式結案照處理；恢復完整時雜湊改變並結案 D", async () => {
    const h = pushHarness();
    const x = item();
    const R = "00000000000000e1";
    await h.push(snapshotV2(T0, [x, item({ fingerprint: D }), item({ fingerprint: R })]));
    h.clock.advance(MINUTE);
    const over = snapshotV2(h.clock.t, [x], {
      openTruncated: 3, resolvedPending: 2, resolved: [{ fingerprint: R, resolvedUtc: iso(T0), reason: "recovered" }],
      absenceProof: { status: "fingerprintLimitExceeded" },
    });
    expect(await (await h.push(over)).json()).toEqual({ code: "accepted", transitions: 1 });
    expect((await byFp())[D]).toMatchObject({ status: "open" });
    expect((await byFp())[R]).toMatchObject({ status: "resolved", resolved_reason: "recovered" });
    h.clock.advance(MINUTE);
    const back = snapshotV2(h.clock.t, [x], { absenceProof: { omittedOpenFingerprints: ["0000000000000a01", "0000000000000a02", "0000000000000a03"], pendingResolvedFingerprints: ["0000000000000b01", "0000000000000b02"] } });
    expect([back.openTruncated, back.resolvedPending]).toEqual([3, 2]);
    expect(back.snapshotHash).not.toBe(snapshotV2(0, [x], { openTruncated: 3, resolvedPending: 2, absenceProof: { status: "fingerprintLimitExceeded" } }).snapshotHash);
    expect(await (await h.push(back)).json()).toEqual({ code: "accepted", transitions: 1 });
    expect(await vanished()).toEqual([D]);
  });

  it("O3D-AC8 重送與競爭：503 conflict 時 D 沒結案也沒歷程；重試勝出只記一列；之後重送不再記；正式結案後到只校正一次；真正重開可再結案一次", async () => {
    const h = pushHarness();
    const x = item();
    await h.push(snapshotV2(T0, [x, item({ fingerprint: D, severity: "critical" })]));
    const original = h.db.batch.bind(h.db);
    h.db.batch = async (stmts) => {
      await db().run(`UPDATE instance SET last_batch = 'other' WHERE id = 'c-001'`);
      h.db.batch = original;
      return original(stmts);
    };
    h.clock.advance(MINUTE);
    const s = snapshotV2(h.clock.t, [x], { absenceProof: { pendingResolvedFingerprints: ["00000000000000f1"] } });
    expect([(await h.push(s)).status]).toEqual([503]);
    expect((await byFp())[D]).toMatchObject({ status: "open" });
    expect(await vanished()).toEqual([]);
    expect(await (await h.push(s)).json()).toEqual({ code: "accepted", transitions: 1 });
    h.clock.advance(MINUTE);
    expect(await (await h.push({ ...s, generatedUtc: iso(h.clock.t) })).json()).toEqual({ code: "unchanged" });
    expect(await vanished()).toEqual([D]);
    // 正式結案後到：校正一次
    h.clock.advance(MINUTE);
    const formal = snapshotV2(h.clock.t, [x], { resolved: [{ fingerprint: D, resolvedUtc: iso(T0 + 30_000), reason: "manual" }] });
    expect(await (await h.push(formal)).json()).toEqual({ code: "accepted", transitions: 1 });
    h.clock.advance(MINUTE);
    expect(await (await h.push({ ...formal, generatedUtc: iso(h.clock.t) })).json()).toEqual({ code: "accepted", transitions: 0 });
    expect((await byFp())[D]).toMatchObject({ status: "resolved", resolved_reason: "manual" });
    // 真正重開（regressed）後再消失：新一次重開可再有一次結案
    h.clock.advance(MINUTE);
    await h.push(snapshotV2(h.clock.t, [x, item({ fingerprint: D, regression: true, reopenCount: 1 })]));
    h.clock.advance(MINUTE);
    await h.push(snapshotV2(h.clock.t, [x], { absenceProof: { omittedOpenFingerprints: [A] } }));
    expect((await historyRows()).filter((r) => r.fingerprint === D).map((r) => r.transition)).toEqual(["opened", "vanished", "resolved", "regressed", "vanished"]);
  });

  it("O3D-AC9 壞證明：共用案例逐一送出都回 400 與相同路徑；即使雜湊和上一輪相同，事件、歷程、實例心跳、金鑰與推播佇列都沒變", async () => {
    const h = pushHarness();
    const first = snapshotV2(T0, [item({ severity: "critical" })]);
    await h.push(first);
    const state = async () => ({
      incidents: await incidents(), history: await historyRows(), outbox: await outbox(),
      instance: await rows(`SELECT * FROM instance`), keys: await rows(`SELECT key_id, last_used_utc FROM push_key`),
    });
    const before = await state();
    h.clock.advance(11 * MINUTE); // 心跳已到期：合法的同雜湊快照會寫心跳，壞證明不能
    for (const c of pushV2Cases.invalid) {
      const body = { ...(c.body as Record<string, unknown>), snapshotHash: first.snapshotHash, generatedUtc: iso(h.clock.t) };
      const r = await h.send(JSON.stringify(body));
      expect([c.name, r.status, await r.json()]).toEqual([c.name, 400, { code: "invalidPayload", path: c.path }]);
    }
    expect(await state()).toEqual(before);
  });

  it("O3D-AC10 升級與混合實例：v1 卡住的 D 不清資料直接升 v2，首份完整證明就結案一次；同時仍接受另一實例的 v1，證明只影響自己的實例", async () => {
    await addInstance(db(), "c-002", "客戶乙雲端");
    await addKey(db(), "c-002-k1", "c-002", PUSH_KEY_2);
    const h = pushHarness();
    const x = item();
    const other = { keyId: "c-002-k1", key: PUSH_KEY_2 };
    await h.push(snapshot(T0, [x, item({ fingerprint: D })]));
    await h.push(snapshot(T0, [x, item({ fingerprint: D })]), other);
    for (let n = 1; n <= 2; n++) {
      h.clock.advance(MINUTE);
      await h.push(snapshot(h.clock.t, [x], { openTruncated: 1, resolvedPending: 1 }));
      await h.push(snapshot(h.clock.t, [x], { openTruncated: 1, resolvedPending: 1 }), other);
    }
    expect((await incidents()).filter((i) => i.fingerprint === D).map((i) => i.status)).toEqual(["open", "open"]);
    h.clock.advance(MINUTE);
    const v2 = snapshotV2(h.clock.t, [x], { absenceProof: { omittedOpenFingerprints: [A], pendingResolvedFingerprints: ["00000000000000f1"] } });
    expect(await (await h.push(v2)).json()).toEqual({ code: "accepted", transitions: 1 });
    expect(await (await h.push(snapshot(h.clock.t, [x], { openTruncated: 1, resolvedPending: 1 }), other)).json()).toEqual({ code: "unchanged" });
    expect((await incidents()).filter((i) => i.fingerprint === D).map((i) => [i.instance_id, i.status]))
      .toEqual([["c-001", "resolved"], ["c-002", "open"]]);
  });

  it("O3D-AC11 消失結案後超過重複提醒間隔，runRenotify 不再替 D 排提醒；消失本身不推播", async () => {
    const h = pushHarness();
    await h.push(snapshotV2(T0, [item(), item({ fingerprint: D, severity: "critical" })]));
    const before = (await outbox()).length;
    h.clock.advance(MINUTE);
    await h.push(snapshotV2(h.clock.t, [item()], { absenceProof: { pendingResolvedFingerprints: ["00000000000000f1"] } }));
    expect((await outbox()).length).toBe(before);
    expect((await historyRows()).find((r) => r.fingerprint === D && r.transition === "vanished")).toMatchObject({ detail: "missingFromSnapshot" });
    h.clock.advance(25 * HOUR);
    expect(await runRenotify({ db: db(), rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(db()) })).toBe(0);
    expect((await outbox()).some((o) => o.dedupe_key.includes(`${D}:renotify`))).toBe(false);
  });

  it("O3D-AC12 空系統：沒有事件的 v2 完整空證明照收", async () => {
    const h = pushHarness();
    expect(await (await h.push(snapshotV2(T0, []))).json()).toEqual({ code: "accepted", transitions: 0 });
    h.clock.advance(MINUTE);
    expect(await (await h.push(snapshotV2(h.clock.t, []))).json()).toEqual({ code: "unchanged" });
  });

  it("O3D-I14 原文數字：收件照原文判斷，1000000000.00000001 不捨入成整數、0.99999999999999999 不當成 1，回欄位路徑、什麼都不寫", async () => {
    const h = pushHarness();
    expect((await h.push(snapshotV2(T0, []))).status).toBe(200);
    const before = await incidents();
    h.clock.advance(MINUTE);
    const text = JSON.stringify(snapshotV2(h.clock.t, []));
    for (const [from, to, path] of [
      ['"openTruncated":0', '"openTruncated":1000000000.00000001', "/openTruncated"],
      ['"pushIntervalMinutes":1', '"pushIntervalMinutes":0.99999999999999999', "/instance/pushIntervalMinutes"],
    ] as const) {
      expect(text).toContain(from);
      const res = await h.send(text.replace(from, to));
      expect(res.status, to).toBe(400);
      expect(await res.json(), to).toEqual({ code: "invalidPayload", path });
    }
    expect(await incidents()).toEqual(before);
  });
});
