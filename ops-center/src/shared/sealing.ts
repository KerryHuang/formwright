// 密封工具（設計 §5.3、O3-T5）：推送金鑰以 Worker secret KEY_SEALING_KEY（32 位元組，base64url）做 AES-256-GCM 加密後存 D1。
// HMAC 驗證要原始金鑰，不能只存雜湊；密封讓「拿到 D1 匯出檔」不等於拿到金鑰。O4 存 MCP 權杖時沿用（§10）。
// 密文格式：base64url(12 位元組 IV ‖ 密文＋16 位元組 tag)；AAD 是呼叫端給的用途字串（例如金鑰編號），密文搬到別的列就解不開。

import { base64url, fromBase64url, randomBytes } from "./util";

const enc = new TextEncoder();
const IV_BYTES = 12;
/** KEY_SEALING_KEY 必須剛好 32 位元組（AES-256）。 */
export const SEALING_KEY_BYTES = 32;

/** 讀 KEY_SEALING_KEY；沒設或長度不對回 null（呼叫端 fail closed）。 */
export async function importSealingKey(raw: string | undefined): Promise<CryptoKey | null> {
  if (!raw?.trim()) return null;
  const bytes = fromBase64url(raw.trim());
  if (!bytes || bytes.byteLength !== SEALING_KEY_BYTES) return null;
  return crypto.subtle.importKey("raw", bytes, { name: "AES-GCM" }, false, ["encrypt", "decrypt"]);
}

export async function seal(key: CryptoKey, plain: Uint8Array, aad: string): Promise<string> {
  const iv = randomBytes(IV_BYTES);
  const ct = new Uint8Array(await crypto.subtle.encrypt({ name: "AES-GCM", iv, additionalData: enc.encode(aad) }, key, plain));
  const out = new Uint8Array(IV_BYTES + ct.byteLength);
  out.set(iv, 0);
  out.set(ct, IV_BYTES);
  return base64url(out);
}

/** 解封；格式不對、金鑰不對、AAD 不符都回 null（不丟例外，呼叫端當成找不到金鑰）。 */
export async function unseal(key: CryptoKey, sealed: string, aad: string): Promise<Uint8Array | null> {
  const bytes = fromBase64url(sealed);
  if (!bytes || bytes.byteLength <= IV_BYTES + 16) return null;
  try {
    const plain = await crypto.subtle.decrypt(
      { name: "AES-GCM", iv: bytes.slice(0, IV_BYTES), additionalData: enc.encode(aad) }, key, bytes.slice(IV_BYTES),
    );
    return new Uint8Array(plain);
  } catch {
    return null;
  }
}
