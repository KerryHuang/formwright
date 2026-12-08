// 部署前檢查必要的 GitHub secrets 都有值：缺任何一個就失敗並列出名稱（不印值），不用預設值、不跳過。
// 用法：node scripts/check-secrets.mjs NAME1 NAME2 …（值從環境變數讀）
import { fileURLToPath } from "node:url";

export function missingSecrets(names, env) {
  if (names.length === 0) throw new Error("沒有指定要檢查的 secret 名稱");
  return names.filter((n) => !env[n] || !String(env[n]).trim());
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  try {
    const missing = missingSecrets(process.argv.slice(2), process.env);
    if (missing.length) {
      console.error(`缺少必要的 GitHub secrets：${missing.join("、")}`);
      process.exit(1);
    }
    console.log(`必要的 secrets 都有值（${process.argv.length - 2} 項）`);
  } catch (e) {
    console.error(e.message);
    process.exit(1);
  }
}
