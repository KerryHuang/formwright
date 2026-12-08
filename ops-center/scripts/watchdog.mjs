// GitHub 看門狗（設計 §6.6、O3-T6）：打 fw-ops-ingest 的 GET /health，失敗就從 GitHub 直接呼叫 Telegram（不經 Cloudflare）。
// 去重：只在「上次成功、這次失敗」推「沒有回應」、「上次失敗、這次成功」推「恢復」；這次失敗時 job 以失敗結束。
// 環境變數：HEALTH_URL（空＝取不到網址，算失敗）、PREVIOUS（上一次完成的結論：success／failure／其他）、
//          TELEGRAM_BOT_TOKEN、TELEGRAM_CHAT_ID、RUN_URL（選填，附在訊息裡）
import { fileURLToPath } from "node:url";

/** 健康端點逾時（技術限制）。 */
export const HEALTH_TIMEOUT_MS = 15_000;

export async function checkHealth(fetchFn, url) {
  if (!url) return { ok: false, reason: "取不到維運中心網址" };
  try {
    const res = await fetchFn(url, { signal: AbortSignal.timeout(HEALTH_TIMEOUT_MS), redirect: "manual" });
    const body = await res.json().catch(() => null);
    if (res.status === 200 && body?.status === "ok") return { ok: true, reason: "ok" };
    return { ok: false, reason: `HTTP ${res.status}${body?.status ? `，status=${body.status}` : ""}` };
  } catch (e) {
    return { ok: false, reason: e?.name === "TimeoutError" ? "逾時" : "連線失敗" };
  }
}

/** 回 "down"、"up" 或 null（不推）。上一次結論只認 failure 是「掛著」；沒有紀錄或其他結論都當成正常。 */
export function decide(previous, ok) {
  const wasDown = previous === "failure";
  if (!ok && !wasDown) return "down";
  if (ok && wasDown) return "up";
  return null;
}

export function message(kind, reason, runUrl) {
  const link = runUrl ? `\n${runUrl}` : "";
  return kind === "down"
    ? `🚨 維運中心沒有回應（GitHub 看門狗）\n原因：${reason}${link}`
    : `✅ 維運中心恢復（GitHub 看門狗）${link}`;
}

export async function sendTelegram(fetchFn, token, chatId, text) {
  if (!token || !chatId) throw new Error("缺少 TELEGRAM_BOT_TOKEN 或 TELEGRAM_CHAT_ID");
  const res = await fetchFn(`https://api.telegram.org/bot${token}/sendMessage`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ chat_id: chatId, text }),
    signal: AbortSignal.timeout(HEALTH_TIMEOUT_MS),
  });
  if (!res.ok) throw new Error(`Telegram 回 HTTP ${res.status}`);
}

export async function run(env, fetchFn) {
  const health = await checkHealth(fetchFn, env.HEALTH_URL);
  const kind = decide(env.PREVIOUS ?? "", health.ok);
  if (kind) await sendTelegram(fetchFn, env.TELEGRAM_BOT_TOKEN, env.TELEGRAM_CHAT_ID, message(kind, health.reason, env.RUN_URL));
  return { ...health, notified: kind };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  try {
    const r = await run(process.env, fetch);
    console.log(`健康檢查：${r.ok ? "正常" : `失敗（${r.reason}）`}；推播：${r.notified ?? "無"}`);
    if (!r.ok) process.exit(1);
  } catch (e) {
    console.error(e.message);
    process.exit(1);
  }
}
