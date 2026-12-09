// 控制台 API client：同源呼叫，寫入帶 X-FW-Console 標頭（CSRF，§13.2.5）；401 交給畫面切回登入頁。

export class ApiError extends Error {
  constructor(
    public status: number,
    public code: string,
    public retryAfter: number | null,
    public detail: Record<string, unknown>,
  ) {
    super(code);
  }
}

let onUnauthorized: () => void = () => {};
export function setUnauthorizedHandler(fn: () => void): void {
  onUnauthorized = fn;
}

export async function api<T>(method: string, path: string, body?: unknown, opts: { quiet401?: boolean } = {}): Promise<T> {
  const headers: Record<string, string> = {};
  if (method !== "GET") headers["x-fw-console"] = "1";
  if (body !== undefined) headers["content-type"] = "application/json";
  const res = await fetch(path, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    credentials: "same-origin",
  });
  if (res.status === 204) return undefined as T;
  const data = (await res.json().catch(() => ({}))) as Record<string, unknown>;
  if (!res.ok) {
    const code = typeof data.code === "string" ? data.code : `http${res.status}`;
    if (res.status === 401 && !opts.quiet401 && !path.startsWith("/api/login/")) onUnauthorized();
    const ra = res.headers.get("retry-after");
    throw new ApiError(res.status, code, ra ? Number(ra) : null, data);
  }
  return data as T;
}

export interface Overview {
  probes: { total: number; up: number; down: number; unknown: number; disabled: number };
  channels: { channel: "telegram" | "email"; lastSuccessUtc: string | null; lastFailureUtc: string | null; consecutiveFailures: number }[];
  writesTodayEstimate: number;
  writesDailyQuota: number;
  /** 近 24 小時新出現的客戶匿名指紋數（o3b）。 */
  anonNew24h: number;
  /** 雲端實例推送狀態與未結事件（o3c）。 */
  instances: { total: number; ok: number; stale: number; unknown: number };
  openIncidents: { critical: number; warning: number; info: number };
  warnings: string[];
}

export interface Probe {
  id: string;
  name: string;
  url: string;
  intervalMinutes: number | null;
  effectiveIntervalMinutes: number;
  enabled: boolean;
  state: "unknown" | "up" | "down";
  stateSinceUtc: string | null;
  lastError: string | null;
  availability24h?: number | null;
  lastLatencyMs?: number | null;
  lastSampleUtc?: string | null;
  instanceId: string | null;
}

export interface ProbeDetail {
  target: Probe;
  samples: { sampledUtc: string; ok: boolean; latencyMs: number; error: string | null }[];
  daily: { day: string; probes: number; failures: number; maxLatencyMs: number; medianLatencyMs: number; downMinutes: number }[];
}

export interface SettingItem {
  key: string;
  label: string;
  type: "int" | "bool" | "rules";
  default: number | boolean | Record<string, boolean>;
  min: number | null;
  max: number | null;
  unit: string | null;
  ruleLabels: Record<string, string> | null;
  value: number | boolean | Record<string, boolean> | null;
}

export interface SessionItem {
  ref: string;
  createdUtc: string;
  lastSeenUtc: string;
  current: boolean;
}

export interface AnonItem {
  fingerprint: string;
  source: "server" | "client";
  exceptionType: string;
  titleKey: string;
  route: string | null;
  installs: number;
  totalCount: number;
  firstVersion: string;
  lastVersion: string;
  firstSeenHour: string;
  lastSeenHour: string;
}

export interface AnonDetail extends AnonItem {
  fingerprintVersion: number;
  frames: string[];
  createdUtc: string;
  newNotifiedUtc: string | null;
  spreadNotifiedUtc: string | null;
  versions: { version: string; installs: number; total: number }[];
  labels: { label: string; installs: number; totalCount: number }[];
}

export interface Release {
  version: string;
  publishedUtc: string;
  security: boolean;
  notesUrl: string | null;
  withdrawn: boolean;
  createdUtc: string;
  updatedUtc: string;
}

export interface Instance {
  id: string;
  name: string;
  muted: boolean;
  version: string | null;
  commit: string | null;
  database: string | null;
  lastPushUtc: string | null;
  pushState: "unknown" | "ok" | "stale";
  pushStateSinceUtc: string | null;
  probeState: "up" | "down" | "unknown" | null;
  openIncidents: number;
  createdUtc: string;
}

export interface PushKey {
  keyId: string;
  state: "active" | "retiring" | "revoked";
  createdUtc: string;
  retireAfterUtc: string | null;
  revokedUtc: string | null;
  lastUsedUtc: string | null;
}

export interface InstanceDetail {
  instance: Instance;
  probes: { id: string; name: string; state: string; enabled: boolean }[];
  keys: PushKey[];
}

export interface Incident {
  instanceId: string;
  instanceName: string;
  fingerprint: string;
  source: string;
  category: string;
  categoryText: string;
  severity: "info" | "warning" | "critical";
  severityText: string;
  reportedSeverity: string;
  raised: boolean;
  status: "open" | "acknowledged" | "resolved";
  code: string;
  title: string;
  moduleKey: string | null;
  ruleKind: string | null;
  ruleId: number | null;
  route: string | null;
  count: number;
  firstSeenUtc: string;
  lastSeenUtc: string;
  firstVersion: string;
  lastVersion: string;
  lastRequestId: string | null;
  regression: boolean;
  reopenCount: number;
  openedUtc: string;
  resolvedUtc: string | null;
  resolvedReason: string | null;
  vendorAckUtc: string | null;
  lastNotifiedUtc: string | null;
}

export interface IncidentDetail {
  incident: Incident;
  history: { transition: string; severity: string; createdUtc: string; detail: string | null }[];
}
