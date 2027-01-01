import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { DeleteCheck, DeleteTargetRef } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { rawCodes } from 'src/test-utils/raw-codes';
import type { ApiError } from 'src/services/api/http';
import DeleteDialog from './DeleteDialog.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { deleteCheck: vi.fn(), deleteTarget: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const clean: DeleteCheck = { canDelete: true, blockers: [], purge: { records: 3, indexRows: 9, historyRows: 8 } };
const blocked: DeleteCheck = {
  canDelete: false, purge: { records: 0, indexRows: 0, historyRows: 0 },
  blockers: [
    { kind: 'referenceField', moduleKey: 'order', id: 12, name: '客戶' },
    { kind: 'liveRecords', moduleKey: 'cust', id: 1, name: '客戶', count: 7 },
  ],
};

async function mountDialog(target: DeleteTargetRef, name = '客戶') {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
  const w = mount(DeleteDialog, {
    props: { modelValue: true, target, name, module: 'm' }, attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const submit = () => q('delete-submit') as HTMLButtonElement;
const typeKey = async (value: string) => {
  // Quasar 把 data-testid 放在原生 input 上
  const input = q('delete-confirm-input') as HTMLInputElement;
  input.value = value;
  input.dispatchEvent(new Event('input'));
  await flushPromises();
};

describe('DeleteDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('checks first, and lists every blocker with its source when deletion is blocked; no submit button', async () => {
    api.deleteCheck.mockResolvedValue(blocked);
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    expect(api.deleteCheck).toHaveBeenCalledWith({ kind: 'module', key: 'cust' });
    const list = q('delete-blockers')!.textContent!;
    expect(list).toContain('參照欄位');
    expect(list).toContain('order');
    expect(list).toContain('客戶');
    expect(list).toContain('7');
    expect(q('delete-submit')).toBeNull();
    w.unmount();
  });

  it('#634：甲的檢查還沒回來就改刪乙，甲的結果晚到不會當成乙的', async () => {
    let release: (c: DeleteCheck) => void = () => undefined;
    api.deleteCheck.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }));
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    await w.setProps({ modelValue: false });
    api.deleteCheck.mockResolvedValue(blocked);
    await w.setProps({ modelValue: true, target: { kind: 'module', key: 'order' } });
    await flushPromises();
    expect(q('delete-blockers')).not.toBeNull();
    release(clean);
    await flushPromises();
    expect(q('delete-blockers')).not.toBeNull();
    expect(q('delete-submit')).toBeNull();
    w.unmount();
  });

  it('uses module display names, never raw i18n keys or module codes', async () => {
    api.deleteCheck.mockResolvedValue({
      canDelete: false, purge: { records: 0, indexRows: 0, historyRows: 0 },
      blockers: [
        { kind: 'moduleActive', moduleKey: 'cust', id: 1, name: '客戶資料' },
        { kind: 'liveRecords', moduleKey: 'cust', id: 1, name: '客戶資料', count: 7 },
        { kind: 'event', moduleKey: 'order', moduleName: '訂單', id: 5, name: '出貨事件' },
        { kind: 'check', moduleKey: 'order', moduleName: '訂單', id: 6, name: '庫存檢查' },
      ],
    });
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    const text = q('delete-blockers')!.textContent!;
    expect(rawCodes(q('delete-blockers')!, ['cust', 'order', 'moduleActive', 'liveRecords', 'event', 'check'])).toEqual([]);
    expect(text).toContain('客戶資料');
    expect(text).toContain('訂單');
    w.unmount();
  });

  it('a masked row (sources the caller cannot see, #279) shows the kind and the backend sentence, no count suffix or null', async () => {
    const hidden = '你看不到的引用來源 2 個（例如別人的個人檢視、報表或儀表板）；請它們的擁有者先移除引用';
    api.deleteCheck.mockResolvedValue({
      canDelete: false, purge: { records: 0, indexRows: 0, historyRows: 0 },
      blockers: [
        { kind: 'view', moduleKey: 'cust', moduleName: '客戶資料', id: 3, name: '我的檢視' },
        { kind: 'view', name: hidden, count: 2, hidden: true },
      ],
    });
    const w = await mountDialog({ kind: 'field', id: 9 });
    const rows = [...q('delete-blockers')!.querySelectorAll('.q-item')].map((r) => r.textContent!.trim());
    expect(rows).toEqual(['檢視 · 客戶資料 · 我的檢視', `檢視 · ${hidden}`]);
    expect(rawCodes(q('delete-blockers')!, ['view', 'null', 'undefined'])).toEqual([]);
    w.unmount();
  });

  it('module: warns with the purge counts and enables the button only after typing the module key', async () => {
    api.deleteCheck.mockResolvedValue(clean);
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    const warn = q('delete-warning')!.textContent!;
    expect(warn).toContain('永久');
    expect(warn).toContain('3');
    expect(warn).toContain('9');
    expect(warn).toContain('8');
    expect(submit().disabled).toBe(true);
    await typeKey('cus');
    expect(submit().disabled).toBe(true);
    await typeKey('cust');
    expect(submit().disabled).toBe(false);
    w.unmount();
  });

  it('confirming sends the purge count the user saw, then closes and goes to the module list', async () => {
    api.deleteCheck.mockResolvedValue(clean);
    api.deleteTarget.mockResolvedValue(undefined as never);
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    await typeKey('cust');
    submit().click();
    await flushPromises();
    expect(api.deleteTarget).toHaveBeenCalledWith({ kind: 'module', key: 'cust' }, 3);
    expect(w.emitted('update:modelValue')?.at(-1)).toEqual([false]);
    await vi.waitFor(() => expect(w.vm.$route.path).toBe('/system/dynamic-modules'));
    w.unmount();
  });

  it('field and block need a checkbox instead of typing a key', async () => {
    api.deleteCheck.mockResolvedValue({ ...clean, purge: { records: 0, indexRows: 0, historyRows: 0 } });
    const w = await mountDialog({ kind: 'field', id: 5 }, '備註');
    expect(api.deleteCheck).toHaveBeenCalledWith({ kind: 'field', id: 5 });
    expect(q('delete-confirm-input')).toBeNull();
    expect(submit().disabled).toBe(true);
    (q('delete-confirm-check') as HTMLElement).click();
    await flushPromises();
    expect(submit().disabled).toBe(false);
    w.unmount();
  });

  it('a stale purge count (409 with a fresh check) shows the new numbers and asks to confirm again', async () => {
    api.deleteCheck.mockResolvedValue(clean);
    const fresh: DeleteCheck = { ...clean, purge: { records: 5, indexRows: 15, historyRows: 12 } };
    api.deleteTarget.mockRejectedValue({ status: 409, message: '要清除的資料筆數已改變', deleteCheck: fresh } satisfies ApiError);
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    await typeKey('cust');
    submit().click();
    await flushPromises();
    expect(q('delete-warning')!.textContent).toContain('5');
    expect(q('delete-stale')).not.toBeNull();
    expect(w.emitted('update:modelValue')).toBeUndefined();
    expect(submit().disabled).toBe(true); // 要重新輸入代碼確認
    w.unmount();
  });

  it('a 409 that turns into blockers (someone referenced it meanwhile) switches to the blocker list', async () => {
    api.deleteCheck.mockResolvedValue(clean);
    api.deleteTarget.mockRejectedValue({ status: 409, message: '不符合刪除條件', deleteCheck: blocked } satisfies ApiError);
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    await typeKey('cust');
    submit().click();
    await flushPromises();
    expect(q('delete-blockers')).not.toBeNull();
    expect(q('delete-submit')).toBeNull();
    w.unmount();
  });

  it('403 on the check shows a no-permission message and no submit button', async () => {
    api.deleteCheck.mockRejectedValue({ status: 403 } satisfies ApiError);
    const w = await mountDialog({ kind: 'module', key: 'cust' });
    expect(q('delete-forbidden')).not.toBeNull();
    expect(q('delete-submit')).toBeNull();
    w.unmount();
  });
});
