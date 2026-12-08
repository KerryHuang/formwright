import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { handleConsole } from "../src/console/index";
import { Db } from "../src/shared/db";
import { HOUR, MINUTE, toHex } from "../src/shared/util";
import { consoleHarness, cookieFrom, KEY_A, KEY_B, ORIGIN, setCookieHeader } from "./console-helpers";
import { FakeNet, resendOk, rows, telegramFail } from "./helpers";

type Json = Record<string, unknown>;
const audits = async () => (await rows<{ action: string; actor: string; session_ref: string | null; summary: string | null }>(
  `SELECT action, actor, session_ref, summary FROM console_audit ORDER BY id`,
));
const wrongCode = (code: string) => (code[0] === "0" ? "1" : "0") + code.slice(1);

describe("控制台登入（§13.2）", () => {
  it("O3-AC39 登入成功：碼只送固定聊天、body 夾帶的收件者被忽略；cookie 屬性；只存 HMAC；稽核與靜音通知", async () => {
    const h = consoleHarness();
    const res = await h.call("POST", "/api/login/code", { body: { chat_id: "999", email: "x@example.com" } });
    expect(res.status).toBe(202);
    const body = (await res.json()) as Json;
    expect(body.sent).toBe("telegram");
    expect(typeof body.expiresUtc).toBe("string");
    const loginCookie = setCookieHeader(res, "__Host-fw_login")!;
    expect(loginCookie).toMatch(/HttpOnly; Secure; SameSite=Strict; Path=\/; Max-Age=300$/);
    const tg = h.net.telegram();
    expect(tg).toHaveLength(1);
    const msg = tg[0]!.body as { chat_id: string; text: string; disable_notification: boolean };
    expect(msg.chat_id).toBe("4242");
    expect(msg.disable_notification).toBe(false);
    const code = /([0-9A-Z]{4}-[0-9A-Z]{4})/.exec(msg.text)![1]!;
    const plain = code.replace("-", "");
    expect(JSON.stringify(body)).not.toContain(plain);

    const [login] = await rows<{ code_mac: string; challenge_hash: string }>(`SELECT code_mac, challenge_hash FROM console_login`);
    const sha = toHex(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(plain)));
    expect(login!.code_mac).not.toBe(sha);
    expect(login!.code_mac).not.toContain(plain);
    expect(login!.challenge_hash).not.toBe(cookieFrom(res, "__Host-fw_login")!.split("=")[1]);

    // 小寫加空白輸入
    const input = ` ${code.toLowerCase().replace("-", " ")} `;
    const v = await h.call("POST", "/api/login/verify", { cookie: cookieFrom(res, "__Host-fw_login"), body: { code: input } });
    expect(v.status).toBe(204);
    const sc = setCookieHeader(v, "__Host-fw_console")!;
    expect(sc).toMatch(/^__Host-fw_console=[A-Za-z0-9_-]{43}; HttpOnly; Secure; SameSite=Strict; Path=\/; Max-Age=86400$/);
    expect(sc).not.toMatch(/Domain/i);
    expect(setCookieHeader(v, "__Host-fw_login")).toMatch(/Max-Age=0/);
    const sessionCookie = cookieFrom(v, "__Host-fw_console")!;
    const [sess] = await rows<{ id_hash: string }>(`SELECT id_hash FROM console_session`);
    expect(sess!.id_hash).not.toBe(sessionCookie.split("=")[1]);

    const a = await audits();
    expect(a.map((x) => x.action)).toEqual(["login.codeRequested", "login.success"]);
    expect(a[1]).toMatchObject({ actor: "vendor" });
    expect(a[1]!.session_ref).toMatch(/^[0-9a-f]{8}$/);
    expect(JSON.stringify(a)).not.toContain(plain);
    const after = h.net.telegram().slice(1);
    expect(after).toHaveLength(1);
    expect(after[0]!.body).toMatchObject({ disable_notification: true });
    expect((after[0]!.body as { text: string }).text).toContain(`控制台已登入（session ${a[1]!.session_ref}）`);
    // 推播佇列也不含碼
    expect(JSON.stringify(await rows(`SELECT * FROM notify_outbox`))).not.toContain(plain);

    const o = await h.call("GET", "/api/overview", { cookie: sessionCookie });
    expect(o.status).toBe(200);
  });

  it("O3-AC40 錯碼 5 次作廢（一般推播）、之後正確碼也 401；並行 10 個錯碼 attempts 不超過 5；格式錯 400 不扣次數", async () => {
    const h = consoleHarness();
    const { cookie, code } = await h.requestCode();
    for (let i = 0; i < 5; i++) {
      const r = await h.call("POST", "/api/login/verify", { cookie, body: { code: wrongCode(code!) } });
      expect(r.status).toBe(401);
      expect(await r.json()).toEqual({ code: "codeInvalid" });
    }
    const [l] = await rows<{ state: string; attempts: number }>(`SELECT state, attempts FROM console_login`);
    expect(l).toEqual({ state: "voided", attempts: 5 });
    const a = await audits();
    expect(a.filter((x) => x.action === "login.failed")).toHaveLength(5);
    expect(a.filter((x) => x.action === "login.codeVoided")).toHaveLength(1);
    const voidMsg = h.net.telegram().map((c) => c.body as { text: string; disable_notification: boolean }).find((b) => b.text.includes("已作廢"));
    expect(voidMsg?.disable_notification).toBe(false);
    expect((await h.call("POST", "/api/login/verify", { cookie, body: { code } })).status).toBe(401);

    // 並行
    h.clock.advance(61_000);
    const second = await h.requestCode();
    const results = await Promise.all(
      Array.from({ length: 10 }, () => h.call("POST", "/api/login/verify", { cookie: second.cookie, body: { code: wrongCode(second.code!) } })),
    );
    expect(results.every((r) => r.status === 401)).toBe(true);
    const [l2] = await rows<{ attempts: number }>(`SELECT attempts FROM console_login WHERE state = 'voided' ORDER BY created_utc DESC`);
    expect(l2!.attempts).toBe(5);

    // 格式錯
    h.clock.advance(61_000);
    const third = await h.requestCode();
    const f = await h.call("POST", "/api/login/verify", { cookie: third.cookie, body: { code: "ABC" } });
    expect(f.status).toBe(400);
    expect(await f.json()).toEqual({ code: "codeFormat" });
    const [l3] = await rows<{ attempts: number }>(`SELECT attempts FROM console_login WHERE state = 'pending'`);
    expect(l3!.attempts).toBe(0);
  });

  it("O3-AC41 登入碼過期：5 分 1 秒後 401（稽核 expired）；有效期改 10 分鐘後 6 分鐘仍可登入、Max-Age 600", async () => {
    const h = consoleHarness();
    const first = await h.requestCode();
    h.clock.advance(5 * MINUTE + 1000);
    expect((await h.call("POST", "/api/login/verify", { cookie: first.cookie, body: { code: first.code } })).status).toBe(401);
    expect((await audits()).at(-1)).toMatchObject({ action: "login.failed", summary: "expired" });

    await new Db(env.DB).run(`INSERT INTO setting (key, value, updated_utc) VALUES ('console.loginCodeTtlMinutes', '10', 'x')`);
    const second = await h.requestCode();
    expect(setCookieHeader(second.res, "__Host-fw_login")).toMatch(/Max-Age=600$/);
    h.clock.advance(6 * MINUTE);
    expect((await h.call("POST", "/api/login/verify", { cookie: second.cookie, body: { code: second.code } })).status).toBe(204);
  });

  it("O3-AC42 重放與換挑戰", async () => {
    const h = consoleHarness();
    // (a) 成功過的碼再驗一次
    const a = await h.requestCode();
    expect((await h.call("POST", "/api/login/verify", { cookie: a.cookie, body: { code: a.code } })).status).toBe(204);
    expect((await h.call("POST", "/api/login/verify", { cookie: a.cookie, body: { code: a.code } })).status).toBe(401);
    // (b) 並行兩個正確碼：恰好一個 204
    h.clock.advance(61_000);
    const b = await h.requestCode();
    const sessionsBefore = (await rows(`SELECT * FROM console_session`)).length;
    const both = await Promise.all([0, 1].map(() => h.call("POST", "/api/login/verify", { cookie: b.cookie, body: { code: b.code } })));
    expect(both.map((r) => r.status).sort()).toEqual([204, 401]);
    expect((await rows(`SELECT * FROM console_session`)).length).toBe(sessionsBefore + 1);
    // (c) A 的碼配 B 的挑戰
    h.clock.advance(61_000);
    const ca = await h.requestCode();
    h.clock.advance(61_000);
    const cb = await h.requestCode();
    expect((await h.call("POST", "/api/login/verify", { cookie: cb.cookie, body: { code: ca.code } })).status).toBe(401);
    // (d) 第二組發出後第一組作廢（前面已用掉 4 組，先避開每小時上限）
    h.clock.advance(HOUR);
    const d1 = await h.requestCode();
    h.clock.advance(61_000);
    await h.requestCode();
    expect((await h.call("POST", "/api/login/verify", { cookie: d1.cookie, body: { code: d1.code } })).status).toBe(401);
    expect((await audits()).at(-1)).toMatchObject({ summary: "superseded" });
  });

  it("O3-AC43 發碼頻率與每小時上限；並行只成功一個；已登入的 session 不受影響", async () => {
    const h = consoleHarness();
    const session = await h.login(); // 用掉第 1 組，時鐘前進 61 秒
    const db = new Db(env.DB);
    const count = async () => (await db.all(`SELECT * FROM console_login`)).length;

    const r2 = await h.requestCode(); // 第 2 組
    expect(r2.res.status).toBe(202);
    const tooSoon = await h.call("POST", "/api/login/code", { body: {} });
    expect(tooSoon.status).toBe(429);
    expect(await tooSoon.json()).toEqual({ code: "codeTooSoon" });
    expect(Number(tooSoon.headers.get("retry-after"))).toBeGreaterThan(0);
    expect(await count()).toBe(2);

    for (let i = 3; i <= 5; i++) {
      h.clock.advance(61_000);
      expect((await h.call("POST", "/api/login/code", { body: {} })).status).toBe(202);
    }
    h.clock.advance(61_000);
    const limited = await h.call("POST", "/api/login/code", { body: {} });
    expect(limited.status).toBe(429);
    expect(await limited.json()).toEqual({ code: "codeHourlyLimit" });
    // 第一組在 61 秒前＋4×61 秒前建立：Retry-After 到它滿 60 分鐘
    expect(Number(limited.headers.get("retry-after"))).toBe(3600 - 5 * 61);
    h.clock.advance(61_000);
    expect((await h.call("POST", "/api/login/code", { body: {} })).status).toBe(429);
    expect((await audits()).filter((a) => a.action === "login.rateLimited")).toHaveLength(1);
    const limitMsgs = h.net.telegram().map((c) => c.body as { text: string; disable_notification: boolean }).filter((b) => b.text.includes("每小時上限"));
    expect(limitMsgs).toHaveLength(1);
    expect(limitMsgs[0]!.disable_notification).toBe(false);
    expect(await count()).toBe(5);

    expect((await h.call("GET", "/api/overview", { cookie: session })).status).toBe(200);

  });

  it("O3-AC43 並行要碼：同一時間兩個請求恰好一個成功", async () => {
    const h = consoleHarness();
    const both = await Promise.all([0, 1].map(() => h.call("POST", "/api/login/code", { body: {} })));
    expect(both.map((r) => r.status).sort()).toEqual([202, 429]);
    expect(await rows(`SELECT * FROM console_login`)).toHaveLength(1);
  });

  it("O3-AC44 設定不全 fail closed：登入端點 503、不呼叫 Telegram、不寫 console_login；/api/overview 401", async () => {
    const base = consoleHarness();
    const session = await base.login();
    const telegramBefore = base.net.telegram().length;
    const variants = [
      { TELEGRAM_BOT_TOKEN: "" },
      { TELEGRAM_CHAT_ID: "" },
      { CONSOLE_SESSION_KEY: "" },
      { CONSOLE_SESSION_KEY: "AAAAAAAAAAAAAAAAAAAAAA" }, // 16 位元組
    ];
    const loginRows = (await rows(`SELECT * FROM console_login`)).length;
    for (const v of variants) {
      base.setEnv({ TELEGRAM_BOT_TOKEN: "123:fake-token", TELEGRAM_CHAT_ID: "4242", CONSOLE_SESSION_KEY: KEY_A, ...v });
      for (const path of ["/api/login/code", "/api/login/verify"]) {
        const r = await base.call("POST", path, { body: { code: "ABCD-EFGH" } });
        expect(r.status, `${JSON.stringify(v)} ${path}`).toBe(503);
        expect(await r.json()).toEqual({ code: "loginNotConfigured" });
      }
      expect((await base.call("GET", "/api/overview", { cookie: session })).status).toBe(401);
    }
    expect(base.net.telegram().length).toBe(telegramBefore);
    expect((await rows(`SELECT * FROM console_login`)).length).toBe(loginRows);

    // 廠商設定的 D1 讀取丟錯：要碼 503
    const broken = new Proxy(env.DB, {
      get(target, prop) {
        if (prop === "prepare") return (sql: string) => {
          if (/FROM setting/.test(sql)) throw new Error("D1 read failed");
          return target.prepare(sql);
        };
        const v = Reflect.get(target, prop);
        return typeof v === "function" ? v.bind(target) : v;
      },
    });
    const net = new FakeNet();
    const r = await handleConsole(
      new Request(`${ORIGIN}/api/login/code`, { method: "POST", headers: { "x-fw-console": "1" } }),
      { DB: broken, ANON: broken, TELEGRAM_BOT_TOKEN: "t", TELEGRAM_CHAT_ID: "1", CONSOLE_SESSION_KEY: KEY_A },
      { db: new Db(broken), anon: new Db(broken), rt: { now: () => Date.now(), fetch: net.fetch, sleep: async () => {} }, waitUntil: () => {} },
    );
    expect(r.status).toBe(503);
    expect(net.calls).toHaveLength(0);
  });

  it("O3-AC45 CSRF：沒有標頭或 Origin 不符 403 且沒有寫入；正確的成功；OPTIONS 沒有 CORS 標頭", async () => {
    const h = consoleHarness();
    const session = await h.login();
    const writesBefore = h.writes();
    for (const [path, body] of [["/api/settings/probe.timeoutMs", { value: 5000 }], ["/api/logout-all", {}]] as const) {
      const method = path.startsWith("/api/settings") ? "PUT" : "POST";
      const noHeader = await h.call(method, path, { cookie: session, body, csrf: false });
      expect(noHeader.status).toBe(403);
      expect(await noHeader.json()).toEqual({ code: "csrf" });
      const evil = await h.call(method, path, { cookie: session, body, origin: "https://evil.example" });
      expect(evil.status).toBe(403);
    }
    expect(h.writes()).toBe(writesBefore);
    const ok = await h.call("PUT", "/api/settings/probe.timeoutMs", { cookie: session, body: { value: 5000 }, origin: ORIGIN });
    expect(ok.status).toBe(200);
    const out = await h.call("POST", "/api/logout-all", { cookie: session, body: {}, origin: ORIGIN });
    expect(out.status).toBe(204);

    const pre = await h.call("OPTIONS", "/api/overview", { csrf: false, origin: "https://evil.example" });
    expect([...pre.headers.keys()].filter((k) => k.startsWith("access-control-"))).toEqual([]);
    // 登入端點同樣要標頭
    expect((await h.call("POST", "/api/login/code", { body: {}, csrf: false })).status).toBe(403);
  });

  it("O3-AC46 登出、全部登出、閒置逾時、絕對效期、換金鑰；最後使用時間 5 分鐘合併寫", async () => {
    const h = consoleHarness();
    let a = await h.login();
    const b = await h.login();
    const out = await h.call("POST", "/api/logout", { cookie: a, body: {} });
    expect(out.status).toBe(204);
    expect(setCookieHeader(out, "__Host-fw_console")).toMatch(/Max-Age=0/);
    expect((await h.call("GET", "/api/overview", { cookie: a })).status).toBe(401);

    a = await h.login();
    expect((await h.call("POST", "/api/logout-all", { cookie: b, body: {} })).status).toBe(204);
    expect((await h.call("GET", "/api/overview", { cookie: a })).status).toBe(401);
    expect((await h.call("GET", "/api/overview", { cookie: b })).status).toBe(401);
    expect(await rows(`SELECT * FROM console_session`)).toHaveLength(0);
    expect((await audits()).find((x) => x.action === "logout.all")?.summary).toBe("deleted=2");

    // 閒置 121 分鐘
    const idle = await h.login();
    h.clock.advance(121 * MINUTE);
    const r = await h.call("GET", "/api/overview", { cookie: idle });
    expect(r.status).toBe(401);
    expect(await r.json()).toEqual({ code: "sessionExpired" });

    // 每 30 分鐘打一次，24 小時後到期；last_seen 只在距上次寫入超過 5 分鐘時更新
    const busy = await h.login();
    const start = h.clock.t - 61_000;
    const writes: number[] = [];
    let expiredAt = -1;
    for (let i = 1; i <= 50; i++) {
      h.clock.t = start + i * 30 * MINUTE;
      const before = h.writes();
      const res = await h.call("GET", "/api/overview", { cookie: busy });
      writes.push(h.writes() - before);
      if (res.status === 401) { expiredAt = i; break; }
    }
    expect(expiredAt).toBe(49); // 24.5 小時那次（第 48 次是剛好 24 小時，還沒超過）
    expect(writes.slice(0, 48).every((w) => w === 1)).toBe(true);
    h.clock.advance(MINUTE);
    const fresh = await h.login();
    const before = h.writes();
    h.clock.advance(3 * MINUTE); // 距登入 4 分 1 秒，還不到 5 分鐘
    await h.call("GET", "/api/overview", { cookie: fresh });
    expect(h.writes()).toBe(before);

    // 換金鑰
    h.setEnv({ CONSOLE_SESSION_KEY: KEY_B });
    expect((await h.call("GET", "/api/overview", { cookie: fresh })).status).toBe(401);
  });

  it("O3-AC47 Telegram 送不出登入碼：(a) 未設備援 502；(b) 備援 on 改寄 Email；(c) 備援 on 但沒信箱同 (a)、總覽顯示未設定", async () => {
    // (a)
    const a = consoleHarness({ net: telegramFail(new FakeNet()) });
    const ra = await a.call("POST", "/api/login/code", { body: {} });
    expect(ra.status).toBe(502);
    const ta = await ra.text();
    expect(JSON.parse(ta)).toEqual({ code: "codeNotSent" });
    expect(cookieFrom(ra, "__Host-fw_login")).toBeNull();
    expect((await rows<{ state: string }>(`SELECT state FROM console_login`))[0]!.state).toBe("sendFailed");
    expect((await audits()).map((x) => x.action)).toEqual(["login.codeRequested", "login.codeSendFailed"]);

    // (b)
    await new Db(env.DB).run(`DELETE FROM console_login`);
    const net = resendOk(telegramFail(new FakeNet()));
    const b = consoleHarness({
      net,
      env: { CONSOLE_LOGIN_EMAIL_FALLBACK: "on", RESEND_API_KEY: "re_x", VENDOR_ALERT_EMAIL: "vendor@example.com", RESEND_FROM: "Ops <ops@example.com>" },
    });
    const rb = await b.call("POST", "/api/login/code", { body: { email: "attacker@example.com" } });
    expect(rb.status).toBe(202);
    expect(((await rb.json()) as Json).sent).toBe("email");
    expect(net.emails()).toHaveLength(1);
    expect((net.emails()[0]!.body as { to: string[] }).to).toEqual(["vendor@example.com"]);
    expect((await rows<{ channel: string }>(`SELECT channel FROM console_login`))[0]!.channel).toBe("email");

    // (c)
    await new Db(env.DB).run(`DELETE FROM console_login`);
    const c = consoleHarness({
      net: resendOk(telegramFail(new FakeNet())),
      env: { CONSOLE_LOGIN_EMAIL_FALLBACK: "on", RESEND_API_KEY: "re_x", VENDOR_ALERT_EMAIL: "", RESEND_FROM: "Ops <ops@example.com>" },
    });
    expect((await c.call("POST", "/api/login/code", { body: {} })).status).toBe(502);
    // 送不出去也算進每小時上限：三種情況各留一列
    expect(await rows(`SELECT * FROM console_login WHERE created_utc >= ?`, new Date(c.clock.t - HOUR).toISOString())).toHaveLength(1);
    // 總覽警示：用 (b) 的 Telegram 正常版本登入
    const ok = consoleHarness({ start: c.clock.t + 2 * MINUTE, env: { CONSOLE_LOGIN_EMAIL_FALLBACK: "on", VENDOR_ALERT_EMAIL: "" } });
    const session = await ok.login();
    const o = (await (await ok.call("GET", "/api/overview", { cookie: session })).json()) as { warnings: string[] };
    expect(o.warnings).toContain("emailFallbackNotConfigured");
  });
});

