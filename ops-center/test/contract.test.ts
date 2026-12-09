// O3-AC33（維運中心側）：shared/ops-center/ 的契約案例與 HMAC 向量；O3-AC37 發版登記。
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { handleIngest } from "../src/ingest/index";
import { Db } from "../src/shared/db";
import { canonical, sign } from "../src/shared/hmac";
import { assertSupported, PUSH_SCHEMA, RELEASE_ADMIN_SCHEMA, RELEASES_SCHEMA, type Schema, TELEMETRY_SCHEMA, validate } from "../src/shared/schema";
import { fromBase64url, toHex } from "../src/shared/util";
import telemetryCases from "../../shared/ops-center/cases/telemetry.json";
import releaseCases from "../../shared/ops-center/cases/releases.json";
import pushCases from "../../shared/ops-center/cases/push.json";
import hmac from "../../shared/ops-center/hmac-cases.json";
import { anonDb, Clock, FakeNet, runtime } from "./helpers";

const enc = new TextEncoder();

describe("O3-AC33 契約案例（維運中心側）", () => {
  const groups: [string, Schema, { valid: { name: string; body: unknown }[]; invalid: { name: string; path: string; body: unknown }[] }][] = [
    ["telemetry", TELEMETRY_SCHEMA, telemetryCases],
    ["releases", RELEASES_SCHEMA, releaseCases.releases],
    ["release-admin", RELEASE_ADMIN_SCHEMA, releaseCases.admin],
    ["push", PUSH_SCHEMA, pushCases],
  ];
  for (const [name, schema, cases] of groups) {
    it(`${name}：合法案例都通過、不合法案例都擋下且路徑相同`, () => {
      expect(cases.valid.length).toBeGreaterThan(0);
      expect(cases.invalid.length).toBeGreaterThan(0);
      for (const c of cases.valid) expect(validate(schema, c.body), c.name).toEqual({ ok: true });
      for (const c of cases.invalid) expect(validate(schema, c.body), c.name).toEqual({ ok: false, path: c.path });
    });
  }

  it("schema 只用直譯器支援的關鍵字（改契約用到新關鍵字會在這裡失敗，不會默默放行）", () => {
    for (const s of [TELEMETRY_SCHEMA, RELEASES_SCHEMA, RELEASE_ADMIN_SCHEMA, PUSH_SCHEMA]) expect(() => assertSupported(s)).not.toThrow();
    expect(() => assertSupported({ type: "object", patternProperties: {} })).toThrow();
  });

  it("HMAC 向量：canonical、body SHA-256 與簽章都一致", async () => {
    expect(hmac.cases.length).toBeGreaterThanOrEqual(3);
    for (const c of hmac.cases) {
      const body = enc.encode(c.body);
      expect(toHex(await crypto.subtle.digest("SHA-256", body)), c.name).toBe(c.bodySha256);
      const text = await canonical(c.keyId, String(c.timestamp), c.method, c.path, body);
      expect(text, c.name).toBe(c.canonical);
      expect(await sign(fromBase64url(c.key)!, text), c.name).toBe(c.signature);
    }
  });
});

