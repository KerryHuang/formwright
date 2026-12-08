// 執行期相依：時間、對外 fetch、等待。正式環境用真的，測試注入替身（手動時鐘、假的 Telegram／Resend）。

export interface Runtime {
  now(): number;
  fetch(input: string, init?: RequestInit): Promise<Response>;
  sleep(ms: number): Promise<void>;
}

export const realRuntime: Runtime = {
  now: () => Date.now(),
  fetch: (input, init) => fetch(input, init),
  sleep: (ms) => new Promise((r) => setTimeout(r, ms)),
};

/** 推播通道用到的 wrangler secret 與部署設定（ingest、console 都可能有）。 */
export interface ChannelEnv {
  TELEGRAM_BOT_TOKEN?: string;
  TELEGRAM_CHAT_ID?: string;
  RESEND_API_KEY?: string;
  VENDOR_ALERT_EMAIL?: string;
  RESEND_FROM?: string;
  CONSOLE_URL?: string;
}
