// 部署與看門狗腳本的測試（在 Node 跑，GitHub Actions 上執行的就是這幾支）。
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { missingSecrets } from "./check-secrets.mjs";
import { pickId } from "./d1-id.mjs";
import { fill } from "./gen-wrangler.mjs";
import { checkHealth, decide, run } from "./watchdog.mjs";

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

  it("去重：第一次失敗推「沒有回應」、連續失敗不再推、恢復時推「恢復」", () => {
    expect(decide("success", false)).toBe("down");
    expect(decide("", false)).toBe("down");
    expect(decide("failure", false)).toBeNull();
    expect(decide("failure", true)).toBe("up");
    expect(decide("success", true)).toBeNull();
    expect(decide("cancelled", true)).toBeNull();
  });

  it("推播直接打 Telegram（不經 Cloudflare），訊息只送 TELEGRAM_CHAT_ID", async () => {
    const calls = [];
    const fetchFn = async (url, init) => {
      calls.push({ url, body: init?.body ? JSON.parse(init.body) : null });
      if (url.startsWith("https://api.telegram.org/")) return new Response("{}", { status: 200 });
      return new Response(JSON.stringify({ status: "stale" }), { status: 503 });
    };
    const env = { HEALTH_URL: "https://fw-ops-ingest.example.workers.dev/health", PREVIOUS: "success", TELEGRAM_BOT_TOKEN: "t", TELEGRAM_CHAT_ID: "42", RUN_URL: "https://github.com/x/actions/runs/1" };
    const r1 = await run(env, fetchFn);
    expect(r1).toMatchObject({ ok: false, notified: "down" });
    const tg = calls.filter((c) => c.url.startsWith("https://api.telegram.org/"));
    expect(tg).toHaveLength(1);
    expect(tg[0].body.chat_id).toBe("42");
    expect(tg[0].body.text).toContain("維運中心沒有回應");
    expect(calls.some((c) => /cloudflare\.com/.test(c.url))).toBe(false);

    const r2 = await run({ ...env, PREVIOUS: "failure" }, fetchFn);
    expect(r2.notified).toBeNull();
    expect(calls.filter((c) => c.url.startsWith("https://api.telegram.org/"))).toHaveLength(1);
  });

  it("Telegram 設定缺少時丟錯（job 會失敗），不靜默略過", async () => {
    await expect(run({ HEALTH_URL: "", PREVIOUS: "success" }, okFetch(200, {}))).rejects.toThrow(/TELEGRAM/);
  });

  it("workflow：每 10 分鐘、讀上一次結論、直接跑看門狗腳本", () => {
    const wf = read("../.github/workflows/ops-center-watchdog.yml");
    expect(wf).toContain("cron: '*/10 * * * *'");
    expect(wf).toContain("gh run list");
    expect(wf).toContain("node ops-center/scripts/watchdog.mjs");
  });
});
