// 控制台的實例與事件分頁 API（設計 §5.3 金鑰輪替、§13.2 實例與事件分頁；O3-AC14 控制台端）。
import { env } from "cloudflare:workers";
import { beforeEach, describe, expect, it } from "vitest";
import { Db } from "../src/shared/db";
import { DAY, fromBase64url, iso, MINUTE } from "../src/shared/util";
import { consoleHarness } from "./console-helpers";
import { addTarget, rows } from "./helpers";
import { addInstance, addKey, item, PUSH_KEY, pushHarness, SEALING_KEY, snapshot } from "./push-helpers";

const db = () => new Db(env.DB);
const T0 = Date.UTC(2026, 11, 8, 9, 0, 0);

async function session() {
  const h = consoleHarness({ env: { KEY_SEALING_KEY: SEALING_KEY } });
  const cookie = await h.login();
  const call = (method: string, path: string, body?: unknown) => h.call(method, path, { cookie, body });
  return { h, call };
}

describe("實例", () => {
  it("新增、清單、改名、靜音；代碼格式不對、多餘欄位、重複都拒收；寫入記稽核", async () => {
    const { call } = await session();
    expect((await call("POST", "/api/instances", { id: "C-001", name: "x" })).status).toBe(400);
    expect((await call("POST", "/api/instances", { id: "c-001", name: "x", extra: 1 })).status).toBe(400);
    expect((await call("POST", "/api/instances", { id: "c-001", name: "客戶甲雲端" })).status).toBe(201);
    expect((await call("POST", "/api/instances", { id: "c-001", name: "重複" })).status).toBe(409);
    expect((await call("PATCH", "/api/instances/c-001", { muted: "yes" })).status).toBe(400);
    expect((await call("PATCH", "/api/instances/c-001", { name: "客戶甲", muted: true })).status).toBe(200);
    expect((await call("PATCH", "/api/instances/c-404", { muted: true })).status).toBe(404);
    const list = (await (await call("GET", "/api/instances")).json()) as Record<string, unknown>[];
    expect(list).toEqual([expect.objectContaining({ id: "c-001", name: "客戶甲", muted: true, pushState: "unknown", probeState: null, openIncidents: 0 })]);
    expect(await rows(`SELECT action, target FROM console_audit WHERE action LIKE 'instance.%' ORDER BY id`)).toEqual([
      { action: "instance.create", target: "c-001" }, { action: "instance.update", target: "c-001" },
    ]);
  });

  it("清單帶推送狀態、關聯探測狀態（有一個掛掉就算掛掉）與未結事件數", async () => {
    await addInstance(db());
    await addKey(db(), "c-001-k1", "c-001", PUSH_KEY);
    const p = pushHarness({ start: T0 });
    await p.push(snapshot(T0, [item(), item({ fingerprint: "00000000000000a1" })]));
    await addTarget(db(), { id: "probe-a", state: "up" });
    await addTarget(db(), { id: "probe-b", state: "down" });
    const { call } = await session();
    expect((await call("PATCH", "/api/probes/probe-a", { instanceId: "c-001" })).status).toBe(200);
    expect((await call("PATCH", "/api/probes/probe-b", { instanceId: "c-404" })).status).toBe(400);
    expect((await call("PATCH", "/api/probes/probe-b", { instanceId: "c-001" })).status).toBe(200);
    const [inst] = (await (await call("GET", "/api/instances")).json()) as Record<string, unknown>[];
    expect(inst).toMatchObject({ pushState: "ok", probeState: "down", openIncidents: 2, version: "1.2.0", database: "postgres" });
    expect((await call("POST", "/api/probes", { id: "probe-c", name: "c", url: "https://c.example.com/api/health/ready", instanceId: "c-001" })).status).toBe(201);
    expect(await rows(`SELECT id, instance_id FROM probe_target ORDER BY id`)).toEqual([
      { id: "probe-a", instance_id: "c-001" }, { id: "probe-b", instance_id: "c-001" }, { id: "probe-c", instance_id: "c-001" },
    ]);
    const overview = (await (await call("GET", "/api/overview")).json()) as Record<string, unknown>;
    expect(overview).toMatchObject({ instances: { total: 1, ok: 1, stale: 0, unknown: 0 }, openIncidents: { critical: 0, warning: 2, info: 0 } });
  });
});

