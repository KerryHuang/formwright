// AI 連線（MCP）個人權杖與管理員頁用的型別（MCP 設計 §13.4）；伺服器省略 null 屬性，所以可空欄位都是可省略。

/** me/mcp 不能用的原因；能用時省略。 */
export type McpReason = 'disabled' | 'notAllowed' | 'policyInvalid' | 'demoSite' | 'accountBlocked';
export type McpTokenStatus = 'active' | 'expired' | 'revoked';
/** 撤銷原因；後四種只出現在 AI 服務連接器的授權（mcp4a）。 */
export type McpRevokeReason = 'owner' | 'admin' | 'userDeactivated' | 'passwordReset' | 'replaced' | 'refreshReuse' | 'codeReuse' | 'client';
/** personal：個人存取權杖；oauth：AI 服務連接器的授權（name 是對方自報的 client 名稱、last4 是空字串）。 */
export type McpTokenKind = 'personal' | 'oauth';

/** me/mcp 的 oauth：AI 服務連接器能不能用（mcp4 設計 §10.2）；reason 在能用時省略。 */
export type McpOAuthReason = 'noPublicHttpsUrl' | 'publicUrlHasPath' | 'disabled' | 'policyInvalid';
export interface McpOAuthStatus { available: boolean; reason?: McpOAuthReason | null }

export interface McpClientExamples { claudeCode: string; codex: string }

export interface McpInfo {
  enabled: boolean;
  canUse: boolean;
  reason?: McpReason | null;
  /** 可建立的範圍。 */
  scopes: string[];
  /** 建立對話框預設勾選的範圍（後端單一來源；寫入範圍預設不勾）。 */
  defaultScopes: string[];
  /** 營運時區的日期（YYYY-MM-DD）；預設與上限都由伺服器依政策算好。 */
  defaultExpiresOn: string;
  maxExpiresOn: string;
  serverUrl: string;
  examples: McpClientExamples;
  /** 舊版後端沒有這個欄位，視為不可用。 */
  oauth?: McpOAuthStatus;
}

export interface McpToken {
  id: number;
  userId: string;
  name: string;
  last4: string;
  scopes: string[];
  createdUtc: string;
  expiresUtc: string;
  expiresOn: string;
  lastUsedUtc?: string | null;
  lastUsedIp?: string | null;
  status: McpTokenStatus;
  revokedUtc?: string | null;
  revokedBy?: string | null;
  revokeReason?: McpRevokeReason | null;
  todayCalls: number;
  /** 舊版後端沒有這兩個欄位，視為個人權杖。 */
  kind?: McpTokenKind;
  redirectHost?: string | null;
}

export interface McpTokenCreated { token: string; item: McpToken }

export interface McpTokenCall {
  id: number;
  action: string;
  tool?: string | null;
  occurredUtc: string;
  result: string;
  reasonCode?: string | null;
}

/** 啟用雙因素的帳號另要 code（帳號安全設計 §8.9）。 */
export interface McpCreateBody { name: string; scopes: string[]; expiresOn: string | null; password: string; code?: string }

/**
 * AI 服務連接器同意頁 inspect 的回應（mcp4 設計 §7.1）。被擋時只有 blocked（主機不允許時加 host）；通過時 blocked 省略，
 * 其餘欄位決定畫面。clientName 是對方自報的不可信文字，只能當純文字顯示。
 */
export interface McpOAuthInspect {
  blocked?: string | null;
  host?: string | null;
  clientName?: string;
  clientHost?: string;
  redirectHost?: string;
  loopback?: boolean;
  userId?: string;
  displayName?: string;
  scopes?: string[];
  defaultScopes?: string[];
  defaultExpiresOn?: string;
  maxExpiresOn?: string;
  reauthRequired?: boolean;
  secondFactorRequired?: boolean;
  existingCount?: number;
  existingLastUsedUtc?: string | null;
  activeCount?: number;
  maxPerUser?: number;
}

export interface McpOAuthApproveBody {
  ticket: string;
  scopes: string[];
  expiresOn: string | null;
  revokeExisting: boolean;
  password?: string;
  code?: string;
  recoveryCode?: string;
}

export interface McpOAuthRedirect { redirectUrl: string }
