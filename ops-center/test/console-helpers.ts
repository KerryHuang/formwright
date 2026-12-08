import { env } from "cloudflare:workers";
import { handleConsole, type ConsoleEnv } from "../src/console/index";
import { Db } from "../src/shared/db";
import { base64url } from "../src/shared/util";
import { CHANNEL_ENV, Clock, countingDb, FakeNet, runtime, telegramOk } from "./helpers";

export const ORIGIN = "https://fw-ops-console.example.workers.dev";
export const KEY_A = base64url(new Uint8Array(32).map((_, i) => i + 1));
export const KEY_B = base64url(new Uint8Array(32).map((_, i) => 200 - i));

export interface CallOpts {
  cookie?: string | null;
  body?: unknown;
  csrf?: boolean;
  origin?: string | null;
  rawBody?: string;
}

export function consoleHarness(opts: { env?: Partial<ConsoleEnv>; start?: number; net?: FakeNet } = {}) {
  const clock = new Clock(opts.start ?? Date.UTC(2026, 11, 8, 9, 0, 0));
  const net = opts.net ?? telegramOk(new FakeNet());
  const rt = runtime(clock, net);
  const counting = countingDb();
  const pending: Promise<unknown>[] = [];
  let consoleEnv: ConsoleEnv = {
    DB: env.DB,
    ANON: env.ANON,
    TELEGRAM_BOT_TOKEN: CHANNEL_ENV.TELEGRAM_BOT_TOKEN,
    TELEGRAM_CHAT_ID: CHANNEL_ENV.TELEGRAM_CHAT_ID,
    CONSOLE_SESSION_KEY: KEY_A,
    ...opts.env,
  };

  async function call(method: string, path: string, o: CallOpts = {}): Promise<Response> {
    const headers = new Headers();
    if (o.csrf !== false && method !== "GET" && method !== "HEAD") headers.set("x-fw-console", "1");
    if (o.origin) headers.set("origin", o.origin);
    if (o.cookie) headers.set("cookie", o.cookie);
    let body: string | undefined;
    if (o.rawBody !== undefined) body = o.rawBody;
    else if (o.body !== undefined) {
      body = JSON.stringify(o.body);
      headers.set("content-type", "application/json");
    }
    const res = await handleConsole(new Request(`${ORIGIN}${path}`, { method, headers, body }), consoleEnv, {
      db: counting.db, anon: new Db(env.ANON), rt, waitUntil: (p) => pending.push(p),
    });
    await settle();
    return res;
  }

  async function settle(): Promise<void> {
    while (pending.length) await pending.shift();
  }

  /** 要碼並從 Telegram 替身取出碼；回挑戰 cookie 與碼。 */
  async function requestCode(): Promise<{ res: Response; cookie: string | null; code: string | null }> {
    const before = net.telegram().length;
    const res = await call("POST", "/api/login/code", { body: {} });
    const sent = net.telegram().slice(before).map((c) => (c.body as { text: string }).text).find((t) => t.includes("登入碼"));
    const code = sent ? /([0-9A-Z]{4}-[0-9A-Z]{4})/.exec(sent)?.[1] ?? null : null;
    return { res, cookie: cookieFrom(res, "__Host-fw_login"), code };
  }

  async function login(): Promise<string> {
    const { cookie, code } = await requestCode();
    const res = await call("POST", "/api/login/verify", { cookie, body: { code } });
    if (res.status !== 204) throw new Error(`login failed ${res.status} ${await res.text()}`);
    clock.advance(61_000); // 下一次要碼不撞最短間隔
    return cookieFrom(res, "__Host-fw_console")!;
  }

  return {
    clock, net, rt, ...counting, call, settle, requestCode, login,
    setEnv: (patch: Partial<ConsoleEnv>) => { consoleEnv = { ...consoleEnv, ...patch }; },
  };
}

/** 從 Set-Cookie 取出「名稱=值」，值為空（清除）回 null。 */
export function cookieFrom(res: Response, name: string): string | null {
  for (const sc of res.headers.getSetCookie()) {
    const [pair] = sc.split(";");
    const [k, v] = pair!.split("=");
    if (k === name) return v ? `${name}=${v}` : null;
  }
  return null;
}

export function setCookieHeader(res: Response, name: string): string | undefined {
  return res.headers.getSetCookie().find((sc) => sc.startsWith(`${name}=`));
}