describe("O3-AC37 發版登記（POST /v1/admin/releases）", () => {
  const vector = hmac.cases.find((c) => c.keyId === "release")!;
  const KEY = vector.key;

  function harness(start = vector.timestamp * 1000) {
    const clock = new Clock(start);
    const rt = runtime(clock, new FakeNet());
    const call = async (body: string, o: { key?: string; keyId?: string; ts?: number; sig?: string } = {}) => {
      const ts = String(o.ts ?? Math.floor(clock.t / 1000));
      const keyId = o.keyId ?? "release";
      const text = await canonical(keyId, ts, "POST", "/v1/admin/releases", enc.encode(body));
      const sig = o.sig ?? await sign(fromBase64url(o.key ?? KEY)!, text);
      return handleIngest(new Request("https://fw-ops-ingest.example.workers.dev/v1/admin/releases", {
        method: "POST", body, headers: { "x-fw-key-id": keyId, "x-fw-timestamp": ts, "x-fw-signature": sig, "content-type": "application/json" },
      }), { DB: env.DB, ANON: env.ANON, RELEASE_HMAC_KEY: KEY }, { rt, db: new Db(env.DB), anon: anonDb() });
    };
    return { clock, call };
  }
  const releases = () => anonDb().all<{ version: string; security: number; withdrawn: number }>(`SELECT version, security, withdrawn FROM release ORDER BY version`);

  it("正確金鑰寫入並標安全修正，GET /v1/releases 看得到；錯的金鑰 401 badSignature、沒有寫入", async () => {
    const h = harness();
    const res = await h.call(vector.body);
    expect(res.status).toBe(200);
    expect(await releases()).toEqual([{ version: "1.3.0", security: 1, withdrawn: 0 }]);

    const other = JSON.stringify({ schema: "fw.release-admin.v1", version: "1.4.0", publishedUtc: "2026-12-09T02:00:00Z", security: false, notesUrl: null });
    const wrongKey = "Z".repeat(43);
    const bad = await h.call(other, { key: wrongKey });
    expect(bad.status).toBe(401);
    expect(await bad.json()).toEqual({ code: "badSignature" });
    expect(await releases()).toHaveLength(1);
  });

  it("用測試向量的簽章原封送出也通過（產品與發版腳本算出的一樣）", async () => {
    const h = harness();
    const res = await h.call(vector.body, { ts: vector.timestamp, sig: vector.signature });
    expect(res.status).toBe(200);
  });

  it("金鑰編號不是 release、沒設金鑰、時間差超過 300 秒、缺標頭都拒收", async () => {
    const h = harness();
    expect(await (await h.call(vector.body, { keyId: "k1" })).json()).toEqual({ code: "unknownKey" });
    const skew = await h.call(vector.body, { ts: vector.timestamp - 301 });
    expect(skew.status).toBe(401);
    expect(await skew.json()).toEqual({ code: "clockSkew" });
    expect(skew.headers.get("x-fw-server-time")).toBe(String(vector.timestamp));
    const noKey = await handleIngest(new Request("https://x.example/v1/admin/releases", { method: "POST", body: vector.body, headers: {
      "x-fw-key-id": "release", "x-fw-timestamp": String(vector.timestamp), "x-fw-signature": vector.signature,
    } }), { DB: env.DB, ANON: env.ANON }, { rt: runtime(new Clock(vector.timestamp * 1000), new FakeNet()), db: new Db(env.DB), anon: anonDb() });
    expect(await noKey.json()).toEqual({ code: "unknownKey" });
    const missing = await handleIngest(new Request("https://x.example/v1/admin/releases", { method: "POST", body: "{}" }),
      { DB: env.DB, ANON: env.ANON, RELEASE_HMAC_KEY: KEY }, { rt: runtime(new Clock(0), new FakeNet()), db: new Db(env.DB), anon: anonDb() });
    expect(missing.status).toBe(400);
    expect(await releases()).toHaveLength(0);
  });

  it("預發版與格式不合回 400；重送同一版只會把安全修正從否改成是，不動撤回", async () => {
    const h = harness();
    const pre = JSON.stringify({ schema: "fw.release-admin.v1", version: "1.3.0-rc.1", publishedUtc: "2026-12-08T02:00:00Z", security: false, notesUrl: null });
    const r = await h.call(pre);
    expect(r.status).toBe(400);
    expect(await r.json()).toEqual({ code: "invalidPayload", path: "/version" });

    await h.call(vector.body);
    await anonDb().run(`UPDATE release SET withdrawn = 1`);
    const again = JSON.stringify({ ...JSON.parse(vector.body), security: false });
    expect((await h.call(again)).status).toBe(200);
    expect(await releases()).toEqual([{ version: "1.3.0", security: 1, withdrawn: 1 }]);
  });

  it("非 POST 回 405", async () => {
    const res = await handleIngest(new Request("https://x.example/v1/admin/releases"), { DB: env.DB, ANON: env.ANON },
      { rt: runtime(new Clock(0), new FakeNet()), db: new Db(env.DB), anon: anonDb() });
    expect(res.status).toBe(405);
  });
});
