import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { RecordBoardConfig } from 'src/domain/dynamic/record-board';
import type { ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import RecordBoardSettingsDialog from './RecordBoardSettingsDialog.vue';

const field = (id: number, type: SchemaField['type'], filterable = false): SchemaField => ({
  id, key: `f${id}`, type, label: { 'zh-TW': `欄${id}` }, options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: filterable, isSortable: false },
});
const schema: ModuleSchema = {
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    field(1, 'text'), field(2, 'enum', true), field(3, 'enum'), field(4, 'user', true), field(5, 'text'), field(6, 'text'),
  ] }],
};

function mountDialog(maxCardFields?: number, config?: RecordBoardConfig) {
  return mount(RecordBoardSettingsDialog, {
    attachTo: document.body,
    props: { modelValue: true, schema, config, maxCardFields },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
  });
}
const selects = (w: ReturnType<typeof mountDialog>) => w.findAllComponents(quasar.QSelect);
/** 對話框內容 teleport 到 body，依出現順序取：分欄、卡片欄位、顏色。 */
const cardSelect = (w: ReturnType<typeof mountDialog>) => selects(w)[1]!;
type Opt = { value: number; disable?: boolean };

describe('RecordBoardSettingsDialog', () => {
  afterEach(() => { document.body.innerHTML = ''; });

  it('group-by offers only groupable fields; card fields exclude the title and the group-by field', async () => {
    const w = mountDialog(6);
    await flushPromises();
    const groupBy = selects(w)[0]!;
    expect((groupBy.props('options') as Opt[]).map((o) => o.value)).toEqual([2, 4]);
    expect((cardSelect(w).props('options') as Opt[]).map((o) => o.value)).toEqual([3, 4, 5, 6]);
  });

  it('cannot add card fields before the limit is read back from /me', async () => {
    const w = mountDialog(undefined);
    await flushPromises();
    expect((cardSelect(w).props('options') as Opt[]).every((o) => o.disable)).toBe(true);
  });

  it('at the limit, unpicked card fields are disabled', async () => {
    const w = mountDialog(2, { version: 1, groupBy: 2, cardFields: [5, 6] });
    await flushPromises();
    const opts = cardSelect(w).props('options') as Opt[];
    expect(opts.filter((o) => o.disable).map((o) => o.value)).toEqual([3, 4]);
  });

  it('apply emits the normalized config (column order only for user or reference group-by)', async () => {
    const w = mountDialog(6, { version: 1, groupBy: 2, cardFields: [5], colorBy: 3, columnOrder: 'title' });
    await flushPromises();
    document.body.querySelector<HTMLElement>('[data-testid="board-settings-apply"]')!.click();
    await flushPromises();
    expect(w.emitted('apply')).toEqual([[{ version: 1, groupBy: 2, cardFields: [5], colorBy: 3, hideEmptyColumns: null, columnOrder: null }]]);
  });
});
