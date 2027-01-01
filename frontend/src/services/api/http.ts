import axios, { AxiosError } from 'axios';
import { currentLocale, tFor } from 'src/i18n/translate';
import type { RestoreMissing } from 'src/domain/dynamic/deleted-records';
import type { BlockingOption, BlockingRef, DeleteCheck } from 'src/domain/dynamic/types';
import type { UpgradePreview } from 'src/services/api/dynamic-api';
import { recordFailedRequest } from 'src/services/ops/last-failure';

export interface ApiError {
  status: number;
  errors?: Record<string, string[]>;
  message?: string;
  /** Machine-readable reason: passwordChangeRequired / twoFactorEnrollmentRequired on 403, stale / ledgerFreezeConfirm on 409, network when the request never got a response, timeout when it gave up waiting (a network failure too). */
  code?: string;
  /** Values that go with code, e.g. { count } for ledgerFreezeConfirm. */
  params?: Record<string, unknown>;
  /** 409 on delete: records that still reference the target. */
  references?: BlockingRef[];
  total?: number;
  /** 409 on group delete: field option scopes that still name the group. */
  blockingOptions?: BlockingOption[];
  /** 409 on module/field/block delete: why it is blocked, or the fresh check when the confirmed purge count is stale. */
  deleteCheck?: DeleteCheck;
  /** 409 upgradeBlocked on apply: the fresh preview (blockers included) to redraw the update page with. */
  upgradePreview?: UpgradePreview;
  /** 409 還原已刪除的記錄被擋：要先還原哪些參照目標。 */
  restoreMissing?: RestoreMissing;
  /** 後端的 X-Request-Id（沒有標頭時取主體的 traceId）；5xx 的 message 尾端附前 8 碼當錯誤代碼。 */
  requestId?: string;
}

/** 沒拿到回應的連線問題（斷線或逾時）。 */
export const isNetworkFailure = (e: ApiError): boolean => e.code === 'network' || e.code === 'timeout';

export const isForbidden = (e: unknown): boolean => (e as ApiError | null)?.status === 403;

export const http = axios.create({ baseURL: '/api/v3/dynamic' });

// 後端訊息依 X-Locale 回傳；目前介面語系在啟動時已從 formwright.locale 讀入，登入前的請求也帶
http.interceptors.request.use((config) => {
  config.headers.set('X-Locale', currentLocale());
  return config;
});

/** axios 沒拿到回應的原因裡，真正屬於連線問題的（斷線、逾時）；取消請求與其他例外不算。 */
const NETWORK_CODES = ['ERR_NETWORK', 'ECONNABORTED', 'ETIMEDOUT'];

/** 瀏覽器自己中止請求（換頁、卸載）時 XHR adapter 也用 ECONNABORTED，訊息固定是這句；不是連線問題。 */
const isBrowserAbort = (err: { code?: string; message?: string } | undefined) => err?.code === 'ECONNABORTED' && err.message === 'Request aborted';

export interface AuthHandlers {
  onUnauthorized(): void;
  onPasswordChangeRequired(): void;
  onTwoFactorEnrollmentRequired(): void;
}

let authHandlers: AuthHandlers | undefined;
export const setAuthHandlers = (h: AuthHandlers) => { authHandlers = h; };

/** 警告確認（s2g4 C-07）：後端回 409 並在 params.warnings 列出要確認的鍵時，問使用者；同意就帶 X-Acknowledge 重送同一個請求。匯入另外帶命中的列（params.warningRows）。 */
export interface WarningRow { line: number; message: string }
/** 匯入的確認綁著它送出的那個檔案：signal 中止（對話框關了）之後不再問，問到一半的也不重送。 */
export interface WarningContext { fileName: string; signal: AbortSignal }
export type WarningConfirm = (message: string, rows?: WarningRow[], context?: WarningContext) => Promise<boolean>;
declare module 'axios' {
  interface AxiosRequestConfig { warningContext?: WarningContext | undefined }
}
let warningConfirm: WarningConfirm | undefined;
export const setWarningConfirm = (c: WarningConfirm | undefined) => { warningConfirm = c; };

export const ACKNOWLEDGE_HEADER = 'X-Acknowledge';

/** 409 回應要確認的警告鍵（params.warnings，逗號分隔）；不是警告時 undefined。 */
export function warningKeys(err: ApiError): string[] | undefined {
  const raw = err.status === 409 ? err.params?.warnings : undefined;
  if (typeof raw !== 'string') return undefined;
  const keys = raw.split(',').map((k) => k.trim()).filter(Boolean);
  return keys.length > 0 ? keys : undefined;
}

/** 後端 request id 是 W3C trace id（32 個小寫十六進位字元）；其他值不當錯誤代碼，也不送進錯誤回報。 */
const REQUEST_ID = /^[0-9a-f]{32}$/;

function readRequestId(headers: unknown, data: { traceId?: unknown } | undefined): string | undefined {
  const h = headers as { get?: (name: string) => unknown; [k: string]: unknown } | undefined;
  const raw = typeof h?.get === 'function' ? h.get('x-request-id') : h?.['x-request-id'];
  const id = raw ?? data?.traceId;
  return typeof id === 'string' && REQUEST_ID.test(id) ? id : undefined;
}

