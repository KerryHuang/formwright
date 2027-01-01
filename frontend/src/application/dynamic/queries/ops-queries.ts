import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, toValue, type MaybeRefOrGetter } from 'vue';
import type {
  AuditFilter, BackupOverview, HealthCheckUpdate, IncidentFilter, MailSettingsInput, SmtpChannelInput,
} from 'src/domain/ops/ops-types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { hideDenied, useScopedRequest, withForbidden } from './denied-queries';
import { SECRET_MUTATION, useSecretMutation } from './secret-mutation';

// 維運監控、稽核、寄信設定（維運設計 §17.3、§17.5）。監控資料會變，所以不設長 staleTime；
// 重試沿用全域設定（不重試），503 databaseUnavailable 立刻顯示整頁提示。
const OPS_KEYS = ['ops-overview', 'ops-health-checks', 'ops-incidents', 'ops-incident'];

export const useOpsOverview = () =>
  withForbidden(['ops-overview'], (o) => useQuery({ ...o, queryFn: dynamicApi.getOpsOverview, refetchInterval: 60_000 }));

export const useHealthChecks = (enabled: MaybeRefOrGetter<boolean> = true) =>
  withForbidden(['ops-health-checks'], (o) => useQuery({ ...o, queryFn: dynamicApi.getHealthChecks, enabled: computed(() => toValue(enabled)) }));

/** 趨勢：最近 N 小時；筆數上限用伺服器的預設（前端不留上限常數）。 */
export function useHealthResults(code: MaybeRefOrGetter<string>, hours: MaybeRefOrGetter<number>, enabled: MaybeRefOrGetter<boolean>) {
  return useQuery({
    queryKey: computed(() => ['ops-health-results', toValue(code), toValue(hours)]),
    queryFn: () => {
      const to = new Date();
      const from = new Date(to.getTime() - toValue(hours) * 3_600_000);
      return dynamicApi.getHealthResults(toValue(code), from.toISOString(), to.toISOString());
    },
    enabled: computed(() => toValue(enabled)),
  });
}

function useOpsMutation<V, R>(fn: (v: V) => Promise<R>, keys = OPS_KEYS, extra: Partial<typeof SECRET_MUTATION> = {}) {
  const qc = useQueryClient();
  return useMutation({
    ...extra,
    mutationFn: fn,
    onSettled: () => Promise.all(keys.map((k) => qc.invalidateQueries({ queryKey: [k] }))),
  });
}

/** 設定表單的儲存：成功才重抓。表單以查詢結果當草稿，失敗也重抓會把使用者填到一半的內容換掉（#601）。 */
function useSettingsMutation<V, R>(fn: (v: V) => Promise<R>, keys: string[], extra: Partial<typeof SECRET_MUTATION> = {}) {
  const qc = useQueryClient();
  return useMutation({
    ...extra,
    mutationFn: fn,
    onSuccess: () => Promise.all(keys.map((k) => qc.invalidateQueries({ queryKey: [k] }))),
  });
}

export const useUpdateHealthCheck = () => useSettingsMutation((v: { code: string; body: HealthCheckUpdate }) => dynamicApi.updateHealthCheck(v.code, v.body), OPS_KEYS);
export const useRunHealthCheck = () => useOpsMutation((code: string) => dynamicApi.runHealthCheck(code), ['ops-overview', 'ops-health-checks', 'ops-health-results']);

export function useIncidents(filter: MaybeRefOrGetter<IncidentFilter>) {
  return withForbidden(computed(() => ['ops-incidents', toValue(filter)]), (o) => useInfiniteQuery({
    ...o,
    queryFn: ({ pageParam }) => dynamicApi.getIncidents(toValue(filter), pageParam),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.nextCursor,
  }), 1);
}

export function useIncident(id: MaybeRefOrGetter<number | null>) {
  return hideDenied(computed(() => ['ops-incident', toValue(id)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getIncident(toValue(id)!),
    enabled: computed(() => toValue(id) !== null),
  }));
}

export const useAcknowledgeIncident = () =>
  useOpsMutation((v: { id: number; expectedStatus: string }) => dynamicApi.acknowledgeIncident(v.id, v.expectedStatus));
export const useResolveIncident = () =>
  useOpsMutation((v: { id: number; expectedStatus: string; note?: string }) => dynamicApi.resolveIncident(v.id, v.expectedStatus, v.note));

