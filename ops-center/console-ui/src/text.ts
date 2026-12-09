// 畫面文字與代碼對照（控制台只做繁中，O3-T14）。

export function when(iso: string | null | undefined): string {
  if (!iso) return "—";
  return new Date(iso).toLocaleString("zh-TW", { hour12: false, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
}

export function since(iso: string | null | undefined): string {
  if (!iso) return "—";
  const min = Math.max(0, Math.round((Date.now() - Date.parse(iso)) / 60000));
  if (min < 60) return `${min} 分`;
  const h = Math.floor(min / 60);
  if (h < 48) return `${h} 小時 ${min % 60} 分`;
  return `${Math.floor(h / 24)} 天`;
}

export const SOURCE_TEXT: Record<string, string> = { server: "伺服器", client: "前端" };

export const LABEL_TEXT: Record<string, string> = { customer: "客戶安裝", demo: "示範", dev: "開發", test: "測試", all: "全部" };

export const STATE_TEXT: Record<string, string> = { up: "正常", down: "掛掉", unknown: "未判定" };

export const PUSH_STATE_TEXT: Record<string, string> = { ok: "正常", stale: "推送中斷", unknown: "還沒推過" };

export const KEY_STATE_TEXT: Record<string, string> = { active: "使用中", retiring: "輪替中（到期停用）", revoked: "已撤銷" };

export const INCIDENT_STATUS_TEXT: Record<string, string> = { open: "未處理", acknowledged: "客戶已確認", resolved: "已結案" };

export const SEVERITY_ICON: Record<string, string> = { info: "🔵", warning: "🟠", critical: "🔴" };

export const TRANSITION_TEXT: Record<string, string> = {
  opened: "新開", regressed: "回歸", escalated: "升級", deescalated: "降級", resolved: "結案", vanished: "從快照消失（記為結案）", vendorAck: "廠商確認",
};

export const RESOLVED_REASON_TEXT: Record<string, string> = {
  recovered: "已恢復", expired: "逾期自動結案", ruleResumed: "規則已恢復", ruleDeleted: "規則已刪除", manual: "客戶手動結案",
  missingFromSnapshot: "從快照消失",
};

export const WARNING_TEXT: Record<string, string> = {
  probeScheduleFull: "探測排程已滿：有一分鐘到期的目標超過單輪上限，超出的目標延到下一分鐘優先探",
  emailFallbackNotConfigured: "Email 備援已開但未設定",
};

export function loginErrorText(code: string, retryAfter: number | null): string {
  switch (code) {
    case "codeInvalid":
      return "登入碼錯誤或已失效，請重新取得";
    case "codeFormat":
      return "請輸入 8 碼登入碼";
    case "codeNotSent":
      return "登入碼送不出去，請稍後再試";
    case "codeTooSoon":
    case "codeHourlyLimit":
      return `要碼太頻繁，請 ${retryAfter ?? 60} 秒後再試`;
    case "loginNotConfigured":
      return "控制台登入尚未設定（Telegram 或 session 金鑰），請照部署文件設定";
    case "csrf":
      return "請求被拒絕（來源不符）";
    default:
      return `發生錯誤（${code}），請稍後再試`;
  }
}

/** 輸入框的數字：不是數字就原樣送出讓伺服器拒收（NaN 經 JSON 會變成 null＝回到出廠值，不能靜默發生）。 */
export function toNumber(text: string): number | string {
  const n = Number(text.trim());
  return text.trim() !== "" && Number.isFinite(n) ? n : text;
}
