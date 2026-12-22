import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import type { FieldType } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';

export function useModules() {
  return useQuery({ queryKey: ['modules'], queryFn: dynamicApi.getModules });
}

export function useMenu() {
  const identity = useIdentityStore();
  return useQuery({ queryKey: computed(() => ['menu', identity.userId]), queryFn: dynamicApi.getMenu });
}

export function useModuleDetail(key: Ref<string>) {
  return useQuery({
    queryKey: ['module', key],
    queryFn: () => dynamicApi.getModule(key.value),
    enabled: computed(() => !!key.value),
    retry: false,
  });
}

/** Reference fields that point at `key` (rollup source candidates); an empty key disables the query. */
/** 設計器勾「入帳後仍可補」前問後端可否勾選與原因（fl1 D-11）；判斷全在後端，前端只顯示。 */
export function useAnnotationEligibility(key: Ref<string>, type: Ref<FieldType | ''>, fieldId: Ref<number | undefined>) {
  return useQuery({
    queryKey: ['annotation-eligibility', key, type, fieldId],
    queryFn: () => dynamicApi.annotationEligibility(key.value, type.value as FieldType, fieldId.value),
    enabled: computed(() => !!key.value && !!type.value),
    staleTime: 0,
    retry: false,
  });
}

export function useRollupSources(key: Ref<string>) {
  return useQuery({
    queryKey: ['rollup-sources', key],
    queryFn: () => dynamicApi.rollupSources(key.value),
    enabled: computed(() => !!key.value),
    retry: false,
  });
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
    onSuccess: (_r, vars) => {
      const key = moduleKey(vars);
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
