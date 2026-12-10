// O3-AC33（維運中心側）：shared/ops-center/ 的契約案例與 HMAC 向量；O3-AC37 發版登記。
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { handleIngest } from "../src/ingest/index";
import { Db } from "../src/shared/db";
import { canonical, sign } from "../src/shared/hmac";
import { parsePushBody, PROOF_MAX_FINGERPRINTS, validatePush } from "../src/shared/push-contract";
import { assertSupported, PUSH_SCHEMA, PUSH_V2_SCHEMA, RELEASE_ADMIN_SCHEMA, RELEASES_SCHEMA, type Schema, TELEMETRY_SCHEMA, validate } from "../src/shared/schema";
import { fromBase64url, toHex } from "../src/shared/util";
import telemetryCases from "../../shared/ops-center/cases/telemetry.json";
import releaseCases from "../../shared/ops-center/cases/releases.json";
import pushCases from "../../shared/ops-center/cases/push.json";
import pushV2Cases from "../../shared/ops-center/cases/push.v2.json";
import pushRawCases from "../../shared/ops-center/cases/push.raw.json";
import limits from "../../shared/ops-center/limits.json";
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

  it("O3D-AC9／AC12 v2 共用案例（schema＋語意）：合法都通過、不合法都擋下且路徑相同；v1 案例照舊用 v1 驗", () => {
    expect(pushV2Cases.valid.length).toBeGreaterThan(0);
    expect(pushV2Cases.invalid.some((c) => c.semantic)).toBe(true);
    for (const c of pushV2Cases.valid) expect(validatePush(c.body), c.name).toEqual({ ok: true });
    for (const c of pushV2Cases.invalid) expect(validatePush(c.body), c.name).toEqual({ ok: false, path: c.path });
    // 新版中心接 v1 合法推送不因 v2 的必填欄位拒收（O3D-AC4）
    for (const c of pushCases.valid) expect(validatePush(c.body), c.name).toEqual({ ok: true });
    expect(() => assertSupported(PUSH_V2_SCHEMA)).not.toThrow();
  });

  it("O3D-I14 原文數字：從原文解析，整數欄位只收整數字面值（0.99999999999999999、1000000000.00000001、1.0、指數、超大整數都擋），路徑和產品相同", () => {
    expect(pushRawCases.cases.length).toBeGreaterThanOrEqual(6);
    for (const c of pushRawCases.cases) {
      const verdict = validatePush(parsePushBody(c.text));
      expect(verdict, c.name).toEqual(c.path === null ? { ok: true } : { ok: false, path: c.path });
    }
    // 非整數字面值換成 NaN；Workers 的 JSON.parse 必須提供數字原文（拿不到也當非整數，fail closed）
    expect(parsePushBody('{"a":1,"b":1.0,"c":[0e0,-0]}')).toEqual({ a: 1, b: Number.NaN, c: [Number.NaN, -0] });
  });

  it("o3d §5.1 技術上界：由共用 limits 推導，和 v2 schema 兩個陣列的 maxItems 一致；合計超過才擋（各自未超、合計超也擋）", () => {
    expect(PROOF_MAX_FINGERPRINTS).toBe(Math.floor((limits.pushMaxBytes - limits.pushByteMargin) / limits.proofFingerprintBytes));
    const proof = (PUSH_V2_SCHEMA.properties as Record<string, Schema>).absenceProof!.properties as Record<string, Schema>;
    expect(proof.omittedOpenFingerprints!.maxItems).toBe(PROOF_MAX_FINGERPRINTS);
    expect(proof.pendingResolvedFingerprints!.maxItems).toBe(PROOF_MAX_FINGERPRINTS);
    const fps = (from: number, n: number) => Array.from({ length: n }, (_, i) => (from + i).toString(16).padStart(16, "0"));
    const big = (omitted: number, pending: number) => {
      const b = structuredClone(pushV2Cases.valid[1]!.body) as Record<string, unknown>;
      b.openTruncated = omitted;
      b.resolvedPending = pending;
      b.absenceProof = { status: "complete", omittedOpenFingerprints: fps(0x1000, omitted), pendingResolvedFingerprints: fps(0x100000, pending) };
      return b;
    };
    const half = Math.floor(PROOF_MAX_FINGERPRINTS / 2);
    expect(validatePush(big(half, PROOF_MAX_FINGERPRINTS - half))).toEqual({ ok: true });
    expect(validatePush(big(half + 1, PROOF_MAX_FINGERPRINTS - half))).toEqual({ ok: false, path: "/absenceProof" });
    expect(validatePush(big(PROOF_MAX_FINGERPRINTS + 1, 0))).toEqual({ ok: false, path: "/absenceProof/omittedOpenFingerprints" });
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
