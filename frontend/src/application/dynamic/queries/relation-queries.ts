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
    // 只有同一筆記錄的同一個關聯換頁才沿用前次結果；換記錄或換參照欄位時，舊的列與總數都不屬於新的關聯
    placeholderData: (prev, prevQuery) =>
      prevQuery?.queryKey[1] === recordId.value && prevQuery.queryKey[2] === fieldId.value ? prev : undefined,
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
