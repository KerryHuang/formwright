// AI 服務連接器同意頁的網址片段（mcp4 設計 §6.4、§7.1）：授權端點把同意請求憑證放在 #t= 後面，不進伺服器 log、不隨 Referer 送出。
// 未登入時登入頁的 redirect 參數是 query string，帶著 # 會讓憑證跑進網址列的 query（重新整理就送到伺服器），
// 所以導去登入前先把片段存進這個分頁的 sessionStorage，redirect 只帶路徑；同意頁先讀網址片段，沒有才讀暫存，讀完就刪。

export const AI_CONNECT_PATH = '/account/ai-connect';
const STORAGE_KEY = 'fw.aiConnect.hash';
// 同意頁讀完暫存就刪，使用中的憑證只在記憶體；頁面被 401／403 導走時要靠它重新暫存（#284）
let held: { ticket: string } | null = null;

export interface AiConnectFragment {
  ticket: string | null;
  error: string | null;
  host: string | null;
}

/** 導頁時要看的目的地欄位（Vue Router 的路由位置）。 */
export interface RouteTarget {
  path: string;
  fullPath: string;
  hash: string;
  matched: readonly { path: string }[];
}

/**
 * 是不是同意頁：依 Router 實際匹配到的路由紀錄判斷，不比對網址字串——Router 預設不分大小寫、接受尾斜線，
 * `/Account/Ai-Connect/` 也會開到同意頁，字串比對會漏掉而讓憑證進 query。
 */
export const isAiConnectRoute = (to: Pick<RouteTarget, 'matched'>) => to.matched.some((r) => r.path === AI_CONNECT_PATH);

/** 同意頁登記使用中的憑證；回傳的函式在用掉或離開頁面時呼叫，只放掉自己登記的那一次。 */
export function holdAiConnectTicket(ticket: string): () => void {
  const mine = { ticket };
  held = mine;
  return () => {
    if (held === mine) held = null;
  };
}

/** 使用者登出＝放棄同意流程：暫存的憑證不留在分頁裡。 */
export function clearAiConnectStash(): void {
  try {
    sessionStorage.removeItem(STORAGE_KEY);
  } catch {
    // 存取不了（隱私模式）代表當初也沒存進去
  }
}

/** 要導去登入頁時的 redirect：同意頁就把片段暫存、只回標準路徑；其他頁照舊回完整路徑。 */
export function loginRedirectOf(to: RouteTarget): string {
  if (!isAiConnectRoute(to)) return to.fullPath;
  const hash = to.hash || (held ? `#${new URLSearchParams({ t: held.ticket })}` : '');
  try {
    if (hash) sessionStorage.setItem(STORAGE_KEY, hash);
  } catch {
    // 存不了（隱私模式）就只能請使用者回 AI 服務重來：同意頁會顯示「已過期或無效」
  }
  return AI_CONNECT_PATH;
}

/**
 * 登入後還要先完成帳號要求（強制改密碼、強制綁雙因素）時的導頁（設計 §7.1：先完成帳號要求、再續行同意流程）：
 * 目的地是同意頁就暫存片段、帶 redirect=同意頁路徑；其他頁照舊只回那一頁。
 */
export function accountStepLocation(stepPath: string, to: RouteTarget): string | { path: string; query: { redirect: string } } {
  if (!isAiConnectRoute(to)) return stepPath;
  return { path: stepPath, query: { redirect: loginRedirectOf(to) } };
}

/** 帳號要求完成後回哪裡：redirect 是同意頁就回同意頁（從暫存讀憑證），其他一律回首頁（沿用原本行為）。 */
export function resumeAfterAccountStep(redirect: unknown): string {
  return redirect === AI_CONNECT_PATH ? AI_CONNECT_PATH : '/';
}

/** 解析 #t=…／#error=…&host=…；網址沒有就讀暫存。讀到的暫存一律刪掉（只用一次）。 */
export function takeAiConnectFragment(hash: string): AiConnectFragment {
  let stored: string | null = null;
  try {
    stored = sessionStorage.getItem(STORAGE_KEY);
    sessionStorage.removeItem(STORAGE_KEY);
  } catch {
    stored = null;
  }
  const source = hash && hash.length > 1 ? hash : stored ?? '';
  const params = new URLSearchParams(source.startsWith('#') ? source.slice(1) : source);
  const value = (k: string) => {
    const v = params.get(k);
    return v ? v : null;
  };
  return { ticket: value('t'), error: value('error'), host: value('host') };
}

/** 手冊「用 Claude、ChatGPT 的連接器連線」一節（同 ops-format 的 UPGRADE_GUIDE_URL 寫法）。 */
export const AI_CONNECT_GUIDE_URL = 'https://github.com/KerryHuang/formwright/blob/main/docs/manual.md#2410-用-claudechatgpt-的連接器連線';

/** 整頁導到 AI 服務（允許、拒絕之後）；獨立成函式，測試可以替換。 */
export function leavePage(url: string): void {
  window.location.assign(url);
}
