// 控制台「匿名回報」與「版本」分頁 API（設計 §13.2 o3b、O3-AC25 的控制台篩選）。
import { env } from "cloudflare:workers";
import { describe, expect, it } from "vitest";
import { flushPendingAudits, pendingAuditStmtIf } from "../src/shared/audit-pending";
import { Db, type Param } from "../src/shared/db";
import { consoleHarness } from "./console-helpers";
import { anonDb } from "./helpers";

const FP = "1a2b3c4d5e6f7a8b";

async function seed() {
  const anon = anonDb();
  const inst = [
    ["0f8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a94", null, "1.2.0", 3],
    ["1a8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a95", null, "1.3.0", 2],
    ["3c8e4a52-6b1d-4c3e-9a7f-2d5b8c1e0a97", "demo", "1.3.0", 50],
  ] as const;
  for (const [id, label, version, n] of inst) {
    await anon.run(
      `INSERT INTO installation (id, label, first_seen_utc, last_seen_utc, last_version, database, os, container, report_day, report_count)
       VALUES (?, ?, 'x', 'x', ?, 'sqlite', 'linux', 1, '2026-12-08', 1)`, id, label, version,
    );
    await anon.run(
      `INSERT INTO anon_occurrence (fingerprint, installation_id, count, first_seen_hour, last_seen_hour, last_version, updated_utc)
       VALUES (?, ?, ?, '2026-12-08T01:00:00Z', '2026-12-08T08:00:00Z', ?, 'x')`, FP, id, n, version,
    );
  }
  await anon.run(
    `INSERT INTO anon_fingerprint (fingerprint, fingerprint_version, source, exception_type, title_key, route, frames, total_count, installs,
       first_seen_hour, last_seen_hour, first_version, last_version, created_utc, updated_utc, notify_pending)
     VALUES (?, 1, 'server', 'System.InvalidOperationException', 'ops.title.serverError', 'api/v3/x', '["A.B.C"]', 5, 2,
       '2026-12-08T01:00:00Z', '2026-12-08T08:00:00Z', '1.2.0', '1.3.0', '2026-12-08T01:00:00.000Z', 'x', 0)`, FP,
  );
}

describe("控制台：匿名回報分頁", () => {
  it("沒登入被拒", async () => {
    const h = consoleHarness();
    expect((await h.call("GET", "/api/anon")).status).toBe(401);
    expect((await h.call("GET", "/api/releases")).status).toBe(401);
  });

  it("出廠只看客戶安裝；依標籤篩選看得到 demo；來源與版本篩選；不合格參數 400", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    await seed();
    const list = async (q: string) => (await (await h.call("GET", `/api/anon${q}`, { cookie })).json()) as { installs: number; totalCount: number }[];
    expect(await list("")).toEqual([expect.objectContaining({ fingerprint: FP, installs: 2, totalCount: 5, route: "api/v3/x" })]);
    expect(await list("?label=demo")).toEqual([expect.objectContaining({ installs: 1, totalCount: 50 })]);
    expect(await list("?label=all")).toEqual([expect.objectContaining({ installs: 3, totalCount: 55 })]);
    expect(await list("?label=test")).toEqual([]);
    expect(await list("?source=client")).toEqual([]);
    expect(await list("?version=1.3.0")).toEqual([expect.objectContaining({ installs: 1, totalCount: 2 })]);
    for (const q of ["?label=x", "?source=db", "?version=a%20b"]) expect((await h.call("GET", `/api/anon${q}`, { cookie })).status, q).toBe(400);
  });

  it("明細：呼叫框、客戶安裝的版本分布、各標籤分布；不存在 404", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    await seed();
    const d = await (await h.call("GET", `/api/anon/${FP}`, { cookie })).json() as Record<string, unknown>;
    expect(d.frames).toEqual(["A.B.C"]);
    expect(d.versions).toEqual([{ version: "1.3.0", installs: 1, total: 2 }, { version: "1.2.0", installs: 1, total: 3 }]);
    expect(d.labels).toEqual([{ label: "customer", installs: 2, totalCount: 5 }, { label: "demo", installs: 1, totalCount: 50 }]);
    expect((await h.call("GET", "/api/anon/ffffffffffffffff", { cookie })).status).toBe(404);
  });

  it("總覽帶近 24 小時新出現的客戶指紋數", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    await seed();
    const o = await (await h.call("GET", "/api/overview", { cookie })).json() as { anonNew24h: number };
    expect(o.anonNew24h).toBe(1);
  });
});

