import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import type { PeriodLockGroup, PeriodLockList, PeriodLockPreview } from 'src/domain/dynamic/period-lock-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { bodyOf, mockHttp, type Call } from 'src/test-utils/mock-http';
import { TEST_LIMITS } from 'src/stores/test-limits';
import PeriodLocksPage from './PeriodLocksPage.vue';

let calls: Call[];
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const group = (o: Partial<PeriodLockGroup> = {}): PeriodLockGroup => ({
  code: 'close', name: { 'zh-TW': '測試月結' }, lockedThrough: '2020-09-30', allowOpenRecords: false, fromApp: false, rowVersion: 'rv1',
  members: [{ module: 'doc', moduleName: { 'zh-TW': '單據' }, dateField: 'f_1', dateFieldLabel: { 'zh-TW': '單據日期' }, dateFieldRequired: false, openStates: [5] }],
  lockGroups: [1], unlockGroups: [1], canLock: true, canUnlock: true, defaultLockDate: '2020-10-31',
  recentHistory: [{ action: 'lock', from: null, to: '2020-09-30', reason: null, userId: 'admin', time: '2020-10-01T02:00:00Z' }], ...o,
});
const list = (groups: PeriodLockGroup[], canDefine = true): PeriodLockList => ({ groups, canDefine, today: '2020-11-15', maxGroups: 20 });
const preview = (open: number, blocked: boolean): PeriodLockPreview => ({
  from: '2020-09-30', to: '2020-10-31', members: [{ module: 'doc', moduleName: { 'zh-TW': '單據' }, records: 3, open, scoped: false, hasRecords: true, hasOpen: open > 0 }],
  openTotal: open, hasOpen: open > 0, blocked,
});
// 呼叫者看不到筆數（沒有讀取權或依據欄位隱藏）：伺服器不給 records、open、openTotal
const uncounted: PeriodLockPreview = {
  from: '2020-09-30', to: '2020-10-31', members: [{ module: 'doc', moduleName: { 'zh-TW': '單據' }, scoped: false, hasRecords: true, hasOpen: true }],
  hasOpen: true, blocked: true,
};

async function mountPage(data: PeriodLockList, check: PeriodLockPreview = preview(0, false), maxCode?: number) {
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('admin');
  if (maxCode !== undefined) useIdentityStore().setNameLimits({ ...TEST_LIMITS, periodLockCode: maxCode });
  calls = mockHttp((c) => {
    if (c.url === '/period-locks' && c.method === 'get') return data;
    if (c.url.endsWith('/preview') && c.method === 'get') return check;
    if (c.url.endsWith('/through') && c.method === 'put') return {};
    // 定義對話框讀群組與模組清單
    if (/groups|modules/.test(c.url) && c.method === 'get') return [];
    return {};
  });
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(PeriodLocksPage))) };
  const w = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify, Dialog: quasar.Dialog } }], pinia, i18n, [VueQueryPlugin, { queryClient: qc }]],
      stubs: { RouterLink: { template: '<a><slot /></a>' } },
    },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