describe("O3-AC09 控制台沒登入被拒", () => {
  it("不帶 cookie、隨機 cookie、D1 的 id_hash 本身、超過絕對效期：都 401，沒有寫入；靜態資源不讀 D1", async () => {
    const h = consoleHarness();
    const session = await h.login();
    const [row] = await rows<{ id_hash: string }>(`SELECT id_hash FROM console_session`);
    const random = Array.from(crypto.getRandomValues(new Uint8Array(32)), (x) => x.toString(16).padStart(2, "0")).join("");
    h.clock.advance(MINUTE);
    const before = h.writes();
    const cases = [null, `__Host-fw_console=${random}`, `__Host-fw_console=${row!.id_hash}`];
    for (const cookie of cases) {
      const r = await h.call("GET", "/api/overview", { cookie });
      expect(r.status).toBe(401);
      expect(await r.json()).toEqual({ code: "unauthorized" });
    }
    h.clock.advance(25 * HOUR);
    const expired = await h.call("GET", "/api/overview", { cookie: session });
    expect(expired.status).toBe(401);
    expect(await expired.json()).toEqual({ code: "sessionExpired" });
    expect(setCookieHeader(expired, "__Host-fw_console")).toMatch(/Max-Age=0/);
    expect(h.writes()).toBe(before);

    // 靜態資源：交給 ASSETS，不碰 D1
    let assetCalls = 0;
    const assets = { fetch: async () => { assetCalls++; return new Response("<html>登入</html>", { headers: { "content-type": "text/html" } }); } } as unknown as Fetcher;
    const noDb = new Proxy({}, { get() { throw new Error("不該讀 D1"); } }) as D1Database;
    const res = await handleConsole(new Request(`${ORIGIN}/`), { DB: noDb, ANON: noDb, ASSETS: assets }, {
      db: new Db(noDb), anon: new Db(noDb), rt: h.rt, waitUntil: () => {},
    });
    expect(res.status).toBe(200);
    expect(assetCalls).toBe(1);
  });
});
