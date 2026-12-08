// 推播通道（設計 §6.5）：Telegram Bot API（主）、Resend HTTP API（寄給廠商信箱）。
// 收件者只取 wrangler secret（TELEGRAM_CHAT_ID、VENDOR_ALERT_EMAIL），不接受呼叫端帶入。

import type { ChannelEnv, Runtime } from "./runtime";

export type Channel = "telegram" | "email";
export const CHANNELS: readonly Channel[] = ["telegram", "email"];

/** Telegram 文字上限 4096 字，截到 3500 留給回覆標記（§6.5，技術限制）。 */
export const TELEGRAM_TEXT_LIMIT = 3500;
/** 呼叫 Telegram／Resend 的逾時（§17 技術限制）。 */
export const CHANNEL_TIMEOUT_MS = 10_000;

export type SendResult = { ok: true; ref?: string } | { ok: false; error: string };

export function telegramConfigured(env: ChannelEnv): boolean {
  return !!env.TELEGRAM_BOT_TOKEN?.trim() && !!env.TELEGRAM_CHAT_ID?.trim();
}

export function emailConfigured(env: ChannelEnv): boolean {
  return !!env.RESEND_API_KEY?.trim() && !!env.VENDOR_ALERT_EMAIL?.trim() && !!env.RESEND_FROM?.trim();
}

export async function sendTelegram(
  rt: Runtime,
  env: ChannelEnv,
  msg: { text: string; silent: boolean; replyToMessageId?: string },
): Promise<SendResult> {
  if (!telegramConfigured(env)) return { ok: false, error: "notConfigured" };
  const text = msg.text.length > TELEGRAM_TEXT_LIMIT ? msg.text.slice(0, TELEGRAM_TEXT_LIMIT - 1) + "…" : msg.text;
  const body: Record<string, unknown> = {
    chat_id: env.TELEGRAM_CHAT_ID!.trim(),
    text,
    disable_notification: msg.silent,
    link_preview_options: { is_disabled: true },
  };
  if (msg.replyToMessageId) {
    body.reply_parameters = { message_id: Number(msg.replyToMessageId), allow_sending_without_reply: true };
  }
  try {
    const res = await rt.fetch(`https://api.telegram.org/bot${env.TELEGRAM_BOT_TOKEN!.trim()}/sendMessage`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(CHANNEL_TIMEOUT_MS),
    });
    if (!res.ok) return { ok: false, error: `http${res.status}` };
    const json = (await res.json().catch(() => null)) as { ok?: boolean; result?: { message_id?: number } } | null;
    if (!json?.ok) return { ok: false, error: "badResponse" };
    return { ok: true, ref: json.result?.message_id != null ? String(json.result.message_id) : undefined };
  } catch (e) {
    return { ok: false, error: errorCode(e) };
  }
}

export async function sendEmail(
  rt: Runtime,
  env: ChannelEnv,
  msg: { subject: string; text: string },
): Promise<SendResult> {
  if (!emailConfigured(env)) return { ok: false, error: "notConfigured" };
  try {
    const res = await rt.fetch("https://api.resend.com/emails", {
      method: "POST",
      headers: { "content-type": "application/json", authorization: `Bearer ${env.RESEND_API_KEY!.trim()}` },
      body: JSON.stringify({
        from: env.RESEND_FROM!.trim(),
        to: [env.VENDOR_ALERT_EMAIL!.trim()],
        subject: msg.subject,
        text: msg.text,
      }),
      signal: AbortSignal.timeout(CHANNEL_TIMEOUT_MS),
    });
    if (!res.ok) return { ok: false, error: `http${res.status}` };
    const json = (await res.json().catch(() => null)) as { id?: string } | null;
    return { ok: true, ref: json?.id };
  } catch (e) {
    return { ok: false, error: errorCode(e) };
  }
}

function errorCode(e: unknown): string {
  const name = e instanceof Error ? e.name : "";
  return name === "TimeoutError" || name === "AbortError" ? "timeout" : "network";
}
