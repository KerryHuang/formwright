import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DesignerToolbar from './DesignerToolbar.vue';

const base = { readonly: false, phone: false, showFlowProps: false, undoable: false, redoable: false, dirty: false, busy: false, errorCount: 0, canDiscard: false, canDelete: false, listOpen: false, trialOpen: false, structure: false, removable: false, compact: false, collapsed: false };
function mountBar(props: Partial<typeof base> = {}) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DesignerToolbar, { props: { ...base, ...props }, attachTo: document.body, global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] } });
}
beforeEach(() => { document.body.innerHTML = ''; });

describe('DesignerToolbar', () => {
  it('a read-only user only gets fit', () => {
    const w = mountBar({ readonly: true });
    expect(w.find('[data-testid="tb-fit"]').exists()).toBe(true);
    for (const id of ['tb-save', 'tb-publish', 'tb-validate', 'tb-undo', 'tb-more']) expect(w.find(`[data-testid="${id}"]`).exists()).toBe(false);
  });

  it('trial is offered to everyone, read-only included; it emits and shows pressed while on', async () => {
    const ro = mountBar({ readonly: true });
    expect(ro.find('[data-testid="tb-trial"]').exists()).toBe(true);
    await ro.get('[data-testid="tb-trial"]').trigger('click');
    expect(ro.emitted('trial')).toHaveLength(1);
    expect(ro.get('[data-testid="tb-trial"]').attributes('aria-pressed')).toBe('false');
    expect(mountBar({ trialOpen: true }).get('[data-testid="tb-trial"]').attributes('aria-pressed')).toBe('true');
    const phone = mountBar({ phone: true });
    expect(phone.get('[data-testid="tb-trial"]').text()).not.toContain('試算');
    expect(phone.get('[data-testid="tb-trial"]').attributes('aria-label')).toBe('試算');
  });

  it('relayout and delete only when structure editing is on (tablet and up, can edit); delete needs a removable selection', async () => {
    expect(mountBar().find('[data-testid="tb-relayout"]').exists()).toBe(false);
    expect(mountBar({ readonly: true, structure: true }).find('[data-testid="tb-remove"]').exists()).toBe(false);
    const w = mountBar({ structure: true });
    expect(w.get('[data-testid="tb-remove"]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-testid="tb-relayout"]').attributes('aria-label')).toBe('整理排版');
    await w.get('[data-testid="tb-relayout"]').trigger('click');
    expect(w.emitted('relayout')).toHaveLength(1);
    const r = mountBar({ structure: true, removable: true });
    await r.get('[data-testid="tb-remove"]').trigger('click');
    expect(r.emitted('remove')).toHaveLength(1);
  });

  it('save is highlighted only when there are unsaved changes', () => {
    expect(mountBar().get('[data-testid="tb-save"]').classes()).not.toContain('bg-primary');
    expect(mountBar({ dirty: true }).get('[data-testid="tb-save"]').classes()).toContain('bg-primary');
  });

  it('the error badge shows the count and opens the list', async () => {
    const w = mountBar({ errorCount: 3 });
    expect(w.get('[data-testid="tb-errors"]').text()).toContain('3');
    await w.get('[data-testid="tb-errors"]').trigger('click');
    expect(w.emitted('issues')).toHaveLength(1);
    expect(mountBar().find('[data-testid="tb-errors"]').exists()).toBe(false);
  });

  it('save, validate and publish emit; busy disables them', async () => {
    const w = mountBar();
    await w.get('[data-testid="tb-save"]').trigger('click');
    await w.get('[data-testid="tb-validate"]').trigger('click');
    await w.get('[data-testid="tb-publish"]').trigger('click');
    expect(['save', 'validate', 'publish'].map((e) => w.emitted(e)?.length)).toEqual([1, 1, 1]);
    const busy = mountBar({ busy: true });
    expect(busy.get('[data-testid="tb-publish"]').attributes('disabled')).toBeDefined();
  });

  it('a flow with a published version and a draft offers discard in the more menu', async () => {
    const w = mountBar({ canDiscard: true });
    await w.get('[data-testid="tb-more"]').trigger('click');
    await new Promise((r) => setTimeout(r, 50));
    expect(document.body.querySelector('[data-testid="tb-discard"]')).not.toBeNull();
    expect(document.body.querySelector('[data-testid="tb-delete"]')).toBeNull();
    w.unmount();
  });

  it('a draft-only flow shows delete flow instead of discard (U64)', async () => {
    const w = mountBar({ canDelete: true });
    await w.get('[data-testid="tb-more"]').trigger('click');
    await new Promise((r) => setTimeout(r, 50));
    expect(document.body.querySelector('[data-testid="tb-delete"]')?.textContent).toContain('刪除流程');
    expect(document.body.querySelector('[data-testid="tb-discard"]')).toBeNull();
    w.unmount();
  });

  it('tablet (compact) keeps only icons and tooltips on the secondary buttons, so the flow name still fits at 820; save and publish keep their words', () => {
    const w = mountBar({ compact: true, structure: true });
    for (const [id, name] of [['tb-fit', '全圖'], ['tb-nodelist', '節點清單'], ['tb-trial', '試算'], ['tb-validate', '驗證']]) {
      expect(w.get(`[data-testid="${id}"]`).text()).not.toContain(name);
      expect(w.get(`[data-testid="${id}"]`).attributes('title')).toBe(name);
    }
    expect(w.get('[data-testid="tb-save"]').text()).toContain('儲存草稿');
    expect(w.get('[data-testid="tb-publish"]').text()).toContain('發布');
  });

  describe('collapsed（手機觸控）：次要操作收進「更多」', () => {
    const folded = ['tb-fit', 'tb-nodelist', 'tb-trial', 'tb-flow-props', 'tb-undo', 'tb-redo', 'tb-validate'];
    const inBar = (w: ReturnType<typeof mountBar>, id: string) => w.find(`[data-testid="${id}"]`).exists();
    const menuItem = (id: string) => document.body.querySelector<HTMLElement>(`.q-menu [data-testid="${id}"]`);
    async function openMore(w: ReturnType<typeof mountBar>) {
      await w.get('[data-testid="tb-more"]').trigger('click');
      await new Promise((r) => setTimeout(r, 50));
    }
    const phone = { collapsed: true, phone: true, showFlowProps: true, undoable: true, redoable: true };

    it('列上只留儲存草稿、發布、更多（有錯誤時加錯誤數）；沒有可捨棄或刪除的流程也有「更多」', () => {
      const w = mountBar(phone);
      for (const id of folded) expect(inBar(w, id), id).toBe(false);
      for (const id of ['tb-save', 'tb-publish', 'tb-more']) expect(inBar(w, id), id).toBe(true);
      expect(inBar(w, 'tb-errors')).toBe(false);
      expect(inBar(mountBar({ ...phone, errorCount: 2 }), 'tb-errors')).toBe(true);
      expect(w.get('[data-testid="de-toolbar"]').classes()).toContain('de-toolbar--collapsed');
    });

    it.each([
      ['tb-fit', 'fit', '全圖'], ['tb-nodelist', 'nodeList', '節點清單'], ['tb-trial', 'trial', '試算'], ['tb-flow-props', 'flowProps', '流程屬性'],
      ['tb-undo', 'undo', '復原'], ['tb-redo', 'redo', '重做'], ['tb-validate', 'validate', '驗證'],
    ])('%s 從選單操作，送出 %s', async (id, event, label) => {
      const w = mountBar(phone);
      await openMore(w);
      expect(menuItem(id)!.textContent).toContain(label);
      menuItem(id)!.click();
      await new Promise((r) => setTimeout(r, 50));
      expect(w.emitted(event)).toHaveLength(1);
      w.unmount();
    });

    it('選單照樣停用不能做的操作，開著的節點清單與試算標成按下', async () => {
      const w = mountBar({ ...phone, undoable: false, redoable: false, busy: true, listOpen: true });
      await openMore(w);
      for (const id of ['tb-undo', 'tb-redo', 'tb-validate']) {
        expect(menuItem(id)!.getAttribute('aria-disabled'), id).toBe('true');
        menuItem(id)!.click();
      }
      expect([w.emitted('undo'), w.emitted('redo'), w.emitted('validate')]).toEqual([undefined, undefined, undefined]);
      expect(menuItem('tb-nodelist')!.getAttribute('aria-pressed')).toBe('true');
      expect(menuItem('tb-trial')!.getAttribute('aria-pressed')).toBe('false');
      w.unmount();
    });

    it('收合時選單的每一列（含捨棄草稿）至少 44px 高', async () => {
      const w = mountBar({ ...phone, canDiscard: true });
      await openMore(w);
      const rows = [...document.body.querySelectorAll('.q-menu .q-item')];
      expect(rows.length).toBe(folded.length + 1);
      // 選單掛在 body 底下：scoped 樣式要選得到，每一列都得帶工具列自己的 scope 屬性
      const scope = [...w.get('[data-testid="de-toolbar"]').element.attributes].map((a) => a.name).find((n) => n.startsWith('data-v-'))!;
      expect(scope).toBeDefined();
      for (const r of rows) {
        expect(r.closest('.de-folded-menu'), r.getAttribute('data-testid')!).not.toBeNull();
        expect(r.hasAttribute(scope), r.getAttribute('data-testid')!).toBe(true);
      }
      // jsdom 不套 SFC 樣式：直接守住 class 對應的規則
      const sfc = readFileSync(resolve(process.cwd(), 'src/presentation/dynamic/approval-designer/graph/DesignerToolbar.vue'), 'utf8');
      expect(sfc).toMatch(/\.de-folded-menu \.q-item \{[^}]*min-height: 44px/);
      w.unmount();
    });

    it('沒收合（桌機、平板）的選單維持原本密度', async () => {
      const w = mountBar({ canDiscard: true });
      await openMore(w);
      expect(document.body.querySelector('.q-menu .q-list--dense')).not.toBeNull();
      expect(document.body.querySelector('.de-folded-menu')).toBeNull();
      w.unmount();
    });

    it.each([
      ['tb-nodelist', 'nodeList', 'listOpen'], ['tb-trial', 'trial', 'trialOpen'],
    ])('%s 是切換按鈕：role=button 帶 aria-pressed，Enter 與空白鍵都能觸發', async (id, event, prop) => {
      for (const open of [false, true]) {
        for (const keyCode of [13, 32]) {
          document.body.innerHTML = '';
          const w = mountBar({ ...phone, [prop]: open });
          await openMore(w);
          const row = menuItem(id)!;
          expect(row.getAttribute('role')).toBe('button');
          expect(row.getAttribute('aria-pressed')).toBe(String(open));
          expect(row.getAttribute('tabindex')).toBe('0');
          row.dispatchEvent(new KeyboardEvent('keyup', { keyCode, bubbles: true }));
          await new Promise((r) => setTimeout(r, 50));
          expect(w.emitted(event), `keyCode ${keyCode}`).toHaveLength(1);
          w.unmount();
        }
      }
    });

    it('一般操作列不帶 aria-pressed', async () => {
      const w = mountBar(phone);
      await openMore(w);
      for (const id of ['tb-fit', 'tb-undo', 'tb-validate']) expect(menuItem(id)!.hasAttribute('aria-pressed'), id).toBe(false);
      w.unmount();
    });

    it('捨棄草稿、刪除流程仍在同一個選單；流程屬性只在需要時列出', async () => {
      const w = mountBar({ ...phone, canDiscard: true, showFlowProps: false });
      await openMore(w);
      expect(menuItem('tb-discard')).not.toBeNull();
      expect(menuItem('tb-flow-props')).toBeNull();
      w.unmount();
    });

    it('唯讀者按鈕少，放得下，不收合', () => {
      const w = mountBar({ ...phone, readonly: true });
      for (const id of ['tb-fit', 'tb-nodelist', 'tb-trial', 'tb-flow-props']) expect(inBar(w, id), id).toBe(true);
      expect(inBar(w, 'tb-more')).toBe(false);
      expect(w.get('[data-testid="de-toolbar"]').classes()).not.toContain('de-toolbar--collapsed');
    });
  });

  it('a flow with neither has no more menu', () => {
    expect(mountBar().find('[data-testid="tb-more"]').exists()).toBe(false);
  });
});
