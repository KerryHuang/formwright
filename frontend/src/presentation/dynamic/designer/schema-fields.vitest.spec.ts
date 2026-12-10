import { describe, expect, it } from 'vitest';
import type { ModuleDetail } from 'src/domain/dynamic/types';
import { rollupTainted } from './schema-fields';

const field = (id: number, type: string, formula?: string) => ({
  id, key: `f${id}`, type, label: { 'zh-TW': `f${id}` }, status: 'Active', options: [], config: formula ? { formula } : {},
});
const mod = (...fields: ReturnType<typeof field>[]) => ({ blocks: [{ fields }] }) as unknown as ModuleDetail;

describe('rollupTainted', () => {
  it('follows formulas that read a rollup field', () => {
    expect([...rollupTainted(mod(field(1, 'rollup'), field(2, 'formula', '{1} + 1')))]).toEqual([1, 2]);
  });

  it('does not treat a numeric text literal as a field reference', () => {
    expect([...rollupTainted(mod(field(1, 'rollup'), field(2, 'formula', 'IF("{1}" = "x", 0, 1)')))]).toEqual([1]);
  });
});
