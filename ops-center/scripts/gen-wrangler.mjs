// 由 wrangler.example.jsonc 產生 wrangler.jsonc：把 <名稱> 換成環境變數的值。
// 任何一個佔位符沒有對應的環境變數就失敗（列出名稱），不留預設值；CONSOLE_URL 例外可以是空字串（推播只是少一個連結）。
// 用法：node scripts/gen-wrangler.mjs [範例檔] [輸出檔]
import { readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

export const OPTIONAL = new Set(["CONSOLE_URL"]);

export function fill(template, env) {
  const names = [...new Set([...template.matchAll(/<([A-Z0-9_]+)>/g)].map((m) => m[1]))];
  const missing = names.filter((n) => env[n] === undefined || (env[n] === "" && !OPTIONAL.has(n)));
  if (missing.length) throw new Error(`缺少設定值：${missing.join("、")}`);
  return template.replace(/<([A-Z0-9_]+)>/g, (_, n) => {
    const v = env[n];
    if (/["\\\n]/.test(v)) throw new Error(`設定值含不允許的字元：${n}`);
    return v;
  });
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [src = "wrangler.example.jsonc", out = "wrangler.jsonc"] = process.argv.slice(2);
  try {
    writeFileSync(out, fill(readFileSync(src, "utf8"), process.env), { mode: 0o600 });
    console.log(`已產生 ${out}`);
  } catch (e) {
    console.error(e.message);
    process.exit(1);
  }
}
