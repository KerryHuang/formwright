// 推播與控制台用的事件標題（設計 §6.5「推播內容」、§14「輸入不可信」）：依 titleKey＋白名單參數以繁中組字。
// 組字表和產品的四語檔分開維護（只做繁中，O3-T14）；不認得的代碼直接顯示代碼。
// 參數都是實例送來的字串（可能是攻擊者塞的）：再過一次格式白名單，不合格顯示成「（略）」；只用代碼查表與數字組字。

export const PARAM_RE = /^[A-Za-z0-9_.:{}/<>@-]{1,200}$/;
const OMITTED = "（略）";

export type TitleParams = Record<string, unknown>;

function p(params: TitleParams, key: string): string {
  const v = params[key];
  if (typeof v === "number" && Number.isFinite(v)) return String(v);
  if (typeof v === "string") return PARAM_RE.test(v) ? v : OMITTED;
  return "";
}

const STATUS: Record<string, string> = {
  ok: "正常", warning: "警告", critical: "嚴重", error: "檢查失敗", notConfigured: "未設定", notApplicable: "不適用", pending: "尚未檢查",
};

/** 標題代碼 → 繁中標題。 */
export function titleText(titleKey: string, params: TitleParams): string {
  const route = () => (p(params, "route") ? `（${p(params, "route")}）` : "");
  switch (titleKey) {
    case "ops.title.serverError": return `伺服器錯誤：${p(params, "exceptionType") || "未知"}${route()}`;
    case "ops.title.clientError": return `前端錯誤：${p(params, "errorName") || "Error"}${route()}`;
    case "ops.title.adminChanged": return `系統管理員權限異動：${p(params, "change") === "granted" ? "授予" : "收回"}`;
    case "ops.title.privilegeChanged": return `系統權限異動：${p(params, "change") === "granted" ? "授予" : "收回"}`;
    case "ops.title.channelFailed": return `告警信寄不出去（${p(params, "stage")}${p(params, "serverCode") ? `，回應碼 ${p(params, "serverCode")}` : ""}）`;
    case "ops.title.accountMailFailed": return `帳號信寄不出去（${p(params, "stage")}）`;
    case "ops.title.rulePaused": return `規則「${p(params, "ruleKey")}」連續失敗 ${p(params, "failures")} 次，已自動暫停`;
    case "ops.title.mcpWriteLoop": return `AI 連線寫入迴圈（權杖 #${p(params, "tokenId")}，${p(params, "minutes")} 分鐘內 ${p(params, "count")} 次）`;
    case "ops.title.mcpDesignWriteLoop": return `AI 設計寫入迴圈（權杖 #${p(params, "tokenId")}，${p(params, "minutes")} 分鐘內 ${p(params, "count")} 次）`;
    case "ops.title.telemetryRejected": return `匿名回報被拒收（欄位 ${p(params, "path") || "—"}）`;
    case "ops.title.centerPushRejected": return `事件推送被維運中心拒收（HTTP ${p(params, "status") || "—"}，欄位 ${p(params, "path") || "—"}）`;
    case "ops.title.adminEmailChanged": return "系統管理員的 Email 被修改";
    case "ops.title.adminPasswordReset": return "系統管理員的密碼被重設";
    case "ops.title.adminTwoFactorReset": return "系統管理員的兩步驟驗證被重設";
    case "ops.title.organizationGranted": return "有人取得組織管理權限";
    case "ops.title.twoFactorFailures": return "兩步驟驗證連續失敗";
    case "ops.title.rescueConfigLeft": return "救援設定沒有移除";
    case "ops.title.keysNotPersisted": return "登入金鑰沒有保存到磁碟";
    case "ops.title.keysMayBeLost": return "登入金鑰可能遺失";
  }
  if (titleKey.startsWith("ops.title.health.")) {
    const status = p(params, "status");
    return `健康檢查「${titleKey.slice("ops.title.health.".length)}」${STATUS[status] ?? status}`;
  }
  if (titleKey.startsWith("ops.title.config.")) {
    return `規則「${p(params, "ruleKey")}」設定有問題：${titleKey.slice("ops.title.config.".length)}`;
  }
  return PARAM_RE.test(titleKey) ? titleKey : OMITTED;
}

export const CATEGORY_TEXT: Record<string, string> = { defect: "產品缺陷", infra: "基礎設施", security: "安全", config: "客戶設定" };
export const SEVERITY_TEXT: Record<string, string> = { info: "資訊", warning: "警告", critical: "嚴重" };
export const SEVERITY_ICON: Record<string, string> = { info: "🔵", warning: "🟠", critical: "🔴" };
