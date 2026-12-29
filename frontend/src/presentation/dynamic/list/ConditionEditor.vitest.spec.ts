import { mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import GenericSelect from 'src/components/framework/GenericSelect.vue';
import TextInput from 'src/components/framework/TextInput.vue';
import ToggleInput from 'src/components/framework/ToggleInput.vue';
import type { ConditionNode, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { TEST_LIMITS } from 'src/stores/test-limits';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ConditionEditor from './ConditionEditor.vue';

const field = (id: number, type: SchemaField['type'], label: string): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false },
});
const fields = [field(1, 'integer', '數量'), field(2, 'decimal', '上限'), field(3, 'text', '名稱'), field(4, 'textarea', '備註'), field(5, 'user', '負責人')];

function mountEditor(props: { modelValue?: ConditionNode; allowFieldRef?: boolean; allowViewerOps?: boolean }) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setNameLimits(TEST_LIMITS);
  return mount(ConditionEditor, {
    props: { fields, ...props },
    global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, i18n] },
  });
}
const last = (w: ReturnType<typeof mountEditor>) => w.emitted('update:modelValue')!.at(-1)![0];

describe('ConditionEditor', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('lets a condition row wrap on narrow screens instead of forcing no-wrap', () => {
    const w = mountEditor({ modelValue: { all: [{ field: 1, op: 'lte', value: 5 }] } });
    const row = w.find('.condition-row');
    expect(row.exists()).toBe(true);
    expect(row.classes()).not.toContain('no-wrap');
  });

  it('offers no field reference unless allowFieldRef', () => {
    const w = mountEditor({ modelValue: { all: [{ field: 1, op: 'lte', value: 5 }] } });
    expect(w.findAllComponents(GenericSelect)).toHaveLength(3);
  });

  it('switches the comparison to another field, listing only fields of the same index kind', async () => {
    const w = mountEditor({ modelValue: { all: [{ field: 1, op: 'lte', value: 5 }] }, allowFieldRef: true });
    const sel = () => w.findAllComponents(GenericSelect);
    sel()[3]!.vm.$emit('update:modelValue', 'field');
    await w.vm.$nextTick();
    const refSelect = sel()[4]!;
    expect((refSelect.props('options') as { label: string }[]).map((o) => o.label)).toEqual(['上限']);
    refSelect.vm.$emit('update:modelValue', '2');
    await w.vm.$nextTick();
    expect(last(w)).toEqual({ all: [{ field: 1, op: 'lte', value: { fieldRef: 2 } }] });
  });

  it('hides the field reference for operators that cannot take one', () => {
    const w = mountEditor({ modelValue: { all: [{ field: 1, op: 'isEmpty' }] }, allowFieldRef: true });
    expect(w.findAllComponents(GenericSelect)).toHaveLength(3);
  });

  it('rule mode offers isEmpty/isNotEmpty on textarea', () => {
    const w = mountEditor({ modelValue: { all: [{ field: 4, op: 'isEmpty' }] }, allowFieldRef: true });
    const ops = w.findAllComponents(GenericSelect)[2]!.props('options') as { value: string }[];
    expect(ops.map((o) => o.value)).toEqual(['isEmpty', 'isNotEmpty']);
  });

  it('falls back to JSON editing for nested conditions', async () => {
    const nested: ConditionNode = { all: [{ field: 1, op: 'eq', value: 1 }, { any: [{ field: 2, op: 'gt', value: 1 }] }] };
    const w = mountEditor({ modelValue: nested, allowFieldRef: true });
    expect(w.findAllComponents(GenericSelect)).toHaveLength(0);
    const ta = w.get('textarea[data-testid="condition-json"]');
    expect((ta.element as HTMLTextAreaElement).value).toContain('"any"');
    await ta.setValue('{"any":[{"field":3,"op":"eq","value":"x"}]}');
    expect(last(w)).toEqual({ any: [{ field: 3, op: 'eq', value: 'x' }] });
  });

  it('reloads rows when the parent clears the model and later sets the same condition again', async () => {
    const w = mountEditor({});
    w.findAll('button').find((b) => b.text().includes('新增條件'))!.trigger('click');
    await w.vm.$nextTick();
    w.findAllComponents(GenericSelect)[1]!.vm.$emit('update:modelValue', '3');
    await w.vm.$nextTick();
    const built = last(w);
    await w.setProps({ modelValue: built as ConditionNode });
    await w.setProps({ modelValue: undefined });
    expect(w.findAllComponents(GenericSelect)).toHaveLength(1);
    await w.setProps({ modelValue: built as ConditionNode });
    expect(w.findAllComponents(GenericSelect)).toHaveLength(3);
  });

  it('disable: every select and value input is inert, and there is no add or remove button', () => {
    const value: ConditionNode = { all: [{ field: 1, op: 'lte', value: 5 }] };
    const on = mountEditor({ modelValue: value, allowFieldRef: true, disable: true } as never);
    expect(on.findAllComponents(GenericSelect).length).toBeGreaterThan(0);
    for (const s of on.findAllComponents(quasar.QSelect)) expect(s.props('disable')).toBe(true);
    for (const i of on.findAllComponents(quasar.QInput)) expect(i.props('disable')).toBe(true);
    expect(on.findAll('.q-field--disabled').length).toBeGreaterThanOrEqual(4);
    expect(on.findAll('button')).toHaveLength(0);
    const off = mountEditor({ modelValue: value, allowFieldRef: true });
    expect(off.findAll('.q-field--disabled')).toHaveLength(0);
    expect(off.findAll('button').length).toBeGreaterThan(0);
  });

  it('emits a deep copy: later edits to the editor rows never change a value it emitted earlier', async () => {
    const w = mountEditor({ modelValue: { all: [{ field: 3, op: 'eq', value: 'a' }] } });
    w.findAllComponents(GenericSelect)[2]!.vm.$emit('update:modelValue', 'eq'); // 第一次 publish
    await w.vm.$nextTick();
    const first = last(w) as { all: { value?: unknown }[] };
    const snapshot = JSON.stringify(first);
    w.findComponent(TextInput).vm.$emit('update:modelValue', 'b');
    await w.vm.$nextTick();
    expect(JSON.stringify(first)).toBe(snapshot);
    expect(last(w)).not.toBe(first);
  });
  describe('list-only user operators (isMe, userActive)', () => {
    const opsOf = (w: ReturnType<typeof mountEditor>) => (w.findAllComponents(GenericSelect)[2]!.props('options') as { value: string }[]).map((o) => o.value);

    it('allowViewerOps adds isMe and userActive to a user field', () => {
      const w = mountEditor({ modelValue: { all: [{ field: 5, op: 'eq' }] }, allowViewerOps: true });
      expect(opsOf(w)).toEqual(['eq', 'ne', 'in', 'notIn', 'isEmpty', 'isNotEmpty', 'isMe', 'userActive']);
    });

    it('without allowViewerOps (checks, events, rollup filters) they are absent', () => {
      expect(opsOf(mountEditor({ modelValue: { all: [{ field: 5, op: 'eq' }] } }))).not.toContain('isMe');
    });

    it('rule mode (allowFieldRef) never offers them, even when allowViewerOps is also set', () => {
      const ops = opsOf(mountEditor({ modelValue: { all: [{ field: 5, op: 'eq' }] }, allowFieldRef: true, allowViewerOps: true }));
      expect(ops).not.toContain('isMe');
      expect(ops).not.toContain('userActive');
    });

    it('other field types get nothing extra', () => {
      const ops = opsOf(mountEditor({ modelValue: { all: [{ field: 3, op: 'eq' }] }, allowViewerOps: true }));
      expect(ops).not.toContain('isMe');
    });

    it('isMe needs no value input and clears a previous value', async () => {
      const w = mountEditor({ modelValue: { all: [{ field: 5, op: 'eq', value: 'u1' }] }, allowViewerOps: true });
      w.findAllComponents(GenericSelect)[2]!.vm.$emit('update:modelValue', 'isMe');
      await w.vm.$nextTick();
      expect(last(w)).toEqual({ all: [{ field: 5, op: 'isMe' }] });
      expect(w.findAllComponents(GenericSelect)).toHaveLength(3);
    });

    it('userActive defaults to true and takes a yes/no toggle', async () => {
      const w = mountEditor({ modelValue: { all: [{ field: 5, op: 'eq', value: 'u1' }] }, allowViewerOps: true });
      w.findAllComponents(GenericSelect)[2]!.vm.$emit('update:modelValue', 'userActive');
      await w.vm.$nextTick();
      expect(last(w)).toEqual({ all: [{ field: 5, op: 'userActive', value: true }] });
      const toggle = w.findComponent(ToggleInput);
      expect(toggle.props('label')).toBe('帳號啟用中');
      toggle.vm.$emit('update:modelValue', false);
      await w.vm.$nextTick();
      expect(last(w)).toEqual({ all: [{ field: 5, op: 'userActive', value: false }] });
    });
  });
});

describe('ConditionEditor 清單上限提示（#239）', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('#239 提示與超量警告的數字跟著 limits.conditionListItems', async () => {
    const w = mountEditor({ modelValue: { all: [{ field: 3, op: 'in', value: ['a', 'b', 'c', 'd'] }] } });
    useIdentityStore().setNameLimits({ ...TEST_LIMITS, conditionListItems: 3 });
    await w.vm.$nextTick();
    expect(w.text()).toContain('最多 3 個');
    expect(w.text()).toContain('超過 3 個，只取前 3 個');
  });
});
