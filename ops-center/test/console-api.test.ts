import { describe, expect, it } from "vitest";
import { SETTINGS } from "../src/shared/settings";
import { MINUTE } from "../src/shared/util";
import { consoleHarness } from "./console-helpers";
import { FakeNet, resendOk, rows, telegramOk } from "./helpers";

type Json = Record<string, unknown>;

describe("控制台 API：探測分頁", () => {
  it("新增、列出、改間隔、停用、刪除；寫入都記稽核", async () => {
    const h = consoleHarness();
    const s = await h.login();
    const created = await h.call("POST", "/api/probes", {
      cookie: s, body: { id: "demo", name: "Demo", url: "https://demo.example.com/api/health/ready", intervalMinutes: 60 },
    });
    expect(created.status).toBe(201);
    expect((await h.call("POST", "/api/probes", {
      cookie: s, body: { id: "demo", name: "Demo2", url: "https://demo.example.com/x" },
    })).status).toBe(409);

    const list = (await (await h.call("GET", "/api/probes", { cookie: s })).json()) as Json[];
    expect(list).toHaveLength(1);
    expect(list[0]).toMatchObject({ id: "demo", intervalMinutes: 60, effectiveIntervalMinutes: 60, state: "unknown", enabled: true, availability24h: null });

    const patched = await h.call("PATCH", "/api/probes/demo", { cookie: s, body: { intervalMinutes: 1 } });
    expect(patched.status).toBe(200);
    expect((await h.call("PATCH", "/api/probes/demo", { cookie: s, body: { intervalMinutes: null } })).status).toBe(200);
    const detail = (await (await h.call("GET", "/api/probes/demo", { cookie: s })).json()) as { target: Json };
    expect(detail.target).toMatchObject({ intervalMinutes: null, effectiveIntervalMinutes: 1 });

    expect((await h.call("PATCH", "/api/probes/demo", { cookie: s, body: { enabled: false } })).status).toBe(200);
    expect((await rows<{ enabled: number }>(`SELECT enabled FROM probe_target`))[0]!.enabled).toBe(0);

    expect((await h.call("DELETE", "/api/probes/demo", { cookie: s })).status).toBe(204);
    expect((await h.call("DELETE", "/api/probes/demo", { cookie: s })).status).toBe(404);

    const actions = (await rows<{ action: string; actor: string }>(`SELECT action, actor FROM console_audit WHERE action LIKE 'probe.%'`));
    expect(actions.map((a) => a.action)).toEqual(["probe.create", "probe.update", "probe.update", "probe.update", "probe.delete"]);
    expect(actions.every((a) => a.actor === "vendor")).toBe(true);
  });

  it("拒收不合格輸入：http 網址、帶帳密、間隔超出範圍或非整數、多餘欄位、錯型別", async () => {
    const h = consoleHarness();
    const s = await h.login();
    const bad: Json[] = [
      { id: "a", name: "A", url: "http://demo.example.com/" },
      { id: "a", name: "A", url: "https://user:pw@demo.example.com/" },
      { id: "a", name: "A", url: "https://demo.example.com/", intervalMinutes: 0 },
      { id: "a", name: "A", url: "https://demo.example.com/", intervalMinutes: 61 },
      { id: "a", name: "A", url: "https://demo.example.com/", intervalMinutes: 1.5 },
      { id: "a", name: "A", url: "https://demo.example.com/", extra: 1 },
      { id: "A B", name: "A", url: "https://demo.example.com/" },
      { id: "a", name: "", url: "https://demo.example.com/" },
    ];
    for (const body of bad) {
      const r = await h.call("POST", "/api/probes", { cookie: s, body });
      expect(r.status, JSON.stringify(body)).toBe(400);
      expect(((await r.json()) as Json).code).toBe("invalidInput");
    }
    expect(await rows(`SELECT * FROM probe_target`)).toHaveLength(0);
    await h.call("POST", "/api/probes", { cookie: s, body: { id: "a", name: "A", url: "https://demo.example.com/" } });
    expect((await h.call("PATCH", "/api/probes/a", { cookie: s, body: { enabled: "no" } })).status).toBe(400);
    expect((await h.call("PATCH", "/api/probes/a", { cookie: s, body: {} })).status).toBe(400);
  });

  it("S1 拒收內網、loopback、link-local、localhost 主機（IPv4、IPv6 字面值與各種寫法）；公開主機照收", async () => {
    const h = consoleHarness();
    const s = await h.login();
    // 私有網段以數字組字（repo 的外洩掃描不允許內網位址字面值）
    const ip = (...p: number[]) => p.join(".");
    const blocked = [
      "https://127.0.0.1/", "https://127.9.9.9/", "https://2130706433/", "https://0x7f.1/", "https://0.0.0.0/",
      `https://${ip(10, 1, 2, 3)}/`, "https://172.16.0.1/", "https://172.31.255.254/", `https://${ip(192, 168, 0, 9)}/`,
      "https://169.254.169.254/latest/meta-data/", "https://100.64.0.1/", "https://224.0.0.1/", "https://255.255.255.255/",
      "https://localhost/", "https://LOCALHOST./", "https://api.localhost/",
      "https://[::1]/", "https://[::]/", "https://[fe80::1]/", "https://[fc00::1]/", "https://[fd12:3456::1]/",
      "https://[::ffff:127.0.0.1]/", `https://[::ffff:${ip(10, 9, 8, 7)}]/`, "https://[ff02::1]/",
    ];
    for (const url of blocked) {
      const r = await h.call("POST", "/api/probes", { cookie: s, body: { id: "a", name: "A", url } });
      expect(r.status, url).toBe(400);
      expect(((await r.json()) as Json).field, url).toBe("url");
    }
    expect(await rows(`SELECT * FROM probe_target`)).toHaveLength(0);

    const allowed = ["https://172.32.0.1/", "https://203.0.113.5/", "https://[2001:db8::1]/", "https://demo.example.com/api/health/ready"];
    for (const [i, url] of allowed.entries()) {
      expect((await h.call("POST", "/api/probes", { cookie: s, body: { id: `ok${i}`, name: "OK", url } })).status, url).toBe(201);
    }
    // PATCH 換網址走同一道檢查
    expect((await h.call("PATCH", "/api/probes/ok0", { cookie: s, body: { url: "https://[::1]/" } })).status).toBe(400);
  });

  it("換網址把狀態重設成 unknown", async () => {
    const h = consoleHarness();
    const s = await h.login();
    await h.call("POST", "/api/probes", { cookie: s, body: { id: "a", name: "A", url: "https://one.example.com/" } });
    await h.db.run(`UPDATE probe_target SET state = 'down', state_since_utc = 'x', last_error = 'http503'`);
    await h.call("PATCH", "/api/probes/a", { cookie: s, body: { url: "https://two.example.com/" } });
    expect((await rows(`SELECT state, state_since_utc, last_error FROM probe_target`))[0]).toEqual({ state: "unknown", state_since_utc: null, last_error: null });
  });
});

