// 部署與看門狗腳本的測試（在 Node 跑，GitHub Actions 上執行的就是這幾支）。
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { missingSecrets } from "./check-secrets.mjs";
import { pickId } from "./d1-id.mjs";
import { fill } from "./gen-wrangler.mjs";
import { canonical, register, releaseBody, sign } from "./register-release.mjs";
import { checkHealth, decide, readState, run, stateJson } from "./watchdog.mjs";

const root = new URL("../", import.meta.url);
const read = (p) => readFileSync(new URL(p, root), "utf8");

describe("check-secrets", () => {
  it("缺值或只有空白的都列出名稱，全部有值回空陣列", () => {
    expect(missingSecrets(["A", "B", "C"], { A: "x", B: "", C: "  " })).toEqual(["B", "C"]);
    expect(missingSecrets(["A"], { A: "x" })).toEqual([]);
  });
  it("沒指定名稱就丟錯（缺席不等於通過）", () => {
    expect(() => missingSecrets([], {})).toThrow();
  });
});

describe("d1-id", () => {
  const list = JSON.stringify([
    { name: "ops_core", uuid: "11111111-2222-3333-4444-555555555555" },
    { name: "other", uuid: "aaaaaaaa-2222-3333-4444-555555555555" },
  ]);
  it("依名稱找 uuid；找不到回 null（由呼叫端建立）", () => {
    expect(pickId(list, "ops_core")).toBe("11111111-2222-3333-4444-555555555555");
    expect(pickId(list, "ops_anon")).toBeNull();
  });
  it("輸出不是 JSON 陣列、同名多筆、uuid 格式不對都丟錯", () => {
    expect(() => pickId("not json", "ops_core")).toThrow();
    expect(() => pickId("{}", "ops_core")).toThrow();
    expect(() => pickId(JSON.stringify([{ name: "x", uuid: "a" }, { name: "x", uuid: "b" }]), "x")).toThrow(/同名/);
    expect(() => pickId(JSON.stringify([{ name: "x", uuid: "bad" }]), "x")).toThrow(/uuid/);
  });
});

describe("gen-wrangler", () => {
  const template = read("wrangler.example.jsonc");
  const env = {
    CLOUDFLARE_ACCOUNT_ID: "acc123",
    D1_OPS_CORE_ID: "11111111-2222-3333-4444-555555555555",
    D1_OPS_ANON_ID: "66666666-7777-8888-9999-000000000000",
    RESEND_FROM: "Ops <onboarding@resend.dev>",
    CONSOLE_URL: "",
  };
  it("範例檔的每個佔位符都換掉；CONSOLE_URL 可以是空字串", () => {
    const out = fill(template, env);
    expect(out).not.toMatch(/<[A-Z0-9_]+>/);
    expect(out).toContain('"account_id": "acc123"');
    expect(out).toContain('"CONSOLE_URL": ""');
  });
  it("缺值就失敗並列出名稱，不留預設", () => {
    expect(() => fill(template, { ...env, D1_OPS_CORE_ID: undefined })).toThrow(/D1_OPS_CORE_ID/);
    expect(() => fill(template, { ...env, CLOUDFLARE_ACCOUNT_ID: "" })).toThrow(/CLOUDFLARE_ACCOUNT_ID/);
  });
  it("值含引號或換行就拒絕（不能把 JSON 弄壞）", () => {
    expect(() => fill(template, { ...env, RESEND_FROM: 'a"b' })).toThrow();
  });
  it("範例檔的設定與設計一致：兩個 cron、Email 備援出廠關、/api/* 先進 Worker", () => {
    expect(template).toContain('"crons": ["* * * * *", "5 0 * * *"]');
    expect(template).toContain('"CONSOLE_LOGIN_EMAIL_FALLBACK": "off"');
    expect(template).toContain('"run_worker_first": ["/api/*"]');
    expect(template).not.toMatch(/ACCESS_/);
  });
  it("o3b：public Worker 關掉觀測、有兩個限流 binding；三個 Worker 都綁 ops_anon", () => {
    const out = fill(template, env);
    const j = JSON.parse(out.replace(/^\s*\/\/.*$/gm, ""));
    expect(Object.keys(j.env)).toEqual(["ingest", "console", "public"]);
    for (const w of Object.values(j.env)) expect(w.d1_databases.map((d) => d.database_name)).toEqual(["ops_core", "ops_anon"]);
    expect(j.env.public.observability).toEqual({ enabled: false });
    expect(j.env.public.ratelimits.map((r) => [r.name, r.simple.limit, r.simple.period])).toEqual([["IP_LIMITER", 10, 60], ["INSTALL_LIMITER", 2, 60]]);
    expect(() => fill(template, { ...env, D1_OPS_ANON_ID: undefined })).toThrow(/D1_OPS_ANON_ID/);
  });
});

