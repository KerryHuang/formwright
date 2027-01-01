import { useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, ref, toValue, type MaybeRefOrGetter } from 'vue';
import type { AvailabilityQuery, AvailableAmount } from 'src/domain/dynamic/availability';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useKeepPreviousAllowed, withForbidden } from './denied-queries';

/** 可用量報表（s2g4 D-48）；每次開頁重讀，佔用隨單據隨時在變。 */
export function useAvailabilityReport(allocationKey: MaybeRefOrGetter<string>, query: MaybeRefOrGetter<AvailabilityQuery> = {}) {
  const keepPrevious = useKeepPreviousAllowed();
  return withForbidden(computed(() => ['availability', toValue(allocationKey), toValue(query)]), (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.getAvailability(toValue(allocationKey), toValue(query)),
    placeholderData: keepPrevious,
    retry: false,
  }), 2);
}

/** 明細模組的可用量提示描述（D-47）：沒有佔用效果指向它就是空陣列；讀不到時當沒有提示。 */
export function useAvailabilityHints(lineModuleKey: MaybeRefOrGetter<string>, enabled: MaybeRefOrGetter<boolean>) {
  return useQuery({
    queryKey: computed(() => ['availability-hints', toValue(lineModuleKey)]),
    queryFn: () => dynamicApi.getAvailabilityHints(toValue(lineModuleKey)).catch(() => []),
    enabled: computed(() => toValue(enabled)),
    staleTime: 5 * 60_000,
    retry: false,
  });
}

/** 單點可用量：同一組維度短時間內共用一份；讀不到（沒權限、索引未完成）就不顯示。 */
export function useAvailableLookup() {
  const qc = useQueryClient();
  const results = ref<Record<string, AvailableAmount | null>>({});
  function lookup(allocationKey: string, dims: (number | null)[]) {
    const id = `${allocationKey}:${dims.join(',')}`;
    if (id in results.value) return results.value[id];
    results.value = { ...results.value, [id]: null };
    void qc.fetchQuery({
      queryKey: ['available', allocationKey, dims],
      queryFn: () => dynamicApi.getAvailable(allocationKey, dims),
      staleTime: 30_000,
      retry: false,
    }).then((r) => { results.value = { ...results.value, [id]: r }; }, () => undefined);
    return null;
  }
  return { lookup };
}
