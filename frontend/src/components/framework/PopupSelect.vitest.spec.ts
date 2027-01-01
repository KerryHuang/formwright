import { flushPromises, mount } from '@vue/test-utils';
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import PopupSelect from './PopupSelect.vue';

const light = vi.spyOn(dynamicApi, 'light');
const URL = '/modules/customer/records/light';

function mountSelect(props: Record<string, unknown> = {}, queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(PopupSelect, {
    props: { modelValue: null, lightUrl: URL, valueKind: 'number', label: '客戶', ...props },
    global: {
      plugins: [[quasar.Quasar, { components: quasar }], i18n,
        [VueQueryPlugin, { queryClient }]],
    },
    attachTo: document.body,
  });
}
const items = () => [...document.body.querySelectorAll('[data-testid="popup-item"]')] as HTMLElement[];
const dialogText = () => document.body.querySelector('[data-testid="popup-dialog"]')?.textContent ?? '';
async function openDialog(w: ReturnType<typeof mountSelect>) {
  await w.get('[data-testid="popup-input"]').trigger('click');
  await flushPromises();
}

describe('PopupSelect', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    light.mockReset();
    light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }, { key: '2', title: '恆川機械' }], total: 2 });
  });
  afterEach(() => { vi.useRealTimers(); document.body.innerHTML = ''; });

  it('opens dialog and lists light items', async () => {
    const w = mountSelect();
    expect(light).not.toHaveBeenCalled();
    await openDialog(w);
    expect(light).toHaveBeenCalledWith(URL, { keyword: '', page: 1, size: 10 });
    expect(items().map((i) => i.textContent?.trim())).toEqual(['嵐岳精密', '恆川機械']);
    w.unmount();
  });

  it.each([['單選', false, 1], ['多選', true, [1, 2]]])('#634：%s挑好之後候選清單被拒，先前記住的名稱不再顯示；之後 500 也一樣，恢復後才有', async (_how, multiple, value) => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const w = mountSelect({ modelValue: value, multiple }, queryClient);
    const shown = () => (w.get('input').element as HTMLInputElement).value + w.text() + dialogText();
    await openDialog(w);
    expect(shown()).toContain('嵐岳精密');
    for (const status of [403, 500]) {
      light.mockRejectedValueOnce({ status });
      await queryClient.refetchQueries();
      await flushPromises();
      expect(shown()).not.toContain('嵐岳精密');
    }
    await queryClient.refetchQueries();
    await flushPromises();
    expect(shown()).toContain('嵐岳精密');
    w.unmount();
  });

  it('#634：上層說這一筆看不到時，優先於自己記住的名稱', async () => {
    const w = mountSelect({ modelValue: [1, 2], multiple: true });
    await openDialog(w);
    const value = () => (w.get('input').element as HTMLInputElement).value;
    expect(value()).toContain('嵐岳精密');
    await w.setProps({ unreadable: { 1: 'restricted' } });
    expect(value()).not.toContain('嵐岳精密');
    expect(value()).toContain('恆川機械');
    w.unmount();
  });

  // 「這一筆看不到」有兩個來源：查過的清單（unreadable）、單據自己帶的參照狀態（reference）
  const MASKS: [string, Record<string, unknown>, Record<string, unknown>][] = [
    ['unreadable', { unreadable: { 1: 'restricted' } }, { unreadable: {}, knownTitles: { 1: '新名稱' } }],
    ['reference', { reference: { key: '1', state: 'missing' } }, { reference: { key: '1', state: 'ok', title: '新名稱' } }],
  ];
  it.each(MASKS.flatMap(([how, mask, unmask]) => [false, true].map((multiple) => [how, multiple ? '多選' : '單選', multiple, mask, unmask] as const)))(
    '#634：%s 說這一筆看不到（%s）：候選列、輸入框、記住的名稱一起遮，重抓中、500 都一樣；讀到新值才恢復成新名稱', async (_how, _n, multiple, mask, unmask) => {
      const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      const w = mountSelect({ modelValue: multiple ? [1] : 1, multiple }, queryClient);
      const input = () => (w.get('input').element as HTMLInputElement).value;
      const everywhere = () => input() + w.text() + dialogText();
      await openDialog(w);
      expect(input()).toContain('嵐岳精密');
      expect(dialogText()).toContain('嵐岳精密');
      let answer!: () => void;
      light.mockImplementation(() => new Promise((_ok, no) => { answer = () => no({ status: 500 }); }));
      await w.setProps(mask);
      await flushPromises();
      expect(everywhere(), '重抓中').not.toContain('嵐岳精密');
      answer();
      await flushPromises();
      expect(everywhere(), '500').not.toContain('嵐岳精密');
      // 清單還列著它也一樣不給看、不給點；別筆照常
      light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }, { key: '2', title: '恆川機械' }], total: 2 });
      await queryClient.refetchQueries();
      await flushPromises();
      expect(items().map((i) => i.textContent?.trim())).toEqual(['恆川機械']);
      expect(everywhere()).not.toContain('嵐岳精密');
      light.mockResolvedValue({ items: [{ key: '1', title: '新名稱' }, { key: '2', title: '恆川機械' }], total: 2 });
      await w.setProps(unmask);
      await flushPromises();
      expect(input()).toContain('新名稱');
      expect(dialogText()).toContain('新名稱');
      expect(everywhere()).not.toContain('嵐岳精密');
      w.unmount();
    });

  it('#634：看不到的那一筆改選掉之後，候選清單也不放回舊名稱，要重新讀到才有', async () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const w = mountSelect({ modelValue: 1 }, queryClient);
    await openDialog(w);
    await w.setProps({ unreadable: { 1: 'restricted' } });
    await flushPromises();
    light.mockRejectedValue({ status: 500 });
    await w.setProps({ modelValue: null, unreadable: {} });
    await flushPromises();
    expect(dialogText()).not.toContain('嵐岳精密');
    light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }], total: 1 });
    await queryClient.refetchQueries();
    await flushPromises();
    expect(dialogText()).toContain('嵐岳精密');
    w.unmount();
  });

  it('keyword triggers search after debounce', async () => {
    const w = mountSelect();
    await openDialog(w);
    vi.useFakeTimers();
    const input = document.body.querySelector('[data-testid="popup-keyword"]') as HTMLInputElement;
    input.value = '恆';
    input.dispatchEvent(new Event('input'));
    await vi.advanceTimersByTimeAsync(299);
    expect(light).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    vi.useRealTimers();
    await flushPromises();
    expect(light).toHaveBeenLastCalledWith(URL, { keyword: '恆', page: 1, size: 10 });
    w.unmount();
  });

  it('select emits number when valueKind is number', async () => {
    const w = mountSelect();
    await openDialog(w);
    items()[1]!.click();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toEqual([[2]]);
    w.unmount();
  });

  it('select emits string when valueKind is string', async () => {
    light.mockResolvedValue({ items: [{ key: 'EQ-0001', title: 'EQ-0001 CNC 車床 A' }], total: 1 });
    const w = mountSelect({ valueKind: 'string' });
    await openDialog(w);
    items()[0]!.click();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toEqual([['EQ-0001']]);
    w.unmount();
  });

  it('shows displayTitle for the current value', () => {
    const w = mountSelect({ modelValue: 7, reference: { key: '7', title: '曜陽電子', state: 'ok' } });
    expect((w.get('input').element as HTMLInputElement).value).toBe('曜陽電子');
    w.unmount();
  });

  it('a freshly picked title wins over the stored reference title', async () => {
    light.mockResolvedValue({ items: [{ key: '8', title: '恆川機械' }], total: 1 });
    const w = mountSelect({ modelValue: 7, reference: { key: '7', title: '曜陽電子', state: 'ok' } });
    await openDialog(w);
    items()[0]!.click();
    await flushPromises();
    await w.setProps({ modelValue: 8 });
    expect((w.get('input').element as HTMLInputElement).value).toBe('恆川機械');
    w.unmount();
  });

  it.each([['missing', zhTW.dynamic.reference.missing], ['restricted', zhTW.dynamic.reference.restricted]])(
    'reference state %s shows the state text instead of the key', (state, text) => {
      const w = mountSelect({ modelValue: 7, reference: { key: '7', state } });
      expect((w.get('input').element as HTMLInputElement).value).toBe(text);
      w.unmount();
    });

  it('light query error shows restricted text instead of empty', async () => {
    light.mockRejectedValue({ status: 403 });
    const w = mountSelect();
    await openDialog(w);
    expect(dialogText()).toContain(zhTW.dynamic.reference.restricted);
    expect(dialogText()).not.toContain(zhTW.dynamic.reference.empty);
    w.unmount();
  });

  it('linePick 沒有候選時顯示明細列的空狀態', async () => {
    light.mockResolvedValue({ items: [], total: 0 });
    const w = mountSelect({ linePick: true });
    await openDialog(w);
    expect(dialogText()).toContain(zhTW.dynamic.reference.lineEmpty);
    expect(dialogText()).not.toContain(zhTW.dynamic.reference.empty);
    w.unmount();
  });

  it('VG-40：伺服器說明看不到挑選條件時顯示原因，不寫「沒有可選的列」', async () => {
    const reason = '沒有挑選條件欄位的檢視權限，無法選取來源明細';
    light.mockResolvedValue({ items: [], total: 0, reason });
    const w = mountSelect({ linePick: true });
    await openDialog(w);
    expect(document.body.querySelector('[data-testid="popup-empty"]')?.textContent).toBe(reason);
    expect(dialogText()).not.toContain(zhTW.dynamic.reference.lineEmpty);
    w.unmount();
  });

  it('clear emits null', async () => {
    const w = mountSelect({ modelValue: 1 });
    await openDialog(w);
    (document.body.querySelector('[data-testid="popup-clear"]') as HTMLElement).click();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toEqual([[null]]);
    w.unmount();
  });

  it('readonly does not open dialog', async () => {
    const w = mountSelect({ readonly: true });
    await openDialog(w);
    expect(light).not.toHaveBeenCalled();
    expect(dialogText()).toBe('');
    w.unmount();
  });

  it('multiple emits array', async () => {
    const w = mountSelect({ multiple: true, modelValue: [] });
    await openDialog(w);
    items()[0]!.click();
    await flushPromises();
    items()[1]!.click();
    await flushPromises();
    (document.body.querySelector('[data-testid="popup-confirm"]') as HTMLElement).click();
    await flushPromises();
    expect(w.emitted('update:modelValue')).toEqual([[[1, 2]]]);
    w.unmount();
  });
});