describe("O3-AC14 金鑰（控制台端）", () => {
  it("新增金鑰只回一次原值、D1 只有密文；再新增時舊的轉 retiring（7 天後到期）；兩把都能推；撤銷立即生效", async () => {
    await addInstance(db());
    const { h, call } = await session();
    const first = (await (await call("POST", "/api/instances/c-001/keys")).json()) as { keyId: string; key: string };
    expect(first.keyId).toMatch(/^c-001-[0-9a-f]{8}$/);
    expect(fromBase64url(first.key)).toHaveLength(32);
    const detail = await (await call("GET", "/api/instances/c-001")).text();
    expect(detail).not.toContain(first.key);
    expect(JSON.stringify(await rows(`SELECT * FROM push_key`))).not.toContain(first.key);

    h.clock.advance(MINUTE);
    const second = (await (await call("POST", "/api/instances/c-001/keys")).json()) as { keyId: string; key: string };
    expect(await rows(`SELECT key_id, state, retire_after_utc FROM push_key ORDER BY created_utc`)).toEqual([
      { key_id: first.keyId, state: "retiring", retire_after_utc: iso(h.clock.t + 7 * DAY) },
      { key_id: second.keyId, state: "active", retire_after_utc: null },
    ]);

    const p = pushHarness({ start: h.clock.t });
    expect((await p.push(snapshot(h.clock.t, [item()]), { keyId: first.keyId, key: fromBase64url(first.key)! })).status).toBe(200);
    p.clock.advance(MINUTE);
    expect((await p.push(snapshot(p.clock.t, [item({ count: 4 })]), { keyId: second.keyId, key: fromBase64url(second.key)! })).status).toBe(200);

    expect((await call("POST", `/api/instances/c-001/keys/${first.keyId}/revoke`)).status).toBe(200);
    expect((await call("POST", `/api/instances/c-001/keys/${first.keyId}/revoke`)).status).toBe(404);
    p.clock.advance(MINUTE);
    const r = await p.push(snapshot(p.clock.t, [item({ count: 5 })]), { keyId: first.keyId, key: fromBase64url(first.key)! });
    expect([r.status, await r.json()]).toEqual([401, { code: "keyRevoked" }]);
    expect(await rows(`SELECT action FROM console_audit WHERE action LIKE 'pushKey.%' ORDER BY id`)).toEqual([
      { action: "pushKey.create" }, { action: "pushKey.create" }, { action: "pushKey.revoke" },
    ]);
  });

  it("密封金鑰沒設時不能新增（fail closed）；實例不存在 404；別的實例的金鑰不能從這裡撤銷", async () => {
    await addInstance(db());
    await addInstance(db(), "c-002", "乙");
    await addKey(db(), "c-002-k1", "c-002", PUSH_KEY);
    const h = consoleHarness();
    const cookie = await h.login();
    expect([(await h.call("POST", "/api/instances/c-001/keys", { cookie })).status]).toEqual([503]);
    h.setEnv({ KEY_SEALING_KEY: SEALING_KEY });
    expect((await h.call("POST", "/api/instances/c-404/keys", { cookie })).status).toBe(404);
    expect((await h.call("POST", "/api/instances/c-001/keys/c-002-k1/revoke", { cookie })).status).toBe(404);
    expect(await rows(`SELECT state FROM push_key`)).toEqual([{ state: "active" }]);
    expect(await rows(`SELECT * FROM console_audit WHERE action LIKE 'pushKey.%'`)).toEqual([]);
  });

  it("沒登入不能動金鑰與事件", async () => {
    const h = consoleHarness({ env: { KEY_SEALING_KEY: SEALING_KEY } });
    expect((await h.call("POST", "/api/instances/c-001/keys")).status).toBe(401);
    expect((await h.call("GET", "/api/incidents")).status).toBe(401);
    expect((await h.call("GET", "/api/instances")).status).toBe(401);
  });
});

