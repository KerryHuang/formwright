// HMAC 簽章（設計 §5.3、O3-T4）：發版登記（o3b）與雲端推送（o3c）共用。測試向量在 shared/ops-center/hmac-cases.json。
// canonical = "fw1\n" + keyId + "\n" + timestamp + "\n" + method + "\n" + path + "\n" + hex(SHA-256(body))
// signature = base64url(HMAC-SHA256(key, canonical))，標頭 X-FW-Signature: fw1=<signature>

import { base64url, fromBase64url, toHex } from "./util";

/** 時間戳與維運中心時鐘最多差幾秒（§17 技術限制）。 */
export const CLOCK_SKEW_SECONDS = 300;

const enc = new TextEncoder();

export async function canonical(keyId: string, timestamp: string, method: string, path: string, body: Uint8Array): Promise<string> {
  const bodyHash = toHex(await crypto.subtle.digest("SHA-256", body));
  return ["fw1", keyId, timestamp, method, path, bodyHash].join("\n");
}

async function hmacKey(raw: Uint8Array, usage: "sign" | "verify"): Promise<CryptoKey> {
  return crypto.subtle.importKey("raw", raw, { name: "HMAC", hash: "SHA-256" }, false, [usage]);
}

export async function sign(key: Uint8Array, text: string): Promise<string> {
  return `fw1=${base64url(new Uint8Array(await crypto.subtle.sign("HMAC", await hmacKey(key, "sign"), enc.encode(text))))}`;
}

export type KeyLookup = (keyId: string) => Promise<{ key: Uint8Array } | "unknown" | "revoked">;

export type VerifyResult =
  | { ok: true; keyId: string; body: Uint8Array }
  | { ok: false; status: number; code: string; headers?: Record<string, string> };

/**
 * 驗證順序（§5.3）：三個標頭與 body 大小 → 時間窗 → 金鑰 → 簽章（crypto.subtle.verify，常數時間）。
 * 任何一步失敗就停，回應只有代碼、不說明是哪個欄位。body 讀成位元組驗簽，之後才交給呼叫端解析 JSON。
 */
export async function verifySigned(req: Request, maxBytes: number, nowMs: number, lookup: KeyLookup): Promise<VerifyResult> {
  const keyId = req.headers.get("x-fw-key-id");
  const ts = req.headers.get("x-fw-timestamp");
  const sig = req.headers.get("x-fw-signature");
  if (!keyId || !ts || !sig) return { ok: false, status: 400, code: "badRequest" };
  const declared = Number(req.headers.get("content-length") ?? "0");
  if (declared > maxBytes) return { ok: false, status: 413, code: "tooLarge" };
  const body = new Uint8Array(await req.arrayBuffer());
  if (body.byteLength > maxBytes) return { ok: false, status: 413, code: "tooLarge" };
  const serverTime = Math.floor(nowMs / 1000);
  if (!/^[0-9]{1,12}$/.test(ts) || Math.abs(Number(ts) - serverTime) > CLOCK_SKEW_SECONDS) {
    return { ok: false, status: 401, code: "clockSkew", headers: { "x-fw-server-time": String(serverTime) } };
  }
  const found = await lookup(keyId);
  if (found === "unknown") return { ok: false, status: 401, code: "unknownKey" };
  if (found === "revoked") return { ok: false, status: 401, code: "keyRevoked" };
  const raw = sig.startsWith("fw1=") ? fromBase64url(sig.slice(4)) : null;
  const text = await canonical(keyId, ts, req.method, new URL(req.url).pathname, body);
  const valid = raw !== null && raw.byteLength === 32 &&
    await crypto.subtle.verify("HMAC", await hmacKey(found.key, "verify"), raw, enc.encode(text));
  if (!valid) return { ok: false, status: 401, code: "badSignature" };
  return { ok: true, keyId, body };
}
