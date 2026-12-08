// 發版登記（設計 §8.1、O3-T12）：release.yml 以 HMAC（金鑰編號 release，Worker secret RELEASE_HMAC_KEY）
// POST /v1/admin/releases。同一版重送只更新發布時間、說明網址與「含安全修正」（只會從否變是，控制台改過的不被倒回）；
// 已撤回的維持撤回。金鑰沒設定時一律 401 unknownKey（fail closed）。

import type { Db } from "../shared/db";
import { verifySigned } from "../shared/hmac";
import type { Runtime } from "../shared/runtime";
import { RELEASE_ADMIN_SCHEMA, validate } from "../shared/schema";
import { fromBase64url, iso } from "../shared/util";

/** 發版登記 body 上限（技術限制，同推送）。 */
export const ADMIN_MAX_BYTES = 64 * 1024;
export const RELEASE_KEY_ID = "release";
const MIN_KEY_BYTES = 32;

export interface ReleaseEnv {
  RELEASE_HMAC_KEY?: string;
}

interface Body {
  version: string;
  publishedUtc: string;
  security: boolean;
  notesUrl: string | null;
}

export async function registerRelease(req: Request, env: ReleaseEnv, anon: Db, rt: Runtime): Promise<Response> {
  const v = await verifySigned(req, ADMIN_MAX_BYTES, rt.now(), async (keyId) => {
    if (keyId !== RELEASE_KEY_ID) return "unknown";
    const key = env.RELEASE_HMAC_KEY?.trim() ? fromBase64url(env.RELEASE_HMAC_KEY.trim()) : null;
    return key && key.byteLength >= MIN_KEY_BYTES ? { key } : "unknown";
  });
  if (!v.ok) return Response.json({ code: v.code }, { status: v.status, headers: v.headers });
  let body: unknown;
  try {
    body = JSON.parse(new TextDecoder("utf-8", { fatal: true, ignoreBOM: false }).decode(v.body));
  } catch {
    return Response.json({ code: "invalidPayload", path: "" }, { status: 400 });
  }
  const verdict = validate(RELEASE_ADMIN_SCHEMA, body);
  if (!verdict.ok) return Response.json({ code: "invalidPayload", path: verdict.path }, { status: 400 });
  const b = body as Body;
  const now = iso(rt.now());
  await anon.run(
    `INSERT INTO release (version, published_utc, security, notes_url, withdrawn, created_utc, updated_utc)
     VALUES (?1, ?2, ?3, ?4, 0, ?5, ?5)
     ON CONFLICT(version) DO UPDATE SET
       published_utc = excluded.published_utc, notes_url = excluded.notes_url,
       security = MAX(security, excluded.security), updated_utc = excluded.updated_utc`,
    b.version, b.publishedUtc, b.security ? 1 : 0, b.notesUrl, now,
  );
  return Response.json({ version: b.version }, { status: 200 });
}
