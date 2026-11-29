import { describe, expect, it } from 'vitest';
import { rawCodes } from './raw-codes';

const dom = (html: string) => {
  const e = document.createElement('div');
  e.innerHTML = html;
  return e;
};

describe('rawCodes', () => {
  it('抓得到翻譯鍵字面，包含 aria-label 裡的', () => {
    expect(rawCodes(dom('<b>apps.upgrade.prop.nodes</b><button aria-label="designer.delete.kind.event"></button>')))
      .toEqual(['apps.upgrade.prop.nodes', 'designer.delete.kind.event']);
  });

  it('抓得到列出的代碼，相鄰元素黏在一起也抓得到', () => {
    expect(rawCodes(dom('<span>nodes</span><span>abc</span> 群組 #101、102'), ['nodes', '101', '102'])).toEqual(['nodes', '101', '102']);
  });

  it('一般文字、版號、信箱、圖示名稱、較長字詞裡的片段不算', () => {
    const html = '版本 1.2.0，寄到 a@menu.example；<i class="q-icon">stages</i> substages order_no 1010';
    expect(rawCodes(dom(html), ['stages', 'order', '101'])).toEqual([]);
  });
});
