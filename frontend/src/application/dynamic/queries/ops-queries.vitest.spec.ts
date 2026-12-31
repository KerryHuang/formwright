import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createApp } from 'vue';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useSaveMailSettings, useSaveSmtpChannel, useUpdateHealthCheck } from './ops-queries';

afterEach(() => vi.restoreAllMocks());

// 這三個表單以查詢結果當草稿：失敗也重抓，填到一半的內容會被換掉（#601）
describe('設定表單的儲存', () => {
  it.each([
    { name: '寄信設定', api: 'saveMailSettings', use: useSaveMailSettings, key: 'mail-settings' },
    { name: '告警通道', api: 'saveSmtpChannel', use: useSaveSmtpChannel, key: 'ops-channel' },
    { name: '健康檢查', api: 'updateHealthCheck', use: useUpdateHealthCheck, key: 'ops-health-checks' },
  ] as const)('$name：失敗不重抓，成功才重抓', async ({ api, use, key }) => {
    const call = vi.spyOn(dynamicApi, api as 'saveSmtpChannel').mockRejectedValueOnce({ status: 400, errors: {} });
    const qc = new QueryClient();
    const spy = vi.spyOn(qc, 'invalidateQueries');
    let save!: (v: never) => Promise<unknown>;
    createApp({ setup: () => { const m = use(); save = ('send' in m ? (v: never) => new Promise((ok, no) => { m.send(v, {}, { onSuccess: ok, onError: no }); }) : m.mutateAsync) as typeof save; return () => null; } })
      .use(VueQueryPlugin, { queryClient: qc }).mount(document.createElement('div'));

    await expect(save({ code: 'c', body: {} } as never)).rejects.toMatchObject({ status: 400 });
    expect(spy).not.toHaveBeenCalled();

    call.mockResolvedValueOnce(undefined as never);
    await save({ code: 'c', body: {} } as never);
    expect(spy.mock.calls.map((c) => (c[0] as { queryKey?: unknown[] }).queryKey)).toContainEqual([key]);
  });
});