export const useSmtpChannel = () => withForbidden(['ops-channel'], (o) => useQuery({ ...o, queryFn: dynamicApi.getSmtpChannel }));
export const useSaveSmtpChannel = () => useSettingsMutation((b: SmtpChannelInput) => dynamicApi.saveSmtpChannel(b), ['ops-channel', 'ops-overview']);
export const useTestSmtpChannel = () => useOpsMutation(() => dynamicApi.testSmtpChannel(), ['ops-channel', 'ops-overview']);

export const useMailSettings = () => withForbidden(['mail-settings'], (o) => useQuery({ ...o, queryFn: dynamicApi.getMailSettings }));
/**
 * 密碼不進 mutation variables：variables 與結果留在共用的 mutation cache（成功、失敗都留，頁面還在就不回收），明文會一直留著。
 * 呼叫端用 send 把當次要送的密碼鍵綁在這次提交（見 useSecretMutation）。
 */
export const useSaveMailSettings = () =>
  useSecretMutation((take: (b: Omit<MailSettingsInput, 'password'>) => Pick<MailSettingsInput, 'password'>) =>
    useSettingsMutation((b: Omit<MailSettingsInput, 'password'>) => dynamicApi.saveMailSettings({ ...b, ...take(b) }), ['mail-settings', 'ops-channel', 'ops-overview'], SECRET_MUTATION));
export const useTestMailSettings = () => useOpsMutation(() => dynamicApi.testMailSettings(), []);

export function useAudit(filter: MaybeRefOrGetter<AuditFilter>) {
  return withForbidden(computed(() => ['ops-audit', toValue(filter)]), (o) => useInfiniteQuery({
    ...o,
    queryFn: ({ pageParam }) => dynamicApi.getAudit(toValue(filter), pageParam),
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last) => last.nextCursor,
  }), 1);
}

export function useAuditEntry(id: MaybeRefOrGetter<number | null>) {
  return hideDenied(computed(() => ['ops-audit-entry', toValue(id)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getAuditEntry(toValue(id)!),
    enabled: computed(() => toValue(id) !== null),
  }));
}

export const useAuditActions = () => useQuery({ queryKey: ['ops-audit-actions'], queryFn: dynamicApi.getAuditActions, staleTime: Infinity });

/** 備份狀態與最近 20 筆歷程；有排隊或執行中的那筆時每 5 秒重讀一次，結束後停（備份設計 §14.1）。`paused`：資料庫中斷期間不輪詢。 */
export const useBackups = (paused: MaybeRefOrGetter<boolean> = false) =>
  withForbidden(['ops-backups'], (o) => useQuery(computed(() => {
    const off = toValue(paused);
    return {
      ...o, queryFn: () => dynamicApi.getBackups(),
      refetchInterval: (q: { state: { data?: BackupOverview } }) => (!off && q.state.data?.current ? 5_000 : false),
    };
  })));
/** 歷程往下翻：以 `nextCursor` 讀下一頁，結果由呼叫端接在第一頁後面；被拒時整份備份狀態算無權限。 */
export function useBackupPage() {
  const request = useScopedRequest();
  return (cursor: number) => request(['ops-backups'], () => dynamicApi.getBackups(cursor));
}
export function useBackupRun(id: MaybeRefOrGetter<number | null>) {
  return hideDenied(computed(() => ['ops-backup', toValue(id)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getBackup(toValue(id)!),
    enabled: computed(() => toValue(id) !== null),
  }));
}
export const useRequestBackup = () => useOpsMutation(() => dynamicApi.requestBackup(), ['ops-backups', 'ops-overview', 'ops-health-checks']);

/** 維運中心狀態與送出紀錄（O3 §13.1）。送出紀錄用「載入更多」接在第一頁後面，所以第一頁走 useQuery、後面頁由呼叫端用 useSentPage 接。 */
export const useOpsCenter = () => useQuery({ queryKey: ['ops-center'], queryFn: dynamicApi.getOpsCenter });
export const useOpsCenterSent = () => withForbidden(['ops-center-sent'], (o) => useQuery({ ...o, queryFn: () => dynamicApi.getOpsCenterSent() }));
export function useSentPage() {
  const request = useScopedRequest();
  return (beforeId: number) => request(['ops-center-sent'], () => dynamicApi.getOpsCenterSent(beforeId));
}
export function useOpsCenterSentItem(id: MaybeRefOrGetter<number | null>) {
  return hideDenied(computed(() => ['ops-center-sent-item', toValue(id)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getOpsCenterSentItem(toValue(id)!),
    enabled: computed(() => toValue(id) !== null),
  }));
}
export const useCheckOpsCenterUpdate = () => useOpsMutation(() => dynamicApi.checkOpsCenterUpdate(), ['ops-center', 'ops-center-sent', 'ops-overview']);
