import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import type { DataFeed } from 'src/domain/dynamic/data-feed-types';
import { dynamicApi } from 'src/services/api/dynamic-api';

// 外部資料來源（tx1a §7.3）：清單與立即執行。執行回傳那一筆的新狀態，直接換進清單快取。
export const useDataFeeds = () => useQuery({ queryKey: ['data-feeds'], queryFn: dynamicApi.getDataFeeds });

export function useRunDataFeed() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (key: string) => dynamicApi.runDataFeed(key),
    onSuccess: (feed) => {
      qc.setQueryData<DataFeed[]>(['data-feeds'], (list) => list?.map((f) => (f.key === feed.key ? feed : f)));
    },
  });
}
