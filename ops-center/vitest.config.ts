import path from "node:path";
import { cloudflareTest, readD1Migrations } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

// 三個測試專案：workers 在 Workers 執行環境（本機 D1）跑維運中心程式；
// scripts 用 node 跑部署與看門狗腳本（GitHub Actions 上執行的那幾支）；console-ui 用 node 跑控制台畫面的純邏輯。
// 不讀 wrangler.jsonc（部署時才由 secrets 產生、不進 repo），測試用的 binding 全部寫在這裡。
export default defineConfig({
  test: {
    projects: [
      {
        plugins: [
          cloudflareTest(async () => ({
            remoteBindings: false,
            miniflare: {
              compatibilityDate: "2026-12-01",
              d1Databases: ["DB", "ANON"],
              bindings: {
                TEST_MIGRATIONS: await readD1Migrations(path.join(import.meta.dirname, "migrations/core")),
                TEST_ANON_MIGRATIONS: await readD1Migrations(path.join(import.meta.dirname, "migrations/anon")),
              },
            },
          })),
        ],
        test: {
          name: "workers",
          include: ["test/**/*.test.ts"],
          setupFiles: ["./test/setup.ts"],
        },
      },
      {
        test: {
          name: "scripts",
          include: ["scripts/**/*.test.mjs"],
          environment: "node",
        },
      },
      {
        test: {
          name: "console-ui",
          include: ["console-ui/src/**/*.test.ts"],
          environment: "node",
        },
      },
    ],
  },
});
