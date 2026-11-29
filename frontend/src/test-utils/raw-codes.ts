import zhTW from 'shared/i18n/zh-TW/ui.json';

// `apps.upgrade.prop.nodes` 這種字面：第一段是 ui.json 的頂層分類，後面至少再一段
const KEY_LITERAL = new RegExp(`(?<![\\w.@-])(?:${Object.keys(zhTW).join('|')})(?:\\.[A-Za-z_$][\\w-]*)+`, 'g');
const READ_ALOUD = ['aria-label', 'title', 'placeholder', 'alt'];

/**
 * 畫面上看得到（或讀得出）的原始代碼（票 #119）：翻譯鍵字面，加上呼叫端列出的識別碼、屬性名、群組 id。
 * 逐個文字節點與屬性比，不用整段 textContent——相鄰元素黏在一起會讓邊界判斷漏掉。回傳找到的清單，空＝乾淨。
 */
export function rawCodes(root: Element, codes: string[] = []): string[] {
  const texts: string[] = [];
  const walker = root.ownerDocument.createTreeWalker(root, 4 /* NodeFilter.SHOW_TEXT */);
  // Material 圖示的文字是字型連字名稱（arrow_back），畫面上是圖示
  for (let n = walker.nextNode(); n; n = walker.nextNode()) if (!n.parentElement?.closest('.q-icon, style, script')) texts.push(n.textContent ?? '');
  for (const e of [root, ...root.querySelectorAll('*')])
    for (const a of READ_ALOUD) if (e.hasAttribute(a)) texts.push(e.getAttribute(a)!);

  const found = new Set<string>();
  for (const text of texts) {
    for (const m of text.match(KEY_LITERAL) ?? []) found.add(m);
    for (const code of codes)
      if (new RegExp(`(?<![\\w-])${code.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?![\\w-])`).test(text)) found.add(code);
  }
  return [...found];
}