describe("O3-AC37 發版登記腳本（register-release）", () => {
  const vectors = JSON.parse(read("../shared/ops-center/hmac-cases.json")).cases;
  const KEY = vectors[0].key;
  const env = { OPS_CENTER_RELEASE_KEY: KEY, OPS_CENTER_INGEST_URL: "https://fw-ops-ingest.example.workers.dev", GITHUB_REPOSITORY: "example/formwright" };

  it("簽法與共用測試向量一致（O3-AC33）", () => {
    for (const c of vectors) {
      const text = canonical(c.keyId, c.timestamp, c.method, c.path, c.body);
      expect(text, c.name).toBe(c.canonical);
      expect(sign(c.key, text), c.name).toBe(c.signature);
    }
  });

  it("tag 註解含 [security] 標安全修正；預發版不登記", () => {
    expect(releaseBody("v1.3.0", "Release 1.3.0 [security]", "2026-12-08T02:00:00.000Z", "example/formwright")).toEqual({
      schema: "fw.release-admin.v1", version: "1.3.0", publishedUtc: "2026-12-08T02:00:00.000Z", security: true,
      notesUrl: "https://github.com/example/formwright/releases/tag/v1.3.0",
    });
    expect(releaseBody("v1.3.0", "", "x", null).security).toBe(false);
    expect(releaseBody("v1.3.0-rc.1", "[security]", "x", null)).toBeNull();
  });

  it("送出帶三個標頭、簽章可用同一把金鑰驗過；預發版不送", async () => {
    const calls = [];
    const fetchImpl = async (url, init) => { calls.push({ url, init }); return new Response(JSON.stringify({ version: "1.3.0" }), { status: 200 }); };
    const now = Date.UTC(2026, 11, 8, 2, 0, 0);
    expect(await register({ tag: "v1.3.0", annotation: "[security]", env, now, fetchImpl })).toEqual({ status: "ok", version: "1.3.0", security: true });
    const { url, init } = calls[0];
    expect(url).toBe("https://fw-ops-ingest.example.workers.dev/v1/admin/releases");
    expect(init.headers["x-fw-key-id"]).toBe("release");
    expect(init.headers["x-fw-timestamp"]).toBe(String(now / 1000));
    expect(init.headers["x-fw-signature"]).toBe(sign(KEY, canonical("release", now / 1000, "POST", "/v1/admin/releases", init.body)));
    expect(await register({ tag: "v1.4.0-beta", annotation: "", env, now, fetchImpl })).toEqual({ status: "skipped" });
    expect(calls).toHaveLength(1);
  });

  it("缺設定或維運中心回錯誤時拋錯（release.yml 只記警告），訊息不含金鑰與網址", async () => {
    const fetchImpl = async () => new Response(JSON.stringify({ code: "badSignature" }), { status: 401 });
    await expect(register({ tag: "v1.3.0", annotation: "", env: {}, fetchImpl })).rejects.toThrow(/OPS_CENTER_RELEASE_KEY、OPS_CENTER_INGEST_URL/);
    await expect(register({ tag: "v1.3.0", annotation: "", env: { ...env, OPS_CENTER_RELEASE_KEY: "c2hvcnQ" }, fetchImpl })).rejects.toThrow(/32 bytes/);
    const err = await register({ tag: "v1.3.0", annotation: "", env, fetchImpl }).catch((e) => e);
    expect(err.message).toContain("401 badSignature");
    expect(err.message).not.toContain(KEY);
    expect(err.message).not.toContain("workers.dev");
    const down = await register({ tag: "v1.3.0", annotation: "", env, fetchImpl: async () => { throw new TypeError("fetch failed"); } }).catch((e) => e);
    expect(down).toBeInstanceOf(Error);
  });
});

