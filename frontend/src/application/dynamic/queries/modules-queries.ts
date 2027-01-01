import { useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import type { DeleteTargetRef, FieldType } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { hideDenied } from './denied-queries';

export function useModules() {
  return hideDenied(['modules'], (o) => useQuery({ ...o, queryFn: dynamicApi.getModules }));
}

export function useMenu() {
  const identity = useIdentityStore();
  return useQuery({ queryKey: computed(() => ['menu', identity.userId]), queryFn: dynamicApi.getMenu });
}

export function useModuleDetail(key: Ref<string>) {
  return hideDenied(['module', key], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getModule(key.value),
    enabled: computed(() => !!key.value),
    retry: false,
  }));
}

/** Reference fields that point at `key` (rollup source candidates); an empty key disables the query. */
/** 設計器勾「入帳後仍可補」前問後端可否勾選與原因（fl1 D-11）；判斷全在後端，前端只顯示。 */
export function useAnnotationEligibility(key: Ref<string>, type: Ref<FieldType | ''>, fieldId: Ref<number | undefined>) {
  return hideDenied(['annotation-eligibility', key, type, fieldId], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.annotationEligibility(key.value, type.value as FieldType, fieldId.value),
    enabled: computed(() => !!key.value && !!type.value),
    staleTime: 0,
    retry: false,
  }));
}

export function useRollupSources(key: Ref<string>) {
  return hideDenied(['rollup-sources', key], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.rollupSources(key.value),
    enabled: computed(() => !!key.value),
    retry: false,
  }));
}

/**
 * 刪除模組、欄位、區塊後要重抓的查詢；留在原頁或離開後才刪完都用這一份。
 * 不重抓全站：別頁的查詢被重抓會蓋掉那頁還沒存的內容（#612）。
 */
export function refreshAfterDelete(qc: QueryClient, target: DeleteTargetRef) {
  if (target.kind === 'module') qc.removeQueries({ queryKey: ['module', target.key] });
  const keys = target.kind === 'module' ? ['modules', 'menu'] : ['module', 'schema', 'views', 'records', 'modules', 'rollup-sources'];
  return Promise.all(keys.map((k) => qc.invalidateQueries({ queryKey: [k] })));
}

/**
 * Wraps one designer write. On success it invalidates the module's GetModule, all schemas, views and record pages (so the generic pages
 * pick up the change) and the module list; `extra` adds more prefixes (e.g. ['menu'] when status changes).
 */
export function useDesignerMutation<V, R>(
  fn: (vars: V) => Promise<R>,
  moduleKey: (vars: V) => string,
  extra: string[] = [],
) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    // 送出當下就定下是哪個模組：元件在模組間沿用，結果回來時畫面可能已經是另一個模組
    onMutate: (vars) => moduleKey(vars),
    onSuccess: (_r, _vars, key) => {
      return Promise.all([
        qc.invalidateQueries({ queryKey: ['module', key] }),
        // all schemas: changing a detail module changes its header's schema
        qc.invalidateQueries({ queryKey: ['schema'] }),
        qc.invalidateQueries({ queryKey: ['views', key] }),
        qc.invalidateQueries({ queryKey: ['records', key] }),
        qc.invalidateQueries({ queryKey: ['modules'] }),
        qc.invalidateQueries({ queryKey: ['rollup-sources'] }),
        ...extra.map((k) => qc.invalidateQueries({ queryKey: [k] })),
      ]);
    },
  });
}
