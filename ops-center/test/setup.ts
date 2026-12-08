import { applyD1Migrations, reset } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { beforeEach } from "vitest";

// 每個測試都從空的 ops_core、ops_anon 開始（同一檔的測試預設共用儲存）
beforeEach(async () => {
  await reset();
  await applyD1Migrations(env.DB, env.TEST_MIGRATIONS);
  await applyD1Migrations(env.ANON, env.TEST_ANON_MIGRATIONS);
});
