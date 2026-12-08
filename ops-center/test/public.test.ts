// fw-ops-public（設計 §7.4、§7.5、§8.2）：匿名回報收件、限流、聚合，版本清單。
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { cleanup } from "../src/ingest/daily";
import { processAnonNotifications } from "../src/ingest/anon";
import publicWorker, { handlePublic, type PublicEnv, TELEMETRY_MAX_BYTES } from "../src/public/index";
import { Db } from "../src/shared/db";
import { loadSettings } from "../src/shared/settings";
import { DAY, HOUR, iso } from "../src/shared/util";
import cases from "../../shared/ops-center/cases/telemetry.json";
import { CHANNEL_ENV, Clock, FakeNet, runtime, telegramOk } from "./helpers";

const NOW = Date.UTC(2026, 11, 8, 9, 30, 0);
const ORIGIN = "https://fw-ops-public.example.workers.dev";
const A = "0f8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a94";
const B = "1a8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a95";
const C = "2b8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a96";
const D = "3c8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a97";
const FP = "1a2b3c4d5e6f7a8b";

/** Rate Limiting binding 替身：每個鍵每「期間」最多 limit 次（期間由測試自己 reset）。 */
class FakeLimiter implements RateLimit {
  seen = new Map<string, number>();
  constructor(private max: number) {}
  async limit({ key }: { key: string }): Promise<{ success: boolean }> {
    const n = (this.seen.get(key) ?? 0) + 1;
    this.seen.set(key, n);
    return { success: n <= this.max };
  }
}

function report(installationId: string, o: { label?: string | null; count?: number; fp?: string; version?: string } = {}) {
  return {
    schema: "fw.telemetry.v1",
    installationId,
    label: o.label ?? null,
    product: { version: o.version ?? "1.2.0", commit: "abc123" },
    runtime: { database: "sqlite", os: "linux", container: true },
    items: [{
      fingerprint: o.fp ?? FP, fingerprintVersion: 1, source: "server", exceptionType: "System.InvalidOperationException",
      titleKey: "ops.title.serverError", route: "api/v3/dynamic/modules/{key}/records",
      frames: ["DynamicModules.Application.Dynamic.RecordService.CreateRecordHandler.Handle"],
      count: o.count ?? 3, firstSeenHour: "2026-12-08T03:00:00Z", lastSeenHour: "2026-12-08T09:00:00Z",
      firstVersion: o.version ?? "1.2.0", lastVersion: o.version ?? "1.2.0",
    }],
  };
}

function harness(o: { limiters?: boolean } = {}) {
  const clock = new Clock(NOW);
  const net = telegramOk(new FakeNet());
  const rt = runtime(clock, net);
  let anonWrites = 0;
  const anon = new Db(env.ANON, (changes) => (anonWrites += changes));
  const ip = new FakeLimiter(10);
  const inst = new FakeLimiter(2);
  const penv: PublicEnv = { DB: env.DB, ANON: env.ANON, ...(o.limiters ? { IP_LIMITER: ip, INSTALL_LIMITER: inst } : {}) };
  async function post(body: unknown, opts: { ip?: string; raw?: string } = {}): Promise<Response> {
    const text = opts.raw ?? JSON.stringify(body);
    return handlePublic(new Request(`${ORIGIN}/v1/telemetry`, {
      method: "POST", body: text, headers: { "content-type": "application/json", "cf-connecting-ip": opts.ip ?? "198.51.100.7" },
    }), penv, { rt, core: new Db(env.DB), anon });
  }
  return { clock, net, rt, anon, ip, inst, penv, post, writes: () => anonWrites };
}

const count = async (table: string) => (await new Db(env.ANON).first<{ n: number }>(`SELECT COUNT(*) AS n FROM ${table}`))!.n;