/** 5xx：沒有訊息時退回四語「系統發生錯誤」；有 request id 就在同一行尾端接錯誤代碼（使用者裁決 B2，O1 計畫判斷 J23）。 */
function serverErrorMessage(message: string | undefined, requestId: string | undefined): string {
  const t = tFor(currentLocale());
  const text = message || t('common.serverError');
  return requestId ? text + t('common.errorCode', { code: requestId.slice(0, 8) }) : text;
}

/** 等回應等到放棄（請求設了 timeout）：XHR adapter 用 ECONNABORTED 加 "timeout of …ms exceeded"，fetch 用 ETIMEDOUT。 */
const isTimeout = (err: { code?: string; message?: string } | undefined) =>
  err?.code === 'ETIMEDOUT' || (err?.code === 'ECONNABORTED' && !!err.message?.startsWith('timeout'));

export function toApiError(e: unknown): ApiError {
  const err = e as AxiosError<{ traceId?: string; errors?: Record<string, string[]>; message?: string; code?: string; params?: Record<string, unknown>; title?: string; references?: BlockingRef[]; total?: number; blockingOptions?: BlockingOption[] } & Partial<DeleteCheck> & Partial<RestoreMissing>>;
  if (!err?.response) {
    return NETWORK_CODES.includes(err?.code ?? '') && !isBrowserAbort(err)
      ? { status: 0, code: isTimeout(err) ? 'timeout' : 'network', message: tFor(currentLocale())('common.networkError') }
      : { status: 0, message: err?.message };
  }
  const { status, headers } = err.response;
  // 代理回的 502 之類可能是 HTML 字串，不是物件
  const data = typeof err.response.data === 'object' ? err.response.data : undefined;
  const requestId = readRequestId(headers, data);
  const rid = requestId ? { requestId } : {};
  // 400 也保留 code：重設密碼頁靠 resetLinkInvalid 分辨「連結失效」（au1b 走查 G1）
  if (status === 400) return { status, errors: data?.errors, message: data?.title, ...(data?.code ? { code: data.code } : {}), ...rid };
  const base = { status, message: status >= 500 ? serverErrorMessage(data?.message ?? data?.title, requestId) : data?.message ?? data?.title, ...(data?.code ? { code: data.code } : {}), ...(data?.params ? { params: data.params } : {}), ...rid };
  if (status === 409 && data?.blockers && data.purge)
    return { ...base, deleteCheck: { canDelete: !!data.canDelete, blockers: data.blockers, purge: data.purge } };
  if (status === 409 && data?.missing)
    return { ...base, restoreMissing: { missing: data.missing, missingTotal: data.missingTotal ?? data.missing.length, hiddenMissing: data.hiddenMissing ?? 0 } };
  if (status === 409 && data?.blockingOptions) return { ...base, blockingOptions: data.blockingOptions };
  if (status === 409 && data?.code === 'upgradeBlocked') return { ...base, upgradePreview: data as unknown as UpgradePreview };
  return status === 409 && data?.references ? { ...base, references: data.references, total: data.total } : base;
}

// Only a failed sign-in attempt is a plain 401; elsewhere under /auth/ (logout, change-password, options) a 401 means the session expired.
const SIGN_IN_URLS = ['/auth/login', '/auth/demo-login'];

/** Session-level reactions to a failed response. Requests that bypass the interceptor (validateStatus) call this themselves. */
export function handleAuthFailure(err: ApiError, url?: string) {
  if (err.status === 401 && !SIGN_IN_URLS.includes(url ?? '')) authHandlers?.onUnauthorized();
  else if (err.status === 403 && err.code === 'passwordChangeRequired') authHandlers?.onPasswordChangeRequired();
  else if (err.status === 403 && err.code === 'twoFactorEnrollmentRequired') authHandlers?.onTwoFactorEnrollmentRequired();
}

/** blob 下載用 validateStatus 繞過 interceptor，由這裡解析錯誤本文（Blob；不是 JSON 就只留狀態碼）、記失敗請求、做 auth 反應並丟出 ApiError。 */
export async function throwIfBlobError(r: { status: number; data: Blob; headers?: unknown }): Promise<void> {
  if (r.status < 400) return;
  let body: unknown;
  try { body = JSON.parse(await r.data.text()); } catch { body = undefined; }
  const err = toApiError({ response: { status: r.status, headers: r.headers, data: body } });
  if (err.requestId) recordFailedRequest(err.requestId);
  handleAuthFailure(err);
  throw err;
}

http.interceptors.response.use((r) => r, async (e) => {
  const err = toApiError(e);
  const config = (e as AxiosError)?.config;
  const keys = warningKeys(err);
  // 警告不是失敗：確認後帶上已確認的鍵重送（同一請求可能接著出現下一層警告，鍵累加）；不確認就照一般 409 交回呼叫端
  const context = config?.warningContext;
  if (keys && config && warningConfirm && !context?.signal.aborted
    && await warningConfirm(err.message ?? '', err.params?.warningRows as WarningRow[] | undefined, context) && !context?.signal.aborted) {
    const before = String(config.headers?.get?.(ACKNOWLEDGE_HEADER) ?? '').split(',').filter(Boolean);
    config.headers.set(ACKNOWLEDGE_HEADER, [...new Set([...before, ...keys])].join(','));
    return http.request(config);
  }
  if (err.requestId) recordFailedRequest(err.requestId);
  handleAuthFailure(err, config?.url);
  return Promise.reject(err);
});