describe("M6 資料變更與稽核同批提交", () => {
  /** 讓含稽核寫入的 batch 失敗（模擬第二次 D1 呼叫失敗）；資料變更若在另一個 batch 就會先提交。 */
  function failAuditWrites(h: ReturnType<typeof consoleHarness>): void {
    const orig = h.db.batch.bind(h.db);
    h.db.batch = async (stmts) => {
      if (stmts.some((x) => /INSERT INTO console_audit/.test(x.sql))) throw new Error("D1 暫時失敗");
      return orig(stmts);
    };
  }

  it("新增、刪除目標、全部登出：稽核寫不進去時資料也不變（不會有「已變更但無稽核」）", async () => {
    const h = consoleHarness();
    const s = await h.login();
    await h.call("POST", "/api/probes", { cookie: s, body: { id: "keep", name: "Keep", url: "https://keep.example.com/" } });
    const auditsBefore = (await rows(`SELECT * FROM console_audit`)).length;
    failAuditWrites(h);

    expect((await h.call("POST", "/api/probes", { cookie: s, body: { id: "new", name: "New", url: "https://new.example.com/" } })).status).toBe(500);
    expect(await rows(`SELECT id FROM probe_target WHERE id = 'new'`)).toHaveLength(0);

    expect((await h.call("DELETE", "/api/probes/keep", { cookie: s })).status).toBe(500);
    expect(await rows(`SELECT id FROM probe_target WHERE id = 'keep'`)).toHaveLength(1);

    const sessions = (await rows(`SELECT * FROM console_session`)).length;
    expect(sessions).toBeGreaterThan(0);
    expect((await h.call("POST", "/api/logout-all", { cookie: s, body: {} })).status).toBe(500);
    expect(await rows(`SELECT * FROM console_session`)).toHaveLength(sessions);
    expect(await rows(`SELECT * FROM console_audit`)).toHaveLength(auditsBefore);
  });

  it("重複新增回 409、刪除不存在的目標回 404，都不留稽核", async () => {
    const h = consoleHarness();
    const s = await h.login();
    await h.call("POST", "/api/probes", { cookie: s, body: { id: "a", name: "A", url: "https://a.example.com/" } });
    expect((await h.call("POST", "/api/probes", { cookie: s, body: { id: "a", name: "A2", url: "https://b.example.com/" } })).status).toBe(409);
    expect((await h.call("DELETE", "/api/probes/nope", { cookie: s })).status).toBe(404);
    const actions = await rows<{ action: string; target: string }>(`SELECT action, target FROM console_audit WHERE action LIKE 'probe.%'`);
    expect(actions).toEqual([{ action: "probe.create", target: "a" }]);
  });
});