describe("控制台：版本分頁", () => {
  it("補登：寫入並記稽核；重複 409 不留稽核；預發版與多餘欄位 400", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    const ok = await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0", security: true, notesUrl: null } });
    expect(ok.status).toBe(201);
    const rel = await anonDb().first<{ version: string; security: number; published_utc: string }>(`SELECT version, security, published_utc FROM release`);
    expect(rel).toMatchObject({ version: "1.3.0", security: 1 });
    expect((await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0" } })).status).toBe(409);
    expect((await h.call("POST", "/api/releases", { cookie, body: { version: "1.4.0-rc.1" } })).status).toBe(400);
    expect((await h.call("POST", "/api/releases", { cookie, body: { version: "1.4.0", extra: 1 } })).status).toBe(400);
    const audits = await new Db(env.DB).all<{ action: string; target: string }>(`SELECT action, target FROM console_audit WHERE action LIKE 'release.%'`);
    expect(audits).toEqual([{ action: "release.create", target: "1.3.0" }]);
    const list = await (await h.call("GET", "/api/releases", { cookie })).json() as { version: string }[];
    expect(list.map((r) => r.version)).toEqual(["1.3.0"]);
  });

  it("改安全修正與撤回並記稽核；不存在 404；型別錯 400；沒帶 CSRF 標頭被擋", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0" } });
    const r = await h.call("PATCH", "/api/releases/1.3.0", { cookie, body: { withdrawn: true, security: true } });
    expect(r.status).toBe(200);
    expect(await anonDb().first(`SELECT security, withdrawn FROM release`)).toEqual({ security: 1, withdrawn: 1 });
    expect((await h.call("PATCH", "/api/releases/9.9.9", { cookie, body: { withdrawn: true } })).status).toBe(404);
    expect((await h.call("PATCH", "/api/releases/1.3.0", { cookie, body: { withdrawn: "yes" } })).status).toBe(400);
    expect((await h.call("PATCH", "/api/releases/1.3.0", { cookie, body: { version: "2" } })).status).toBe(400);
    expect((await h.call("PATCH", "/api/releases/1.3.0", { cookie, body: { withdrawn: false }, csrf: false })).status).toBe(403);
    const audits = await new Db(env.DB).all<{ action: string }>(`SELECT action FROM console_audit WHERE action LIKE 'release.%' ORDER BY id`);
    expect(audits.map((a) => a.action)).toEqual(["release.create", "release.update"]);
  });
});

describe("審查 M8 版本異動的稽核不會永久遺失", () => {
  const audits = () => new Db(env.DB).all<{ action: string; target: string }>(`SELECT action, target FROM console_audit WHERE action LIKE 'release.%' ORDER BY id`);
  const pending = () => anonDb().all(`SELECT event_id FROM audit_pending`);

  it("core 稽核寫入失敗一次：版本已寫入、待送還在；補送後 core 恰好一筆、待送清空；再補送不重複", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    const core = new Db(env.DB);
    await core.run(`ALTER TABLE console_audit RENAME TO console_audit_x`);
    const res = await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0" } });
    await core.run(`ALTER TABLE console_audit_x RENAME TO console_audit`);
    expect(res.status).toBe(201);
    expect(await anonDb().first(`SELECT version FROM release`)).toEqual({ version: "1.3.0" });
    expect(await pending()).toHaveLength(1);
    expect(await audits()).toEqual([]);
    // 重試補登回 409，也不多留待送
    expect((await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0" } })).status).toBe(409);
    expect(await pending()).toHaveLength(1);
    // 之後的請求會補送
    expect((await h.call("PATCH", "/api/releases/1.3.0", { cookie, body: { withdrawn: true } })).status).toBe(200);
    expect((await audits()).map((a) => a.action)).toEqual(["release.create", "release.update"]);
    expect(await pending()).toHaveLength(0);
  });

  it("補送中途失敗（core 已寫入、待送沒刪成）再補送，不會寫出兩筆", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    const core = new Db(env.DB);
    await core.run(`ALTER TABLE console_audit RENAME TO console_audit_x`);
    await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0" } });
    await core.run(`ALTER TABLE console_audit_x RENAME TO console_audit`);
    const p = await anonDb().first<Record<string, string | null>>(`SELECT * FROM audit_pending`);
    await core.run(
      `INSERT INTO console_audit (event_id, created_utc, actor, session_ref, action, target, summary) VALUES (?, ?, ?, ?, ?, ?, ?)`,
      p!.event_id!, p!.created_utc!, p!.actor!, p!.session_ref!, p!.action!, p!.target!, p!.summary!,
    );
    await flushPendingAudits(core, anonDb());
    expect(await audits()).toEqual([{ action: "release.create", target: "1.3.0" }]);
    expect(await pending()).toHaveLength(0);
  });

  it("r2 反例：兩個補送者並行，舊紀錄刪掉後新紀錄重用編號，慢的補送者不會誤刪新紀錄", async () => {
    const h = consoleHarness();
    const cookie = await h.login();
    const core = new Db(env.DB);
    await core.run(`ALTER TABLE console_audit RENAME TO console_audit_x`);
    await h.call("POST", "/api/releases", { cookie, body: { version: "1.3.0" } });
    await core.run(`ALTER TABLE console_audit_x RENAME TO console_audit`);
    expect(await pending()).toHaveLength(1);
    let interleaved = false;
    // 慢的補送者 A：已讀到舊紀錄，第一次要寫 core 前，B 已經送完並刪掉舊紀錄、又有一筆新異動進待送
    class SlowCore extends Db {
      override async run(sql: string, ...params: Param[]): Promise<number> {
        if (!interleaved) {
          interleaved = true;
          await flushPendingAudits(new Db(env.DB), anonDb());
          const anon = anonDb();
          await anon.batch([pendingAuditStmtIf(anon, Date.UTC(2026, 11, 8, 10, 0, 0),
            { actor: "vendor", sessionRef: "abcd1234", action: "release.update", target: "1.3.0", summary: "{}" }, "1 = 1", [])]);
        }
        return super.run(sql, ...params);
      }
    }
    await flushPendingAudits(new SlowCore(env.DB), anonDb());
    const left = (await anonDb().all<{ action: string }>(`SELECT action FROM audit_pending`)).map((r) => r.action);
    const sent = (await audits()).map((a) => a.action);
    expect({ sent, left }).toEqual({ sent: ["release.create"], left: ["release.update"] });
  });
});