describe("事件", () => {
  beforeEach(async () => {
    await addInstance(db());
    await addKey(db(), "c-001-k1", "c-001", PUSH_KEY);
    const p = pushHarness({ start: T0 });
    await p.push(snapshot(T0, [
      item({ severity: "critical" }),
      item({ fingerprint: "00000000000000a2", category: "config", source: "config", titleKey: "ops.title.rulePaused", titleParams: { ruleKey: "orders.notify", failures: 3 } }),
    ]));
    p.clock.advance(MINUTE);
    await p.push(snapshot(T0 + MINUTE, [item({ severity: "critical" })], {
      resolved: [{ fingerprint: "00000000000000a2", resolvedUtc: iso(T0), reason: "recovered" }],
    }));
  });

  it("清單出廠只看未結；可篩實例、類別、嚴重度、狀態；不認得的篩選值拒收；標題是繁中文字", async () => {
    const { call } = await session();
    const get = async (q: string) => (await (await call("GET", `/api/incidents${q}`)).json()) as { items: Record<string, unknown>[]; truncated: boolean };
    const open = await get("");
    expect(open.items.map((i) => i.fingerprint)).toEqual(["1a2b3c4d5e6f7a8b"]);
    expect(open.items[0]).toMatchObject({
      instanceName: "客戶甲雲端", categoryText: "產品缺陷", severityText: "嚴重",
      title: "伺服器錯誤：InvalidOperationException（api/v3/dynamic/modules/{key}/records）",
    });
    expect((await get("?status=all")).items).toHaveLength(2);
    expect((await get("?status=resolved&category=config")).items.map((i) => i.fingerprint)).toEqual(["00000000000000a2"]);
    expect((await get("?severity=info")).items).toEqual([]);
    expect((await get("?instance=c-002")).items).toEqual([]);
    for (const q of ["?status=closed", "?severity=fatal", "?category=x", "?instance=C!", "?sort=x"]) {
      expect((await call("GET", `/api/incidents${q}`)).status).toBe(400);
    }
  });

  it("詳細看歷程；確認後記歷程與稽核、停止重複提醒；已確認或已結案再確認回 409", async () => {
    const { call } = await session();
    const d = (await (await call("GET", "/api/incidents/c-001/00000000000000a2")).json()) as { history: { transition: string }[] };
    expect(d.history.map((h) => h.transition)).toEqual(["resolved", "opened"]);
    expect((await call("GET", "/api/incidents/c-001/ffffffffffffffff")).status).toBe(404);

    expect((await call("POST", "/api/incidents/c-001/1a2b3c4d5e6f7a8b/ack")).status).toBe(200);
    expect((await call("POST", "/api/incidents/c-001/1a2b3c4d5e6f7a8b/ack")).status).toBe(409);
    expect((await call("POST", "/api/incidents/c-001/00000000000000a2/ack")).status).toBe(409);
    expect((await call("POST", "/api/incidents/c-001/ffffffffffffffff/ack")).status).toBe(404);
    const after = (await (await call("GET", "/api/incidents/c-001/1a2b3c4d5e6f7a8b")).json()) as {
      incident: { vendorAckUtc: string | null }; history: { transition: string }[];
    };
    expect(after.incident.vendorAckUtc).not.toBeNull();
    expect(after.history[0]!.transition).toBe("vendorAck");
    expect(await rows(`SELECT action, target FROM console_audit WHERE action = 'incident.ack'`)).toEqual([
      { action: "incident.ack", target: "c-001/1a2b3c4d5e6f7a8b" },
    ]);
  });
});
