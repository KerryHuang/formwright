// 依名稱找 D1 資料庫 ID；找不到就建立再找（主控裁決：資料庫 ID 不存 GitHub secret，設計 §11 第 6 項）。
// 用法：node scripts/d1-id.mjs ops_core   → stdout 只印 ID
// 需要環境變數 CLOUDFLARE_ACCOUNT_ID、CLOUDFLARE_API_TOKEN（wrangler 自己讀）。
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";

/** 從 `wrangler d1 list --json` 的輸出找同名資料庫的 uuid；格式不對就丟錯，名稱重複也丟錯（不猜）。 */
export function pickId(listJson, name) {
  let list;
  try {
    list = JSON.parse(listJson);
  } catch {
    throw new Error("wrangler d1 list --json 的輸出不是 JSON");
  }
  if (!Array.isArray(list)) throw new Error("wrangler d1 list --json 的輸出不是陣列");
  const hits = list.filter((d) => d && d.name === name);
  if (hits.length > 1) throw new Error(`有 ${hits.length} 個同名的 D1 資料庫：${name}`);
  if (hits.length === 0) return null;
  const id = hits[0].uuid;
  if (typeof id !== "string" || !/^[0-9a-f-]{36}$/i.test(id)) throw new Error(`D1 資料庫 ${name} 的 uuid 格式不對`);
  return id;
}

function wrangler(args) {
  return execFileSync("npx", ["wrangler", ...args], { encoding: "utf8", stdio: ["ignore", "pipe", "inherit"] });
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const name = process.argv[2];
  try {
    if (!name || !/^[a-z0-9_]+$/.test(name)) throw new Error("用法：node scripts/d1-id.mjs <資料庫名稱>");
    let id = pickId(wrangler(["d1", "list", "--json"]), name);
    if (!id) {
      console.error(`找不到 D1 資料庫 ${name}，建立中`);
      wrangler(["d1", "create", name]);
      id = pickId(wrangler(["d1", "list", "--json"]), name);
      if (!id) throw new Error(`建立後仍找不到 D1 資料庫 ${name}`);
    }
    process.stdout.write(id);
  } catch (e) {
    console.error(e.message);
    process.exit(1);
  }
}
