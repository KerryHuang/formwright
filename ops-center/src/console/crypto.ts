// 控制台的金鑰、登入碼與 HMAC（設計 §13.2.2、§13.2.4、O3-T21、O3-T22、O3-T24）。
// 同一把 CONSOLE_SESSION_KEY 以前綴字串分三種用途：挑戰、碼、session，互不相通。

import { fromBase64url, randomBytes, toHex } from "../shared/util";

/** Crockford Base32：0-9、A-Z 去掉 I、L、O、U，共 32 個符號（32 整除 256，取低 5 位元沒有偏差）。 */
export const CODE_ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
export const CODE_LENGTH = 8;
const CODE_RE = /^[0-9A-HJKMNP-TV-Z]{8}$/;
/** CONSOLE_SESSION_KEY 至少 32 位元組（§13.2.6）。 */
export const MIN_KEY_BYTES = 32;

export async function importSessionKey(raw: string | undefined): Promise<CryptoKey | null> {
  if (!raw?.trim()) return null;
  const bytes = fromBase64url(raw.trim());
  if (!bytes || bytes.length < MIN_KEY_BYTES) return null;
  return crypto.subtle.importKey("raw", bytes, { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
}

async function mac(key: CryptoKey, text: string): Promise<string> {
  return toHex(await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(text)));
}

export const challengeHash = (key: CryptoKey, token: string) => mac(key, `fw-console-challenge\n${token}`);
export const codeMac = (key: CryptoKey, challenge: string, code: string) => mac(key, `fw-console-code\n${challenge}\n${code}`);
export const sessionHash = (key: CryptoKey, token: string) => mac(key, `fw-console-session\n${token}`);

/** 產生登入碼：crypto 安全亂數 8 個位元組，各取低 5 位元（不得用 Math.random）。 */
export function generateCode(): string {
  return Array.from(randomBytes(CODE_LENGTH), (b) => CODE_ALPHABET[b & 31]).join("");
}

export function displayCode(code: string): string {
  return `${code.slice(0, 4)}-${code.slice(4)}`;
}

/** 輸入正規化：去空白與連字號、轉大寫；不是 8 個登入碼字元回 null。 */
export function normalizeCode(input: unknown): string | null {
  if (typeof input !== "string") return null;
  const s = input.replace(/[\s-]/g, "").toUpperCase();
  return CODE_RE.test(s) ? s : null;
}

/** 常數時間比對兩個十六進位雜湊。 */
export function sameHash(a: string, b: string): boolean {
  const x = new TextEncoder().encode(a);
  const y = new TextEncoder().encode(b);
  if (x.length !== y.length) return false;
  return crypto.subtle.timingSafeEqual(x, y);
}