describe("O3-AC22 匿名收件拒收不合格內容", () => {
  it("共用案例的不合格內容都 400 invalidPayload 並回欄位路徑、沒有 D1 寫入；17 KB 回 413", async () => {
    const h = harness();
    for (const c of cases.invalid) {
      const res = await h.post(c.body);
      expect(res.status, c.name).toBe(400);
      expect(await res.json(), c.name).toEqual({ code: "invalidPayload", path: c.path });
    }
    const big = JSON.stringify({ ...report(A), pad: "x".repeat(17 * 1024) });
    expect(big.length).toBeGreaterThan(TELEMETRY_MAX_BYTES);
    const res = await h.post(null, { raw: big });
    expect(res.status).toBe(413);
    expect(await h.post(null, { raw: "{not json" })).toHaveProperty("status", 400);
    expect(h.writes()).toBe(0);
    expect(await count("installation")).toBe(0);
  });

  it("共用案例的合法內容都 202", async () => {
    const h = harness();
    for (const c of cases.valid) {
      const res = await h.post(c.body);
      expect(res.status, c.name).toBe(202);
    }
  });

  it("只收 POST /v1/telemetry 與 GET /v1/releases；其他路徑 404、錯方法 405", async () => {
    const h = harness();
    const call = (m: string, p: string) => handlePublic(new Request(`${ORIGIN}${p}`, { method: m }), h.penv, { rt: h.rt, core: new Db(env.DB), anon: h.anon });
    expect((await call("GET", "/v1/telemetry")).status).toBe(405);
    expect((await call("POST", "/v1/releases")).status).toBe(405);
    expect((await call("GET", "/v1/push")).status).toBe(404);
  });

  it("執行中出例外回 503、不帶內容（不記錄來源）", async () => {
    const broken = { prepare: () => { throw new Error("d1 down"); }, batch: () => { throw new Error("d1 down"); } } as unknown as D1Database;
    const res = await publicWorker.fetch(new Request(`${ORIGIN}/v1/telemetry`, { method: "POST", body: JSON.stringify(report(A)) }), { DB: broken, ANON: broken });
    expect(res.status).toBe(503);
    expect(await res.json()).toEqual({ code: "unavailable" });
  });
});

describe("O3-AC23 限流（Rate Limiting binding）", () => {
  it("同一 IP 一分鐘第 11 份起 429 rateLimited、Retry-After 60，被擋的沒有 D1 寫入", async () => {
    const h = harness({ limiters: true });
    const ids = Array.from({ length: 15 }, (_, i) => `${(0x10000000 + i).toString(16)}-6b1d-4c3e-9a7f-2d5b8c1e0a94`);
    const statuses: number[] = [];
    let writesAfter10 = 0;
    for (const [i, id] of ids.entries()) {
      const res = await h.post(report(id));
      statuses.push(res.status);
      if (i === 9) writesAfter10 = h.writes();
      if (res.status === 429) expect(res.headers.get("retry-after")).toBe("60");
    }
    expect(statuses.slice(0, 10).every((s) => s === 202)).toBe(true);
    expect(statuses.slice(10).every((s) => s === 429)).toBe(true);
    expect(h.writes()).toBe(writesAfter10);
    expect(await count("installation")).toBe(10);
  });

  it("同一安裝每分鐘第 3 份起 429（安裝限流在格式驗證之後，用安裝識別碼當鍵）", async () => {
    const h = harness({ limiters: true });
    const s = [];
    for (let i = 0; i < 3; i++) s.push((await h.post(report(A), { ip: `198.51.100.${i}` })).status);
    expect(s).toEqual([202, 202, 429]);
    expect([...h.inst.seen.keys()]).toEqual([A]);
  });

  it("沒有 binding（免費方案退路）時不做每分鐘限流，只靠 D1 的每日計數", async () => {
    const h = harness();
    for (let i = 0; i < 15; i++) expect((await h.post(report(A))).status).toBe(202);
  });

  it("IP 不寫進 D1（任何表都沒有來源 IP）", async () => {
    const h = harness({ limiters: true });
    await h.post(report(A), { ip: "203.0.113.99" });
    for (const t of ["installation", "anon_fingerprint", "anon_occurrence", "anon_daily"]) {
      const rows = await new Db(env.ANON).all<Record<string, unknown>>(`SELECT * FROM ${t}`);
      expect(JSON.stringify(rows), t).not.toContain("203.0.113.99");
    }
  });
});

