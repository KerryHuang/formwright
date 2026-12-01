import { defineConfig, devices } from '@playwright/test';

// 只打本機起的站台。案例會改資料，所以每次執行用全新資料庫、單一 worker、不重試。
const baseURL = `http://127.0.0.1:${process.env.E2E_PORT || '5181'}`;

export default defineConfig({
  testDir: './tests',
  workers: 1,
  retries: 0,
  // 遺留的 test.only 會讓關卡只跑一條就通過；本機只跑單條用檔名或 --grep
  forbidOnly: true,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  reporter: process.env.CI ? [['list'], ['html', { open: 'never' }]] : 'list',
  use: {
    ...devices['Desktop Chrome'],
    viewport: { width: 1366, height: 768 },
    baseURL,
    locale: 'zh-TW',
    timezoneId: 'Asia/Taipei',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
  // 埠已經有人在聽就直接失敗：沿用別人的站台等於打到別人的資料庫
  webServer: {
    command: 'bash serve.sh',
    url: `${baseURL}/api/health`,
    reuseExistingServer: false,
    // 含 Demo 資料產生（實測本機約 1 分鐘、CI runner 約 2 分半鐘）；留大餘裕，卡住才會碰到
    timeout: 900_000,
    stderr: 'pipe',
  },
});
