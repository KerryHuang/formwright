import { useQuery } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import { dynamicApi } from 'src/services/api/dynamic-api';

export function useEntities() {
  return useQuery({ queryKey: ['entities'], queryFn: () => dynamicApi.entities() });
}

export function useRelatedTabs(recordId: Ref<number>) {
  return useQuery({
    queryKey: ['related', recordId],
    queryFn: () => dynamicApi.related(recordId.value),
    enabled: computed(() => Number.isFinite(recordId.value)),
  });
}

export function useRelatedPaged(recordId: Ref<number>, fieldId: Ref<number | undefined>, page: Ref<number>, size: Ref<number>) {
  return useQuery({
    queryKey: ['related-paged', recordId, fieldId, page, size],
    queryFn: () => dynamicApi.relatedPaged(recordId.value, fieldId.value!, page.value, size.value),
    enabled: computed(() => Number.isFinite(recordId.value) && fieldId.value !== undefined),
    // 只有同一筆記錄的同一個關聯換頁才沿用前次結果；換記錄或換參照欄位時，舊的列與總數都不屬於新的關聯。
    // 關聯一變就換一個新函式：前次結果已是 placeholder 且函式沒變時，TanStack 直接沿用、不再呼叫比對（#180 複審）。
    placeholderData: computed(() => {
      const record = recordId.value;
      const field = fieldId.value;
      return (prev: Awaited<ReturnType<typeof dynamicApi.relatedPaged>> | undefined, prevQuery?: { queryKey: readonly unknown[] }) =>
        prevQuery?.queryKey[1] === record && prevQuery.queryKey[2] === field ? prev : undefined;
    }),
  });
}

export function useRecordByHost(moduleKey: Ref<string>, hostKey: Ref<string | undefined>) {
  return useQuery({
    queryKey: ['record-by-host', moduleKey, hostKey],
    queryFn: () => dynamicApi.recordByHost(moduleKey.value, hostKey.value!),
    enabled: computed(() => !!hostKey.value),
    retry: false,
  });
}
