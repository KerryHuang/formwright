import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query';
import type { PlanScheduleInput, PlanSettings } from 'src/domain/dynamic/plan-types';
import { dynamicApi } from 'src/services/api/dynamic-api';

// 計畫與排程設定（s4p 設計 §8.5）：儲存回傳那一個計畫的新狀態，直接換進快取。
export const usePlanSettings = () => useQuery({ queryKey: ['plan-settings'], queryFn: dynamicApi.getPlanSettings });

export function useSavePlanSchedule() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ key, body }: { key: string; body: PlanScheduleInput }) => dynamicApi.savePlanSchedule(key, body),
    onSuccess: (plan) => {
      qc.setQueryData<PlanSettings>(['plan-settings'], (d) => d && { ...d, plans: d.plans.map((p) => (p.key === plan.key ? plan : p)) });
      // 執行紀錄的清單頁也顯示排程狀態，資料在模組結構裡
      return qc.invalidateQueries({ queryKey: ['schema'] });
    },
  });
}
