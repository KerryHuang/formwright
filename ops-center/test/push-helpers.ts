// 雲端推送測試的替身：建實例與金鑰（以測試用 KEY_SEALING_KEY 密封）、組快照、以產品同一套簽法送 POST /v1/push。
import { env } from "cloudflare:workers";
import { handleIngest, type IngestEnv } from "../src/ingest/index";
import { keyAad, type OpenItem, type Snapshot } from "../src/ingest/push";
import { Db } from "../src/shared/db";
import { canonical, sign } from "../src/shared/hmac";
import { importSealingKey, seal } from "../src/shared/sealing";
import { base64url, iso } from "../src/shared/util";
import { anonDb, CHANNEL_ENV, Clock, countingDb, FakeNet, resendOk, runtime, telegramOk } from "./helpers";

export const SEALING_KEY = base64url(new Uint8Array(32).map((_, i) => 100 + i));
export const PUSH_KEY = new Uint8Array(32).map((_, i) => 7 * i + 3);
export const PUSH_KEY_2 = new Uint8Array(32).map((_, i) => 250 - i);
const enc = new TextEncoder();

export async function addInstance(db: Db, id = "c-001", name = "客戶甲雲端", opts: { muted?: boolean } = {}): Promise<void> {
  await db.run(`INSERT INTO instance (id, name, muted, created_utc) VALUES (?, ?, ?, ?)`, id, name, opts.muted ? 1 : 0, "2026-12-01T00:00:00.000Z");
}

export async function addKey(
  db: Db, keyId: string, instanceId: string, raw: Uint8Array,
  o: { state?: string; retireAfter?: string | null } = {},
): Promise<string> {
  const k = (await importSealingKey(SEALING_KEY))!;
  const sealed = await seal(k, raw, keyAad(keyId));
  await db.run(
    `INSERT INTO push_key (key_id, instance_id, sealed, state, created_utc, retire_after_utc) VALUES (?, ?, ?, ?, ?, ?)`,
    keyId, instanceId, sealed, o.state ?? "active", "2026-12-01T00:00:00.000Z", o.retireAfter ?? null,
  );
  return sealed;
}

let nextId = 1;
export function item(o: Partial<OpenItem> = {}): OpenItem {
  return {
    id: nextId++, fingerprint: "1a2b3c4d5e6f7a8b", fingerprintVersion: 1, source: "server", category: "defect", severity: "warning",
    status: "open", code: "InvalidOperationException", titleKey: "ops.title.serverError",
    titleParams: { exceptionType: "InvalidOperationException", route: "api/v3/dynamic/modules/{key}/records" },
    moduleKey: "sample_orders", ruleKind: null, ruleId: null, route: "api/v3/dynamic/modules/{key}/records", count: 3,
    firstSeenUtc: "2026-12-08T09:00:00.000Z", lastSeenUtc: "2026-12-08T09:30:00.000Z", firstVersion: "1.2.0", lastVersion: "1.2.0",
    lastRequestId: "0HN7ABC:00000001", regression: false, reopenCount: 0, ...o,
  };
}

/** 組快照；hash 由內容算（和產品一樣：open、health、openTruncated、有沒有待送的結案變了雜湊就變），測試也可以直接指定。 */
export function snapshot(generated: number, open: OpenItem[], o: Partial<Snapshot> = {}): Snapshot {
  const base = {
    schema: "fw.push.v1" as const, generatedUtc: iso(generated),
    instance: { version: "1.2.0", commit: "abc1234", database: "postgres", pushIntervalMinutes: 1 },
    health: { overall: "ok", checks: [{ code: "db.connect", status: "ok" }] },
    open, openTruncated: 0, resolved: [], resolvedPending: 0, ...o,
  };
  return { ...base, snapshotHash: o.snapshotHash ?? fakeHash(JSON.stringify([base.open, base.health, base.openTruncated, base.resolvedPending > 0])) };
}

export type Proof = NonNullable<Snapshot["absenceProof"]>;

/**
 * 組 v2 快照（o3d §3）：預設完整證明、兩個陣列空；完整時 openTruncated／resolvedPending 預設等於陣列長度。
 * 雜湊和產品 v2 一樣把版本標記、狀態與完整排序後的兩份陣列算進去（§4.2），成員變了雜湊就變；測試也可以直接指定。
 */
