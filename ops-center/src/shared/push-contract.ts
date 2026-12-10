// 推送快照的完整驗證（o3d 設計 §3.2、§3.3、§7）：依 body 的 schema 欄位選 v1／v2 契約，再做 JSON schema 表達不了的跨欄位檢查。
// 產品端 OpsCenterSchemas.PushError 實作同一套規則，兩邊跑同一批案例（shared/ops-center/cases/push.v2.json），回同一個 JSON Pointer。

import limits from "../../../shared/ops-center/limits.json";
import { PUSH_SCHEMA, PUSH_V2_SCHEMA, validate, type Verdict } from "./schema";

/**
 * 缺席證明兩個陣列合計的技術上界（§5.1、§5.2）：由共用 limits 推導，不另寫數字；v2 schema 的 maxItems 與它有一致性測試。
 * 這不是產品的出廠政策值（ops.centerPushProofMaxFingerprints），維運中心不知道也不驗客戶本輪的政策值。
 */
export const PROOF_MAX_FINGERPRINTS: number =
  Math.floor((limits.pushMaxBytes - limits.pushByteMargin) / limits.proofFingerprintBytes);

interface Body {
  schema: string;
  open: { fingerprint: string }[];
  resolved: { fingerprint: string }[];
  openTruncated: number;
  resolvedPending: number;
  absenceProof?: { status: string; omittedOpenFingerprints: string[]; pendingResolvedFingerprints: string[] };
}

/**
 * 驗一份推送：合格回 ok，否則回第一個不合格的欄位路徑。不認得的 schema 版本照 v1 驗（/schema 不合）。
 * 檢查順序（兩端一致）：schema → open[]、resolved[] 各自指紋不重複 → v2 缺席證明的語意。
 */
export function validatePush(body: unknown): Verdict {
  const isObject = typeof body === "object" && body !== null && !Array.isArray(body);
  const version = isObject ? (body as { schema?: unknown }).schema : undefined;
  // 不認得的版本直接拒收在 /schema（§6），不拿 v1 驗：v1 會先撞到 v2 才有的欄位，回報的路徑誤導
  if (isObject && Object.hasOwn(body, "schema") && version !== "fw.push.v1" && version !== "fw.push.v2") return fail("/schema");
  const v2 = version === "fw.push.v2";
  const verdict = validate(v2 ? PUSH_V2_SCHEMA : PUSH_SCHEMA, body);
  if (!verdict.ok) return verdict;
  const snap = body as Body;
  // 同一個指紋在 open[] 或 resolved[] 出現兩次就整份拒收（審查 S7、複審 r5 M2）；同一指紋同時在兩邊是允許的（未結優先，§5.4）
  for (const [name, list] of [["open", snap.open], ["resolved", snap.resolved]] as const) {
    const seen = new Set<string>();
    for (const [i, it] of list.entries()) {
      if (seen.has(it.fingerprint)) return fail(`/${name}/${i}/fingerprint`);
      seen.add(it.fingerprint);
    }
  }
  return v2 ? proofError(snap) : { ok: true };
}

const fail = (path: string): Verdict => ({ ok: false, path });

/** JSON 整數字面值（沒有小數點與指數）。 */
const INTEGER_LITERAL = /^-?(?:0|[1-9][0-9]*)$/;

/**
 * 解析推送原文（o3d §14 O3D-I14）：數字照原文判斷，只有整數字面值保留數值；小數點、指數寫法換成 NaN，
 * 驗證時就不是整數、也不比範圍（0.99999999999999999 這類原文解析成 double 會捨入成 1，不能放行）。
 * 產品端 ContractSchema 用同一條規則讀原文，兩端對同一份原文結果相同。執行環境沒提供數字原文時也換成 NaN（fail closed）。
 * 原文不是合法 JSON 時丟 SyntaxError，由呼叫端回 400。
 */
export function parsePushBody(text: string): unknown {
  return JSON.parse(text, (_key, value: unknown, context?: { source?: string }) =>
    typeof value === "number" && !(typeof context?.source === "string" && INTEGER_LITERAL.test(context.source)) ? Number.NaN : value);
}

/** v2 缺席證明的跨欄位限制（§3.2、§7）：不修成合法快照，回第一個違例的路徑。 */
function proofError(snap: Body): Verdict {
  const proof = snap.absenceProof!;
  const omitted = proof.omittedOpenFingerprints;
  const pending = proof.pendingResolvedFingerprints;
  const base = "/absenceProof";
  // 非完整：兩個陣列都必須是空的（沒有「前 N 件可用」的語意）；長度不符回陣列路徑
  if (proof.status !== "complete") {
    if (omitted.length > 0) return fail(`${base}/omittedOpenFingerprints`);
    if (pending.length > 0) return fail(`${base}/pendingResolvedFingerprints`);
    return { ok: true };
  }
  const open = new Set(snap.open.map((o) => o.fingerprint));
  const resolved = new Set(snap.resolved.map((r) => r.fingerprint));
  // 各自依 ordinal 嚴格遞增（同時擋重複）；省略未結不得在 open[]／resolved[]；待送結案不得在省略未結、open[]、resolved[]
  for (const [i, fp] of omitted.entries()) {
    if ((i > 0 && !(omitted[i - 1]! < fp)) || open.has(fp) || resolved.has(fp)) return fail(`${base}/omittedOpenFingerprints/${i}`);
  }
  const omittedSet = new Set(omitted);
  for (const [i, fp] of pending.entries()) {
    if ((i > 0 && !(pending[i - 1]! < fp)) || omittedSet.has(fp) || open.has(fp) || resolved.has(fp)) {
      return fail(`${base}/pendingResolvedFingerprints/${i}`);
    }
  }
  if (omitted.length !== snap.openTruncated) return fail(`${base}/omittedOpenFingerprints`);
  if (pending.length !== snap.resolvedPending) return fail(`${base}/pendingResolvedFingerprints`);
  if (omitted.length + pending.length > PROOF_MAX_FINGERPRINTS) return fail(base);
  return { ok: true };
}