describe('PeriodLocksPage', () => {
  it('card shows the lock date, members, recent history and buttons by right; admins can define', async () => {
    const w = await mountPage(list([group(), group({ code: 'open', lockedThrough: null, canLock: false, canUnlock: false, fromApp: true, recentHistory: [] })]));
    expect(q('period-lock-through-close')?.textContent).toContain('鎖定至 2020-09-30');
    expect(q('period-lock-close')?.textContent).toContain('單據（單據日期）');
    expect(q('period-lock-close')?.textContent).toContain('建議把依據欄位設為必填');
    expect(q('period-lock-close')?.textContent).toContain('鎖定');
    expect(q('period-lock-through-open')?.textContent).toContain('尚未鎖定');
    expect(q('period-lock-lock-open')).toBeNull();
    expect(q('period-lock-unlock-close')).not.toBeNull();
    expect(q('period-lock-delete-open')).toBeNull();
    expect(q('period-lock-delete-close')).not.toBeNull();
    expect(q('period-lock-add')).not.toBeNull();
    w.unmount();
  });

  it('non-admins see only their groups, no define buttons', async () => {
    const w = await mountPage(list([group({ canUnlock: false })], false));
    expect(q('period-lock-add')).toBeNull();
    expect(q('period-lock-edit-close')).toBeNull();
    expect(q('period-lock-unlock-close')).toBeNull();
    w.unmount();
  });

  it('lock dialog previews the default date and posts it with the row version', async () => {
    const w = await mountPage(list([group()]));
    q('period-lock-lock-close')!.click();
    await flushPromises();
    expect(calls.some((c) => c.url === '/period-locks/close/preview' && c.params?.through === '2020-10-31')).toBe(true);
    expect(q('period-lock-check')?.textContent).toContain('3');
    q('period-lock-confirm')!.click();
    await flushPromises();
    const put = calls.find((c) => c.method === 'put' && c.url === '/period-locks/close/through');
    expect(bodyOf(put)).toEqual({ through: '2020-10-31', reason: null, rowVersion: 'rv1' });
    w.unmount();
  });

  it('unfinished records block the lock: confirm stays disabled with the reason', async () => {
    const w = await mountPage(list([group()]), preview(2, true));
    q('period-lock-lock-close')!.click();
    await flushPromises();
    expect(q('period-lock-blocked')?.textContent).toContain('還有 2 筆未完成的記錄');
    expect(q('period-lock-confirm')?.hasAttribute('disabled') || q('period-lock-confirm')?.classList.contains('disabled')).toBe(true);
    w.unmount();
  });

  it('counts the caller cannot see show a generic note, never a number', async () => {
    const w = await mountPage(list([group()]), uncounted);
    q('period-lock-lock-close')!.click();
    await flushPromises();
    expect(q('period-lock-uncounted')?.textContent).toContain('無權查看筆數');
    expect(q('period-lock-count-note')).not.toBeNull();
    expect(q('period-lock-blocked')?.textContent).toContain('這段期間還有未完成的記錄');
    expect(q('period-lock-check')?.textContent).not.toMatch(/\d/);
    expect(q('period-lock-confirm')?.hasAttribute('disabled') || q('period-lock-confirm')?.classList.contains('disabled')).toBe(true);
    w.unmount();
  });

  it('a lock date not later than the current one is refused in the dialog (moving back is an unlock)', async () => {
    const w = await mountPage(list([group({ defaultLockDate: '2020-09-30' })]));
    q('period-lock-lock-close')!.click();
    await flushPromises();
    expect(q('period-lock-lock-dialog')?.textContent).toContain('要晚於目前的鎖定日 2020-09-30');
    expect(calls.some((c) => c.url.endsWith('/preview'))).toBe(false);
    expect(q('period-lock-confirm')?.hasAttribute('disabled') || q('period-lock-confirm')?.classList.contains('disabled')).toBe(true);
    w.unmount();
  });

  it('unlock needs a reason; unlock-all sends a null date', async () => {
    const w = await mountPage(list([group()]));
    q('period-lock-unlock-close')!.click();
    await flushPromises();
    const confirm = () => q('period-lock-confirm')!;
    expect(confirm().hasAttribute('disabled') || confirm().classList.contains('disabled')).toBe(true);
    (q('period-unlock-all')!).click();
    const box = q('period-unlock-reason')!;
    const reason = (box.matches('textarea, input') ? box : box.querySelector('textarea, input')) as HTMLInputElement;
    reason.value = '補登十月單據';
    reason.dispatchEvent(new Event('input'));
    await flushPromises();
    confirm().click();
    await flushPromises();
    const put = calls.find((c) => c.method === 'put' && c.url === '/period-locks/close/through');
    expect(bodyOf(put)).toEqual({ through: null, reason: '補登十月單據', rowVersion: 'rv1' });
    w.unmount();
  });
});

// #591：代號提示的字數上限取自 GET /me
describe('PeriodLocksPage 代號提示', () => {
  it('提示的上限跟著 /me limits，還沒拿到時不顯示', async () => {
    for (const [max, expected] of [[17, zhTW.periodLocks.codeHint.replace('{max}', '17')], [undefined, undefined]] as const) {
      const w = await mountPage(list([]), preview(0, false), max);
      q('period-lock-add')!.click();
      await flushPromises();
      const field = q('period-lock-code')!.closest('.q-field')!;
      if (expected) expect(field.textContent).toContain(expected);
      else expect(field.textContent).not.toContain('英文字母開頭');
      w.unmount();
      document.body.innerHTML = '';
    }
  });
});
