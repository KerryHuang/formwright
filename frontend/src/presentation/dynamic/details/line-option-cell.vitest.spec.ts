import { describe, expect, it } from 'vitest';
import type { LineOptionColumn } from 'src/domain/dynamic/types';
import { lineOptionCell } from './line-option-cell';

const col = (format: LineOptionColumn['format']): LineOptionColumn => ({ key: 'f_1', label: { 'zh-TW': '單價' }, format });

/** s3c6 走查 r2：挑選對話框的金額欄照記錄清單、詳情同一個格式化（千分位、有位數來源時不補零到上限，I-69）。 */
describe('lineOptionCell', () => {
  it('formats amounts like the record list: thousands separator, no padding when the scale comes from each record', () => {
    const price = col({ type: 'currency', scale: 6, scaleFrom: true });
    expect(lineOptionCell('85.000000', price, 'zh-TW')).toBe('85');
    expect(lineOptionCell('25920.000000', price, 'zh-TW')).toBe('25,920');
    expect(lineOptionCell('1234.500000', price, 'zh-TW')).toBe('1,234.5');
    const amount = col({ type: 'formula', scale: 6, resultType: 'currency', scaleFrom: true });
    expect(lineOptionCell('120.000000', amount, 'zh-TW')).toBe('120');
  });

  it('keeps the fixed scale of an amount without a scale source, and leaves other columns as the server text', () => {
    expect(lineOptionCell('1234.50', col({ type: 'currency', scale: 2, scaleFrom: false }), 'zh-TW')).toBe('1,234.50');
    expect(lineOptionCell('11957.000000', col({ type: 'formula', scale: 6, resultType: 'number', scaleFrom: true }), 'zh-TW')).toBe('11,957');   // #531
    expect(lineOptionCell('AB-001', col(null), 'zh-TW')).toBe('AB-001');
    // 有金額格式但文字不是數字（解析失敗）：照伺服器文字，不顯示 NaN 或空白
    expect(lineOptionCell('AB-001', col({ type: 'currency', scale: 6, scaleFrom: true }), 'zh-TW')).toBe('AB-001');
    expect(lineOptionCell('', col({ type: 'currency', scale: 6, scaleFrom: true }), 'zh-TW')).toBe('');
    expect(lineOptionCell(undefined, col({ type: 'currency', scale: 6, scaleFrom: true }), 'zh-TW')).toBe('');
  });
});
