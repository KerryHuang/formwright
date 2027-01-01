import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import { dynamicApi, type GroupMapTarget, type OpenAppBody, type UpgradeApplyBody, type UpgradeBody } from 'src/services/api/dynamic-api';
import { hideDenied, withForbidden } from './denied-queries';

/** Opening/closing changes module statuses, so menu, module list and every cached schema (readOnly) go stale. */
const invalidateAll = (qc: QueryClient) => Promise.all(
  ['apps', 'app-packages', 'menu', 'modules', 'schema'].map((k) => qc.invalidateQueries({ queryKey: [k] })));

export function useAppPackages() {
  return hideDenied(['app-packages'], (o) => useQuery({ ...o, queryFn: dynamicApi.getAppPackages }));
}

/** Upgrade preview; a 409 means up to date / no candidate / downgrade. */
/** body 是畫面上改的群組對應（§10.2 第 3 點）；改了就重新預覽。 */
export function useAppUpgradePreview(key: string, body?: Ref<UpgradeBody>) {
  return useQuery({
    queryKey: computed(() => ['app-upgrade', key, body?.value ?? {}]),
    queryFn: () => dynamicApi.previewAppUpgrade(key, body?.value ?? {}),
    retry: false,
  });
}

export function useApplyAppUpgrade(key: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (body: UpgradeApplyBody) => dynamicApi.applyAppUpgrade(key, body),
    // 套用會改模組、欄位與選單，同開啟一樣全部重抓
    onSuccess: () => invalidateAll(qc),
  });
}

export function useApps() {
  return hideDenied(['apps'], (o) => useQuery({ ...o, queryFn: dynamicApi.getApps }));
}

/** One app for its detail page; a 404 is final. Key sits under 'apps' so opening/closing refreshes it too. */
export function useApp(key: Ref<string>) {
  return withForbidden(computed(() => ['apps', key.value]), (o) => useQuery({ ...o, queryFn: () => dynamicApi.getApp(key.value), retry: false }));
}

/** 啟停或重試整合：會停用或恢復事件、欄位，所以同開關積木包一樣全部重抓。 */
export function useSetIntegration(key: Ref<string>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (v: { code: string; enabled: boolean }) => dynamicApi.setAppIntegration(key.value, v.code, v.enabled),
    onSuccess: () => invalidateAll(qc),
  });
}

export function useRetryIntegration(key: Ref<string>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (code: string) => dynamicApi.retryAppIntegration(key.value, code),
    onSuccess: () => invalidateAll(qc),
  });
}

/** 抓積木包詳細頁的最新內容並更新畫面；抓不到會丟錯，畫面維持原樣（不讓整頁變成載入失敗）。 */
export function useRefetchApp(key: Ref<string>) {
  const qc = useQueryClient();
  return async () => {
    const latest = await dynamicApi.getApp(key.value);
    qc.setQueryData(['apps', key.value], latest);
    return latest;
  };
}

export function useSetIntegrationNotify(key: Ref<string>) {
  const qc = useQueryClient();
  return useMutation({
    // 離線時直接報錯，不要卡在等待、連線後才默默送出
    networkMode: 'always',
    mutationFn: (v: { code: string; event: string; groupIds: number[]; token: string }) => dynamicApi.setAppIntegrationNotify(key.value, v.code, v.event, v.groupIds, v.token),
    onSuccess: () => invalidateAll(qc),
  });
}

export function useAppGroupMap(key: Ref<string>) {
  return hideDenied(computed(() => ['app-group-map', key.value]), (o) => useQuery({ ...o, queryFn: () => dynamicApi.getAppGroupMap(key.value) }));
}

export function useSetAppGroupMap(key: Ref<string>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (v: { group: string; body: GroupMapTarget & { token: string } }) => dynamicApi.setAppGroupMap(key.value, v.group, v.body),
    // 可能建了新群組，也改了模組權限
    onSuccess: () => Promise.all(['app-group-map', 'admin-groups', 'groups', 'module-permissions', 'me']
      .map((k) => qc.invalidateQueries({ queryKey: [k] }))),
  });
}

export function useImportAppPackage() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (json: string) => dynamicApi.importAppPackage(json),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['app-packages'] }),
  });
}

export function usePreviewOpenApp() {
  return useMutation({ mutationFn: (v: { id: string; body: OpenAppBody }) => dynamicApi.previewOpenApp(v.id, v.body) });
}

export function useOpenApp() {
  const qc = useQueryClient();
  return useMutation({
    // 離線時照送、直接報錯，不排隊等連線：開啟對話框在做完之前不能關，排隊會讓人卡在裡面
    networkMode: 'always',
    mutationFn: (v: { id: string; body: OpenAppBody }) => dynamicApi.openApp(v.id, v.body),
    onSuccess: () => invalidateAll(qc),
  });
}

export function useCloseApp() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (v: { key: string; cascade: boolean }) => dynamicApi.closeApp(v.key, v.cascade),
    onSuccess: () => invalidateAll(qc),
  });
}

export function useReopenApp() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (key: string) => dynamicApi.reopenApp(key),
    onSuccess: () => invalidateAll(qc),
  });
}

export function useDeleteApp() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (v: { key: string; purged: number }) => dynamicApi.deleteApp(v.key, v.purged),
    onSuccess: () => invalidateAll(qc),
  });
}
