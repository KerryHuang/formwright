import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import { computed, type Ref } from 'vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { withForbidden } from './denied-queries';

/** 一個模組的已刪除記錄；換模組時不沿用前一個模組的列。 */
export function useDeletedBatches(moduleKey: Ref<string>, page: Ref<number>, size: number) {
  return withForbidden(['deleted-batches', moduleKey, page], (o) => useQuery({
    ...o,
    queryFn: () => dynamicApi.deletedBatches(moduleKey.value, page.value, size),
    placeholderData: (prev, prevQuery) => (prevQuery?.queryKey[1] === moduleKey.value ? prev : undefined),
  }), 2);
}

/** 預覽每次打開都重抓：可能已被別人還原，不拿舊內容當現況。 */
export function useDeletedBatch(id: Ref<number | null>) {
  return useQuery({
    queryKey: ['deleted-batch', id],
    queryFn: () => dynamicApi.deletedBatch(id.value!),
    enabled: computed(() => id.value !== null),
    gcTime: 0,
  });
}

/** 還原會連動別的模組（參照接回、彙總、任務、上游狀態），成功後把記錄相關的查詢都標成要重抓。 */
export function useRestoreBatch() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (i: { id: number; rowVersion: string }) => dynamicApi.restoreBatch(i.id, i.rowVersion),
    // 失敗多半是批次的狀態變了（別人先還原、版本過舊），清單也要重抓
    onSettled: () => qc.invalidateQueries({ queryKey: ['deleted-batches'] }),
    onSuccess: () => Promise.all(['records', 'record', 'record-history', 'record-tasks'].map((k) => qc.invalidateQueries({ queryKey: [k] }))),
  });
}