describe("O3-AC24 每安裝與全帳號每日上限", () => {
  it("同一安裝一天第 25 份 429、Retry-After 到 UTC 午夜；隔天重新計算", async () => {
    const h = harness();
    for (let i = 0; i < 24; i++) expect((await h.post(report(A, { count: 3 + i }))).status, `第 ${i + 1} 份`).toBe(202);
    const res = await h.post(report(A, { count: 99 }));
    expect(res.status).toBe(429);
    expect(await res.json()).toEqual({ code: "rateLimited" });
    const midnight = Date.UTC(2026, 11, 9) - NOW;
    expect(res.headers.get("retry-after")).toBe(String(midnight / 1000));
    h.clock.advance(midnight);
    expect((await h.post(report(A, { count: 100 }))).status).toBe(202);
  });

  it("anon.maxReportsPerDay 設 100 時第 101 份 503 quotaExceeded、Retry-After 到 UTC 午夜，沒有寫入", async () => {
    const h = harness();
    await new Db(env.DB).run(`INSERT INTO setting (key, value, updated_utc) VALUES ('anon.maxReportsPerDay', '100', 'x')`);
    await new Db(env.ANON).run(`INSERT INTO anon_daily (day, accepted) VALUES ('2026-12-08', 99)`);
    expect((await h.post(report(A))).status).toBe(202);
    const before = h.writes();
    const res = await h.post(report(B));
    expect(res.status).toBe(503);
    expect(await res.json()).toEqual({ code: "quotaExceeded" });
    expect(res.headers.get("retry-after")).toBe(String((Date.UTC(2026, 11, 9) - NOW) / 1000));
    expect(h.writes()).toBe(before);
  });

  it("讀不到設定時 503，不用出廠值硬收", async () => {
    const h = harness();
    await new Db(env.DB).run(`INSERT INTO setting (key, value, updated_utc) VALUES ('anon.maxReportsPerDay', '"x"', 'x')`);
    const res = await h.post(report(A));
    expect(res.status).toBe(503);
    expect(h.writes()).toBe(0);
  });
});

