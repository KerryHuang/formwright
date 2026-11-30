import { describe, expect, it, vi } from 'vitest';
import th from 'shared/i18n/th/ui.json';
import vn from 'shared/i18n/vi/ui.json';
import en from 'shared/i18n/en-US/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { FORMULA_RESULT_TYPES } from './types';

// 換掉 shared 清單的內容：常數跟著變，才代表前端沒有自己的副本。
vi.mock('shared/formula-result-types.json', () => ({ default: ['number', 'from-shared'] }));

describe('formula result types', () => {
  it('come from the shared list (the backend embeds the same file)', () => {
    expect([...FORMULA_RESULT_TYPES]).toEqual(['number', 'from-shared']);
  });

  it('have a label in every built-in language', async () => {
    const real = await vi.importActual<{ default: string[] }>('shared/formula-result-types.json');
    expect(real.default.length).toBeGreaterThan(0);
    for (const ui of [zhTW, en, th, vn]) {
      const labels = (ui as unknown as { designer: { formula: { resultTypes: Record<string, string> } } }).designer.formula.resultTypes;
      for (const value of real.default) expect(labels[value]).toBeTruthy();
    }
  });
});
