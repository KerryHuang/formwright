import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ref } from 'vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { recheckRecord, useRecord } from './records-queries';

// 失敗後重抓單據的共用規則（#622 第二輪必修 6）：單據頁、轉單、簽核、看板的表單都靠它
function use(draft: boolean, client: QueryClient) {
  let query!: ReturnType<typeof useRecord>;
  const w = mount({ setup() { query = useRecord(ref(5), draft); return () => null; } }, { global: { plugins: [[VueQueryPlugin, { queryClient: client }]] } });
  return { w, query: () => query };
}
const client = () => new QueryClient({ defaultOptions: { queries: { retry: false } } });
afterEach(() => vi.restoreAllMocks());

describe('recheckRecord', () => {
  it.each([
    ['沒有人在編輯：換成新的', [false], 'new'],
    ['有人拿它當表單的底：不換，只標過期', [true], 'old'],
    ['同時有人在看、有人在編輯：以編輯為準', [false, true], 'old'],
  ] as const)('%s', async (_, drafts, title) => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockResolvedValue({ id: 5, title: 'old' } as never);
    const qc = client();
    const uses = drafts.map((d) => use(d, qc));
    await flushPromises();
    get.mockResolvedValue({ id: 5, title: 'new' } as never);
    await recheckRecord(qc, 5);
    for (const u of uses) expect(u.query().data.value!.title).toBe(title);
    expect(qc.getQueryState(['record', 5])!.isInvalidated).toBe(title === 'old');
    uses.forEach((u) => u.w.unmount());
  });

  it.each([[403, true], [404, true], [500, false], [0, false]])('正在編輯、確認時讀取回 %s：要收掉畫面＝%s', async (status, gone) => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockResolvedValue({ id: 5, title: 'old' } as never);
    const qc = client();
    const u = use(true, qc);
    await flushPromises();
    get.mockRejectedValue({ status });
    await recheckRecord(qc, 5);
    expect((u.query().error.value as { status?: number } | null)?.status).toBe(gone ? status : undefined);
    u.w.unmount();
  });
});
