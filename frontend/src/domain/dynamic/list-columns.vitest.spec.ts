import { describe, expect, it } from 'vitest';
import { listColumnFields } from './list-columns';
import type { ModuleSchema, SchemaField } from './types';

const field = (id: number, showInList = true): SchemaField => ({
  id, key: `f_${id}`, type: 'text', label: { 'zh-TW': `欄${id}` }, options: [],
  config: { required: false, readOnly: false, showInList, isFilterable: true, isSortable: true },
});
const block = (id: number, fields: SchemaField[]) => ({ id, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields });
const schema = {
  blocks: [block(1, [field(1), field(5), field(2, false)]), block(2, [field(4), field(3)])],
} as unknown as ModuleSchema;
const keys = (exclude: (string | null)[] = []) => listColumnFields(schema, exclude).map((f) => f.key);

describe('listColumnFields', () => {
  it('lists the show-in-list fields in block and field order', () => {
    expect(keys()).toEqual(['f_1', 'f_5', 'f_4', 'f_3']);
  });

  it('leaves out the excluded keys, such as the title field and the field pointing back', () => {
    expect(keys(['f_1', 'f_4'])).toEqual(['f_5', 'f_3']);
  });

  it('a hidden title field (null key) excludes nothing', () => {
    expect(keys([null])).toEqual(['f_1', 'f_5', 'f_4', 'f_3']);
  });
});
