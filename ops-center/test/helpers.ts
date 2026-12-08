// 測試替身：手動時鐘、可程式化的對外 fetch（Telegram、Resend、探測目標都不打真的網路）、會計算寫入列數的 Db。
import { env } from "cloudflare:workers";
import { Db } from "../src/shared/db";
import type { Runtime } from "../src/shared/runtime";

export interface Call {
  url: string;
  method: string;
  headers: Record<string, string>;
  body: unknown;
}

export type Handler = (call: Call) => Response | Promise<Response>;

export class FakeNet {
  calls: Call[] = [];
  private handlers: { match: (url: string) => boolean; handle: Handler }[] = [];

  on(match: string | RegExp | ((url: string) => boolean), handle: Handler): this {
    const m = typeof match === "function" ? match : typeof match === "string" ? (u: string) => u.startsWith(match) : (u: string) => match.test(u);
    this.handlers.unshift({ match: m, handle });
    return this;
  }

  telegram(): Call[] {
    return this.calls.filter((c) => c.url.startsWith("https://api.telegram.org/"));
  }

  emails(): Call[] {
    return this.calls.filter((c) => c.url === "https://api.resend.com/emails");
  }

  fetch = async (input: string, init?: RequestInit): Promise<Response> => {
    const headers: Record<string, string> = {};
    new Headers(init?.headers).forEach((v, k) => (headers[k] = v));
    let body: unknown = undefined;
    if (typeof init?.body === "string") {
      try {
        body = JSON.parse(init.body);
      } catch {
        body = init.body;
      }
    }
    const call = { url: input, method: init?.method ?? "GET", headers, body };
    this.calls.push(call);
    const h = this.handlers.find((x) => x.match(input));
    if (!h) throw new TypeError(`network: 沒有替身處理 ${input}`);
    return h.handle(call);
  };
}

/** Telegram 替身：成功並回遞增的 message_id。 */
export function telegramOk(net: FakeNet): FakeNet {
  let id = 100;
  return net.on("https://api.telegram.org/", () => Response.json({ ok: true, result: { message_id: ++id } }));
}

export function telegramFail(net: FakeNet, status = 500): FakeNet {
  return net.on("https://api.telegram.org/", () => new Response("boom", { status }));
}

export function resendOk(net: FakeNet): FakeNet {
  let id = 0;
  return net.on("https://api.resend.com/", () => Response.json({ id: `em-${++id}` }));
}

export class Clock {
  constructor(public t: number) {}
  advance(ms: number): void {
    this.t += ms;
  }
}

export function runtime(clock: Clock, net: FakeNet, opts: { sleepAdvances?: boolean } = {}): Runtime & { sleeps: number[] } {
  const sleeps: number[] = [];
  return {
    now: () => clock.t,
    fetch: net.fetch,
    sleep: async (ms) => {
      sleeps.push(ms);
      if (opts.sleepAdvances !== false) clock.advance(ms);
    },
    sleeps,
  };
}

export function countingDb(): { db: Db; writes: () => number; log: string[] } {
  let n = 0;
  const log: string[] = [];
  const db = new Db(env.DB, (changes, sql) => {
    n += changes;
    log.push(`${changes} ${sql.trim().split(/\s+/).slice(0, 3).join(" ")}`);
  });
  return { db, writes: () => n, log };
}

export const CHANNEL_ENV = {
  TELEGRAM_BOT_TOKEN: "123:fake-token",
  TELEGRAM_CHAT_ID: "4242",
  RESEND_API_KEY: "re_fake",
  VENDOR_ALERT_EMAIL: "vendor@example.com",
  RESEND_FROM: "Ops <ops@example.com>",
  CONSOLE_URL: "https://console.example.workers.dev",
};

export async function addTarget(
  db: Db,
  t: { id: string; url?: string; interval?: number | null; state?: string; since?: string | null; created?: string },
): Promise<void> {
  await db.run(
    `INSERT INTO probe_target (id, name, url, interval_minutes, enabled, state, state_since_utc, created_utc) VALUES (?, ?, ?, ?, 1, ?, ?, ?)`,
    t.id, t.id === "demo" ? "Demo" : t.id, t.url ?? `https://${t.id}.example.com/api/health/ready`, t.interval ?? null,
    t.state ?? "up", t.since ?? null, t.created ?? "2026-01-01T00:00:00.000Z",
  );
}

export async function rows<T>(sql: string, ...params: (string | number | null)[]): Promise<T[]> {
  return new Db(env.DB).all<T>(sql, ...params);
}

export const ready = () => Response.json({ status: "ready" });

/** ops_anon 的 Db（o3b）。 */
export const anonDb = () => new Db(env.ANON);
