// 發版登記（O3 設計 §8.1、O3-T12）：release.yml 建好 GitHub Release 之後，以 HMAC（金鑰編號 release）
// POST fw-ops-ingest 的 /v1/admin/releases。簽法與 shared/ops-center/hmac-cases.json 的向量一致。
// 預發版（x.y.z 後面有後綴）不登記；tag 註解含 [security] 就標「含安全修正」。
// 失敗一律以非 0 結束並寫出原因（不印金鑰與網址的值）；release.yml 這一步 continue-on-error，只留警告、不擋發版。
//
// 用法：node scripts/register-release.mjs <tag> [tag 註解檔]
// 環境變數：OPS_CENTER_RELEASE_KEY（base64url，至少 32 bytes）、OPS_CENTER_INGEST_URL（https://fw-ops-ingest.<子網域>.workers.dev）
import { createHash, createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

const PATH = "/v1/admin/releases";
const STABLE = /^[0-9]+\.[0-9]+\.[0-9]+$/;

export function canonical(keyId, timestamp, method, path, body) {
  const hash = createHash("sha256").update(body, "utf8").digest("hex");
  return ["fw1", keyId, String(timestamp), method, path, hash].join("\n");
}

export function sign(keyB64url, text) {
  return `fw1=${createHmac("sha256", Buffer.from(keyB64url, "base64url")).update(text, "utf8").digest("base64url")}`;
}

/** 由 tag 與註解組出登記內容；預發版回 null（不登記）。 */
export function releaseBody(tag, annotation, publishedUtc, repo) {
  const version = tag.replace(/^v/, "");
  if (!STABLE.test(version)) return null;
  return {
    schema: "fw.release-admin.v1",
    version,
    publishedUtc,
    security: /\[security\]/i.test(annotation ?? ""),
    notesUrl: repo ? `https://github.com/${repo}/releases/tag/${tag}` : null,
  };
}

/** 回 { status: "skipped" | "ok" }，或拋出不含秘密值的錯誤。 */
export async function register({ tag, annotation, env, now = Date.now(), fetchImpl = fetch }) {
  const key = env.OPS_CENTER_RELEASE_KEY?.trim();
  const base = env.OPS_CENTER_INGEST_URL?.trim();
  const missing = [!key && "OPS_CENTER_RELEASE_KEY", !base && "OPS_CENTER_INGEST_URL"].filter(Boolean);
  if (missing.length) throw new Error(`缺少設定：${missing.join("、")}（維運中心沒登記這一版，請到控制台「版本」分頁補登）`);
  if (Buffer.from(key, "base64url").byteLength < 32) throw new Error("OPS_CENTER_RELEASE_KEY 長度不足 32 bytes");
  if (!/^https:\/\//.test(base)) throw new Error("OPS_CENTER_INGEST_URL 必須是 https 網址");
  const body = releaseBody(tag, annotation, new Date(now).toISOString(), env.GITHUB_REPOSITORY);
  if (!body) return { status: "skipped" };
  const text = JSON.stringify(body);
  const ts = Math.floor(now / 1000);
  const res = await fetchImpl(new URL(PATH, base).toString(), {
    method: "POST",
    headers: {
      "content-type": "application/json",
      "x-fw-key-id": "release",
      "x-fw-timestamp": String(ts),
      "x-fw-signature": sign(key, canonical("release", ts, "POST", PATH, text)),
    },
    body: text,
    signal: AbortSignal.timeout(15_000),
  });
  if (!res.ok) {
    const code = await res.json().then((j) => j?.code).catch(() => null);
    throw new Error(`維運中心回 ${res.status}${code ? ` ${code}` : ""}（請到控制台「版本」分頁補登）`);
  }
  return { status: "ok", version: body.version, security: body.security };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [tag, annotationFile] = process.argv.slice(2);
  try {
    if (!tag) throw new Error("用法：node scripts/register-release.mjs <tag> [tag 註解檔]");
    const annotation = annotationFile ? readFileSync(annotationFile, "utf8") : "";
    const r = await register({ tag, annotation, env: process.env });
    console.log(r.status === "skipped" ? `${tag} 是預發版，不登記到維運中心` : `已登記 ${r.version}${r.security ? "（含安全修正）" : ""}`);
  } catch (e) {
    console.error(e.message);
    process.exit(1);
  }
}