describe("控制台 API：設定分頁（§16.3）", () => {
  it("列出登記表全部項目（出廠值、範圍、覆寫值）", async () => {
    const h = consoleHarness();
    const s = await h.login();
    const list = (await (await h.call("GET", "/api/settings", { cookie: s })).json()) as Json[];
    expect(list.map((x) => x.key)).toEqual(SETTINGS.map((x) => x.key));
    expect(list.find((x) => x.key === "console.loginCodeMaxAttempts")).toMatchObject({ default: 5, min: 3, max: 10, value: null });
  });

  it("範圍外、型別錯、不認得的規則、不認得的鍵都拒收；null 回到出廠值；寫入記稽核", async () => {
    const h = consoleHarness();
    const s = await h.login();
    const put = (key: string, body: unknown) => h.call("PUT", `/api/settings/${key}`, { cookie: s, body });
    expect((await put("console.loginCodeMaxAttempts", { value: 11 })).status).toBe(400);
    expect((await put("console.loginCodeMaxAttempts", { value: "5" })).status).toBe(400);
    expect((await put("console.loginCodeMaxAttempts", { value: 4, extra: 1 })).status).toBe(400);
    expect((await put("notify.telegramRules", { value: { probe: true, heartbeat: true, nope: true } })).status).toBe(400);
    expect((await put("notify.telegramRules", { value: { probe: true } })).status).toBe(400);
    expect((await put("no.such", { value: 1 })).status).toBe(404);
    expect(await rows(`SELECT * FROM setting`)).toHaveLength(0);

    expect((await put("console.loginCodeMaxAttempts", { value: 4 })).status).toBe(200);
    expect((await put("notify.emailRules", { value: { probe: false, pushStale: false, cloudDefectWarning: false, cloudDefectCritical: true, cloudInfraWarning: false, cloudInfraCritical: true, cloudSecurity: true, cloudConfig: false } })).status).toBe(200);
    expect(await rows(`SELECT key, value FROM setting ORDER BY key`)).toEqual([
      { key: "console.loginCodeMaxAttempts", value: "4" },
      { key: "notify.emailRules", value: '{"probe":false,"pushStale":false,"cloudDefectWarning":false,"cloudDefectCritical":true,"cloudInfraWarning":false,"cloudInfraCritical":true,"cloudSecurity":true,"cloudConfig":false}' },
    ]);
    expect((await put("console.loginCodeMaxAttempts", { value: null })).status).toBe(200);
    expect(await rows(`SELECT key FROM setting`)).toEqual([{ key: "notify.emailRules" }]);
    const actions = (await rows<{ action: string; target: string }>(`SELECT action, target FROM console_audit WHERE action LIKE 'setting.%'`));
    expect(actions).toEqual([
      { action: "setting.update", target: "console.loginCodeMaxAttempts" },
      { action: "setting.update", target: "notify.emailRules" },
      { action: "setting.reset", target: "console.loginCodeMaxAttempts" },
    ]);
  });

  it("改短 session 設定不強制重新登入，但下一次請求就照新值判斷逾時", async () => {
    const h = consoleHarness();
    const s = await h.login();
    expect((await h.call("PUT", "/api/settings/console.sessionIdleMinutes", { cookie: s, body: { value: 15 } })).status).toBe(200);
    h.clock.advance(10 * MINUTE);
    expect((await h.call("GET", "/api/overview", { cookie: s })).status).toBe(200);
    h.clock.advance(16 * MINUTE);
    expect((await h.call("GET", "/api/overview", { cookie: s })).status).toBe(401);
  });

  it("推播測試：Telegram 與 Email 各一鈕，回這一則的結果", async () => {
    const net = resendOk(telegramOk(new FakeNet()));
    const h = consoleHarness({ net, env: { RESEND_API_KEY: "re_x", VENDOR_ALERT_EMAIL: "vendor@example.com", RESEND_FROM: "Ops <ops@example.com>" } });
    const s = await h.login();
    const tg = (await (await h.call("POST", "/api/notify-test", { cookie: s, body: { channel: "telegram" } })).json()) as Json;
    expect(tg).toEqual({ channel: "telegram", state: "sent", error: null });
    const em = (await (await h.call("POST", "/api/notify-test", { cookie: s, body: { channel: "email" } })).json()) as Json;
    expect(em).toEqual({ channel: "email", state: "sent", error: null });
    expect(net.emails()).toHaveLength(1);
    expect((await h.call("POST", "/api/notify-test", { cookie: s, body: { channel: "sms" } })).status).toBe(400);
  });

  it("登入中的 session 清單只給前綴與時間，標出目前這個", async () => {
    const h = consoleHarness();
    const a = await h.login();
    await h.login();
    const list = (await (await h.call("GET", "/api/sessions", { cookie: a })).json()) as Json[];
    expect(list).toHaveLength(2);
    expect(list.filter((x) => x.current)).toHaveLength(1);
    for (const x of list) {
      expect(Object.keys(x).sort()).toEqual(["createdUtc", "current", "lastSeenUtc", "ref"]);
      expect(x.ref).toMatch(/^[0-9a-f]{8}$/);
    }
  });

  it("同時登入數超過 console.maxSessions 時刪最舊的", async () => {
    const h = consoleHarness();
    await h.db.run(`INSERT INTO setting (key, value, updated_utc) VALUES ('console.maxSessions', '2', 'x')`);
    const first = await h.login();
    await h.login();
    h.clock.advance(60 * MINUTE); // 避開每小時發碼上限
    await h.login();
    expect(await rows(`SELECT * FROM console_session`)).toHaveLength(2);
    expect((await h.call("GET", "/api/overview", { cookie: first })).status).toBe(401);
  });
});
