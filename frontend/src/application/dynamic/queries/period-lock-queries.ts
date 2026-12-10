import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import type { PeriodLockDefinition } from 'src/domain/dynamic/period-lock-types';
import { dynamicApi } from 'src/services/api/dynamic-api';

// 期間鎖定（s3b §11、§12.2）：清單、鎖前檢查、鎖定與解鎖、定義。改了鎖定日，記錄與 schema 的鎖定提示也跟著變，一併失效。
const KEY = ['period-locks'];

export const usePeriodLocks = () => useQuery({ queryKey: KEY, queryFn: dynamicApi.getPeriodLocks });

function useInvalidateAll() {
  const qc = useQueryClient();
  return async () => {
    await qc.invalidateQueries({ queryKey: KEY });
    await qc.invalidateQueries({ queryKey: ['record'] });
    await qc.invalidateQueries({ queryKey: ['schema'] });
  };
}

export function useSetPeriodLockThrough() {
  const invalidate = useInvalidateAll();
  return useMutation({
    mutationFn: (v: { code: string; through: string | null; reason?: string | null; rowVersion: string }) =>
      dynamicApi.setPeriodLockThrough(v.code, { through: v.through, reason: v.reason ?? null, rowVersion: v.rowVersion }),
    onSuccess: invalidate,
  });
}

export function useSavePeriodLock() {
  const invalidate = useInvalidateAll();
  return useMutation({
    mutationFn: (v: { code?: string; body: PeriodLockDefinition }) =>
      v.code ? dynamicApi.updatePeriodLock(v.code, v.body) : dynamicApi.createPeriodLock(v.body),
    onSuccess: invalidate,
  });
}

export function useDeletePeriodLock() {
  const invalidate = useInvalidateAll();
  return useMutation({ mutationFn: (code: string) => dynamicApi.deletePeriodLock(code), onSuccess: invalidate });
}