describe("O3-AC25 跨安裝聚合與推播", () => {
  it("A 首報推新指紋；A 再報只加增量；C 進來達擴散門檻推一次；D（demo）不計入；控制台依標籤看得到 D", async () => {
    const h = harness();
    const settings = () => loadSettings(new Db(env.DB));
    const notify = async () => processAnonNotifications({ db: new Db(env.DB), anon: h.anon, rt: h.rt, env: CHANNEL_ENV, settings: await settings() });
    const fp = () => new Db(env.ANON).first<{ total_count: number; installs: number; notify_pending: number }>(
      `SELECT total_count, installs, notify_pending FROM anon_fingerprint WHERE fingerprint = ?`, FP,
    );
    const outbox = () => new Db(env.DB).all<{ dedupe_key: string; channel: string; body: string }>(`SELECT dedupe_key, channel, body FROM notify_outbox ORDER BY id`);

    expect((await h.post(report(A, { count: 3 }))).status).toBe(202);
    expect(await fp()).toMatchObject({ total_count: 3, installs: 1, notify_pending: 1 });
    expect(await notify()).toBe(1);
    let ob = await outbox();
    expect(ob.map((o) => o.dedupe_key)).toEqual(["anon:new:1a2b3c4d5e6f7a8b"]);
    expect(ob[0]!.body).toContain("新錯誤特徵");
    expect(ob[0]!.body).toContain("伺服器錯誤：System.InvalidOperationException（api/v3/dynamic/modules/{key}/records）");
    expect((await fp())!.notify_pending).toBe(0);

    h.clock.advance(HOUR);
    expect((await h.post(report(A, { count: 5 }))).status).toBe(202);
    expect(await fp()).toMatchObject({ total_count: 5, installs: 1, notify_pending: 0 });

    await h.post(report(B, { count: 1 }));
    expect(await fp()).toMatchObject({ total_count: 6, installs: 2, notify_pending: 0 });
    expect(await notify()).toBe(0);

    await h.post(report(C, { count: 2 }));
    expect(await fp()).toMatchObject({ total_count: 8, installs: 3, notify_pending: 1 });
    await notify();
    ob = await outbox();
    expect(ob.map((o) => o.dedupe_key)).toEqual(["anon:new:1a2b3c4d5e6f7a8b", "anon:spread:1a2b3c4d5e6f7a8b"]);
    expect(ob[1]!.body).toContain("擴散到 3 套");

    await h.post(report(D, { label: "demo", count: 50 }));
    expect(await fp()).toMatchObject({ total_count: 8, installs: 3, notify_pending: 0 });
    expect(await notify()).toBe(0);
    expect(await outbox()).toHaveLength(2);
    const occ = await new Db(env.ANON).all<{ installation_id: string }>(`SELECT installation_id FROM anon_occurrence ORDER BY installation_id`);
    expect(occ.map((o) => o.installation_id)).toEqual([A, B, C, D].sort());
  });

  it("推播規則 anon 關掉時一樣記成已推、不排推播", async () => {
    const h = harness();
    await new Db(env.DB).run(`INSERT INTO setting (key, value, updated_utc) VALUES ('notify.telegramRules', '{"anon":false}', 'x')`);
    await h.post(report(A));
    await processAnonNotifications({ db: new Db(env.DB), anon: h.anon, rt: h.rt, env: CHANNEL_ENV, settings: await loadSettings(new Db(env.DB)) });
    expect(await new Db(env.DB).all(`SELECT * FROM notify_outbox`)).toHaveLength(0);
    const r = await new Db(env.ANON).first<{ notify_pending: number; new_notified_utc: string | null }>(`SELECT notify_pending, new_notified_utc FROM anon_fingerprint`);
    expect(r).toMatchObject({ notify_pending: 0, new_notified_utc: iso(NOW) });
  });

  it("累計次數變小（客戶還原資料）時以這份為準，不扣總數", async () => {
    const h = harness();
    await h.post(report(A, { count: 10 }));
    await h.post(report(A, { count: 4 }));
    const r = await new Db(env.ANON).first<{ total_count: number }>(`SELECT total_count FROM anon_fingerprint`);
    expect(r!.total_count).toBe(14);
  });

  it("審查 M3：同一安裝首次並行送兩份同指紋 count=3，total_count 是 3、installs 是 1", async () => {
    const h = harness();
    const rs = await Promise.all([h.post(report(A, { count: 3 })), h.post(report(A, { count: 3 }))]);
    expect(rs.map((r) => r.status)).toEqual([202, 202]);
    const f = await new Db(env.ANON).first<{ total_count: number; installs: number }>(`SELECT total_count, installs FROM anon_fingerprint`);
    expect(f).toEqual({ total_count: 3, installs: 1 });
    const o = await new Db(env.ANON).first<{ count: number }>(`SELECT count FROM anon_occurrence`);
    expect(o!.count).toBe(3);
  });

  it("審查 M6：A 的 occurrence 過保留期被清後，A 用同一 UUID 再回報，安裝數仍是 2（不是 3）", async () => {
    const h = harness();
    await h.post(report(A));
    h.clock.advance(60 * DAY);
    await h.post(report(B));
    h.clock.advance(40 * DAY); // A 距今 100 天（> 90）、B 40 天
    const core = new Db(env.DB);
    await cleanup(core, await loadSettings(core), h.clock.t, h.anon);
    const fp = () => new Db(env.ANON).first<{ total_count: number; installs: number }>(`SELECT total_count, installs FROM anon_fingerprint`);
    expect(await fp()).toEqual({ total_count: 3, installs: 1 });
    await h.post(report(A));
    expect(await fp()).toEqual({ total_count: 6, installs: 2 });
    const occ = await new Db(env.ANON).first<{ n: number }>(`SELECT COUNT(*) AS n FROM anon_occurrence`);
    expect(occ!.n).toBe(2);
  });

  it("審查 M6（r2）：清理額度用完時，仍有 occurrence 的指紋與安裝不被刪；原安裝再送同累計，聚合不歸零", async () => {
    const h = harness();
    const F1 = "0000000000000001";
    const F2 = "fffffffffffffff2"; // 排在 F1 之後：occurrence 依 fingerprint 排序取批，輪不到 F2
    await h.post(report(A, { fp: F2, count: 3 }));
    await h.post(report(B, { fp: F1, count: 1 }));
    // F1 另有 5000 個安裝各一筆 occurrence（安裝本身也在），讓 occurrence 一天清不完
    const anon = new Db(env.ANON);
    const old = iso(NOW);
    await anon.batch([
      anon.stmt(`WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 5000)
                 INSERT INTO installation (id, label, first_seen_utc, last_seen_utc, last_version, database, os, container, report_day, report_count)
                 SELECT printf('i%05d', x), NULL, ?1, ?1, '1.2.0', 'sqlite', 'linux', 1, '2026-12-08', 1 FROM n`, old),
      anon.stmt(`WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 5000)
                 INSERT INTO anon_occurrence (fingerprint, installation_id, count, first_seen_hour, last_seen_hour, last_version, updated_utc)
                 SELECT ?1, printf('i%05d', x), 1, '2026-12-08T03:00:00Z', '2026-12-08T09:00:00Z', '1.2.0', ?2 FROM n`, F1, old),
    ]);
    h.clock.advance(100 * DAY);
    const core = new Db(env.DB);
    await cleanup(core, await loadSettings(core), h.clock.t, h.anon);
    const orphanFp = await anon.first<{ n: number }>(`SELECT COUNT(*) AS n FROM anon_occurrence o
      WHERE NOT EXISTS (SELECT 1 FROM anon_fingerprint f WHERE f.fingerprint = o.fingerprint)`);
    const orphanInst = await anon.first<{ n: number }>(`SELECT COUNT(*) AS n FROM anon_occurrence o
      WHERE NOT EXISTS (SELECT 1 FROM installation i WHERE i.id = o.installation_id)`);
    expect({ fp: orphanFp!.n, inst: orphanInst!.n }).toEqual({ fp: 0, inst: 0 });
    expect(await anon.first(`SELECT COUNT(*) AS n FROM anon_occurrence WHERE fingerprint = ?`, F2)).toEqual({ n: 1 });
    await h.post(report(A, { fp: F2, count: 3 }));
    const f2 = await anon.first<{ total_count: number; installs: number }>(
      `SELECT total_count, installs FROM anon_fingerprint WHERE fingerprint = ?`, F2);
    expect(f2).toEqual({ total_count: 3, installs: 1 });
  });

  it("審查 M6（r2）：新建指紋時不受殘留的舊 occurrence 影響（增量與安裝數照新指紋算）", async () => {
    const h = harness();
    const anon = new Db(env.ANON);
    await anon.batch([anon.stmt(
      `INSERT INTO anon_occurrence (fingerprint, installation_id, count, first_seen_hour, last_seen_hour, last_version, updated_utc)
       VALUES (?, ?, 3, '2026-12-01T03:00:00Z', '2026-12-01T09:00:00Z', '1.1.0', ?)`, FP, A, iso(NOW - DAY))]);
    await h.post(report(A, { count: 3 }));
    const f = await anon.first<{ total_count: number; installs: number }>(`SELECT total_count, installs FROM anon_fingerprint`);
    expect(f).toEqual({ total_count: 3, installs: 1 });
  });

  it("寫入列數在估算（anonWrites＝每份 12 列）以內：單件回報", async () => {
    const h = harness();
    await h.post(report(A));
    h.clock.advance(DAY);
    await h.post(report(A, { count: 4 }));
    expect(h.writes()).toBeLessThanOrEqual(2 * 12);
  });
});

