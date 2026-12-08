// 審查 M9：body 上限用串流累計，超過就停；沒有 Content-Length 也一樣。
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { handlePublic, TELEMETRY_MAX_BYTES } from "../src/public/index";
import { Db } from "../src/shared/db";
import { verifySigned } from "../src/shared/hmac";
import { Clock, FakeNet, runtime } from "./helpers";

/** 不斷送資料、不帶 Content-Length 的 body；記錄被拉了幾次、有沒有被取消。 */
function endless(chunk = 4096) {
  const state = { pulls: 0, cancelled: false };
  const body = new ReadableStream<Uint8Array>({
    pull(c) {
      state.pulls++;
      c.enqueue(new Uint8Array(chunk).fill(120));
      if (state.pulls >= 400) c.close(); // 防呆：舊實作讀到底也會結束，不拖垮測試
    },
    cancel() {
      state.cancelled = true;
    },
  });
  return { body, state };
}

const post = (path: string, body: ReadableStream, headers: Record<string, string> = {}) =>
  new Request(`https://example.workers.dev${path}`, {
    method: "POST", body, headers, duplex: "half",
  } as RequestInit);

describe("審查 M9 有界讀取", () => {
  it("telemetry：沒有 Content-Length 的無盡串流回 413，且超過上限後就停止讀取並取消", async () => {
    const { body, state } = endless();
    const rt = runtime(new Clock(Date.UTC(2026, 11, 8)), new FakeNet());
    const res = await handlePublic(post("/v1/telemetry", body), { DB: env.DB, ANON: env.ANON }, { rt, core: new Db(env.DB), anon: new Db(env.ANON) });
    expect(res.status).toBe(413);
    expect(state.cancelled).toBe(true);
    expect(state.pulls).toBeLessThan(Math.ceil(TELEMETRY_MAX_BYTES / 4096) + 8);
  });

  it("HMAC 端點：三個標頭齊全、無盡串流回 413，且讀取停止", async () => {
    const { body, state } = endless();
    const req = post("/v1/admin/releases", body, { "x-fw-key-id": "k", "x-fw-timestamp": "1", "x-fw-signature": "fw1=x" });
    const r = await verifySigned(req, 16 * 1024, Date.now(), async () => "unknown");
    expect(r).toMatchObject({ ok: false, status: 413, code: "tooLarge" });
    expect(state.cancelled).toBe(true);
    expect(state.pulls).toBeLessThan(Math.ceil(16 * 1024 / 4096) + 8);
  });
});
