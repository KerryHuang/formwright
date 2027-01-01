import { QueryClient, useQuery, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { Notify, Quasar, useQuasar } from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { withForbidden } from 'src/application/dynamic/queries/denied-queries';
import { endSessionNotices } from 'src/stores/session-notices';
import { useLateNotify, type LateNotice } from './useLateNotify';

// 送出後才回來的結果用通知說；來源在送出之後失去過讀取權，就不能再帶名稱或伺服器的錯誤內容（第三輪必修 5）
const NAME = '機密名稱';
const DETAIL = '機密的伺服器訊息';
let qc: QueryClient;
let reply: () => Promise<string>;
let late!: (send?: { deletes?: boolean }) => LateNotice;
let $q: ReturnType<typeof useQuasar>;

beforeEach(async () => {
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  reply = () => Promise.resolve('內容');
  mount(defineComponent({
    setup() {
      withForbidden(['報表', 1], (o) => useQuery({ ...o, queryFn: () => reply() }));
      $q = useQuasar();
      late = useLateNotify(() => [['報表', 1]]);
      return () => null;
    },
  }), { global: { plugins: [[VueQueryPlugin, { queryClient: qc }], [Quasar, { plugins: { Notify } }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] } });
  await flushPromises();
});
afterEach(() => { endSessionNotices(); vi.restoreAllMocks(); });

const answer = async (next: unknown) => {
  reply = () => (typeof next === 'string' ? Promise.resolve(next) : Promise.reject(next));
  await qc.refetchQueries();
  await flushPromises();
};
const shown = () => {
  const spy = vi.spyOn($q, 'notify');
  return () => JSON.stringify(spy.mock.calls);
};

describe('useLateNotify', () => {
  const [DENIED, GONE, DOWN] = [{ status: 403 }, { status: 404 }, { status: 500 }];
  it.each([
    ['被拒', [DENIED], true], ['看不到了', [GONE], true], ['被拒又恢復', [DENIED, '內容'], true], ['看不到又恢復', [GONE, '內容'], true], ['被拒後又失敗', [DENIED, DOWN], true],
    ['一直讀得到', ['內容'], false], ['只是讀取失敗', [DOWN], false],
  ] as [string, unknown[], boolean][])('送出後來源%s', async (_how, steps, hidden) => {
    const say = late();
    for (const s of steps) await answer(s);
    const texts = shown();
    say({ type: 'positive', message: `已複製 ${NAME}`, caption: DETAIL });
    say({ type: 'warning', message: `已處理 ${NAME}`, caption: DETAIL });
    say({ type: 'negative', message: `${NAME}：${DETAIL}` });
    expect(texts().includes(NAME)).toBe(!hidden);
    expect(texts().includes(DETAIL)).toBe(!hidden);
    expect(texts().includes(zhTW.common.lateDone), '成功要說成功').toBe(hidden);
    expect(texts().includes(zhTW.common.lateFailed), '失敗要說失敗').toBe(hidden);
  });

  it('送出之前就恢復的那一次不算；送出之後才看', async () => {
    await answer(DENIED);
    await answer('內容');
    const say = late();
    const texts = shown();
    say({ type: 'positive', message: NAME });
    expect(texts()).toContain(NAME);
  });

  it('自己刪掉造成的 404 不算失去讀取權，被拒還是算', async () => {
    for (const [lost, named] of [[GONE, true], [DENIED, false]] as const) {
      await answer('內容');
      const say = late({ deletes: true });
      await answer(lost);
      const texts = shown();
      say({ type: 'positive', message: NAME });
      expect(texts().includes(NAME)).toBe(named);
      say({ type: 'negative', message: DETAIL });
      expect(texts(), '沒刪成，那一筆是真的看不到').not.toContain(DETAIL);
      vi.restoreAllMocks();
    }
  });

  it('一次送出有好幾句（結果加每一條警告）：讀不到之後只說一句', async () => {
    const say = late();
    await answer(DENIED);
    const spy = vi.spyOn($q, 'notify');
    for (const message of [NAME, DETAIL, NAME]) say({ type: 'warning', message });
    expect(spy).toHaveBeenCalledTimes(1);
  });

  it('登入結束後什麼都不說', () => {
    const say = late();
    endSessionNotices();
    const texts = shown();
    say({ type: 'negative', message: NAME });
    expect(texts()).toBe('[]');
  });
});