describe("GET /v1/releases（§8.2）", () => {
  it("只回未撤回的版本、最多 20 個、新的在前；回應符合 releases 契約", async () => {
    const h = harness();
    const db = new Db(env.ANON);
    for (let i = 0; i < 22; i++) {
      await db.run(
        `INSERT INTO release (version, published_utc, security, notes_url, withdrawn, created_utc, updated_utc) VALUES (?, ?, ?, NULL, ?, 'x', 'x')`,
        `1.${i}.0`, iso(NOW - (22 - i) * DAY), i === 21 ? 1 : 0, i === 20 ? 1 : 0,
      );
    }
    const res = await handlePublic(new Request(`${ORIGIN}/v1/releases?x=1`), h.penv, { rt: h.rt, core: new Db(env.DB), anon: h.anon });
    expect(res.status).toBe(200);
    const body = await res.json() as { schema: string; releases: { version: string; security: boolean }[] };
    expect(body.schema).toBe("fw.releases.v1");
    expect(body.releases).toHaveLength(20);
    expect(body.releases[0]).toMatchObject({ version: "1.21.0", security: true });
    expect(body.releases.some((r) => r.version === "1.20.0")).toBe(false);
  });

  it("IP 限流同樣適用；被擋時 429", async () => {
    const h = harness({ limiters: true });
    const get = () => handlePublic(new Request(`${ORIGIN}/v1/releases`, { headers: { "cf-connecting-ip": "198.51.100.1" } }), h.penv, { rt: h.rt, core: new Db(env.DB), anon: h.anon });
    for (let i = 0; i < 10; i++) expect((await get()).status).toBe(200);
    expect((await get()).status).toBe(429);
  });
});