describe("O3-AC08 GitHub 看門狗", () => {
  const okFetch = (status, body) => async () => new Response(JSON.stringify(body), { status });

  it("健康判定：200 且 status ok 才算正常；503、取不到網址、連線失敗都算失敗", async () => {
    expect((await checkHealth(okFetch(200, { status: "ok" }), "https://x/health")).ok).toBe(true);
    expect((await checkHealth(okFetch(503, { status: "stale" }), "https://x/health"))).toEqual({ ok: false, reason: "HTTP 503，status=stale" });
    expect((await checkHealth(okFetch(200, { status: "stale" }), "https://x/health")).ok).toBe(false);
    expect((await checkHealth(okFetch(200, {}), "")).reason).toBe("取不到維運中心網址");
    expect((await checkHealth(async () => { throw new TypeError("x"); }, "https://x/health")).reason).toBe("連線失敗");
  });

  it("去重看「告警是否已送達」：未送達過就推「沒有回應」、已送達就不重推、送達過才推「恢復」", () => {
    expect(decide("none", false)).toBe("down");
    expect(decide("", false)).toBe("down");
    expect(decide("down", false)).toBeNull();
    expect(decide("down", true)).toBe("up");
    expect(decide("none", true)).toBeNull();
    expect(decide("", true)).toBeNull();
  });

  const tgFetch = (tgStatus, calls) => async (url, init) => {
    calls.push({ url, body: init?.body ? JSON.parse(init.body) : null });
    if (url.startsWith("https://api.telegram.org/")) return new Response("{}", { status: tgStatus() });
    return new Response(JSON.stringify({ status: "stale" }), { status: 503 });
  };
  const ENV = { HEALTH_URL: "https://fw-ops-ingest.example.workers.dev/health", TELEGRAM_BOT_TOKEN: "t", TELEGRAM_CHAT_ID: "42", RUN_URL: "https://github.com/x/actions/runs/1" };

  it("推播直接打 Telegram（不經 Cloudflare），訊息只送 TELEGRAM_CHAT_ID；送達後同一次故障不重推", async () => {
    const calls = [];
    const fetchFn = tgFetch(() => 200, calls);
    const r1 = await run({ ...ENV, ALERTED: "none" }, fetchFn);
    expect(r1).toMatchObject({ ok: false, notified: "down", alerted: "down", sendError: null });
    const tg = calls.filter((c) => c.url.startsWith("https://api.telegram.org/"));
    expect(tg).toHaveLength(1);
    expect(tg[0].body.chat_id).toBe("42");
    expect(tg[0].body.text).toContain("維運中心沒有回應");
    expect(calls.some((c) => /cloudflare\.com/.test(c.url))).toBe(false);

    const r2 = await run({ ...ENV, ALERTED: r1.alerted }, fetchFn);
    expect(r2).toMatchObject({ notified: null, alerted: "down" });
    expect(calls.filter((c) => c.url.startsWith("https://api.telegram.org/"))).toHaveLength(1);
  });

  it("M1：首輪健康失敗＋Telegram 失敗 → 次輪 Telegram 恢復、健康仍失敗 → 仍會送出告警", async () => {
    const calls = [];
    let tg = 503;
    const fetchFn = tgFetch(() => tg, calls);
    const r1 = await run({ ...ENV, ALERTED: "none" }, fetchFn);
    expect(r1).toMatchObject({ ok: false, notified: null, alerted: "none" });
    expect(r1.sendError).toMatch(/HTTP 503/);

    tg = 200;
    const r2 = await run({ ...ENV, ALERTED: r1.alerted }, fetchFn);
    expect(r2).toMatchObject({ ok: false, notified: "down", alerted: "down", sendError: null });
    expect(calls.filter((c) => c.url.startsWith("https://api.telegram.org/"))).toHaveLength(2);
  });

  it("「恢復」送不出去時保留已告警狀態，下一輪重送「恢復」", async () => {
    const calls = [];
    let tg = 500;
    const fetchFn = async (url, init) => {
      calls.push({ url, body: init?.body ? JSON.parse(init.body) : null });
      if (url.startsWith("https://api.telegram.org/")) return new Response("{}", { status: tg });
      return new Response(JSON.stringify({ status: "ok" }), { status: 200 });
    };
    const r1 = await run({ ...ENV, ALERTED: "down" }, fetchFn);
    expect(r1).toMatchObject({ ok: true, notified: null, alerted: "down" });
    tg = 200;
    const r2 = await run({ ...ENV, ALERTED: r1.alerted }, fetchFn);
    expect(r2).toMatchObject({ ok: true, notified: "up", alerted: "none" });
    expect(calls.at(-1).body.text).toContain("恢復");
  });

  it("Telegram 設定缺少時回報送出錯誤（job 會失敗），不當成已送達", async () => {
    const r = await run({ HEALTH_URL: "", ALERTED: "none" }, okFetch(200, {}));
    expect(r).toMatchObject({ ok: false, notified: null, alerted: "none" });
    expect(r.sendError).toMatch(/TELEGRAM/);
  });

  it("狀態檔：讀不到或壞掉時當成未告警（最多多推一次），寫出的值只有 down／none", () => {
    expect(readState(null)).toBe("none");
    expect(readState("{")).toBe("none");
    expect(readState(JSON.stringify({ alerted: "down" }))).toBe("down");
    expect(readState(JSON.stringify({ alerted: "weird" }))).toBe("none");
    expect(JSON.parse(stateJson("down"))).toEqual({ alerted: "down" });
  });

  it("workflow：每 10 分鐘、取回上一次的告警狀態檔、跑看門狗腳本、不論成敗都存回狀態檔", () => {
    const wf = read("../.github/workflows/ops-center-watchdog.yml");
    expect(wf).toContain("cron: '*/10 * * * *'");
    expect(wf).toContain("gh run download");
    expect(wf).toContain("STATE_FILE");
    expect(wf).toMatch(/upload-artifact[\s\S]*if: always\(\)|if: always\(\)[\s\S]*upload-artifact/);
    expect(wf).toContain("node ops-center/scripts/watchdog.mjs");
  });
});
