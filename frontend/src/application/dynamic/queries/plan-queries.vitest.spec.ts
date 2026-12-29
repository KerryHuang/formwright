import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createApp } from 'vue';
import { describe, expect, it, vi } from 'vitest';
import type { PlanSetting } from 'src/domain/dynamic/plan-types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useSavePlanSchedule } from './plan-queries';

describe('useSavePlanSchedule', () => {
  it('儲存後模組結構失效：執行紀錄的清單頁才看得到新的排程狀態', async () => {
    vi.spyOn(dynamicApi, 'savePlanSchedule').mockResolvedValue({ key: 'p.a' } as PlanSetting);
    const qc = new QueryClient();
    const spy = vi.spyOn(qc, 'invalidateQueries');
    let mutation!: ReturnType<typeof useSavePlanSchedule>;
    createApp({ setup: () => { mutation = useSavePlanSchedule(); return () => null; } })
      .use(VueQueryPlugin, { queryClient: qc }).mount(document.createElement('div'));
    await mutation.mutateAsync({ key: 'p.a', body: { active: false, time: null, runAsUserId: null, rowVersion: null } });
    expect(spy.mock.calls.map((c) => (c[0] as { queryKey?: unknown[] }).queryKey)).toContainEqual(['schema']);
  });
});
