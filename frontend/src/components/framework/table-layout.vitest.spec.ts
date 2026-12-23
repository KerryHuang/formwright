import { describe, expect, it } from 'vitest';
import { layoutFor, TOGGLE_WIDTH } from './table-layout';

const columns = [{ minWidth: 100 }, { minWidth: 200 }, { minWidth: 100, secondary: true }];

describe('layoutFor（#278）', () => {
  it.each([
    [450, 'table'], [449, 'compact'], [350 + TOGGLE_WIDTH, 'compact'], [349 + TOGGLE_WIDTH, 'cards'],
  ])('容器 %i px → %s', (width, layout) => expect(layoutFor(columns, width, 50)).toBe(layout));

  it('寬度還沒量到、欄位沒給最小寬度時維持表格', () => {
    expect(layoutFor(columns, 0, 50)).toBe('table');
    expect(layoutFor([{}, { secondary: true }], 10, 50)).toBe('table');
  });

  it('沒有可收的欄，或全部都可收時，放不下就用卡片', () => {
    expect(layoutFor([{ minWidth: 300 }, { minWidth: 300 }], 500, 0)).toBe('cards');
    expect(layoutFor([{ minWidth: 300, secondary: true }, { minWidth: 300, secondary: true }], 500, 0)).toBe('cards');
  });
});