describe('PopupSelect 外框', () => {
  const classes = (props: Record<string, unknown>) => {
    const w = mountSelect(props);
    const list = w.get('.q-field').classes();
    w.unmount();
    return list;
  };

  it('可編輯時標記 popup-select--editable（外框實線、不上灰底）', () => {
    expect(classes({})).toContain('popup-select--editable');
    expect(classes({ readonly: false })).toContain('popup-select--editable');
  });

  it('真的唯讀時不標記，走唯讀欄位的樣式', () => {
    expect(classes({ readonly: true })).not.toContain('popup-select--editable');
  });
});

describe('PopupSelect with a blank parent (rf1)', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    light.mockReset();
    light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }], total: 1 });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  it('shows only the hint: no candidates, no search, no request', async () => {
    const w = mountSelect({ blocked: '請先選客戶' });
    await openDialog(w);
    expect(dialogText()).toContain('請先選客戶');
    expect(items()).toHaveLength(0);
    expect(document.body.querySelector('[data-testid="popup-keyword"]')).toBeNull();
    expect(light).not.toHaveBeenCalled();
  });

  it('does not show the previous candidates while the new parent is loading', async () => {
    const w = mountSelect({ lightUrl: `${URL}?parentValue=1` });
    await openDialog(w);
    expect(items()).toHaveLength(1);
    light.mockReturnValue(new Promise(() => {}));
    await w.setProps({ lightUrl: `${URL}?parentValue=2` });
    await flushPromises();
    expect(items()).toHaveLength(0);
  });

  it('換頁還沒回來上層就改值：一樣不列出別人的候選與頁數', async () => {
    light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }], total: 25 });
    const w = mountSelect({ lightUrl: `${URL}?parentValue=1` });
    await openDialog(w);
    light.mockReturnValue(new Promise(() => {}));
    const pager = () => document.body.querySelector('[data-testid="popup-dialog"] .q-pagination');
    [...pager()!.querySelectorAll('button')].find((b) => b.textContent === '2')!.click();
    await flushPromises();
    expect(items()).toHaveLength(1);
    await w.setProps({ lightUrl: `${URL}?parentValue=2` });
    await flushPromises();
    expect(items()).toHaveLength(0);
    expect(pager()).toBeNull();
    w.unmount();
  });

  it('候選清單被拒後不再列出先前的候選；再次成功才恢復', async () => {
    light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }], total: 25 });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const w = mountSelect({}, client);
    await openDialog(w);
    for (const status of [403, 500]) {
      light.mockRejectedValue({ status });
      await client.refetchQueries();
      await flushPromises();
      expect(items(), String(status)).toHaveLength(0);
      expect(dialogText()).toContain(zhTW.dynamic.reference.restricted);
      expect(document.body.querySelector('[data-testid="popup-dialog"] .q-pagination')).toBeNull();
    }
    light.mockResolvedValue({ items: [{ key: '1', title: '嵐岳精密' }], total: 25 });
    await client.refetchQueries();
    await flushPromises();
    expect(items()).toHaveLength(1);
    w.unmount();
  });

  it('indents tree items by depth (departments)', async () => {
    light.mockResolvedValue({ items: [{ key: '1', title: '總經理室', depth: 0 }, { key: '2', title: '業務部', depth: 1 }, { key: '3', title: '業務一課', depth: 2 }], total: 3 });
    const w = mountSelect();
    await openDialog(w);
    const pads = items().map((i) => (i.querySelector('.q-item__section') as HTMLElement).style.paddingLeft);
    expect(pads).toEqual(['', '16px', '32px']);
    w.unmount();
  });

  it('marks a saved value that has since been deactivated', async () => {
    const w = mountSelect({ modelValue: 7, reference: { key: '7', title: '舊部門', state: 'ok', inactive: true } });
    await flushPromises();
    expect((w.get('input').element as HTMLInputElement).value).toBe('舊部門（已停用）');
    w.unmount();
  });
});

