// GitHub 看門狗（設計 §6.6、O3-T6）：打 fw-ops-ingest 的 GET /health，失敗就從 GitHub 直接呼叫 Telegram（不經 Cloudflare）。
// 去重看「告警是否已送達」，不看上一次 job 的成敗：健康判定與告警狀態分開保存。
//   告警狀態 alerted＝down（「沒有回應」已送達、還沒送出「恢復」）或 none。
//   失敗且 none → 推「沒有回應」，送達才改成 down；成功且 down → 推「恢復」，送達才改成 none。
//   推播失敗時狀態不變，下一輪重試。健康失敗或推播失敗時 job 以失敗結束。
// 環境變數：HEALTH_URL（空＝取不到網址，算失敗）、STATE_FILE（告警狀態檔，讀上一輪、寫這一輪；讀不到當 none）、
//          TELEGRAM_BOT_TOKEN、TELEGRAM_CHAT_ID、RUN_URL（選填，附在訊息裡）
import { readFileSync, writeFileSync } from "node:fs";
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

/** 回 "down"、"up" 或 null（不推）。alerted 只認 "down" 是「已告警」；其他值都當成未告警。 */
export function decide(alerted, ok) {
  const wasAlerted = alerted === "down";
  if (!ok && !wasAlerted) return "down";
  if (ok && wasAlerted) return "up";
  return null;
}

/** 狀態檔內容 → "down"／"none"；讀不到或壞掉當 none（最多多推一次「沒有回應」，不會漏報）。 */
export function readState(text) {
  try {
    return JSON.parse(text ?? "")?.alerted === "down" ? "down" : "none";
  } catch {
    return "none";
  }
}

export function stateJson(alerted) {
  return JSON.stringify({ alerted: alerted === "down" ? "down" : "none" });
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

/** env.ALERTED＝上一輪的告警狀態。回 { ok, reason, notified（實際送達的種類或 null）, alerted（這一輪之後的狀態）, sendError }。 */
export async function run(env, fetchFn) {
  const previous = env.ALERTED === "down" ? "down" : "none";
  const health = await checkHealth(fetchFn, env.HEALTH_URL);
  const kind = decide(previous, health.ok);
  if (!kind) return { ...health, notified: null, alerted: previous, sendError: null };
  try {
    await sendTelegram(fetchFn, env.TELEGRAM_BOT_TOKEN, env.TELEGRAM_CHAT_ID, message(kind, health.reason, env.RUN_URL));
  } catch (e) {
    return { ...health, notified: null, alerted: previous, sendError: e?.message ?? String(e) };
  }
  return { ...health, notified: kind, alerted: kind === "down" ? "down" : "none", sendError: null };
}

function readFileOrNull(path) {
  try {
    return readFileSync(path, "utf8");
  } catch {
    return null;
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const stateFile = process.env.STATE_FILE;
  const alerted = readState(stateFile ? readFileOrNull(stateFile) : null);
  const r = await run({ ...process.env, ALERTED: alerted }, fetch);
  if (stateFile) writeFileSync(stateFile, stateJson(r.alerted));
  console.log(`健康檢查：${r.ok ? "正常" : `失敗（${r.reason}）`}；上一輪告警狀態：${alerted}；推播：${r.notified ?? "無"}；告警狀態：${r.alerted}`);
  if (r.sendError) console.error(`推播失敗，下一輪重試：${r.sendError}`);
  if (!r.ok || r.sendError) process.exit(1);
}
