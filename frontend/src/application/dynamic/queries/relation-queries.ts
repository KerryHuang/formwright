import { useQuery } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { hideDenied, withForbidden } from './denied-queries';

export function useEntities() {
  return hideDenied(['entities'], (o) => useQuery({ ...o, queryFn: () => dynamicApi.entities() }));
}

export function useRelatedTabs(recordId: Ref<number>) {
  return hideDenied(['related', recordId], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.related(recordId.value),
    enabled: computed(() => Number.isFinite(recordId.value)),
  }));
}

export function useRelatedPaged(recordId: Ref<number>, fieldId: Ref<number | undefined>, page: Ref<number>, size: Ref<number>) {
  // 只有同一筆記錄的同一個關聯換頁才沿用前次結果；換記錄或換參照欄位時，舊的列與總數都不屬於新的關聯
  return withForbidden(['related-paged', recordId, fieldId, page, size], (o, keepPrevious) => useQuery({
    ...o,
    queryFn: () => dynamicApi.relatedPaged(recordId.value, fieldId.value!, page.value, size.value),
    enabled: computed(() => Number.isFinite(recordId.value) && fieldId.value !== undefined),
    placeholderData: keepPrevious,
  }), 3);
}