export function snapshotV2(generated: number, open: OpenItem[], o: Partial<Omit<Snapshot, "absenceProof">> & { absenceProof?: Partial<Proof> } = {}): Snapshot {
  const proof: Proof = { status: "complete", omittedOpenFingerprints: [], pendingResolvedFingerprints: [], ...o.absenceProof };
  const complete = proof.status === "complete";
  const { absenceProof: _ignored, snapshotHash, ...rest } = o;
  const base = {
    schema: "fw.push.v2" as const, generatedUtc: iso(generated),
    instance: { version: "1.2.0", commit: "abc1234", database: "postgres", pushIntervalMinutes: 1 },
    health: { overall: "ok", checks: [{ code: "db.connect", status: "ok" }] },
    open, openTruncated: complete ? proof.omittedOpenFingerprints.length : 0, resolved: [],
    resolvedPending: complete ? proof.pendingResolvedFingerprints.length : 0, ...rest, absenceProof: proof,
  };
  const sorted = { status: proof.status, o: [...proof.omittedOpenFingerprints].sort(), p: [...proof.pendingResolvedFingerprints].sort() };
  return {
    ...base,
    snapshotHash: snapshotHash ?? fakeHash(JSON.stringify(["fw.push.v2", base.open, base.health, base.openTruncated, base.resolvedPending > 0, sorted])),
  };
}

function fakeHash(text: string): string {
  let h = 0;
  for (let i = 0; i < text.length; i++) h = (h * 31 + text.charCodeAt(i)) >>> 0;
  return h.toString(16).padStart(8, "0").repeat(8);
}

export function pushHarness(opts: { start?: number; env?: Partial<IngestEnv>; net?: FakeNet } = {}) {
  const clock = new Clock(opts.start ?? Date.UTC(2026, 11, 8, 10, 0, 0));
  const net = opts.net ?? resendOk(telegramOk(new FakeNet()));
  const rt = runtime(clock, net);
  const counting = countingDb();
  const ingestEnv: IngestEnv = { DB: env.DB, ANON: env.ANON, KEY_SEALING_KEY: SEALING_KEY, ...CHANNEL_ENV, ...opts.env };

  async function send(body: string, o: { keyId?: string; key?: Uint8Array; ts?: number; sig?: string; headers?: Record<string, string | null> } = {}) {
    const keyId = o.keyId ?? "c-001-k1";
    const ts = String(o.ts ?? Math.floor(clock.t / 1000));
    const text = await canonical(keyId, ts, "POST", "/v1/push", enc.encode(body));
    const sig = o.sig ?? await sign(o.key ?? PUSH_KEY, text);
    const headers = new Headers({ "x-fw-key-id": keyId, "x-fw-timestamp": ts, "x-fw-signature": sig, "content-type": "application/json" });
    for (const [k, v] of Object.entries(o.headers ?? {})) if (v === null) headers.delete(k); else headers.set(k, v);
    return handleIngest(new Request("https://fw-ops-ingest.example.workers.dev/v1/push", { method: "POST", body, headers }), ingestEnv,
      { rt, db: counting.db, anon: anonDb() });
  }

  const push = (s: Snapshot, o: Parameters<typeof send>[1] = {}) => send(JSON.stringify(s), o);
  return { clock, net, rt, ...counting, env: ingestEnv, send, push };
}

export const incidents = () =>
  new Db(env.DB).all<Record<string, unknown>>(`SELECT * FROM incident ORDER BY instance_id, fingerprint`);
export const historyRows = () =>
  new Db(env.DB).all<{ fingerprint: string; transition: string; severity: string; detail: string | null }>(
    `SELECT fingerprint, transition, severity, detail FROM incident_history ORDER BY id`,
  );
/** 去掉雲端事件 dedupe_key 裡的開啟時間，斷言才讀得懂；鍵的完整格式由 outbox-recheck.test.ts 另外驗。 */
const shortKey = (k: string) => k.replace(/^(inc:[^:]+:[^:]+:[a-z]+:\d+):\d{4}-\d\d-\d\dT[\d:.]+Z/, "$1");
export const outbox = async () =>
  (await new Db(env.DB).all<{ dedupe_key: string; channel: string; kind: string; body: string; reply_to_key: string | null; state: string }>(
    `SELECT dedupe_key, channel, kind, body, reply_to_key, state FROM notify_outbox ORDER BY id`,
  )).map((o) => ({ ...o, dedupe_key: shortKey(o.dedupe_key), reply_to_key: o.reply_to_key && shortKey(o.reply_to_key) }));
