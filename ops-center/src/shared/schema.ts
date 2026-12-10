// 契約驗證（設計 §5.2、§7.2、§8、O3-AC22、O3-AC33）：shared/ops-center/*.schema.json 的子集直譯器。
// Workers 執行環境不允許 eval／new Function，Ajv 這類產生程式碼的驗證器不能用，所以只實作契約用到的關鍵字：
// type、const、enum、properties、required、additionalProperties（只收 false）、items、pattern、minLength、maxLength、
// minimum、maximum、minItems、maxItems。schema 用到其他關鍵字時直接丟錯（不靜默略過，見 assertSupported）。
// 產品端用 JsonSchema.Net 驗同一份 schema；兩邊跑同一批案例（shared/ops-center/cases/），結果必須一致。

import pushSchema from "../../../shared/ops-center/push.v1.schema.json";
import pushV2Schema from "../../../shared/ops-center/push.v2.schema.json";
import releaseAdminSchema from "../../../shared/ops-center/release-admin.v1.schema.json";
import releasesSchema from "../../../shared/ops-center/releases.v1.schema.json";
import telemetrySchema from "../../../shared/ops-center/telemetry.v1.schema.json";

export type Schema = Record<string, unknown>;
export type Verdict = { ok: true } | { ok: false; path: string };

const SUPPORTED = new Set([
  "$schema", "$id", "$comment", "type", "const", "enum", "properties", "required", "additionalProperties", "items",
  "pattern", "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems",
]);

const regexCache = new Map<string, RegExp>();
function regex(p: string): RegExp {
  let r = regexCache.get(p);
  if (!r) regexCache.set(p, (r = new RegExp(p, "u")));
  return r;
}

function typeOf(v: unknown): string {
  if (v === null) return "null";
  if (Array.isArray(v)) return "array";
  if (typeof v === "number") return Number.isInteger(v) ? "integer" : "number";
  return typeof v;
}

function typeMatches(want: string, v: unknown): boolean {
  const got = typeOf(v);
  return want === got || (want === "number" && got === "integer");
}

function deepEqual(a: unknown, b: unknown): boolean {
  if (a === b) return true;
  if (typeof a !== "object" || typeof b !== "object" || a === null || b === null) return false;
  if (Array.isArray(a) !== Array.isArray(b)) return false;
  const ka = Object.keys(a);
  const kb = Object.keys(b);
  return ka.length === kb.length && ka.every((k) => deepEqual((a as Record<string, unknown>)[k], (b as Record<string, unknown>)[k]));
}

const esc = (k: string) => k.replace(/~/g, "~0").replace(/\//g, "~1");

/** 驗證；不合格回第一個不合格的位置（JSON Pointer，"" 是根）。 */
export function validate(schema: Schema, value: unknown, path = ""): Verdict {
  const fail = (p = path): Verdict => ({ ok: false, path: p });
  if ("const" in schema && !deepEqual(schema.const, value)) return fail();
  if (Array.isArray(schema.enum) && !schema.enum.some((e) => deepEqual(e, value))) return fail();
  if (schema.type !== undefined) {
    const types = Array.isArray(schema.type) ? (schema.type as string[]) : [schema.type as string];
    if (!types.some((t) => typeMatches(t, value))) return fail();
  }
  if (typeof value === "string") {
    const len = [...value].length;
    if (typeof schema.minLength === "number" && len < schema.minLength) return fail();
    if (typeof schema.maxLength === "number" && len > schema.maxLength) return fail();
    if (typeof schema.pattern === "string" && !regex(schema.pattern).test(value)) return fail();
  }
  if (typeof value === "number") {
    if (typeof schema.minimum === "number" && value < schema.minimum) return fail();
    if (typeof schema.maximum === "number" && value > schema.maximum) return fail();
  }
  if (Array.isArray(value)) {
    if (typeof schema.minItems === "number" && value.length < schema.minItems) return fail();
    if (typeof schema.maxItems === "number" && value.length > schema.maxItems) return fail();
    if (schema.items && typeof schema.items === "object") {
      for (let i = 0; i < value.length; i++) {
        const r = validate(schema.items as Schema, value[i], `${path}/${i}`);
        if (!r.ok) return r;
      }
    }
  }
  if (typeOf(value) === "object") {
    const obj = value as Record<string, unknown>;
    const props = (schema.properties ?? {}) as Record<string, Schema>;
    for (const k of (schema.required ?? []) as string[]) if (!Object.hasOwn(obj, k)) return fail(`${path}/${esc(k)}`);
    if (schema.additionalProperties === false) {
      for (const k of Object.keys(obj)) if (!Object.hasOwn(props, k)) return fail(`${path}/${esc(k)}`);
    }
    for (const [k, sub] of Object.entries(props)) {
      if (!Object.hasOwn(obj, k)) continue;
      const r = validate(sub, obj[k], `${path}/${esc(k)}`);
      if (!r.ok) return r;
    }
  }
  return { ok: true };
}

/** schema 只能用直譯器實作的關鍵字；additionalProperties 只收 false。模組載入時檢查全部契約。 */
export function assertSupported(schema: Schema, at = "#"): void {
  for (const k of Object.keys(schema)) if (!SUPPORTED.has(k)) throw new Error(`契約用了不支援的關鍵字 ${k}（${at}）`);
  if ("additionalProperties" in schema && schema.additionalProperties !== false) throw new Error(`additionalProperties 只支援 false（${at}）`);
  for (const [k, sub] of Object.entries((schema.properties ?? {}) as Record<string, Schema>)) assertSupported(sub, `${at}/properties/${k}`);
  if (schema.items && typeof schema.items === "object") assertSupported(schema.items as Schema, `${at}/items`);
}

export const TELEMETRY_SCHEMA = telemetrySchema as Schema;
export const RELEASES_SCHEMA = releasesSchema as Schema;
export const RELEASE_ADMIN_SCHEMA = releaseAdminSchema as Schema;
/** 雲端事件快照（o3c，§5.2）。 */
export const PUSH_SCHEMA = pushSchema as Schema;
/** 雲端事件快照 v2（o3d §3：多了缺席證明）；收件依 body 的 schema 欄位選版本，見 push-contract.ts。 */
export const PUSH_V2_SCHEMA = pushV2Schema as Schema;
for (const s of [TELEMETRY_SCHEMA, RELEASES_SCHEMA, RELEASE_ADMIN_SCHEMA, PUSH_SCHEMA, PUSH_V2_SCHEMA]) assertSupported(s);
