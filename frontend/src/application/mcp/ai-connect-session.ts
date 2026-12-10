// AI 服務連接器同意請求憑證在這個分頁裡的保存（mcp4 設計 B-02）：導去登入或帳號步驟前暫存在 sessionStorage，
// 使用中的憑證只在記憶體。網址片段的解析與導頁在 presentation/mcp/ai-connect-ticket。

const STORAGE_KEY = 'fw.aiConnect.hash';
// 同意頁讀完暫存就刪；頁面被 401／403 導走時要靠它重新暫存（#284）
let held: { ticket: string } | null = null;

/** 同意頁登記使用中的憑證；回傳的函式在用掉或離開頁面時呼叫，只放掉自己登記的那一次。 */
export function holdAiConnectTicket(ticket: string): () => void {
  const mine = { ticket };
  held = mine;
  return () => {
    if (held === mine) held = null;
  };
}

/** 暫存網址片段；片段是空的就用使用中的憑證，兩者都沒有就不寫。 */
export function stashAiConnect(hash: string): void {
  const value = hash || (held ? `#${new URLSearchParams({ t: held.ticket })}` : '');
  try {
    if (value) sessionStorage.setItem(STORAGE_KEY, value);
  } catch {
    // 存不了（隱私模式）就只能請使用者回 AI 服務重來：同意頁會顯示「已過期或無效」
  }
}

/** 讀出暫存並刪掉（只用一次）。 */
export function takeAiConnectStash(): string | null {
  try {
    const stored = sessionStorage.getItem(STORAGE_KEY);
    sessionStorage.removeItem(STORAGE_KEY);
    return stored;
  } catch {
    return null;
  }
}

/** 使用者登出＝放棄同意流程：暫存的憑證不留在分頁裡。 */
export function clearAiConnectStash(): void {
  try {
    sessionStorage.removeItem(STORAGE_KEY);
  } catch {
    // 存取不了（隱私模式）代表當初也沒存進去
  }
}
