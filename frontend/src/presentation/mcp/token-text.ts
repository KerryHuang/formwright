import { labelOr } from 'src/domain/ops/ops-format';
import type { McpToken } from 'src/domain/mcp/mcp-types';

type Translate = (key: string, named?: Record<string, unknown>) => string;
type Exists = (key: string) => boolean;

/** 狀態文字：有效、已過期，或「已撤銷（原因）」；沒登記的原因代碼原樣顯示。 */
export function tokenStatusText(t: Translate, te: Exists, k: McpToken): string {
  if (k.status !== 'revoked') return t(`aiTokens.status.${k.status}`);
  if (!k.revokeReason) return t('aiTokens.status.revokedNoReason');
  return t('aiTokens.status.revoked', { reason: labelOr(t, te, `aiTokens.revokeReasons.${k.revokeReason}`, k.revokeReason) });
}

/** 範圍的白話說明；新版後端多了範圍代碼、前端還沒跟上時顯示代碼。 */
export const scopeText = (t: Translate, te: Exists, scope: string) => labelOr(t, te, `aiTokens.scopes.${scope}`, scope);

/** AI 服務連接器的授權（mcp4a）：卡片名稱前加「連接器」標籤、末四碼改顯示「來自 {RedirectHost}」。舊版後端沒有 kind，視為個人權杖。 */
export const isConnector = (k: McpToken) => k.kind === 'oauth';

/** 卡片名稱下的一行：個人權杖是末四碼，連接器是導回主機。 */
export const tokenSourceText = (t: Translate, k: McpToken) =>
  isConnector(k) ? t('aiTokens.connectorFrom', { host: k.redirectHost ?? '' }) : t('aiTokens.last4', { last4: k.last4 });
